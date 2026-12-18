using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Siemens.Engineering;
using Siemens.Engineering.HmiUnified;
using Siemens.Engineering.HmiUnified.HmiConnections;
using Siemens.Engineering.HmiUnified.HmiTags;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Tags;

namespace TiaOpennessMcp.Tia
{
    // In-place rename of one PLC tag (tag-table tag) with exact-name resolution, a CPU-wide collision check,
    // a best-effort scan of Unified HMI tags that reference it, and exact read-back. Scope: the PLC software's
    // own tag tables (PlcSoftware.TagTableGroup); tags inside S7-1500 software units are not searched.
    public partial class TiaManager
    {
        private const string PlcTagScopeNote = "Only the PLC software's own tag tables are searched; tags inside software units are not.";

        private static readonly string[] PlcTagRenameNotScanned =
        {
            "Tags inside S7-1500 software units",
            "HMI script code that names the PLC tag in a string",
            "Faceplate interfaces and library types",
            "PLC alarm, ProDiag and other texts that name the tag",
            "Classic (non-Unified) HMI devices, other projects and libraries",
            "Program text, SIMATIC SD or XML exports made before the rename"
        };

        public PlcTagRenameResult RenamePlcTag(
            string? plcName,
            string tagName,
            string newName,
            string? tableName = null,
            string? groupPath = null,
            string? onConflict = null,
            bool dryRun = false)
        {
            var result = new PlcTagRenameResult
            {
                PlcName = plcName ?? "",
                OldName = tagName ?? "",
                Name = newName ?? "",
                TableName = tableName,
                GroupPath = groupPath,
                DryRun = dryRun,
                NotScanned = PlcTagRenameNotScanned.ToList()
            };
            bool mutationStarted = false;
            try
            {
                string? group = ValidateRenameInput(tagName!, "tag_name", newName!, groupPath, onConflict, out string? inputError);
                inputError ??= PlcTagRenameLogic.CheckNewTagName(newName);
                if (inputError == null && tableName != null)
                    inputError = PlcBlockToolLogic.CheckLookupName(tableName, "table_name");
                if (inputError != null)
                    return FailPlcTagRename(result, "invalid_input", inputError);
                result.GroupPath = group;

                PlcSoftware plc = ResolveMutationPlc(plcName);
                result.PlcName = plc.Name;

                List<PlcTagTableLocation> tables = CollectPlcTagTableLocations(plc.TagTableGroup);
                List<PlcTagLocation> allTags = CollectPlcTagLocations(tables);
                var candidates = allTags
                    .Where(location => group == null || string.Equals(location.GroupPath, group, StringComparison.Ordinal))
                    .Where(location => tableName == null || string.Equals(location.TableName, tableName, StringComparison.Ordinal))
                    .ToList();
                List<KeyValuePair<string, string>> constants = CollectPlcConstantNames(tables, result.Warnings);
                List<PlcTypeLocation> allTypes = CollectPlcTypeLocations(plc.TypeGroup);
                List<PlcBlockLocation> allBlocks = CollectPlcBlockLocations(plc.BlockGroup);

                NameSelection selection = PlcBlockToolLogic.SelectExactName(candidates.Select(location => location.Name).ToList(), tagName!);
                if (selection.Status != "ok")
                {
                    string message = selection.Status == "ambiguous"
                        ? $"More than one PLC tag is named '{tagName}'; pass table_name and group_path to select one."
                        : PlcTagNotFoundMessage(tagName!, tableName, group, tables, allTags, constants, allBlocks, allTypes, selection.Hint);
                    return FailPlcTagRename(result, selection.Status, message);
                }

                PlcTagLocation target = candidates[selection.Index];
                string oldName = target.Name;
                result.TableName = target.TableName;
                result.GroupPath = target.GroupPath;
                result.TargetPath = target.TablePath + "/" + oldName;
                result.DataType = ReadTagText(() => target.Tag.DataTypeName);
                result.LogicalAddress = ReadTagText(() => target.Tag.LogicalAddress);
                result.IsSafety = ReadTagSafety(target.Tag);

                var scope = allTags.Where(location => !ReferenceEquals(location, target))
                    .Select(location => new KeyValuePair<string, string>(location.Name, $"PLC tag in tag table '{location.TablePath}'"))
                    .Concat(constants)
                    .Concat(allBlocks.Select(location => new KeyValuePair<string, string>(location.Name, "program block")))
                    .Concat(allTypes.Select(location => new KeyValuePair<string, string>(location.Name, "PLC data type")))
                    .Concat(CollectSystemObjectNames(plc).Select(name => new KeyValuePair<string, string>(name, "system block or system data type")))
                    .Concat(CollectTechnologyObjectNames(plc).Select(name => new KeyValuePair<string, string>(name, "technology object")));
                string? clash = PlcTagRenameLogic.FindCollision(scope, newName!);
                if (clash != null)
                {
                    return FailPlcTagRename(result, "collision",
                        $"The name '{newName}' is already used in PLC '{plc.Name}' by a {clash}. PLC tag names must be unique in the whole CPU " +
                        "across all tag tables, constants, blocks and technology objects (compared case-insensitively). Nothing was renamed.");
                }

                if (result.IsSafety)
                    result.Warnings.Add("This is a safety (F) tag. TIA Portal may refuse the rename or require the safety program password; the safety program must be compiled again.");

                List<string> plcIdentifiers = CollectPlcIdentifiers(plc);
                var hmiTags = new List<HmiTag>();
                ScanHmiPlcTagReferences(oldName, newName!, plcIdentifiers, result, hmiTags);

                if (dryRun)
                {
                    result.Success = true;
                    result.Status = "dry_run";
                    result.Message = $"Dry run: nothing was changed. PLC tag '{oldName}' in tag table '{target.TablePath}' can be renamed to '{newName}'; no name clash was found. " +
                        "HmiReferences lists the Unified HMI tags whose PlcTag refers to it.";
                    return result;
                }

                mutationStarted = true;
                try
                {
                    target.Tag.Name = newName;
                }
                catch (Exception setterException) when (setterException is EngineeringException || setterException is COMException)
                {
                    // TIA rejected the new name; report no partial change when the read-back still shows the old name.
                    mutationStarted = !NameUnchanged(() => CollectPlcTagLocations(CollectPlcTagTableLocations(plc.TagTableGroup)).Select(TagEntry),
                        target.TablePath, oldName, newName!);
                    throw;
                }

                result.TargetPath = target.TablePath + "/" + newName;
                var readBack = CollectPlcTagLocations(CollectPlcTagTableLocations(plc.TagTableGroup))
                    .Where(location => string.Equals(location.TablePath, target.TablePath, StringComparison.Ordinal))
                    .ToList();
                List<PlcTagLocation> renamed = readBack.Where(location => string.Equals(location.Name, newName, StringComparison.Ordinal)).ToList();
                if (renamed.Count != 1 || readBack.Any(location => string.Equals(location.Name, oldName, StringComparison.Ordinal)))
                    return VerifyFailPlcTagRename(result, $"The renamed PLC tag could not be verified by exact-name read-back in tag table '{target.TablePath}'.");
                string? dataTypeAfter = ReadTagText(() => renamed[0].Tag.DataTypeName);
                string? addressAfter = ReadTagText(() => renamed[0].Tag.LogicalAddress);
                if (!string.Equals(dataTypeAfter, result.DataType, StringComparison.Ordinal) ||
                    !string.Equals(addressAfter, result.LogicalAddress, StringComparison.Ordinal))
                    return VerifyFailPlcTagRename(result,
                        $"The renamed PLC tag reads data type '{dataTypeAfter}' and address '{addressAfter}', but before the rename they were '{result.DataType}' and '{result.LogicalAddress}'.");

                ReadBackHmiPlcTagReferences(result, hmiTags);
                int stale = PlcTagRenameLogic.CountStale(result.HmiReferences);
                result.StaleHmiReferenceCount = stale;
                result.Success = true;
                result.Status = stale == 0 ? "renamed" : "renamed_with_stale_references";
                result.Message = $"PLC tag '{oldName}' renamed to '{newName}' in tag table '{target.TablePath}' and verified by read-back (data type and address unchanged). " +
                    "TIA Portal updates the uses in program blocks itself; run tia_compile to check them. " +
                    "Not updated: program text or SIMATIC SD/XML exports made before the rename, HMI JSON exports, HMI scripts that name the tag in a string, " +
                    "and symbolic paths used with PLCSIM or online tools.";
                if (stale > 0)
                {
                    result.Message += $" {stale} Unified HMI tag(s) still reference the old name (see HmiReferences with Updated=false); " +
                        "set their PLC tag with hmi_create_tag or hmi_import_json.";
                }
                return result;
            }
            catch (PlcMutationRejectedException ex)
            {
                return FailPlcTagRename(result, ex.Status, ex.Message);
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                result.Success = false;
                result.Status = "api_failure";
                result.Partial = mutationStarted;
                result.Message = $"{ex.GetType().Name}: {ex.Message}";
                if (mutationStarted)
                    result.Warnings.Add("The API call may have changed project state before failing; inspect the tag by read-back.");
                return result;
            }
        }

        private static PlcTagRenameResult FailPlcTagRename(PlcTagRenameResult result, string status, string message)
        {
            result.Success = false;
            result.Status = status;
            result.Partial = false;
            result.Message = message;
            return result;
        }

        private static PlcTagRenameResult VerifyFailPlcTagRename(PlcTagRenameResult result, string message)
        {
            result.Success = false;
            result.Status = "verification_failed";
            result.Partial = true;
            result.Message = message;
            result.Warnings.Add("The API call may have changed project state; inspect the tag by read-back before retrying.");
            return result;
        }

        private static string PlcTagNotFoundMessage(
            string tagName,
            string? tableName,
            string? group,
            List<PlcTagTableLocation> tables,
            List<PlcTagLocation> allTags,
            List<KeyValuePair<string, string>> constants,
            List<PlcBlockLocation> allBlocks,
            List<PlcTypeLocation> allTypes,
            string? caseHint)
        {
            string where = tableName != null
                ? $" in tag table '{(group == null ? tableName : BuildResultPath(group, tableName))}'"
                : group == null ? "" : group.Length == 0 ? " in the tag tables directly under 'PLC tags'" : $" in tag-table group '{group}'";
            var parts = new List<string> { $"PLC tag '{tagName}' was not found{where}." };
            if (tableName != null && !tables.Any(table => string.Equals(table.Name, tableName, StringComparison.Ordinal) &&
                                                          (group == null || string.Equals(table.GroupPath, group, StringComparison.Ordinal))))
                parts.Add($"No tag table named '{tableName}' exists there.");
            if (tableName != null || group != null)
            {
                string? tableHint = PlcTagRenameLogic.OtherTableHint(allTags.Select(TagEntry), tagName);
                if (tableHint != null) parts.Add(tableHint);
            }

            KeyValuePair<string, string> constant = constants.FirstOrDefault(entry => string.Equals(entry.Key, tagName, StringComparison.OrdinalIgnoreCase));
            if (constant.Key != null)
                parts.Add($"'{constant.Key}' is a {constant.Value}; this tool renames PLC tags only.");
            else if (PlcBlockToolLogic.FindNameIgnoringCase(allBlocks.Select(block => block.Name), tagName) is string blockName)
                parts.Add($"'{blockName}' is a program block; use tia_rename_block.");
            else if (PlcBlockToolLogic.FindNameIgnoringCase(allTypes.Select(type => type.Name), tagName) is string typeName)
                parts.Add($"'{typeName}' is a PLC data type (UDT); use tia_rename_plc_type.");

            if (caseHint != null) parts.Add(caseHint);
            parts.Add(PlcTagScopeNote);
            return string.Join(" ", parts);
        }

        private static string? ReadTagText(Func<string?> read)
        {
            try
            {
                return read();
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                return null;
            }
        }

        private static bool ReadTagSafety(PlcTag tag)
        {
            try
            {
                return tag.IsSafety;
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                return false;
            }
        }

        private static KeyValuePair<string, string> TagEntry(PlcTagLocation location) =>
            new KeyValuePair<string, string>(location.Name, location.TablePath);

        private static List<PlcTagTableLocation> CollectPlcTagTableLocations(PlcTagTableGroup root)
        {
            var result = new List<PlcTagTableLocation>();

            void Walk(PlcTagTableGroup group, string path)
            {
                foreach (PlcTagTable table in group.TagTables)
                    result.Add(new PlcTagTableLocation { Table = table, Name = table.Name, GroupPath = path });
                foreach (PlcTagTableUserGroup sub in group.Groups)
                    Walk(sub, path.Length == 0 ? sub.Name : $"{path}/{sub.Name}");
            }

            Walk(root, "");
            return result;
        }

        private static List<PlcTagLocation> CollectPlcTagLocations(List<PlcTagTableLocation> tables)
        {
            var result = new List<PlcTagLocation>();
            foreach (PlcTagTableLocation table in tables)
            {
                string tablePath = BuildResultPath(table.GroupPath, table.Name);
                foreach (PlcTag tag in table.Table.Tags)
                {
                    result.Add(new PlcTagLocation
                    {
                        Tag = tag,
                        Name = tag.Name,
                        TableName = table.Name,
                        GroupPath = table.GroupPath,
                        TablePath = tablePath
                    });
                }
            }
            return result;
        }

        /// <summary>
        /// User and system constant names with a description, for the collision scope. Best effort: a table whose
        /// constants cannot be read is skipped with a warning (TIA then rejects a colliding name itself).
        /// </summary>
        private static List<KeyValuePair<string, string>> CollectPlcConstantNames(List<PlcTagTableLocation> tables, List<string> warnings)
        {
            var result = new List<KeyValuePair<string, string>>();
            foreach (PlcTagTableLocation table in tables)
            {
                string tablePath = BuildResultPath(table.GroupPath, table.Name);
                try
                {
                    foreach (PlcUserConstant constant in table.Table.UserConstants)
                        result.Add(new KeyValuePair<string, string>(constant.Name, $"user constant in tag table '{tablePath}'"));
                    foreach (PlcSystemConstant constant in table.Table.SystemConstants)
                        result.Add(new KeyValuePair<string, string>(constant.Name, $"system constant in tag table '{tablePath}'"));
                }
                catch (Exception ex) when (ex is EngineeringException || ex is COMException)
                {
                    warnings.Add($"The constants of tag table '{tablePath}' could not be read and were not checked for a name clash: {ex.Message}");
                }
            }
            return result;
        }

        /// <summary>Device, device item and software names of the PLC, to match HMI connection partners.</summary>
        private List<string> CollectPlcIdentifiers(PlcSoftware plc)
        {
            var names = new List<string> { plc.Name };
            WalkAllPlcs((device, item, software) =>
            {
                if (ReferenceEquals(software, plc) || software.Equals(plc))
                {
                    names.Add(device.Name);
                    names.Add(item.Name);
                }
            });
            return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Best-effort scan of every Unified HMI target for HMI tags whose PlcTag refers to the PLC tag. Targets or
        /// tables that cannot be read are skipped with a warning. hmiTags receives the tag objects in the order of
        /// result.HmiReferences, for the read-back after the rename.
        /// </summary>
        private void ScanHmiPlcTagReferences(string oldName, string newName, List<string> plcIdentifiers, PlcTagRenameResult result, List<HmiTag> hmiTags)
        {
            foreach (HmiPlcTagEntry entry in CollectHmiPlcTagEntries(result.Warnings, out _))
            {
                if (!PlcTagRenameLogic.ReferencesPlcTag(entry.PlcTag, oldName))
                    continue;
                result.HmiReferences.Add(DescribeHmiPlcTagReference(entry, oldName, newName, plcIdentifiers));
                hmiTags.Add(entry.Tag);
            }
            AddHmiScanWarnings(result.HmiReferences, oldName, result.Warnings);
            result.Warnings.Add("The HMI scan is best-effort and only reads the PlcTag of Unified HMI tags; see NotScanned for what it does not read. HMI tags are never rewritten by this tool.");
        }

        private static void AddHmiScanWarnings(List<PlcTagHmiReference> references, string tagName, List<string> warnings)
        {
            int otherPlc = references.Count(reference => reference.PlcMatch == PlcTagRenameLogic.OtherPlc);
            if (otherPlc > 0)
                warnings.Add($"{otherPlc} HMI tag(s) name '{tagName}' through a connection to another PLC (PlcMatch=other_plc); they are listed but not counted as stale.");
            if (references.Any(reference => reference.PlcMatch == PlcTagRenameLogic.UnknownPlc))
                warnings.Add("Some HMI references have no readable connection partner (PlcMatch=unknown); check that they belong to this PLC.");
        }

        /// <summary>
        /// Every Unified HMI tag in the project that has a PlcTag, with where it is. Best effort: targets or tables
        /// that cannot be read are skipped with a warning.
        /// </summary>
        private List<HmiPlcTagEntry> CollectHmiPlcTagEntries(List<string> warnings, out bool complete)
        {
            var entries = new List<HmiPlcTagEntry>();
            complete = true;
            List<KeyValuePair<string, HmiSoftware>> targets;
            try
            {
                targets = CollectAllHmiSoftware();
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException || ex is InvalidOperationException)
            {
                warnings.Add($"The Unified HMI targets could not be listed, so no HMI tag was checked: {ex.Message}");
                complete = false;
                return entries;
            }

            foreach (KeyValuePair<string, HmiSoftware> target in targets)
            {
                HmiSoftware hmi = target.Value;
                string targetName = SafeHmiName(hmi);
                try
                {
                    var partners = new Dictionary<string, KeyValuePair<string?, string?>>(StringComparer.Ordinal);
                    bool partnersRead = true;
                    try
                    {
                        foreach (HmiConnection connection in hmi.Connections)
                            partners[connection.Name] = new KeyValuePair<string?, string?>(connection.Partner, connection.Station);
                    }
                    catch (Exception ex) when (ex is EngineeringException || ex is COMException)
                    {
                        partnersRead = false;
                    }

                    int before = entries.Count;
                    foreach (var location in EnumerateHmiTagTables(hmi.TagTables, hmi.TagTableGroups, null))
                    {
                        foreach (HmiTag tag in location.Table.Tags)
                        {
                            string? plcTag = tag.PlcTag;
                            if (string.IsNullOrEmpty(plcTag))
                                continue;
                            entries.Add(new HmiPlcTagEntry
                            {
                                Tag = tag,
                                PlcTag = plcTag!,
                                HmiTarget = targetName,
                                HmiDevice = target.Key,
                                TableName = location.Table.Name,
                                TableGroup = location.Group,
                                Partners = partners
                            });
                        }
                    }
                    if (!partnersRead && entries.Count > before)
                        warnings.Add($"The connections of HMI target '{targetName}' could not be read; its references are marked PlcMatch=unknown.");
                }
                catch (Exception ex) when (ex is EngineeringException || ex is COMException)
                {
                    warnings.Add($"The HMI tags of target '{targetName}' could not be read completely; references there may be missing: {ex.Message}");
                    complete = false;
                }
            }
            return entries;
        }

        private static PlcTagHmiReference DescribeHmiPlcTagReference(HmiPlcTagEntry entry, string oldName, string newName, List<string> plcIdentifiers)
        {
            string? connection = null;
            try
            {
                connection = NullIfBlank(entry.Tag.Connection);
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
            }
            string? partner = null;
            string? station = null;
            if (connection != null && entry.Partners.TryGetValue(connection, out KeyValuePair<string?, string?> found))
            {
                partner = found.Key;
                station = found.Value;
            }
            return new PlcTagHmiReference
            {
                HmiTarget = entry.HmiTarget,
                HmiDevice = entry.HmiDevice,
                TableName = entry.TableName,
                TableGroup = entry.TableGroup,
                HmiTag = SafeHmiTagName(entry.Tag),
                Connection = connection,
                ConnectionPartner = NullIfBlank(partner) ?? NullIfBlank(station),
                PlcMatch = PlcTagRenameLogic.ClassifyConnectionPartner(partner, station, plcIdentifiers),
                PlcTagBefore = entry.PlcTag,
                ExpectedAfter = PlcTagRenameLogic.RewritePlcTagReference(entry.PlcTag, oldName, newName)
            };
        }

        private static string SafeHmiTagName(HmiTag tag)
        {
            try
            {
                return tag.Name;
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                return "(unreadable)";
            }
        }

        private static void ReadBackHmiPlcTagReferences(PlcTagRenameResult result, List<HmiTag> hmiTags)
        {
            for (int i = 0; i < result.HmiReferences.Count && i < hmiTags.Count; i++)
            {
                PlcTagHmiReference reference = result.HmiReferences[i];
                try
                {
                    reference.PlcTagAfter = hmiTags[i].PlcTag;
                    reference.Updated = string.Equals(reference.PlcTagAfter, reference.ExpectedAfter, StringComparison.Ordinal);
                }
                catch (Exception ex) when (ex is EngineeringException || ex is COMException)
                {
                    reference.Updated = null;
                    result.Warnings.Add($"HMI tag '{reference.HmiTag}' in target '{reference.HmiTarget}' could not be read back after the rename: {ex.Message}");
                }
            }
        }

        private static string SafeHmiName(HmiSoftware hmi)
        {
            try
            {
                return hmi.Name;
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                return "(unreadable)";
            }
        }

        /// <summary>Every Unified HMI software in the project, keyed by device name (ungrouped and grouped devices).</summary>
        private List<KeyValuePair<string, HmiSoftware>> CollectAllHmiSoftware()
        {
            EnsureProjectOpen();
            var result = new List<KeyValuePair<string, HmiSoftware>>();

            void InspectItems(DeviceItemComposition items, string deviceName)
            {
                foreach (DeviceItem item in items)
                {
                    if (item.GetService<SoftwareContainer>()?.Software is HmiSoftware hmi)
                        result.Add(new KeyValuePair<string, HmiSoftware>(deviceName, hmi));
                    if (item.DeviceItems.Count > 0)
                        InspectItems(item.DeviceItems, deviceName);
                }
            }

            void WalkGroup(DeviceUserGroup group)
            {
                foreach (Device device in group.Devices)
                    InspectItems(device.DeviceItems, device.Name);
                foreach (DeviceUserGroup sub in group.Groups)
                    WalkGroup(sub);
            }

            foreach (Device device in _project!.Devices)
                InspectItems(device.DeviceItems, device.Name);
            foreach (DeviceUserGroup group in _project.DeviceGroups)
                WalkGroup(group);
            return result;
        }

        private sealed class HmiPlcTagEntry
        {
            public HmiTag Tag { get; set; } = null!;
            /// <summary>The PlcTag text when it was last read.</summary>
            public string PlcTag { get; set; } = "";
            public string HmiTarget { get; set; } = "";
            public string HmiDevice { get; set; } = "";
            public string TableName { get; set; } = "";
            public string? TableGroup { get; set; }
            public Dictionary<string, KeyValuePair<string?, string?>> Partners { get; set; } = null!;
        }

        private sealed class PlcTagTableLocation
        {
            public PlcTagTable Table { get; set; } = null!;
            public string Name { get; set; } = "";
            public string GroupPath { get; set; } = "";
        }

        private sealed class PlcTagLocation
        {
            public PlcTag Tag { get; set; } = null!;
            public string Name { get; set; } = "";
            public string TableName { get; set; } = "";
            public string GroupPath { get; set; } = "";
            public string TablePath { get; set; } = "";
        }
    }
}
