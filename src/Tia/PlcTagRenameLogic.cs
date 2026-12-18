using System;
using System.Collections.Generic;
using System.Linq;

namespace TiaOpennessMcp.Tia
{
    /// <summary>
    /// Pure decision helpers for tia_rename_plc_tag (no Siemens types, testable offline).
    /// </summary>
    public static class PlcTagRenameLogic
    {
        public const string ThisPlc = "this_plc";
        public const string OtherPlc = "other_plc";
        public const string UnknownPlc = "unknown";

        /// <summary>
        /// Extra check for a new PLC tag name on top of the general name check: TIA does not allow quotation
        /// marks in PLC tag names. Returns an error text or null.
        /// </summary>
        public static string? CheckNewTagName(string? newName)
        {
            if (newName != null && newName.IndexOf('"') >= 0)
                return "'new_name' must not contain a double quote (\"); TIA Portal does not allow quotation marks in PLC tag names.";
            return null;
        }

        /// <summary>
        /// True when an HMI tag's PlcTag text refers to the PLC tag tagName: exactly the name, the name in double
        /// quotes, or either form followed by a member or element ('Tag.%X0', '"Tag".x', 'Tag[2]').
        /// A reference into another object ('"DB".Tag') or a longer name ('Tag2') does not match. Case-sensitive.
        /// </summary>
        public static bool ReferencesPlcTag(string? plcTag, string tagName)
        {
            return SplitReference(plcTag, tagName) != null;
        }

        /// <summary>
        /// The PlcTag text expected after renaming oldName to newName: the first segment is replaced and its
        /// quoting and any member or element suffix are kept. Returns the text unchanged when it does not refer
        /// to oldName.
        /// </summary>
        public static string RewritePlcTagReference(string plcTag, string oldName, string newName)
        {
            string? rest = SplitReference(plcTag, oldName);
            if (rest == null)
                return plcTag;
            return plcTag.StartsWith("\"", StringComparison.Ordinal)
                ? "\"" + newName + "\"" + rest
                : newName + rest;
        }

        // Returns the text after the tag name (and its closing quote) when the reference names tagName, else null.
        private static string? SplitReference(string? plcTag, string tagName)
        {
            if (string.IsNullOrEmpty(plcTag) || string.IsNullOrEmpty(tagName))
                return null;
            string text = plcTag!;
            string rest;
            if (text.StartsWith("\"", StringComparison.Ordinal))
            {
                int close = text.IndexOf('"', 1);
                if (close < 0 || !string.Equals(text.Substring(1, close - 1), tagName, StringComparison.Ordinal))
                    return null;
                rest = text.Substring(close + 1);
            }
            else
            {
                if (!text.StartsWith(tagName, StringComparison.Ordinal))
                    return null;
                rest = text.Substring(tagName.Length);
            }
            if (rest.Length == 0 || rest[0] == '.' || rest[0] == '[')
                return rest;
            return null;
        }

        /// <summary>
        /// Returns the description (value) of the first entry whose name (key) equals newName ignoring case, or
        /// null. The scope must not contain the tag being renamed, so a case-only rename is no collision.
        /// </summary>
        public static string? FindCollision(IEnumerable<KeyValuePair<string, string>> nameAndKind, string newName)
        {
            foreach (KeyValuePair<string, string> entry in nameAndKind)
            {
                if (string.Equals(entry.Key, newName, StringComparison.OrdinalIgnoreCase))
                    return entry.Value;
            }
            return null;
        }

        /// <summary>
        /// For a not-found result after a table_name or group_path filter: names the tag table(s) (path
        /// 'group/table') that hold a tag with exactly the requested name. Returns null when there is none.
        /// </summary>
        public static string? OtherTableHint(IEnumerable<KeyValuePair<string, string>> nameAndTablePath, string requested)
        {
            List<string> tables = nameAndTablePath
                .Where(entry => string.Equals(entry.Key, requested, StringComparison.Ordinal))
                .Select(entry => "'" + entry.Value + "'")
                .Distinct()
                .ToList();
            return tables.Count == 0
                ? null
                : $"PLC tag '{requested}' is in tag table {string.Join(", ", tables)}; pass the matching table_name and group_path, or omit them.";
        }

        /// <summary>
        /// Decides whether an HMI connection points to the PLC whose tag is renamed. The connection's partner and
        /// station texts are compared (case-insensitively) with the PLC's device, device item and software names.
        /// No connection data gives "unknown"; data that matches none of the names gives "other_plc".
        /// </summary>
        public static string ClassifyConnectionPartner(string? partner, string? station, IEnumerable<string> plcIdentifiers)
        {
            var texts = new[] { partner, station }.Where(text => !string.IsNullOrWhiteSpace(text)).ToList();
            if (texts.Count == 0)
                return UnknownPlc;
            var identifiers = plcIdentifiers.Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
            return texts.Any(text => identifiers.Any(name => string.Equals(text, name, StringComparison.OrdinalIgnoreCase)))
                ? ThisPlc
                : OtherPlc;
        }

        /// <summary>
        /// Number of HMI references that still do not read the expected new PlcTag text after the rename.
        /// References through a connection to another PLC are not counted.
        /// </summary>
        public static int CountStale(IEnumerable<PlcTagHmiReference> references)
        {
            return references.Count(reference => reference.Updated == false &&
                !string.Equals(reference.PlcMatch, OtherPlc, StringComparison.Ordinal));
        }
    }

    /// <summary>One Unified HMI tag whose PlcTag refers to the renamed PLC tag.</summary>
    public sealed class PlcTagHmiReference
    {
        public string HmiTarget { get; set; } = "";
        public string HmiDevice { get; set; } = "";
        public string TableName { get; set; } = "";
        public string? TableGroup { get; set; }
        public string HmiTag { get; set; } = "";
        public string? Connection { get; set; }
        public string? ConnectionPartner { get; set; }
        /// <summary>this_plc, other_plc (not counted as stale) or unknown (no connection data).</summary>
        public string PlcMatch { get; set; } = PlcTagRenameLogic.UnknownPlc;
        public string PlcTagBefore { get; set; } = "";
        public string ExpectedAfter { get; set; } = "";
        public string? PlcTagAfter { get; set; }
        /// <summary>True/false after the rename; null in a dry run or when the read-back failed.</summary>
        public bool? Updated { get; set; }
    }

    /// <summary>Result of tia_rename_plc_tag.</summary>
    public sealed class PlcTagRenameResult
    {
        public bool Success { get; set; }
        public string Operation { get; set; } = "rename_plc_tag";
        public string Status { get; set; } = "";
        public string PlcName { get; set; } = "";
        public string OldName { get; set; } = "";
        public string Name { get; set; } = "";
        public string? TableName { get; set; }
        public string? GroupPath { get; set; }
        public string TargetPath { get; set; } = "";
        public string? DataType { get; set; }
        public string? LogicalAddress { get; set; }
        public bool IsSafety { get; set; }
        public bool DryRun { get; set; }
        public bool Partial { get; set; }
        public string Message { get; set; } = "";
        public List<string> Warnings { get; set; } = new List<string>();
        public List<PlcTagHmiReference> HmiReferences { get; set; } = new List<PlcTagHmiReference>();
        public int StaleHmiReferenceCount { get; set; }
        public List<string> NotScanned { get; set; } = new List<string>();
    }
}
