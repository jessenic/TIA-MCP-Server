using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;

namespace TiaOpennessMcp.Tia
{
    // OB attributes (cyclic interrupt interval, phase offset, priority): import warnings, read and in-place write.
    // The unit of the OB attributes CyclicTime and PhaseOffset (Int32 in SimaticML and Openness) depends on the CPU family:
    // microseconds on S7-1500 and S7-1200 G2 (default CyclicTime 100000 = 100 ms) and milliseconds on the classic S7-1200
    // (default 100 = 100 ms), per the Openness manual table "OB specific attributes" and the S7-1200 G2 comparison table.
    // The API unit is "us", "ms", or null when the family is unknown.
    public partial class TiaManager
    {
        internal static readonly string[] SettableBlockAttributes = { "CyclicTime", "PhaseOffset", "PriorityNumber" };
        private const long MaxCyclicTimeMilliseconds = 60000L;

        private const string UnknownTimeUnitNote =
            "the CPU family of the target PLC could not be determined from its order number (CyclicTime and PhaseOffset are milliseconds on S7-1200 and microseconds on S7-1200 G2 and S7-1500)";

        // Maps a CPU type identifier ("OrderNumber:6ES7 214-1AG40-0XB0/V4.6") to the OB time unit. Only the classic S7-1200
        // (6ES7 21x-1xx30/40, SIPLUS 6AG1/6AG2, firmware V2..V4) uses milliseconds. The S7-1200 G2 (6ES7 21x-1xx50, firmware V1.x)
        // uses microseconds ("Functional description of S7-1200 G2 CPUs > Comparison with S7-1200 CPUs"), as do S7-1500,
        // ET 200SP/ET 200pro CPUs and software controllers. Returns null when the type identifier is not an order number.
        internal static string? ObTimeUnitFromTypeIdentifier(string? typeIdentifier)
        {
            string text = (typeIdentifier ?? "").Replace(" ", "").ToUpperInvariant();
            const string prefix = "ORDERNUMBER:";
            int index = text.IndexOf(prefix, StringComparison.Ordinal);
            if (index < 0)
                return null;
            string order = text.Substring(index + prefix.Length);
            if (order.Length == 0)
                return null;

            bool s71200Family = (order.StartsWith("6ES72", StringComparison.Ordinal) ||
                                 order.StartsWith("6AG12", StringComparison.Ordinal) ||
                                 order.StartsWith("6AG22", StringComparison.Ordinal));
            if (!s71200Family)
                return "us";

            // Generation digit: the fourth character of the middle block ('4' in 1AG40, '5' in 1AH50).
            int slash = order.IndexOf('/');
            string orderPart = slash >= 0 ? order.Substring(0, slash) : order;
            string[] blocks = orderPart.Split('-');
            if (blocks.Length >= 2 && blocks[1].Length >= 4 && char.IsDigit(blocks[1][3]))
                return blocks[1][3] >= '5' ? "us" : "ms";

            // Unspecified CPU (placeholders such as 6ES7 2XX-XXXXX-XXXX): decide by firmware, V1.x = G2, V2..V4 = classic.
            string firmware = slash >= 0 ? order.Substring(slash + 1) : "";
            if (firmware.StartsWith("V1.", StringComparison.Ordinal))
                return "us";
            if (firmware.StartsWith("V2.", StringComparison.Ordinal) || firmware.StartsWith("V3.", StringComparison.Ordinal) ||
                firmware.StartsWith("V4.", StringComparison.Ordinal))
                return "ms";
            return null;
        }

        // The OB time unit of the CPU that owns this PLC software (its DeviceItem type identifier); null when unknown.
        internal static string? GetObTimeUnit(PlcSoftware plc)
        {
            try
            {
                IEngineeringInstance? current = plc;
                while (current != null && !(current is DeviceItem))
                    current = current.Parent as IEngineeringInstance;
                return current is DeviceItem item ? ObTimeUnitFromTypeIdentifier(item.TypeIdentifier) : null;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                return null;
            }
        }

        // Pure check of a SimaticML document before tia_import_block. Never throws; malformed XML gives no warnings.
        // apiTimeUnit is the OB time unit of the target CPU ("ms", "us", or null when unknown).
        internal static List<string> InspectSimaticMlBlockAttributes(string? xml, string? apiTimeUnit)
        {
            var warnings = new List<string>();
            if (string.IsNullOrWhiteSpace(xml))
                return warnings;

            XDocument document;
            try
            {
                document = XDocument.Parse(xml);
            }
            catch
            {
                return warnings;
            }

            string unitWord = apiTimeUnit == "ms" ? "milliseconds on S7-1200"
                : apiTimeUnit == "us" ? "microseconds on S7-1500 and S7-1200 G2"
                : "milliseconds on S7-1200, microseconds on S7-1200 G2 and S7-1500";

            foreach (XElement ob in document.Descendants().Where(e => e.Name.LocalName == "SW.Blocks.OB"))
            {
                XElement? attributes = ob.Elements().FirstOrDefault(e => e.Name.LocalName == "AttributeList");
                if (attributes == null)
                    continue;

                string? Read(string name) =>
                    attributes.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
                bool Has(string name) => attributes.Elements().Any(e => e.Name.LocalName == name);

                string name = Read("Name") ?? "";
                string? numberText = Read("Number");
                string label = string.IsNullOrEmpty(numberText) ? $"OB '{name}'" : $"OB '{name}' (OB{numberText})";
                string? secondaryType = Read("SecondaryType");
                bool cyclic = secondaryType == null ? Has("CyclicTime") : IsCyclicInterruptSecondaryType(secondaryType);

                long? cyclicTime = ParseLong(Read("CyclicTime"));
                long? phaseOffset = ParseLong(Read("PhaseOffset"));

                if (cyclic && cyclicTime.HasValue)
                {
                    long v = cyclicTime.Value;
                    if (apiTimeUnit == "us" && v < 1000)
                    {
                        string hint = v >= 1
                            ? $"For {v} ms use <CyclicTime>{v * 1000}</CyclicTime>."
                            : "For 100 ms use <CyclicTime>100000</CyclicTime>.";
                        warnings.Add($"{label}: on this CPU CyclicTime is in microseconds; {FormatObTime(v, apiTimeUnit)} is below the 1 ms minimum " +
                                     "of the TIA Interval setting (1..60000 ms), so compiling fails with 'Interval: The value must be between 1 and 60000'. " + hint);
                    }
                    else if (apiTimeUnit == "us" && v % 1000 != 0)
                    {
                        warnings.Add($"{label}: CyclicTime {FormatObTime(v, apiTimeUnit)} is not a whole number of milliseconds.");
                    }
                    else if (apiTimeUnit == "ms" && (v < 1 || v > MaxCyclicTimeMilliseconds))
                    {
                        string hint = v > MaxCyclicTimeMilliseconds && v % 1000 == 0 && v / 1000 <= MaxCyclicTimeMilliseconds
                            ? $" The value looks like microseconds (S7-1500 / S7-1200 G2 style); for {v / 1000} ms use <CyclicTime>{v / 1000}</CyclicTime>."
                            : "";
                        warnings.Add($"{label}: on S7-1200 CyclicTime is in milliseconds; {FormatObTime(v, apiTimeUnit)} is outside 1..60000 ms, " +
                                     "so TIA rejects it ('The value must be between 1 and 60000')." + hint);
                    }
                    else if (apiTimeUnit == null)
                    {
                        warnings.Add($"{label}: CyclicTime {v} was not checked because {UnknownTimeUnitNote}.");
                    }
                }

                if (Has("PhaseShift"))
                {
                    warnings.Add($"{label}: OBs have no attribute 'PhaseShift'; the phase shift of a cyclic interrupt OB is 'PhaseOffset' ({unitWord}).");
                }
                if (Has("CyclicApplicationCycleTime"))
                {
                    warnings.Add($"{label}: 'CyclicApplicationCycleTime' is read-only and is not the cyclic interrupt interval; set 'CyclicTime' ({unitWord}).");
                }

                if (cyclicTime.HasValue && phaseOffset.HasValue && phaseOffset.Value >= cyclicTime.Value)
                {
                    warnings.Add($"{label}: PhaseOffset {FormatObTime(phaseOffset.Value, apiTimeUnit)} must be smaller than CyclicTime {FormatObTime(cyclicTime.Value, apiTimeUnit)}.");
                }

                long? number = ParseLong(numberText);
                if (number.HasValue && number.Value >= 30 && number.Value <= 38 &&
                    (secondaryType == null || !IsCyclicInterruptSecondaryType(secondaryType)))
                {
                    warnings.Add($"{label}: OB30..OB38 are cyclic interrupt OBs, but SecondaryType is '{secondaryType ?? "(missing)"}'; TIA checks that SecondaryType matches the OB number on import (expected 'CyclicInterrupt').");
                }
            }

            return warnings;
        }

        // Checks the attribute name of a tia_set_block_attribute request; needs no PLC.
        internal static bool TryResolveSettableBlockAttribute(string? attributeName, out string canonicalName, out string error)
        {
            canonicalName = "";
            error = "";
            string? match = SettableBlockAttributes.FirstOrDefault(
                name => string.Equals(name, (attributeName ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                error = $"attribute_name '{attributeName}' is not settable; allowed: {string.Join(", ", SettableBlockAttributes)}. " +
                        "('PhaseShift' does not exist on OBs, use PhaseOffset; 'CyclicApplicationCycleTime' is read-only.)";
                return false;
            }
            canonicalName = match;
            return true;
        }

        // Checks the unit rules that do not depend on the CPU, so argument errors are reported before the PLC lookup.
        internal static bool TryCheckBlockAttributeUnit(string canonicalName, long value, string? unit, out string error)
        {
            error = "";
            string normalizedUnit = NormalizeUnit(unit);
            if (canonicalName == "CyclicTime" || canonicalName == "PhaseOffset")
            {
                if (normalizedUnit != "ms" && normalizedUnit != "us")
                {
                    error = $"{canonicalName} needs unit 'ms' or 'us'; the value is converted to the CPU's unit (milliseconds on S7-1200, microseconds on S7-1200 G2 and S7-1500).";
                    return false;
                }
                return true;
            }
            if (normalizedUnit.Length > 0)
            {
                error = $"{canonicalName} has no unit; omit 'unit'.";
                return false;
            }
            if (canonicalName == "PriorityNumber" && (value < 1 || value > int.MaxValue))
            {
                error = "PriorityNumber must be a positive integer; TIA Portal checks the range the CPU allows.";
                return false;
            }
            return true;
        }

        // Validates one tia_set_block_attribute request and converts the value to the CPU's API unit
        // (Int32; apiTimeUnit "us" on S7-1500, "ms" on S7-1200; null = unknown, which refuses time attributes).
        internal static bool TryNormalizeBlockAttributeRequest(
            string? attributeName,
            long value,
            string? unit,
            string? apiTimeUnit,
            out string canonicalName,
            out int apiValue,
            out string error)
        {
            apiValue = 0;
            if (!TryResolveSettableBlockAttribute(attributeName, out canonicalName, out error))
                return false;

            if (!TryConvertBlockAttributeValue(canonicalName, value, unit, apiTimeUnit, out long converted, out error))
                return false;

            if (canonicalName == "CyclicTime" || canonicalName == "PhaseOffset")
            {
                long perMs = apiTimeUnit == "us" ? 1000L : 1L;
                long min = canonicalName == "CyclicTime" ? 1 : 0;
                long max = MaxCyclicTimeMilliseconds * perMs;
                if (converted < min || converted > max)
                {
                    error = $"{canonicalName} must be {min}..60000 ms" +
                            (apiTimeUnit == "us" ? $" ({min}..{max} us)" : "") +
                            $"; got {value} {NormalizeUnit(unit)}.";
                    return false;
                }
            }
            if (canonicalName == "PriorityNumber" && (converted < 1 || converted > int.MaxValue))
            {
                error = "PriorityNumber must be a positive integer; TIA Portal checks the range the CPU allows.";
                return false;
            }

            apiValue = (int)converted;
            return true;
        }

        // Converts a value given in the request unit to the CPU's API unit, without range checks
        // (used for expected_current_value too).
        internal static bool TryConvertBlockAttributeValue(string canonicalName, long value, string? unit, string? apiTimeUnit, out long converted, out string error)
        {
            converted = 0;
            error = "";
            string normalizedUnit = NormalizeUnit(unit);
            bool timeAttribute = canonicalName == "CyclicTime" || canonicalName == "PhaseOffset";
            if (timeAttribute)
            {
                if (normalizedUnit != "ms" && normalizedUnit != "us")
                {
                    error = $"{canonicalName} needs unit 'ms' or 'us'; the value is converted to the CPU's unit (milliseconds on S7-1200, microseconds on S7-1200 G2 and S7-1500).";
                    return false;
                }
                if (apiTimeUnit != "ms" && apiTimeUnit != "us")
                {
                    error = $"{canonicalName} is not written because {UnknownTimeUnitNote}.";
                    return false;
                }
                if (normalizedUnit == apiTimeUnit)
                {
                    converted = value;
                }
                else if (normalizedUnit == "ms")
                {
                    if (value > long.MaxValue / 1000 || value < long.MinValue / 1000)
                    {
                        error = $"{canonicalName} value {value} ms is out of range.";
                        return false;
                    }
                    converted = value * 1000;
                }
                else
                {
                    if (value % 1000 != 0)
                    {
                        error = $"{canonicalName} on S7-1200 is stored in whole milliseconds; {value} us is not a whole number of milliseconds.";
                        return false;
                    }
                    converted = value / 1000;
                }
            }
            else
            {
                if (normalizedUnit.Length > 0)
                {
                    error = $"{canonicalName} has no unit; omit 'unit'.";
                    return false;
                }
                converted = value;
            }

            if (converted > int.MaxValue || converted < int.MinValue)
            {
                error = $"{canonicalName} value is outside the Int32 range of the API.";
                return false;
            }
            return true;
        }

        // Formats a CyclicTime or PhaseOffset value stored in the CPU's unit.
        internal static string FormatObTime(long value, string? apiTimeUnit)
        {
            string number = value.ToString(CultureInfo.InvariantCulture);
            if (apiTimeUnit == "us")
                return $"{number} us ({(value / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)} ms)";
            if (apiTimeUnit == "ms")
                return $"{number} ms";
            return $"{number} (unit unknown: ms on S7-1200, us on S7-1200 G2 and S7-1500)";
        }

        internal static double? ObTimeToMilliseconds(long value, string? apiTimeUnit)
        {
            if (apiTimeUnit == "us") return value / 1000.0;
            if (apiTimeUnit == "ms") return value;
            return null;
        }

        internal static bool IsCyclicInterruptSecondaryType(string? secondaryType)
        {
            return string.Equals((secondaryType ?? "").Trim(), "CyclicInterrupt", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeUnit(string? unit) => (unit ?? "").Trim().ToLowerInvariant();

        private static long? ParseLong(string? text)
        {
            return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value)
                ? value
                : (long?)null;
        }

        private static long? TryReadLongAttribute(IEngineeringObject target, string attributeName)
        {
            try
            {
                object? value = target.GetAttribute(attributeName);
                return value == null ? (long?)null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                return null;
            }
        }

        // OB-only attributes added to tia_get_block_attributes. Each one is read on its own; a missing one is 'not_supported'.
        // CyclicTime and PhaseOffset carry the CPU's unit ('ms' on S7-1200, 'us' on S7-1200 G2 and S7-1500; null when unknown) and ValueMs.
        private static List<PlcMetadataAttribute> ReadObAttributes(OB ob, string? apiTimeUnit)
        {
            var results = new List<PlcMetadataAttribute>();

            string? secondaryType = null;
            bool secondaryOk = true;
            try { secondaryType = ob.SecondaryType; }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { secondaryOk = false; }
            results.Add(new PlcMetadataAttribute
            {
                Name = "SecondaryType",
                Status = secondaryOk ? "available" : "not_supported",
                Value = secondaryType
            });

            foreach (string name in new[] { "CyclicTime", "PhaseOffset" })
            {
                long? value = TryReadLongAttribute(ob, name);
                results.Add(new PlcMetadataAttribute
                {
                    Name = name,
                    Status = value.HasValue ? "available" : "not_supported",
                    Value = value,
                    Unit = value.HasValue ? apiTimeUnit : null,
                    ValueMs = value.HasValue ? ObTimeToMilliseconds(value.Value, apiTimeUnit) : null
                });
            }

            long? priority = TryReadLongAttribute(ob, "PriorityNumber");
            results.Add(new PlcMetadataAttribute
            {
                Name = "PriorityNumber",
                Status = priority.HasValue ? "available" : "not_supported",
                Value = priority
            });

            object? cycleTime = null;
            bool cycleOk = true;
            try { cycleTime = ob.GetAttribute("CyclicApplicationCycleTime"); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { cycleOk = false; }
            results.Add(new PlcMetadataAttribute
            {
                Name = "CyclicApplicationCycleTime",
                Status = cycleOk && cycleTime != null ? "available" : "not_supported",
                Value = cycleTime is IConvertible ? cycleTime : cycleTime?.ToString()
            });

            return results;
        }

        // After tia_import_block: the cycle settings TIA actually stored for each imported cyclic interrupt OB.
        // xmlTimes (from ReadSimaticMlObTimes, SimaticML only) are compared with the stored values; a difference is added to
        // warnings and never fails the import.
        private static List<string> DescribeImportedObAttributes(
            IEnumerable<PlcBlock> importedBlocks,
            string? apiTimeUnit,
            IDictionary<string, long?[]>? xmlTimes = null,
            List<string>? warnings = null)
        {
            var lines = new List<string>();
            foreach (PlcBlock block in importedBlocks)
            {
                if (!(block is OB ob))
                    continue;
                string? secondaryType = null;
                try { secondaryType = ob.SecondaryType; }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
                if (!IsCyclicInterruptSecondaryType(secondaryType))
                    continue;

                string name = TryReadBlockName(ob) ?? "";
                long? number = TryReadBlockNumber(ob);
                string label = number.HasValue ? $"OB '{name}' (OB{number.Value})" : $"OB '{name}'";
                long? cyclicTime = TryReadLongAttribute(ob, "CyclicTime");
                long? phaseOffset = TryReadLongAttribute(ob, "PhaseOffset");
                lines.Add($"{label} read back: CyclicTime " +
                          (cyclicTime.HasValue ? FormatObTime(cyclicTime.Value, apiTimeUnit) : "not readable") +
                          ", PhaseOffset " +
                          (phaseOffset.HasValue ? FormatObTime(phaseOffset.Value, apiTimeUnit) : "not readable") + ".");

                if (warnings != null && xmlTimes != null && xmlTimes.TryGetValue(name, out long?[]? xmlValues) && xmlValues != null && xmlValues.Length >= 2)
                    warnings.AddRange(CompareObReadBack(label, xmlValues[0], xmlValues[1], cyclicTime, phaseOffset, apiTimeUnit));
            }
            return lines;
        }

        private static string? TryReadBlockName(PlcBlock block)
        {
            try { return block.Name; }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
        }

        private static long? TryReadBlockNumber(PlcBlock block)
        {
            try { return block.Number; }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return TryReadLongAttribute(block, "Number"); }
        }

        // CyclicTime and PhaseOffset per OB name (case-insensitive) as written in a SimaticML document: { CyclicTime, PhaseOffset },
        // null where the element is missing or not a number. Never throws; malformed XML gives an empty dictionary.
        internal static Dictionary<string, long?[]> ReadSimaticMlObTimes(string? xml)
        {
            var result = new Dictionary<string, long?[]>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(xml))
                return result;

            XDocument document;
            try
            {
                document = XDocument.Parse(xml);
            }
            catch
            {
                return result;
            }

            foreach (XElement ob in document.Descendants().Where(e => e.Name.LocalName == "SW.Blocks.OB"))
            {
                XElement? attributes = ob.Elements().FirstOrDefault(e => e.Name.LocalName == "AttributeList");
                if (attributes == null)
                    continue;
                string? Read(string name) =>
                    attributes.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

                string? name = Read("Name");
                if (string.IsNullOrEmpty(name) || result.ContainsKey(name!))
                    continue;
                result[name!] = new[] { ParseLong(Read("CyclicTime")), ParseLong(Read("PhaseOffset")) };
            }
            return result;
        }

        // Warnings for an imported cyclic interrupt OB whose stored CyclicTime or PhaseOffset differs from the SimaticML value.
        // Both sides are in the CPU's unit. An attribute is skipped when the XML does not set it or the stored value is not readable.
        internal static List<string> CompareObReadBack(
            string obLabel,
            long? xmlCyclicTime,
            long? xmlPhaseOffset,
            long? readCyclicTime,
            long? readPhaseOffset,
            string? apiTimeUnit)
        {
            var warnings = new List<string>();
            void Compare(string attribute, long? xmlValue, long? readValue)
            {
                if (!xmlValue.HasValue || !readValue.HasValue || xmlValue.Value == readValue.Value)
                    return;
                warnings.Add($"{obLabel}: the XML sets {attribute} {FormatObTime(xmlValue.Value, apiTimeUnit)}, but TIA Portal stored " +
                             $"{FormatObTime(readValue.Value, apiTimeUnit)}; TIA Portal did not apply the value on import. TIA Portal V21 drops " +
                             "CyclicTime from SimaticML for a new cyclic interrupt OB on the classic S7-1200, even from its own export. " +
                             DescribeObTimeFix(attribute, xmlValue.Value, apiTimeUnit));
            }
            Compare("CyclicTime", xmlCyclicTime, readCyclicTime);
            Compare("PhaseOffset", xmlPhaseOffset, readPhaseOffset);
            return warnings;
        }

        // The tia_set_block_attribute call that sets an OB time attribute to a value given in the CPU's unit.
        private static string DescribeObTimeFix(string attribute, long apiValue, string? apiTimeUnit)
        {
            string call;
            if (apiTimeUnit == "ms" || (apiTimeUnit == "us" && apiValue % 1000 == 0))
            {
                long ms = apiTimeUnit == "us" ? apiValue / 1000 : apiValue;
                call = $"value {ms.ToString(CultureInfo.InvariantCulture)} unit 'ms'";
            }
            else if (apiTimeUnit == "us")
            {
                call = $"value {apiValue.ToString(CultureInfo.InvariantCulture)} unit 'us'";
            }
            else
            {
                return $"Set it in TIA Portal; tia_set_block_attribute cannot set it because {UnknownTimeUnitNote}.";
            }
            return $"To set it in place, call tia_set_block_attribute with attribute_name '{attribute}' {call}.";
        }

        // After a SIMATIC SD import: a warning when another OB of the PLC has the number reported for the imported OB, so the
        // number is not stated as fact; null when no other OB has it. otherObs are name/number pairs of the PLC's OBs
        // (the imported OB itself is skipped by name).
        internal static string? DescribeObNumberConflict(string obName, long number, IEnumerable<KeyValuePair<string, long>> otherObs)
        {
            string? other = (otherObs ?? Enumerable.Empty<KeyValuePair<string, long>>())
                .Where(o => o.Value == number && !string.Equals(o.Key, obName, StringComparison.OrdinalIgnoreCase))
                .Select(o => o.Key)
                .FirstOrDefault();
            if (other == null)
                return null;
            string n = number.ToString(CultureInfo.InvariantCulture);
            return $"OB '{obName}': TIA Portal reports OB{n} after the import, which is also the number of OB '{other}'. " +
                   "TIA Portal gives the OB a free number when the PLC is compiled; run tia_compile, then read the final number with tia_list_blocks.";
        }

        internal static string AppendImportNotes(string message, IList<string> readBack, IList<string> warnings)
        {
            string result = message;
            foreach (string line in readBack)
                result += Environment.NewLine + line;
            if (warnings.Count > 0)
            {
                result += Environment.NewLine + "Warnings:";
                foreach (string warning in warnings)
                    result += Environment.NewLine + "- " + warning;
            }
            return result;
        }

        public PlcMutationResult SetBlockAttribute(
            string? plcName,
            string blockName,
            string? groupPath,
            string attributeName,
            long value,
            string? unit,
            long? expectedCurrentValue)
        {
            const string operation = "set_block_attribute";
            bool mutationStarted = false;
            string targetPath = BuildResultPath(groupPath, blockName);
            try
            {
                if (string.IsNullOrWhiteSpace(blockName))
                    return PlcMutationResult.FailureOutcome(operation, "invalid_input", plcName, blockName, targetPath, "block_name is required.");

                if (!TryResolveSettableBlockAttribute(attributeName, out string name, out string error))
                    return PlcMutationResult.FailureOutcome(operation, "invalid_input", plcName, blockName, targetPath, error);
                if (!TryCheckBlockAttributeUnit(name, value, unit, out error))
                    return PlcMutationResult.FailureOutcome(operation, "invalid_input", plcName, blockName, targetPath, error);

                string? requestedGroup = groupPath == null ? null : NormalizePlcMutationGroupPath(groupPath);
                var plc = ResolveMutationPlc(plcName);
                string? apiTimeUnit = GetObTimeUnit(plc);

                if (!TryNormalizeBlockAttributeRequest(name, value, unit, apiTimeUnit, out name, out int apiValue, out error))
                    return PlcMutationResult.FailureOutcome(operation, "invalid_input", plc.Name, blockName, targetPath, error);

                long? expectedApiValue = null;
                if (expectedCurrentValue.HasValue)
                {
                    if (!TryConvertBlockAttributeValue(name, expectedCurrentValue.Value, unit, apiTimeUnit, out long expected, out error))
                        return PlcMutationResult.FailureOutcome(operation, "invalid_input", plc.Name, blockName, targetPath, "expected_current_value: " + error);
                    expectedApiValue = expected;
                }

                var matches = FindMetadataBlocks(plc.BlockGroup, blockName, requestedGroup);
                if (matches.Count == 0)
                    return PlcMutationResult.FailureOutcome(operation, "not_found", plc.Name, blockName, targetPath,
                        "No block with this exact name was found" + (requestedGroup == null ? "." : $" at group path '{requestedGroup}'."));
                if (matches.Count > 1)
                    return PlcMutationResult.FailureOutcome(operation, "ambiguous", plc.Name, blockName, targetPath,
                        "More than one block has this exact name; specify group_path.");

                var location = matches[0];
                var block = location.Block;
                targetPath = AppendPath(location.GroupPath, block.Name);

                if (!(block is OB ob))
                    return PlcMutationResult.FailureOutcome(operation, "invalid_target", plc.Name, block.Name, targetPath,
                        $"Block '{block.Name}' is {GetBlockTypeName(block)}; only OB attributes can be set with this tool.");

                if (block.IsKnowHowProtected)
                    return PlcMutationResult.FailureOutcome(operation, "protected", plc.Name, block.Name, targetPath,
                        $"Block '{block.Name}' is know-how protected.");

                if (name != "PriorityNumber")
                {
                    string? secondaryType = ob.SecondaryType;
                    if (!IsCyclicInterruptSecondaryType(secondaryType))
                        return PlcMutationResult.FailureOutcome(operation, "invalid_target", plc.Name, block.Name, targetPath,
                            $"{name} applies only to cyclic interrupt OBs; OB '{block.Name}' has SecondaryType '{secondaryType}'.");
                }

                EngineeringAttributeInfo? info = block.GetAttributeInfos()
                    .FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
                // Write only when TIA lists the attribute as writable; an unlisted attribute is never written.
                if (info == null)
                {
                    return PlcMutationResult.FailureOutcome(operation, "not_supported", plc.Name, block.Name, targetPath,
                        $"TIA Portal does not list attribute '{name}' for OB '{block.Name}' (GetAttributeInfos), so it is not written.");
                }
                if ((info.AccessMode & EngineeringAttributeAccessMode.Write) != EngineeringAttributeAccessMode.Write)
                {
                    return PlcMutationResult.FailureOutcome(operation, "not_supported", plc.Name, block.Name, targetPath,
                        $"TIA Portal reports attribute '{name}' of OB '{block.Name}' as not writable (AccessMode {info.AccessMode}).");
                }

                long? current = TryReadLongAttribute(block, name);
                if (!current.HasValue)
                    return PlcMutationResult.FailureOutcome(operation, "not_supported", plc.Name, block.Name, targetPath,
                        $"OB '{block.Name}' has no readable attribute '{name}'.");

                bool time = name != "PriorityNumber";
                string Show(long v) => time ? FormatObTime(v, apiTimeUnit) : v.ToString(CultureInfo.InvariantCulture);

                if (expectedApiValue.HasValue && expectedApiValue.Value != current.Value)
                    return PlcMutationResult.FailureOutcome(operation, "conflict", plc.Name, block.Name, targetPath,
                        $"{name} is {Show(current.Value)}, not the expected {Show(expectedApiValue.Value)}; nothing was changed.");

                if (name == "PhaseOffset")
                {
                    long? cyclicTime = TryReadLongAttribute(block, "CyclicTime");
                    if (cyclicTime.HasValue && apiValue >= cyclicTime.Value)
                        return PlcMutationResult.FailureOutcome(operation, "invalid_input", plc.Name, block.Name, targetPath,
                            $"PhaseOffset {Show(apiValue)} must be smaller than CyclicTime {Show(cyclicTime.Value)}.");
                }
                if (name == "CyclicTime")
                {
                    long? phaseOffset = TryReadLongAttribute(block, "PhaseOffset");
                    if (phaseOffset.HasValue && phaseOffset.Value >= apiValue)
                        return PlcMutationResult.FailureOutcome(operation, "invalid_input", plc.Name, block.Name, targetPath,
                            $"CyclicTime {Show(apiValue)} must be greater than the current PhaseOffset {Show(phaseOffset.Value)}; change PhaseOffset first.");
                }

                if (current.Value == apiValue)
                    return PlcMutationResult.CreateOutcome(operation, "unchanged", plc.Name, block.Name, targetPath,
                        $"{name} is already {Show(current.Value)}; nothing was written.", "Int32", Show(current.Value));

                mutationStarted = true;
                block.SetAttribute(name, apiValue);

                long? readBack = TryReadLongAttribute(block, name);
                if (!readBack.HasValue || readBack.Value != apiValue)
                    return PlcMutationResult.VerificationFailureOutcome(operation, plc.Name, block.Name, targetPath,
                        $"{name} read back as {(readBack.HasValue ? Show(readBack.Value) : "unreadable")} after writing {Show(apiValue)}.");

                var result = PlcMutationResult.CreateOutcome(operation, "updated", plc.Name, block.Name, targetPath,
                    $"{name} changed from {Show(current.Value)} to {Show(readBack.Value)}. The project is not compiled or saved; run tia_compile.",
                    "Int32", Show(readBack.Value));
                return result;
            }
            catch (PlcMutationRejectedException ex)
            {
                return PlcMutationResult.FailureOutcome(operation, ex.Status, plcName, blockName, targetPath, ex.Message);
            }
            catch (EngineeringException ex)
            {
                return PlcMutationResult.ApiFailureOutcome(operation, plcName, blockName, targetPath, ex, mutationStarted);
            }
            catch (COMException ex)
            {
                return PlcMutationResult.ApiFailureOutcome(operation, plcName, blockName, targetPath, ex, mutationStarted);
            }
        }
    }
}
