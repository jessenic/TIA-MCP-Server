using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Siemens.Engineering;
using Siemens.Engineering.CrossReference;
using Siemens.Engineering.HmiUnified.HmiTags;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Tags;

namespace TiaOpennessMcp.Tia
{
    // Create, update (incl. in-place rename), delete and move of PLC tags, single or as a batch.
    // Every call runs in one Openness transaction: when any operation fails, or for a dry run, nothing is committed
    // and TIA Portal rolls the project back. A new or changed name is checked against the whole CPU (tags, constants,
    // blocks, PLC data types, system objects and technology objects), as tia_rename_plc_tag does. Delete and move
    // list the tag's "used by" cross-references and the Unified HMI tags that use it first.
    public partial class TiaManager
    {
        private const string TagTransactionText = "PLC tag changes (MCP)";

        // State shared by the operations of one call; the name scope and the HMI index are read once, when first needed.
        private sealed class PlcTagCallContext
        {
            private readonly Func<PlcTagNamespace> _buildNames;
            private readonly Func<List<HmiPlcTagEntry>> _buildHmi;
            private PlcTagNamespace? _names;
            private List<HmiPlcTagEntry>? _hmi;
            private List<string>? _plcIdentifiers;
            private readonly Func<List<string>> _buildIdentifiers;

            public PlcTagCallContext(Func<PlcTagNamespace> buildNames, Func<List<HmiPlcTagEntry>> buildHmi, Func<List<string>> buildIdentifiers)
            {
                _buildNames = buildNames;
                _buildHmi = buildHmi;
                _buildIdentifiers = buildIdentifiers;
            }

            public PlcTagNamespace Names => _names ??= _buildNames();
            /// <summary>False until a check needed the name scope; updates after a change are skipped until then.</summary>
            public bool NamesBuilt => _names != null;
            public List<HmiPlcTagEntry> Hmi => _hmi ??= _buildHmi();
            /// <summary>False when some Unified HMI target or table could not be read (valid after Hmi was read).</summary>
            public bool HmiComplete { get; set; } = true;
            public List<string> PlcIdentifiers => _plcIdentifiers ??= _buildIdentifiers();
            public bool HmiRead => _hmi != null;

            /// <summary>HMI tags whose PlcTag should follow a rename in this call, for the read-back after the commit.</summary>
            public List<RenamedHmiTag> RenamedHmiTags { get; } = new List<RenamedHmiTag>();

            /// <summary>
            /// Unified HMI tags that name a PLC tag this call deletes, moves or renames, with their PlcTag before the call.
            /// TIA Portal V21 clears such a link when it rolls back a delete, so it is checked and set again afterwards.
            /// </summary>
            public List<HmiBinding> HmiBindings { get; } = new List<HmiBinding>();

            public void RecordHmiBinding(HmiPlcTagEntry entry, string action)
            {
                HmiBinding? existing = HmiBindings.FirstOrDefault(binding => ReferenceEquals(binding.Entry.Tag, entry.Tag));
                if (existing == null)
                    HmiBindings.Add(new HmiBinding(entry, entry.PlcTag, action));
                else
                {
                    existing.LastAction = action;
                    existing.TextBeforeLastAction = entry.PlcTag;
                }
            }
        }

        private sealed class HmiBinding
        {
            public HmiBinding(HmiPlcTagEntry entry, string original, string action)
            {
                Entry = entry;
                Original = original;
                LastAction = action;
                TextBeforeLastAction = original;
            }

            public HmiPlcTagEntry Entry { get; }
            /// <summary>The PlcTag text before the call.</summary>
            public string Original { get; }
            public string LastAction { get; set; }
            public string TextBeforeLastAction { get; set; }
        }

        private sealed class RenamedHmiTag
        {
            public RenamedHmiTag(PlcTagOperationOutcome outcome, PlcTagHmiReference reference, HmiTag tag)
            {
                Outcome = outcome;
                Reference = reference;
                Tag = tag;
            }

            public PlcTagOperationOutcome Outcome { get; }
            public PlcTagHmiReference Reference { get; }
            public HmiTag Tag { get; }
        }

        private PlcTagCallContext CreatePlcTagCallContext(PlcSoftware plc, List<string> warnings)
        {
            PlcTagCallContext? context = null;
            context = new PlcTagCallContext(
                () => BuildPlcTagNamespace(plc, warnings),
                () =>
                {
                    List<HmiPlcTagEntry> entries = CollectHmiPlcTagEntries(warnings, out bool complete);
                    context!.HmiComplete = complete;
                    return entries;
                },
                () => CollectPlcIdentifiers(plc));
            return context;
        }

        public PlcTagToolResult ApplyPlcTagOperations(string operationName, string? plcName, List<PlcTagOperation> operations, bool dryRun)
        {
            var result = new PlcTagToolResult { Operation = operationName, DryRun = dryRun };
            string? inputError = PlcTagToolLogic.ValidateBatch(operations, single: operationName != "apply_plc_tag_batch");
            if (inputError != null)
                return result.Fail("invalid_input", inputError, plcName);

            PlcSoftware plc;
            try
            {
                plc = ResolveMutationPlc(plcName);
            }
            catch (PlcMutationRejectedException ex)
            {
                return result.Fail(ex.Status, ex.Message, plcName);
            }
            result.PlcName = plc.Name;

            Dictionary<string, string> initialState;
            try
            {
                initialState = ReadTagState(plc);
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                return result.Fail("api_failure", $"The PLC tags could not be read before the change: {ex.Message} Nothing was changed.", plc.Name);
            }
            PlcTagCallContext context = CreatePlcTagCallContext(plc, result.Warnings);

            bool failed = false;
            try
            {
                using (ExclusiveAccess access = _tiaPortal!.ExclusiveAccess(TagTransactionText))
                using (Transaction transaction = access.Transaction(_project!, TagTransactionText))
                {
                    for (int i = 0; i < operations.Count; i++)
                    {
                        var outcome = new PlcTagOperationOutcome
                        {
                            Index = i,
                            Action = operations[i].Action,
                            TagName = operations[i].TagName,
                            NewName = operations[i].NewName,
                            TablePath = BuildResultPath(operations[i].GroupPath, operations[i].TableName)
                        };
                        result.Operations.Add(outcome);
                        try
                        {
                            ApplyPlcTagOperation(plc, operations[i], outcome, context, reportOnlyDelete: false);
                        }
                        catch (PlcMutationRejectedException ex)
                        {
                            outcome.Status = ex.Status;
                            outcome.Message = ex.Message;
                        }
                        catch (Exception ex) when (ex is EngineeringException || ex is COMException)
                        {
                            outcome.Status = "api_failure";
                            outcome.Message = $"TIA Portal rejected the change: {ex.Message}";
                        }
                        catch (Exception ex) when (!IsFatalException(ex))
                        {
                            outcome.Status = "api_failure";
                            outcome.Message = $"The change failed: {ex.GetType().Name}: {ex.Message}";
                        }

                        if (outcome.Status != "ok")
                        {
                            failed = true;
                            break;
                        }
                    }

                    if (!failed && !dryRun)
                        transaction.CommitOnDispose();
                }
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException || ex is InvalidOperationException)
            {
                // The transaction itself (start, commit or rollback) failed.
                result.Success = false;
                result.Status = "api_failure";
                result.Committed = false;
                result.Message = $"The tag transaction failed: {ex.Message}. Read the tags back before retrying.";
                result.Warnings.Add("The project state is unknown; check the tags with tia_get_tags.");
                return result;
            }

            result.Committed = !failed && !dryRun;
            VerifyAfterTransaction(plc, initialState, result);
            RestoreHmiBindings(context, result);
            if (result.Committed)
                ReadBackRenamedHmiTags(context);
            bool rollbackUnverified = !result.Committed && result.Warnings.Any(w =>
                w.StartsWith("Verification after rollback", StringComparison.Ordinal) ||
                w.StartsWith("Verification read-back failed", StringComparison.Ordinal));
            foreach (var outcome in result.Operations)
                outcome.StaleHmiReferenceCount = PlcTagRenameLogic.CountStale(outcome.HmiReferences);

            if (failed)
            {
                var failure = result.Operations.Last();
                foreach (var done in result.Operations.Where(outcome => outcome.Status == "ok"))
                    done.Status = "rolled_back";
                result.Success = false;
                result.Status = rollbackUnverified ? "rollback_unverified" : failure.Status;
                result.Message = (operations.Count > 1 ? $"Operation {failure.Index} ({failure.Action} '{failure.TagName}') failed: " : "") +
                                 failure.Message +
                                 (rollbackUnverified
                                     ? " The transaction was rolled back, but the read-back shows tags that are not as before or could not be read (see warnings); check them with tia_get_tags."
                                     : " Nothing was changed; the transaction was rolled back.");
                foreach (var skipped in operations.Skip(result.Operations.Count).Select((op, k) => (op, k)))
                    result.Operations.Add(new PlcTagOperationOutcome
                    {
                        Index = result.Operations.Count,
                        Action = skipped.op.Action,
                        TagName = skipped.op.TagName,
                        NewName = skipped.op.NewName,
                        TablePath = BuildResultPath(skipped.op.GroupPath, skipped.op.TableName),
                        Status = "not_run"
                    });
            }
            else
            {
                if (dryRun)
                    foreach (var outcome in result.Operations)
                        outcome.Status = "checked";
                result.StaleHmiReferenceCount = result.Operations.Sum(outcome => outcome.StaleHmiReferenceCount);
                result.Success = result.Warnings.All(w => !w.StartsWith("Verification", StringComparison.Ordinal));
                result.Status = rollbackUnverified ? "rollback_unverified"
                    : !result.Success ? "verification_failed"
                    : dryRun ? "dry_run"
                    : result.StaleHmiReferenceCount > 0 ? "applied_with_stale_references" : "applied";
                result.Message = rollbackUnverified
                    ? "Dry run: every operation was run by TIA Portal inside a transaction that was rolled back, but the read-back shows tags that are not as before " +
                      "or could not be read (see warnings); check them with tia_get_tags."
                    : dryRun
                    ? "Dry run: every operation was run by TIA Portal inside a transaction that was rolled back. Nothing was changed."
                    : $"{operations.Count} operation(s) applied in one transaction and read back.";
                if (result.StaleHmiReferenceCount > 0 && !dryRun)
                    result.Message += $" {result.StaleHmiReferenceCount} Unified HMI tag(s) still name an old tag name (see HmiReferences with Updated=false); " +
                                      "set their PLC tag with hmi_create_tag or hmi_import_json.";
            }
            return result;
        }

        private static bool IsFatalException(Exception ex) =>
            ex is OutOfMemoryException || ex is StackOverflowException || ex is AccessViolationException ||
            ex is System.Threading.ThreadAbortException;

        public PlcTagToolResult DeletePlcTagWithReferenceCheck(string? plcName, PlcTagOperation operation, bool dryRun)
        {
            // A dry-run delete only reports the tag and its references; nothing is deleted or rolled back.
            if (!dryRun)
                return ApplyPlcTagOperations("delete_plc_tag", plcName, new List<PlcTagOperation> { operation }, false);

            var result = new PlcTagToolResult { Operation = "delete_plc_tag", DryRun = true };
            string? inputError = PlcTagToolLogic.ValidateOperation(operation);
            if (inputError != null)
                return result.Fail("invalid_input", inputError, plcName);
            try
            {
                var plc = ResolveMutationPlc(plcName);
                result.PlcName = plc.Name;
                var outcome = new PlcTagOperationOutcome
                {
                    Action = "delete",
                    TagName = operation.TagName,
                    TablePath = BuildResultPath(operation.GroupPath, operation.TableName)
                };
                result.Operations.Add(outcome);
                ApplyPlcTagOperation(plc, operation, outcome, CreatePlcTagCallContext(plc, result.Warnings), reportOnlyDelete: true);
                result.Success = outcome.Status == "planned";
                result.Status = result.Success ? "dry_run" : outcome.Status;
                result.Message = result.Success
                    ? "Dry run: the tag would be deleted. Nothing was changed."
                    : outcome.Message;
                return result;
            }
            catch (PlcMutationRejectedException ex)
            {
                if (result.Operations.Count == 1) { result.Operations[0].Status = ex.Status; result.Operations[0].Message = ex.Message; }
                return result.Fail(ex.Status, ex.Message, result.PlcName.Length > 0 ? result.PlcName : plcName);
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                return result.Fail("api_failure", ex.Message, result.PlcName.Length > 0 ? result.PlcName : plcName);
            }
        }

        private void ApplyPlcTagOperation(PlcSoftware plc, PlcTagOperation op, PlcTagOperationOutcome outcome, PlcTagCallContext context, bool reportOnlyDelete)
        {
            PlcTagTable table = ResolveTagTable(plc.TagTableGroup, op.TableName, op.GroupPath);
            string groupPath = NormalizePlcMutationGroupPath(op.GroupPath);
            outcome.TablePath = AppendPath(groupPath, table.Name);

            if (op.Action == "create")
            {
                if (context.Names.FindCollision(op.TagName, null) is string createClash)
                    throw new PlcMutationRejectedException("collision",
                        $"The name '{op.TagName}' is already used in PLC '{plc.Name}' by a {createClash}. PLC tag names must be unique in the whole CPU " +
                        "across all tag tables, constants, blocks, PLC data types and technology objects (compared case-insensitively). Existing tags are never overwritten.");
                AddOverlapWarning(context, op.LogicalAddress!, op.TagName, outcome);

                PlcTag created = table.Tags.Create(op.TagName, op.DataType!, op.LogicalAddress!);
                ApplyTagProperties(created, op);
                outcome.After = VerifyTag(table, op.TagName, groupPath, op, outcome);
                if (context.NamesBuilt) context.Names.SetTag(op.TagName, outcome.TablePath, outcome.After.LogicalAddress);
                outcome.Status = "ok";
                outcome.Message = "Tag created.";
                return;
            }

            PlcTag target = FindTagInTable(table, op.TagName, outcome.TablePath);
            outcome.Before = ReadPlcTagSnapshot(target, table.Name, groupPath);

            switch (op.Action)
            {
                case "update":
                {
                    string oldName = target.Name;
                    string finalName = op.NewName ?? oldName;
                    bool renamed = op.NewName != null && !string.Equals(op.NewName, oldName, StringComparison.Ordinal);
                    List<HmiPlcTagEntry> hmiUsers = new List<HmiPlcTagEntry>();
                    if (renamed)
                    {
                        if (context.Names.FindCollision(op.NewName!, oldName) is string renameClash)
                            throw new PlcMutationRejectedException("collision",
                                $"The name '{op.NewName}' is already used in PLC '{plc.Name}' by a {renameClash}. PLC tag names must be unique in the whole CPU " +
                                "across all tag tables, constants, blocks, PLC data types and technology objects (compared case-insensitively).");
                        if (ReadTagSafety(target))
                            outcome.Warnings.Add("This is a safety (F) tag. TIA Portal may refuse the rename or require the safety program password; the safety program must be compiled again.");
                        hmiUsers = context.Hmi.Where(entry => PlcTagRenameLogic.ReferencesPlcTag(entry.PlcTag, oldName)).ToList();
                        foreach (HmiPlcTagEntry entry in hmiUsers)
                            context.RecordHmiBinding(entry, "update");
                        target.Name = op.NewName;
                        context.Names.RenameTag(oldName, op.NewName!);
                        RecordRenamedHmiTags(context, outcome, hmiUsers, oldName, op.NewName!);
                    }
                    if ((op.DataType == null) != (op.LogicalAddress == null) &&
                        PlcTagToolLogic.CheckTypeFitsAddress(op.DataType ?? outcome.Before.DataType,
                            op.LogicalAddress ?? outcome.Before.LogicalAddress) is string widthError)
                        throw new PlcMutationRejectedException("invalid_input", widthError);
                    if (op.LogicalAddress != null && !PlcTagToolLogic.SameAddress(op.LogicalAddress, outcome.Before.LogicalAddress))
                        AddOverlapWarning(context, op.LogicalAddress, finalName, outcome);
                    SetTypeAndAddress(target, op.DataType, op.LogicalAddress);
                    ApplyTagProperties(target, op);
                    outcome.After = VerifyTag(table, finalName, groupPath, op, outcome);
                    if (context.NamesBuilt) context.Names.SetTag(finalName, outcome.TablePath, outcome.After.LogicalAddress);
                    outcome.Status = "ok";
                    outcome.Message = renamed
                        ? "Tag updated and renamed in place. TIA Portal updates the uses in program blocks (run tia_compile to check them) and Unified HMI tags on an " +
                          "integrated connection to this PLC (see HmiReferences). Not updated: HMI scripts that name the tag in a string, alarm and other texts, " +
                          "exports made before the rename and symbolic paths used with PLCSIM or online tools."
                        : "Tag updated.";
                    return;
                }
                case "delete":
                {
                    CheckReferences(target, op, outcome, "delete", context);
                    if (reportOnlyDelete)
                    {
                        outcome.Status = "planned";
                        outcome.Message = "The tag would be deleted.";
                        return;
                    }
                    target.Delete();
                    if (table.Tags.Find(op.TagName) != null)
                        throw new PlcMutationRejectedException("verification_failed", "Delete() returned but the tag is still in the table.");
                    if (context.NamesBuilt) context.Names.RemoveTag(op.TagName);
                    outcome.Status = "ok";
                    outcome.Message = outcome.References.Count > 0
                        ? "Tag deleted. What used it (see references) is left with an undefined tag: blocks no longer compile (\"Tag not defined\") and HMI tags lose their PLC tag until they are changed."
                        : "Tag deleted.";
                    return;
                }
                case "move":
                {
                    PlcTagTable destination = ResolveTagTable(plc.TagTableGroup, op.TargetTableName!, op.TargetGroupPath);
                    string destinationPath = NormalizePlcMutationGroupPath(op.TargetGroupPath);
                    outcome.TargetTablePath = AppendPath(destinationPath, destination.Name);
                    if (ReferenceEquals(destination, table) || destination.Equals(table))
                        throw new PlcMutationRejectedException("invalid_input", "The tag is already in the target tag table.");
                    if (ReadTagSafety(target))
                        throw new PlcMutationRejectedException("invalid_input",
                            $"Tag '{target.Name}' is a safety (F) tag. Moving deletes and creates the tag again, which this tool does not do for safety tags; move it in TIA Portal.");
                    CheckReferences(target, op, outcome, "move", context);

                    // Openness has no move: the tag is deleted and created again in the target table with the same
                    // name, data type, address, comments and HMI/OPC UA access flags.
                    PlcTagSnapshot before = outcome.Before;
                    var recreate = new PlcTagOperation
                    {
                        Action = "create",
                        TagName = before.Name,
                        DataType = before.DataType,
                        LogicalAddress = before.LogicalAddress,
                        Comments = before.Comments.Count > 0 ? new Dictionary<string, string>(before.Comments) : null,
                        ExternalAccessible = before.ExternalAccessible,
                        ExternalVisible = before.ExternalVisible,
                        ExternalWritable = before.ExternalWritable
                    };
                    target.Delete();
                    PlcTag moved = destination.Tags.Create(before.Name, before.DataType, before.LogicalAddress);
                    ApplyTagProperties(moved, recreate);
                    outcome.After = VerifyTag(destination, before.Name, destinationPath, recreate, outcome);
                    if (table.Tags.Find(before.Name) != null)
                        throw new PlcMutationRejectedException("verification_failed", "The tag is still in the source table after the move.");
                    if (context.NamesBuilt) context.Names.SetTag(before.Name, outcome.TargetTablePath, outcome.After.LogicalAddress);
                    outcome.Status = "ok";
                    outcome.Message = "Tag moved: deleted and created again with the same name, data type, address, comments and access flags. " +
                                      "Other tag data (for example ProDiag supervisions) is not carried over.";
                    if (outcome.References.Count > 0)
                        outcome.Warnings.Add("The tag is used (see references). Program blocks find it again by name; run tia_compile to confirm. " +
                                             "Unified HMI tags were not checked after the move; run hmi_compile to confirm they still resolve the PLC tag.");
                    return;
                }
            }
        }

        // TIA Portal V21 clears the PlcTag of a Unified HMI tag when it rolls back the delete of the PLC tag it names (seen
        // live after a dry-run move). After the transaction every recorded link is compared with what it should be and
        // set again when TIA dropped it: after a rollback the text before the call, after a committed move the same name.
        // A committed delete or rename is left alone (the rename read-back reports those).
        private static void RestoreHmiBindings(PlcTagCallContext context, PlcTagToolResult result)
        {
            foreach (HmiBinding binding in context.HmiBindings)
            {
                string? expected = !result.Committed ? binding.Original
                    : binding.LastAction == "move" ? binding.TextBeforeLastAction
                    : null;
                if (expected == null) continue;
                string tagName = SafeHmiTagName(binding.Entry.Tag);
                try
                {
                    string current = binding.Entry.Tag.PlcTag ?? "";
                    if (string.Equals(current, expected, StringComparison.Ordinal)) continue;
                    binding.Entry.Tag.PlcTag = expected;
                    string after = binding.Entry.Tag.PlcTag ?? "";
                    binding.Entry.PlcTag = after;
                    if (string.Equals(after, expected, StringComparison.Ordinal))
                        result.Warnings.Add($"HMI tag '{tagName}' in target '{binding.Entry.HmiTarget}' lost its PLC tag '{expected}' when TIA Portal " +
                                            (result.Committed ? "moved the PLC tag" : "rolled the transaction back") + $" (it read '{current}'); it was set again.");
                    else
                        result.Warnings.Add($"Verification after {(result.Committed ? "commit" : "rollback")}: HMI tag '{tagName}' in target '{binding.Entry.HmiTarget}' " +
                                            $"should name PLC tag '{expected}' but reads '{after}'; set it with hmi_create_tag.");
                }
                catch (Exception ex) when (ex is EngineeringException || ex is COMException)
                {
                    result.Warnings.Add($"Verification after {(result.Committed ? "commit" : "rollback")}: HMI tag '{tagName}' in target '{binding.Entry.HmiTarget}' " +
                                        $"could not be checked or set to PLC tag '{expected}': {ex.Message}");
                }
            }
        }

        // The HMI tags that named oldName. Whether TIA rewrote their PlcTag is read right after the rename, inside the
        // transaction (later operations then see the current text), and again after the commit. When a later rename in
        // the same call changes the same HMI tag again, only the later one is read back after the commit.
        private static void RecordRenamedHmiTags(PlcTagCallContext context, PlcTagOperationOutcome outcome, List<HmiPlcTagEntry> users, string oldName, string newName)
        {
            if (users.Count == 0) return;
            foreach (HmiPlcTagEntry entry in users)
            {
                PlcTagHmiReference reference = DescribeHmiPlcTagReference(entry, oldName, newName, context.PlcIdentifiers);
                outcome.HmiReferences.Add(reference);
                context.RenamedHmiTags.RemoveAll(tracked => ReferenceEquals(tracked.Tag, entry.Tag));
                try
                {
                    entry.PlcTag = entry.Tag.PlcTag ?? "";
                    reference.PlcTagAfter = entry.PlcTag;
                    reference.Updated = string.Equals(reference.PlcTagAfter, reference.ExpectedAfter, StringComparison.Ordinal);
                }
                catch (Exception ex) when (ex is EngineeringException || ex is COMException)
                {
                    reference.Updated = null;
                }
                context.RenamedHmiTags.Add(new RenamedHmiTag(outcome, reference, entry.Tag));
            }
            AddHmiScanWarnings(outcome.HmiReferences, oldName, outcome.Warnings);
        }

        private static void ReadBackRenamedHmiTags(PlcTagCallContext context)
        {
            foreach (RenamedHmiTag tracked in context.RenamedHmiTags)
            {
                PlcTagHmiReference reference = tracked.Reference;
                try
                {
                    reference.PlcTagAfter = tracked.Tag.PlcTag;
                    reference.Updated = string.Equals(reference.PlcTagAfter, reference.ExpectedAfter, StringComparison.Ordinal);
                }
                catch (Exception ex) when (ex is EngineeringException || ex is COMException)
                {
                    reference.Updated = null;
                    tracked.Outcome.Warnings.Add($"HMI tag '{reference.HmiTag}' in target '{reference.HmiTarget}' could not be read back after the commit: {ex.Message}");
                }
            }
        }
        // Comments and access flags; name, data type and address are set by the caller.
        private void ApplyTagProperties(PlcTag tag, PlcTagOperation op)
        {
            if (op.Comment != null || op.Comments != null)
                SetComments(tag.Comment, op.Comment, op.Comments);
            if (op.ExternalAccessible.HasValue) tag.ExternalAccessible = op.ExternalAccessible.Value;
            if (op.ExternalVisible.HasValue) tag.ExternalVisible = op.ExternalVisible.Value;
            if (op.ExternalWritable.HasValue) tag.ExternalWritable = op.ExternalWritable.Value;
        }

        private static void SetTypeAndAddress(PlcTag tag, string? dataType, string? address)
        {
            if (dataType == null && address == null) return;
            if (dataType != null && address != null)
            {
                // Some changes need the address first (Bool %I1.5 -> Int %IW2), others the type first.
                try
                {
                    tag.DataTypeName = dataType;
                    tag.LogicalAddress = address;
                }
                catch (Exception first) when (first is EngineeringException || first is COMException)
                {
                    try
                    {
                        tag.LogicalAddress = address;
                        tag.DataTypeName = dataType;
                    }
                    catch (Exception second) when (second is EngineeringException || second is COMException)
                    {
                        throw new PlcMutationRejectedException("api_failure",
                            $"TIA Portal rejected data type '{dataType}' with address '{address}': {first.Message}");
                    }
                }
                return;
            }
            if (dataType != null) tag.DataTypeName = dataType;
            if (address != null) tag.LogicalAddress = address;
        }

        private void SetComments(MultilingualText text, string? editingLanguageComment, Dictionary<string, string>? comments)
        {
            var settings = _project!.LanguageSettings;
            if (editingLanguageComment != null)
            {
                Language editing = settings.EditingLanguage;
                MultilingualTextItem? item = text.Items.Find(editing);
                if (item == null)
                    throw new PlcMutationRejectedException("invalid_input",
                        $"The editing language '{editing.Culture.Name}' has no comment entry on this tag.");
                item.Text = editingLanguageComment;
            }
            if (comments == null) return;
            foreach (var pair in comments)
            {
                Language? language = settings.Languages.FirstOrDefault(candidate =>
                    string.Equals(candidate.Culture.Name, pair.Key.Trim(), StringComparison.OrdinalIgnoreCase));
                MultilingualTextItem? item = language == null ? null : text.Items.Find(language);
                if (item == null)
                {
                    string active = string.Join(", ", text.Items.Select(i => i.Language.Culture.Name));
                    throw new PlcMutationRejectedException("invalid_input",
                        $"Comment language '{pair.Key}' is not an active project language. Active languages: {active}.");
                }
                item.Text = pair.Value ?? "";
            }
        }

        private PlcTagSnapshot VerifyTag(PlcTagTable table, string name, string groupPath, PlcTagOperation op, PlcTagOperationOutcome outcome)
        {
            PlcTag? tag = table.Tags.Find(name);
            if (tag == null || !string.Equals(tag.Name, name, StringComparison.Ordinal))
                throw new PlcMutationRejectedException("verification_failed", $"Tag '{name}' was not found in table '{table.Name}' on read-back.");
            PlcTagSnapshot snapshot = ReadPlcTagSnapshot(tag, table.Name, groupPath);

            var mismatches = new List<string>();
            if (op.DataType != null && !PlcTagToolLogic.SameDataType(op.DataType, snapshot.DataType))
                mismatches.Add($"data type is '{snapshot.DataType}', not '{op.DataType}'");
            if (op.LogicalAddress != null && !PlcTagToolLogic.SameAddress(snapshot.LogicalAddress, op.LogicalAddress))
                mismatches.Add($"address is '{snapshot.LogicalAddress}', not '{op.LogicalAddress}'");
            if (op.Comment != null && !string.Equals(snapshot.Comment, op.Comment, StringComparison.Ordinal) &&
                !string.Equals(ReadCommentFor(tag, _project!.LanguageSettings.EditingLanguage), op.Comment, StringComparison.Ordinal))
                mismatches.Add("the editing-language comment differs");
            if (op.Comments != null)
                foreach (var pair in op.Comments)
                {
                    snapshot.Comments.TryGetValue(FindCultureKey(snapshot.Comments, pair.Key) ?? pair.Key, out string? actual);
                    if (!string.Equals(actual ?? "", pair.Value ?? "", StringComparison.Ordinal))
                        mismatches.Add($"comment '{pair.Key}' differs");
                }
            if (op.ExternalAccessible.HasValue && snapshot.ExternalAccessible != op.ExternalAccessible)
                mismatches.Add($"external_accessible is {snapshot.ExternalAccessible}");
            if (op.ExternalVisible.HasValue && snapshot.ExternalVisible != op.ExternalVisible)
                mismatches.Add($"external_visible is {snapshot.ExternalVisible}");
            if (op.ExternalWritable.HasValue && snapshot.ExternalWritable != op.ExternalWritable)
                mismatches.Add($"external_writable is {snapshot.ExternalWritable}");
            if (mismatches.Count > 0)
                throw new PlcMutationRejectedException("verification_failed",
                    $"Read-back of '{name}' does not match the request: {string.Join("; ", mismatches)}. TIA Portal may have adjusted a dependent value.");
            return snapshot;
        }

        private static string? FindCultureKey(Dictionary<string, string> texts, string culture) =>
            texts.Keys.FirstOrDefault(key => string.Equals(key, culture, StringComparison.OrdinalIgnoreCase));

        private static string ReadCommentFor(PlcTag tag, Language language)
        {
            try { return tag.Comment.Items.Find(language)?.Text ?? ""; }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException) { return ""; }
        }

        private void CheckReferences(PlcTag tag, PlcTagOperation op, PlcTagOperationOutcome outcome, string verb, PlcTagCallContext context)
        {
            string name = tag.Name;
            outcome.References = ReadTagReferences(tag, out bool known, out string? readError);
            if (readError != null)
                outcome.Warnings.Add($"The cross-references of '{name}' could not be read: {readError}");

            // Unified HMI tags that name the tag. TIA's cross-references list those on an integrated connection to this PLC
            // (checked live on V21); the scan adds the ones they miss and is skipped for the ones they list.
            var hmiEntries = context.Hmi.Where(entry => PlcTagRenameLogic.ReferencesPlcTag(entry.PlcTag, name)).ToList();
            var hmiUsers = hmiEntries.Select(entry => DescribeHmiPlcTagReference(entry, name, name, context.PlcIdentifiers)).ToList();
            for (int i = 0; i < hmiEntries.Count; i++)
            {
                if (hmiUsers[i].PlcMatch != PlcTagRenameLogic.OtherPlc)
                    context.RecordHmiBinding(hmiEntries[i], verb);
            }
            foreach (PlcTagHmiReference reference in hmiUsers.Where(reference => reference.PlcMatch != PlcTagRenameLogic.OtherPlc))
            {
                // TIA's cross-references list HMI tags on an integrated connection themselves ("@HMI_Tag ▶ Property.PLC tag").
                if (outcome.References.Any(existing => existing.ObjectType.StartsWith("HMI", StringComparison.OrdinalIgnoreCase) &&
                                                       existing.Location.StartsWith("@" + reference.HmiTag + " ", StringComparison.Ordinal)))
                    continue;
                outcome.References.Add(new PlcTagReference
                {
                    Object = $"{reference.HmiDevice}/{reference.HmiTarget}/{(reference.TableGroup == null ? "" : reference.TableGroup + "/")}{reference.TableName}/{reference.HmiTag}",
                    ObjectType = "Unified HMI tag",
                    Location = $"PlcTag '{reference.PlcTagBefore}'" + (reference.Connection == null ? "" : $", connection '{reference.Connection}'"),
                    Access = reference.PlcMatch == PlcTagRenameLogic.UnknownPlc ? "connection partner unknown" : ""
                });
            }
            int otherPlc = hmiUsers.Count(reference => reference.PlcMatch == PlcTagRenameLogic.OtherPlc);
            if (otherPlc > 0)
                outcome.Warnings.Add($"{otherPlc} Unified HMI tag(s) name '{name}' through a connection to another PLC; they are not counted as references.");
            if (!context.HmiComplete)
            {
                // Uses that could not be read are unknown uses: 'fail' then refuses (references_unknown).
                known = false;
                outcome.Warnings.Add("Some Unified HMI tags could not be read (see the call's warnings), so HMI uses of the tag may be missing.");
            }

            outcome.ReferencesKnown = known;
            if (PlcTagToolLogic.DecideReferencedTag(outcome.References.Count, known, op.OnReferenced ?? PlcTagToolLogic.DefaultOnReferenced(verb)) == "refuse")
            {
                throw new PlcMutationRejectedException(outcome.References.Count > 0 ? "referenced" : "references_unknown", outcome.References.Count > 0
                    ? $"Tag '{name}' is used in {outcome.References.Count} place(s) (see references); not going to {verb} it. " +
                      "Pass on_referenced 'ignore' to " + verb + " it anyway" +
                      (verb == "delete" ? ", or give it a new name with tia_rename_plc_tag (dry_run first), which keeps the references." : ".")
                    : $"The uses of tag '{name}' could not be read completely (cross-references or Unified HMI tags; see warnings), so its use is unknown; " +
                      $"pass on_referenced 'ignore' to {verb} it anyway.");
            }
        }

        private static List<PlcTagReference> ReadTagReferences(PlcTag tag, out bool known, out string? error)
        {
            var references = new List<PlcTagReference>();
            error = null;
            known = false;
            try
            {
                CrossReferenceService? service = tag.GetService<CrossReferenceService>();
                if (service == null)
                {
                    error = "TIA Portal's cross-reference service is not available for the tag.";
                    return references;
                }

                CrossReferenceResult crossReferences = service.GetCrossReferences(CrossReferenceFilter.ObjectsWithReferences);
                void Walk(SourceObject source)
                {
                    foreach (ReferenceObject reference in source.References)
                    {
                        foreach (Location location in reference.Locations)
                        {
                            if (location.ReferenceType != ReferenceType.UsedBy) continue;
                            references.Add(new PlcTagReference
                            {
                                Object = string.IsNullOrEmpty(reference.Path) ? reference.Name : reference.Path,
                                ObjectType = reference.TypeName ?? "",
                                Location = location.ReferenceLocation ?? location.Name ?? "",
                                Access = location.Access.ToString()
                            });
                        }
                    }
                    foreach (SourceObject child in source.Children) Walk(child);
                }
                foreach (SourceObject source in crossReferences.Sources) Walk(source);
                known = true;
                return references;
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException || ex is InvalidOperationException)
            {
                references.Clear();
                error = ex.Message;
                return references;
            }
        }

        private static void AddOverlapWarning(PlcTagCallContext context, string address, string tagName, PlcTagOperationOutcome outcome)
        {
            List<string> overlaps = context.Names.FindOverlaps(address, tagName);
            if (overlaps.Count > 0)
                outcome.Warnings.Add($"Address {address} overlaps the memory of {string.Join(", ", overlaps)}.");
        }

        private static PlcTag FindTagInTable(PlcTagTable table, string tagName, string tablePath)
        {
            PlcTag? tag = table.Tags.Find(tagName);
            if (tag != null && string.Equals(tag.Name, tagName, StringComparison.Ordinal))
                return tag;
            var caseOnly = table.Tags.Cast<PlcTag>()
                .FirstOrDefault(candidate => string.Equals(candidate.Name, tagName, StringComparison.OrdinalIgnoreCase));
            throw new PlcMutationRejectedException("not_found",
                $"Tag '{tagName}' was not found in tag table '{tablePath}'." +
                (caseOnly != null ? $" Names are matched exactly; did you mean '{caseOnly.Name}'?" : ""));
        }

        /// <summary>
        /// Every name in the CPU a PLC tag name must not clash with: all tags (with table and address) and the
        /// constants, program blocks, PLC data types, system objects and technology objects. The same scope as
        /// tia_rename_plc_tag; constants that cannot be read are skipped with a warning.
        /// </summary>
        private static PlcTagNamespace BuildPlcTagNamespace(PlcSoftware plc, List<string> warnings)
        {
            List<PlcTagTableLocation> tables = CollectPlcTagTableLocations(plc.TagTableGroup);
            var others = CollectPlcConstantNames(tables, warnings)
                .Concat(CollectPlcBlockLocations(plc.BlockGroup).Select(location => new KeyValuePair<string, string>(location.Name, "program block")))
                .Concat(CollectPlcTypeLocations(plc.TypeGroup).Select(location => new KeyValuePair<string, string>(location.Name, "PLC data type")))
                .Concat(CollectSystemObjectNames(plc).Select(name => new KeyValuePair<string, string>(name, "system block or system data type")))
                .Concat(CollectTechnologyObjectNames(plc).Select(name => new KeyValuePair<string, string>(name, "technology object")));
            var names = new PlcTagNamespace(others);
            foreach (PlcTagLocation location in CollectPlcTagLocations(tables))
                names.SetTag(location.Name, AppendPath(location.GroupPath, location.TableName), ReadTagText(() => location.Tag.LogicalAddress));
            return names;
        }

        private static IEnumerable<(PlcTagTable Table, string GroupPath)> EnumeratePlcTagTables(PlcTagTableGroup group, string path)
        {
            foreach (PlcTagTable table in group.TagTables) yield return (table, path);
            foreach (PlcTagTableUserGroup sub in group.Groups)
                foreach (var entry in EnumeratePlcTagTables(sub, string.IsNullOrEmpty(path) ? sub.Name : $"{path}/{sub.Name}"))
                    yield return entry;
        }

        private static IEnumerable<(PlcTag Tag, PlcTagTable Table, string GroupPath)> EnumeratePlcTags(PlcTagTableGroup root, string path)
        {
            foreach (var (table, groupPath) in EnumeratePlcTagTables(root, path))
                foreach (PlcTag tag in table.Tags) yield return (tag, table, groupPath);
        }

        // Name -> "group/table|type|address|access flags|comments" of every tag in the PLC.
        private static Dictionary<string, string> ReadTagState(PlcSoftware plc)
        {
            var state = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (tag, table, groupPath) in EnumeratePlcTags(plc.TagTableGroup, ""))
            {
                string comments = string.Join(";", ReadMultilingualTexts(tag.Comment).OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(pair => pair.Key + "=" + pair.Value));
                string flags;
                try
                {
                    flags = (tag.ExternalAccessible ? "A" : "-") + (tag.ExternalVisible ? "V" : "-") + (tag.ExternalWritable ? "W" : "-");
                }
                catch (Exception ex) when (ex is EngineeringException || ex is COMException)
                {
                    flags = "???";
                }
                state[tag.Name] = AppendPath(groupPath, table.Name) + "|" + tag.DataTypeName + "|" + tag.LogicalAddress + "|" + flags + "|" + comments;
            }
            return state;
        }

        private void VerifyAfterTransaction(PlcSoftware plc, Dictionary<string, string> initialState, PlcTagToolResult result)
        {
            // After commit: the net effect of the operations must be there (a later operation may change what an earlier
            // one wrote). After rollback: every touched name must be exactly as before.
            try
            {
                Dictionary<string, string> current = ReadTagState(plc);
                if (result.Committed)
                {
                    Dictionary<string, string?> expected = PlcTagToolLogic.ExpectedTagLocations(result.Operations
                        .Where(outcome => outcome.Status == "ok")
                        .Select(outcome => new PlcTagStep
                        {
                            Action = outcome.Action,
                            TagName = outcome.TagName,
                            BeforeName = outcome.Before?.Name,
                            AfterName = outcome.After?.Name,
                            AfterTablePath = outcome.After == null ? null : AppendPath(outcome.After.GroupPath, outcome.After.TableName)
                        }));
                    foreach (var entry in expected)
                    {
                        bool exists = current.TryGetValue(entry.Key, out string? found);
                        if (entry.Value == null && exists)
                            result.Warnings.Add($"Verification after commit: tag '{entry.Key}' still exists, but the operations removed or renamed it.");
                        else if (entry.Value != null && (!exists || !found!.StartsWith(entry.Value + "|", StringComparison.Ordinal)))
                            result.Warnings.Add($"Verification after commit: tag '{entry.Key}' is not in tag table '{entry.Value}' as written.");
                    }
                    return;
                }

                var touched = new HashSet<string>(StringComparer.Ordinal);
                foreach (var outcome in result.Operations)
                {
                    touched.Add(outcome.TagName);
                    if (outcome.NewName != null) touched.Add(outcome.NewName);
                    if (outcome.Before != null) touched.Add(outcome.Before.Name);
                    if (outcome.After != null) touched.Add(outcome.After.Name);
                }
                foreach (string name in touched)
                {
                    initialState.TryGetValue(name, out string? before);
                    current.TryGetValue(name, out string? now);
                    if (!string.Equals(before, now, StringComparison.Ordinal))
                        result.Warnings.Add($"Verification after rollback: tag '{name}' is not back as it was " +
                                            $"(before: {before ?? "absent"}, now: {now ?? "absent"}); check it in TIA Portal.");
                }
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                result.Warnings.Add($"Verification read-back failed: {ex.Message}");
            }
        }

        internal PlcTagSnapshot ReadPlcTagSnapshot(PlcTag tag, string tableName, string groupPath)
        {
            Dictionary<string, string> comments = ReadMultilingualTexts(tag.Comment);
            return new PlcTagSnapshot
            {
                Name = tag.Name,
                DataType = tag.DataTypeName,
                LogicalAddress = tag.LogicalAddress,
                Comment = PickProjectComment(comments),
                Comments = comments,
                ExternalAccessible = tag.ExternalAccessible,
                ExternalVisible = tag.ExternalVisible,
                ExternalWritable = tag.ExternalWritable,
                TableName = tableName,
                GroupPath = groupPath
            };
        }

        /// <summary>Non-empty texts of a multilingual text by culture name (fi-FI, en-US, ...).</summary>
        private static Dictionary<string, string> ReadMultilingualTexts(MultilingualText? text)
        {
            var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (text == null) return texts;
            try
            {
                foreach (MultilingualTextItem item in text.Items)
                {
                    string value = item.Text ?? "";
                    if (value.Length > 0) texts[item.Language.Culture.Name] = value;
                }
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException) { }
            return texts;
        }

        /// <summary>The comment in the project's editing language, else its reference language, else the first non-empty one.</summary>
        private string PickProjectComment(Dictionary<string, string> texts)
        {
            if (texts.Count == 0) return "";
            string? editing = null, reference = null;
            try
            {
                editing = _project?.LanguageSettings.EditingLanguage?.Culture.Name;
                reference = _project?.LanguageSettings.ReferenceLanguage?.Culture.Name;
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException) { }
            return PlcTagToolLogic.PickComment(texts, editing, reference);
        }

        private string ReadPlcTagComment(PlcTag tag, string? editingCulture, string? referenceCulture)
        {
            try
            {
                return PlcTagToolLogic.PickComment(ReadMultilingualTexts(tag.Comment), editingCulture, referenceCulture);
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                return "";
            }
        }

        /// <summary>The project comment (a multilingual text): editing language, then reference language, then any.</summary>
        private string ReadProjectComment()
        {
            try
            {
                ReadProjectCommentCultures(out string? editing, out string? reference);
                return PlcTagToolLogic.PickComment(ReadMultilingualTexts(_project!.Comment), editing, reference);
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                return "";
            }
        }

        /// <summary>The culture names of the project's editing and reference languages; null when not readable.</summary>
        private void ReadProjectCommentCultures(out string? editing, out string? reference)
        {
            editing = null;
            reference = null;
            try
            {
                editing = _project?.LanguageSettings.EditingLanguage?.Culture.Name;
                reference = _project?.LanguageSettings.ReferenceLanguage?.Culture.Name;
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException) { }
        }
    }

    public class PlcTagSnapshot
    {
        public string Name { get; set; } = "";
        public string DataType { get; set; } = "";
        public string LogicalAddress { get; set; } = "";
        public string Comment { get; set; } = "";
        public Dictionary<string, string> Comments { get; set; } = new Dictionary<string, string>();
        public bool ExternalAccessible { get; set; }
        public bool ExternalVisible { get; set; }
        public bool ExternalWritable { get; set; }
        public string TableName { get; set; } = "";
        public string GroupPath { get; set; } = "";
    }

    public class PlcTagReference
    {
        public string Object { get; set; } = "";
        public string ObjectType { get; set; } = "";
        public string Location { get; set; } = "";
        public string Access { get; set; } = "";
    }

    public class PlcTagOperationOutcome
    {
        public int Index { get; set; }
        public string Action { get; set; } = "";
        public string Status { get; set; } = "";
        public string TagName { get; set; } = "";
        public string TablePath { get; set; } = "";
        public string? NewName { get; set; }
        public string? TargetTablePath { get; set; }
        public string Message { get; set; } = "";
        public PlcTagSnapshot? Before { get; set; }
        public PlcTagSnapshot? After { get; set; }
        public bool? ReferencesKnown { get; set; }
        public List<PlcTagReference> References { get; set; } = new List<PlcTagReference>();
        /// <summary>update with new_name: the Unified HMI tags that named the old name and whether TIA rewrote them.</summary>
        public List<PlcTagHmiReference> HmiReferences { get; set; } = new List<PlcTagHmiReference>();
        public int StaleHmiReferenceCount { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public class PlcTagToolResult
    {
        public bool Success { get; set; }
        public string Operation { get; set; } = "";
        public string Status { get; set; } = "";
        public string PlcName { get; set; } = "";
        public bool DryRun { get; set; }
        public bool Committed { get; set; }
        /// <summary>Unified HMI tags that still name an old tag name after a rename (Updated=false, not another PLC's).</summary>
        public int StaleHmiReferenceCount { get; set; }
        public string Message { get; set; } = "";
        public List<PlcTagOperationOutcome> Operations { get; set; } = new List<PlcTagOperationOutcome>();
        public List<string> Warnings { get; set; } = new List<string>();

        public PlcTagToolResult Fail(string status, string message, string? plcName)
        {
            Success = false;
            Status = status;
            Message = message;
            PlcName = plcName ?? PlcName;
            return this;
        }
    }
}
