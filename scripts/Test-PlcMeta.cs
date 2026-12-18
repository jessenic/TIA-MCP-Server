using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using TiaOpennessMcp.Protocol;
using TiaOpennessMcp.Tia;
using TiaOpennessMcp.Tools;

// Offline checks for the PLC metadata tools: OB attribute warnings and setter validation (#14),
// tia_get_block_code format selection (#16), compile up-to-date detection and compile state (#18),
// SIMATIC SD import line endings, OB number and OB read-back comparison (#24).
// No TIA Portal or PLCSIM is started or attached.
internal static class PlcMetaTests
{
    private static int _checks;
    private static string _binaryDirectory;
    private static string _apiDirectory;

    private static int Main(string[] args)
    {
        _binaryDirectory = args[0];
        _apiDirectory = args[1];
        AppDomain.CurrentDomain.AssemblyResolve += ResolveAssembly;
        try
        {
            Run();
            Console.WriteLine("PASS: " + _checks + " offline PLC metadata checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static Assembly ResolveAssembly(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name;
        foreach (string directory in new[] { _binaryDirectory, _apiDirectory })
        {
            foreach (string extension in new[] { ".dll", ".exe" })
            {
                string path = Path.Combine(directory, name + extension);
                if (File.Exists(path))
                    return Assembly.LoadFrom(path);
            }
        }
        return null;
    }

    private static object Invoke(string name, params object[] args)
    {
        MethodInfo method = typeof(TiaManager).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        if (method == null) throw new InvalidOperationException("Missing TiaManager." + name);
        try { return method.Invoke(null, args); }
        catch (TargetInvocationException error) { throw error.InnerException; }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + name);
        _checks++;
    }

    private static void Throws<T>(Action action, string name) where T : Exception
    {
        try { action(); }
        catch (T) { _checks++; return; }
        throw new InvalidOperationException("FAILED (no " + typeof(T).Name + "): " + name);
    }

    private static string Ob(string number, string secondaryType, string extra)
    {
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?><Document><SW.Blocks.OB ID=\"0\"><AttributeList>" +
               "<Name>Cyclic interrupt</Name><Number>" + number + "</Number>" +
               (secondaryType == null ? "" : "<SecondaryType>" + secondaryType + "</SecondaryType>") +
               extra + "</AttributeList></SW.Blocks.OB></Document>";
    }

    // The checks default to S7-1500 (microseconds); pass "ms" for S7-1200 or null for an unknown CPU family.
    private static List<string> Inspect(string xml, string apiTimeUnit = "us")
    {
        return (List<string>)Invoke("InspectSimaticMlBlockAttributes", xml, apiTimeUnit);
    }

    private static bool Normalize(string name, long value, string unit, out int apiValue, out string error)
    {
        return NormalizeFor("us", name, value, unit, out apiValue, out error);
    }

    private static bool NormalizeFor(string apiTimeUnit, string name, long value, string unit, out int apiValue, out string error)
    {
        var args = new object[] { name, value, unit, apiTimeUnit, null, null, null };
        bool ok = (bool)Invoke("TryNormalizeBlockAttributeRequest", args);
        apiValue = (int)args[5];
        error = (string)args[6];
        return ok;
    }

    private static void Run()
    {
        ObAttributeChecks();
        ObReadBackChecks();
        ImportLineEndingChecks();
        BlockCodeFormatChecks();
        CompileChecks();
        RegistryChecks();
    }

    private static void ObAttributeChecks()
    {
        List<string> tooSmall = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100</CyclicTime><PhaseOffset>0</PhaseOffset>"));
        Check(tooSmall.Count == 1 && tooSmall[0].Contains("microseconds") && tooSmall[0].Contains("100000"),
            "CyclicTime 100 warns that the unit is microseconds and suggests 100000");
        Check(tooSmall[0].Contains("OB30"), "warning names the OB number");

        Check(Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime ReadOnly=\"false\">100000</CyclicTime><PhaseOffset ReadOnly=\"false\">0</PhaseOffset>")).Count == 0,
            "CyclicTime 100000 with ReadOnly XML attributes gives no warning");

        string namespaced = "<Document xmlns=\"http://www.siemens.com/automation/Openness/SW/Interface/v5\"><SW.Blocks.OB><AttributeList>" +
                            "<Name>OB</Name><Number>31</Number><SecondaryType>CyclicInterrupt</SecondaryType><CyclicTime>50</CyclicTime></AttributeList></SW.Blocks.OB></Document>";
        Check(Inspect(namespaced).Count == 1, "elements are matched by local name in a namespaced document");

        List<string> notWholeMs = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100500</CyclicTime>"));
        Check(notWholeMs.Count == 1 && notWholeMs[0].Contains("whole number of milliseconds"), "CyclicTime 100500 warns about whole ms");

        List<string> phaseShift = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100000</CyclicTime><PhaseShift>0</PhaseShift>"));
        Check(phaseShift.Count == 1 && phaseShift[0].Contains("PhaseOffset"), "PhaseShift element warns to use PhaseOffset");

        List<string> cycleTime = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100000</CyclicTime><CyclicApplicationCycleTime>100</CyclicApplicationCycleTime>"));
        Check(cycleTime.Count == 1 && cycleTime[0].Contains("read-only"), "CyclicApplicationCycleTime warns that it is read-only");

        List<string> phase = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100000</CyclicTime><PhaseOffset>100000</PhaseOffset>"));
        Check(phase.Count == 1 && phase[0].Contains("smaller than CyclicTime"), "PhaseOffset >= CyclicTime warns");

        List<string> secondary = Inspect(Ob("30", "ProgramCycle", ""));
        Check(secondary.Count == 1 && secondary[0].Contains("CyclicInterrupt"), "OB30 with another SecondaryType warns");

        Check(Inspect(Ob("1", "ProgramCycle", "")).Count == 0, "Main OB1 gives no warning");
        Check(Inspect("<Document><SW.Blocks.FB><AttributeList><Name>FB</Name><Number>1</Number></AttributeList></SW.Blocks.FB></Document>").Count == 0,
            "FB gives no warning");
        Check(Inspect("<Document><SW.Blocks.OB>").Count == 0, "malformed XML gives no warning and does not throw");
        Check(Inspect(null).Count == 0, "null XML gives no warning");

        // S7-1200 stores CyclicTime and PhaseOffset in milliseconds (Openness manual, OB specific attributes).
        Check(Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100</CyclicTime><PhaseOffset>10</PhaseOffset>"), "ms").Count == 0,
            "S7-1200: CyclicTime 100 (ms) with PhaseOffset 10 gives no warning");
        List<string> us1200 = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100000</CyclicTime>"), "ms");
        Check(us1200.Count == 1 && us1200[0].Contains("S7-1200") && us1200[0].Contains("milliseconds") && us1200[0].Contains("<CyclicTime>100</CyclicTime>"),
            "S7-1200: CyclicTime 100000 warns and suggests 100");
        Check(Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>0</CyclicTime>"), "ms").Count == 1, "S7-1200: CyclicTime 0 warns");
        Check(Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>60000</CyclicTime>"), "ms").Count == 0, "S7-1200: CyclicTime 60000 is the maximum");
        List<string> phase1200 = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100</CyclicTime><PhaseOffset>100</PhaseOffset>"), "ms");
        Check(phase1200.Count == 1 && phase1200[0].Contains("100 ms"), "S7-1200: PhaseOffset >= CyclicTime is shown in ms");
        List<string> shift1200 = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100</CyclicTime><PhaseShift>0</PhaseShift>"), "ms");
        Check(shift1200.Count == 1 && shift1200[0].Contains("milliseconds on S7-1200"), "S7-1200: PhaseShift hint names the ms unit");
        List<string> zero1500 = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>0</CyclicTime>"));
        Check(zero1500.Count == 1 && zero1500[0].Contains("<CyclicTime>100000</CyclicTime>") && !zero1500[0].Contains("<CyclicTime>0</CyclicTime>"),
            "S7-1500: CyclicTime 0 suggests a valid example, not 0");
        List<string> huge1200 = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100000000</CyclicTime>"), "ms");
        Check(huge1200.Count == 1 && !huge1200[0].Contains("looks like microseconds"), "S7-1200: no microsecond hint when value/1000 is still out of range");
        List<string> unknown = Inspect(Ob("30", "CyclicInterrupt", "<CyclicTime>100</CyclicTime>"), null);
        Check(unknown.Count == 1 && unknown[0].Contains("could not be determined"), "unknown CPU family: CyclicTime is reported as unchecked");

        int api; string error;
        Check(Normalize("CyclicTime", 100, "ms", out api, out error) && api == 100000, "CyclicTime 100 ms -> 100000 us");
        Check(Normalize("cyclictime", 100000, "us", out api, out error) && api == 100000, "CyclicTime 100000 us, name case-insensitive");
        Check(!Normalize("CyclicTime", 100, null, out api, out error) && error.Contains("unit"), "CyclicTime without unit is rejected");
        Check(!Normalize("PhaseOffset", 0, "", out api, out error), "PhaseOffset without unit is rejected");
        Check(!Normalize("CyclicTime", 0, "ms", out api, out error), "CyclicTime 0 ms is rejected");
        Check(!Normalize("CyclicTime", 60001, "ms", out api, out error), "CyclicTime 60001 ms is rejected");
        Check(Normalize("CyclicTime", 60000, "ms", out api, out error) && api == 60000000, "CyclicTime 60000 ms is the maximum");
        Check(!Normalize("PhaseOffset", -1, "us", out api, out error), "negative PhaseOffset is rejected");
        Check(Normalize("PhaseOffset", 20, "ms", out api, out error) && api == 20000, "PhaseOffset 20 ms -> 20000 us");
        Check(Normalize("PriorityNumber", 14, null, out api, out error) && api == 14, "PriorityNumber 14 without unit");
        Check(!Normalize("PriorityNumber", 14, "ms", out api, out error) && error.Contains("no unit"), "PriorityNumber with unit is rejected");
        Check(!Normalize("PriorityNumber", 0, null, out api, out error), "PriorityNumber 0 is rejected");
        Check(!Normalize("PhaseShift", 0, "us", out api, out error) && error.Contains("CyclicTime, PhaseOffset, PriorityNumber"),
            "PhaseShift is rejected with the allow-list");
        Check(!Normalize("CyclicApplicationCycleTime", 1, "us", out api, out error), "CyclicApplicationCycleTime is rejected");
        Check(!Normalize("CyclicTime", 3000000000L, "us", out api, out error), "value above Int32 is rejected");
        Check(!Normalize("CyclicTime", long.MaxValue, "ms", out api, out error), "ms overflow is rejected");

        var convertArgs = new object[] { "CyclicTime", 100L, "us", "us", null, null };
        Check((bool)Invoke("TryConvertBlockAttributeValue", convertArgs) && (long)convertArgs[4] == 100L,
            "expected_current_value 100 us converts without range check");

        // S7-1200: the API unit is milliseconds.
        Check(NormalizeFor("ms", "CyclicTime", 100, "ms", out api, out error) && api == 100, "S7-1200: CyclicTime 100 ms -> 100");
        Check(NormalizeFor("ms", "CyclicTime", 100000, "us", out api, out error) && api == 100, "S7-1200: CyclicTime 100000 us -> 100");
        Check(!NormalizeFor("ms", "CyclicTime", 100500, "us", out api, out error) && error.Contains("whole milliseconds"),
            "S7-1200: a us value that is not whole ms is rejected");
        Check(NormalizeFor("ms", "CyclicTime", 60000, "ms", out api, out error) && api == 60000, "S7-1200: CyclicTime 60000 ms is the maximum");
        Check(!NormalizeFor("ms", "CyclicTime", 60001, "ms", out api, out error) && !error.Contains(" us)"), "S7-1200: CyclicTime 60001 ms is rejected");
        Check(!NormalizeFor("ms", "CyclicTime", 0, "ms", out api, out error), "S7-1200: CyclicTime 0 ms is rejected");
        Check(NormalizeFor("ms", "PhaseOffset", 10, "ms", out api, out error) && api == 10, "S7-1200: PhaseOffset 10 ms -> 10");
        Check(NormalizeFor("ms", "PriorityNumber", 9, null, out api, out error) && api == 9, "S7-1200: PriorityNumber is unit-free");
        var convert1200 = new object[] { "CyclicTime", 100L, "ms", "ms", null, null };
        Check((bool)Invoke("TryConvertBlockAttributeValue", convert1200) && (long)convert1200[4] == 100L,
            "S7-1200: expected_current_value 100 ms stays 100");

        // Unit rules checked before the PLC lookup.
        var unitArgs = new object[] { "CyclicTime", 100L, null, null };
        Check(!(bool)Invoke("TryCheckBlockAttributeUnit", unitArgs) && ((string)unitArgs[3]).Contains("unit"), "pre-check: CyclicTime without unit");
        unitArgs = new object[] { "PhaseOffset", 10L, "ms", null };
        Check((bool)Invoke("TryCheckBlockAttributeUnit", unitArgs), "pre-check: PhaseOffset in ms is fine");
        unitArgs = new object[] { "PriorityNumber", 9L, "ms", null };
        Check(!(bool)Invoke("TryCheckBlockAttributeUnit", unitArgs), "pre-check: PriorityNumber with unit");
        unitArgs = new object[] { "PriorityNumber", 0L, null, null };
        Check(!(bool)Invoke("TryCheckBlockAttributeUnit", unitArgs), "pre-check: PriorityNumber 0");

        // Unknown CPU family: time values are refused, PriorityNumber still works.
        Check(!NormalizeFor(null, "CyclicTime", 100, "ms", out api, out error) && error.Contains("could not be determined"),
            "unknown CPU family: CyclicTime is refused");
        Check(NormalizeFor(null, "PriorityNumber", 9, null, out api, out error) && api == 9, "unknown CPU family: PriorityNumber is allowed");

        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 214-1AG40-0XB0/V4.6") == "ms", "CPU 1214C -> ms");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 212-1AG50-0XB0/V1.0") == "us", "S7-1200 G2 CPU 1212C -> us");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 214-1AH50-0XB0/V1.0") == "us", "S7-1200 G2 CPU 1214C -> us");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 214-1AF50-0XB0/V1.0") == "us", "S7-1200 G2 F-CPU -> us");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 214-1HF40-0XB0/V4.6") == "ms", "classic S7-1200 F-CPU -> ms");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 211-1BE31-0XB0/V3.0") == "ms", "older S7-1200 (generation 3) -> ms");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 2XX-XXXXX-XXXX/V4.6") == "ms", "unspecified S7-1200 V4.6 -> ms");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 2XX-XXXXX-XXXX/V1.0") == "us", "unspecified S7-1200 G2 V1.0 -> us");
        Check(Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 2XX-XXXXX-XXXX") == null, "unspecified S7-1200 without firmware -> unknown");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 518-4AX00-1AC0/V3.1") == "us", "CPU 1518 MFP -> us");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6AG4 104-4AA00-0AA0/V30.0") == "us", "other order numbers keep microseconds as in v2.14.0");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6AG1 214-1AG40-2XB0/V4.6") == "ms", "SIPLUS S7-1200 -> ms");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 516-3AN02-0AB0/V3.1") == "us", "CPU 1516-3 PN/DP -> us");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 510-1DJ01-0AB0/V3.1") == "us", "ET 200SP CPU -> us");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7 672-7AC01-0YA0/V21.9") == "us", "software controller -> us");
        Check((string)Invoke("ObTimeUnitFromTypeIdentifier", "OrderNumber:6ES7214-1AG40-0XB0/V4.6") == "ms", "order number without space");
        Check(Invoke("ObTimeUnitFromTypeIdentifier", "GSD:GSDML-V2.4-X.XML/DAP/1") == null, "GSD device -> unknown");
        Check(Invoke("ObTimeUnitFromTypeIdentifier", new object[] { null }) == null, "null type identifier -> unknown");

        Check((string)Invoke("FormatObTime", 100L, "us") == "100 us (0.1 ms)", "FormatObTime 100 us");
        Check((string)Invoke("FormatObTime", 100000L, "us") == "100000 us (100 ms)", "FormatObTime 100000 us");
        Check((string)Invoke("FormatObTime", 100L, "ms") == "100 ms", "FormatObTime 100 ms");
        Check(((string)Invoke("FormatObTime", 100L, null)).Contains("unit unknown"), "FormatObTime unknown unit");
        Check((double?)Invoke("ObTimeToMilliseconds", 100L, "ms") == 100.0, "ValueMs on S7-1200");
        Check((double?)Invoke("ObTimeToMilliseconds", 100000L, "us") == 100.0, "ValueMs on S7-1500");
        Check(Invoke("ObTimeToMilliseconds", 100L, null) == null, "ValueMs unknown unit");
        Check((bool)Invoke("IsCyclicInterruptSecondaryType", "cyclicinterrupt"), "SecondaryType compare is case-insensitive");
        Check(!(bool)Invoke("IsCyclicInterruptSecondaryType", new object[] { null }), "null SecondaryType is not cyclic");

        string notes = (string)Invoke("AppendImportNotes", "Imported.", new List<string> { "read back" }, new List<string> { "w1" });
        Check(notes.StartsWith("Imported.") && notes.Contains("read back") && notes.Contains("Warnings:") && notes.Contains("- w1"),
            "import text keeps the message and appends read-back and warnings");
        Check((string)Invoke("AppendImportNotes", "Imported.", new List<string>(), new List<string>()) == "Imported.",
            "import text is unchanged without notes");

        string attributeJson = JsonSerializer.Serialize(new PlcMetadataAttribute { Name = "IsConsistent", Status = "available", Value = true });
        Check(!attributeJson.Contains("Unit") && !attributeJson.Contains("ValueMs"), "attributes without unit keep their old JSON shape");
        string timeJson = JsonSerializer.Serialize(new PlcMetadataAttribute { Name = "CyclicTime", Status = "available", Value = 100000L, Unit = "us", ValueMs = 100 });
        Check(timeJson.Contains("\"Unit\":\"us\"") && timeJson.Contains("\"ValueMs\":100"), "time attributes carry unit and ms");
    }

    // #24 B and D: the OB number reported after a SIMATIC SD import, and SimaticML CyclicTime/PhaseOffset compared with the read-back.
    private static void ObReadBackChecks()
    {
        var times = (Dictionary<string, long?[]>)Invoke("ReadSimaticMlObTimes",
            Ob("30", "CyclicInterrupt", "<CyclicTime>100</CyclicTime><PhaseOffset>0</PhaseOffset>"));
        Check(times.Count == 1 && times.ContainsKey("cyclic INTERRUPT"), "XML OB times are keyed by OB name, case-insensitive");
        Check(times["Cyclic interrupt"][0] == 100 && times["Cyclic interrupt"][1] == 0, "XML CyclicTime 100 and PhaseOffset 0 are read");
        times = (Dictionary<string, long?[]>)Invoke("ReadSimaticMlObTimes", Ob("30", "CyclicInterrupt", "<CyclicTime>100000</CyclicTime>"));
        Check(times["Cyclic interrupt"][0] == 100000 && times["Cyclic interrupt"][1] == null, "a missing PhaseOffset is null");
        string namespaced = "<Document xmlns=\"urn:x\"><SW.Blocks.OB><AttributeList><Name>OB_Ns</Name><CyclicTime>250</CyclicTime>" +
                            "<PhaseOffset>5</PhaseOffset></AttributeList></SW.Blocks.OB></Document>";
        times = (Dictionary<string, long?[]>)Invoke("ReadSimaticMlObTimes", namespaced);
        Check(times.ContainsKey("OB_Ns") && times["OB_Ns"][0] == 250 && times["OB_Ns"][1] == 5, "namespaced SimaticML is read");
        Check(((Dictionary<string, long?[]>)Invoke("ReadSimaticMlObTimes", "<Document><broken")).Count == 0, "malformed XML gives no OB times");
        Check(((Dictionary<string, long?[]>)Invoke("ReadSimaticMlObTimes", new object[] { null })).Count == 0, "null XML gives no OB times");

        // Item D on S7-1200: the XML sets 100 ms, TIA stored 0.
        var mismatch = (List<string>)Invoke("CompareObReadBack", "OB 'Cyclic interrupt' (OB30)", (long?)100, (long?)0, (long?)0, (long?)0, "ms");
        Check(mismatch.Count == 1, "a stored CyclicTime that differs from the XML gives one warning");
        Check(mismatch[0].Contains("OB 'Cyclic interrupt' (OB30)") && mismatch[0].Contains("CyclicTime 100 ms") && mismatch[0].Contains("stored 0 ms"),
            "the mismatch warning names the OB and both values with the unit");
        Check(mismatch[0].Contains("tia_set_block_attribute") && mismatch[0].Contains("attribute_name 'CyclicTime' value 100 unit 'ms'"),
            "the mismatch warning suggests tia_set_block_attribute with value and unit");
        Check(mismatch[0].Contains("did not apply the value") && !mismatch[0].Contains("order"), "the mismatch warning states what TIA did, not a guess about element order");
        Check(((List<string>)Invoke("CompareObReadBack", "OB 'X'", (long?)100, (long?)0, (long?)100, (long?)0, "ms")).Count == 0,
            "equal values give no warning");
        Check(((List<string>)Invoke("CompareObReadBack", "OB 'X'", null, null, (long?)100, (long?)0, "ms")).Count == 0,
            "values not set in the XML are not compared");
        Check(((List<string>)Invoke("CompareObReadBack", "OB 'X'", (long?)100, (long?)10, null, null, "ms")).Count == 0,
            "values that cannot be read back are not compared");

        var us = (List<string>)Invoke("CompareObReadBack", "OB 'X' (OB30)", (long?)100000, null, (long?)0, null, "us");
        Check(us.Count == 1 && us[0].Contains("100000 us (100 ms)") && us[0].Contains("value 100 unit 'ms'"),
            "on S7-1500 the warning shows microseconds and suggests whole milliseconds");
        var usFraction = (List<string>)Invoke("CompareObReadBack", "OB 'X' (OB30)", (long?)1500, null, (long?)100000, null, "us");
        Check(usFraction.Count == 1 && usFraction[0].Contains("value 1500 unit 'us'"), "a value that is not whole milliseconds is suggested in us");
        var phase = (List<string>)Invoke("CompareObReadBack", "OB 'X' (OB30)", (long?)100000, (long?)20000, (long?)100000, (long?)0, "us");
        Check(phase.Count == 1 && phase[0].Contains("PhaseOffset 20000 us (20 ms)") && phase[0].Contains("attribute_name 'PhaseOffset' value 20 unit 'ms'"),
            "a PhaseOffset mismatch names PhaseOffset");
        Check(((List<string>)Invoke("CompareObReadBack", "OB 'X'", (long?)100, (long?)1, (long?)0, (long?)0, "ms")).Count == 2,
            "CyclicTime and PhaseOffset mismatches give one warning each");
        var unknown = (List<string>)Invoke("CompareObReadBack", "OB 'X'", (long?)100, null, (long?)0, null, null);
        Check(unknown.Count == 1 && unknown[0].Contains("unit unknown") && unknown[0].Contains("Set it in TIA Portal"),
            "with an unknown CPU family the warning says so and does not suggest a unit");

        // Item B: TIA reported OB1 for the imported OB while Main is OB1.
        var obs = new List<KeyValuePair<string, long>>
        {
            new KeyValuePair<string, long>("Main", 1),
            new KeyValuePair<string, long>("OB_Testi", 1),
            new KeyValuePair<string, long>("Startup", 100)
        };
        string conflict = (string)Invoke("DescribeObNumberConflict", "OB_Testi", 1L, obs);
        Check(conflict != null && conflict.Contains("OB 'OB_Testi'") && conflict.Contains("OB1") && conflict.Contains("OB 'Main'"),
            "an OB number also used by another OB is reported with both names");
        Check(conflict.Contains("tia_compile") && conflict.Contains("tia_list_blocks"), "the number warning says how to check the number");
        Check(Invoke("DescribeObNumberConflict", "OB_Testi", 123L, obs) == null, "a free OB number gives no warning");
        Check(Invoke("DescribeObNumberConflict", "ob_testi", 1L,
            new List<KeyValuePair<string, long>> { new KeyValuePair<string, long>("OB_Testi", 1) }) == null,
            "the imported OB itself is not a conflict");
    }

    // #24 A: SIMATIC SD (and SCL source) text is written with CRLF line breaks and a UTF-8 BOM before TIA Portal imports it.
    private static void ImportLineEndingChecks()
    {
        Check(PlcImportDocument.ToCrLf("A\nB\r\nC\rD") == "A\r\nB\r\nC\r\nD", "LF, CRLF and CR all become CRLF");
        Check(PlcImportDocument.ToCrLf("X") == "X", "no line break is added");
        Check(PlcImportDocument.ToCrLf("A\r\n") == "A\r\n", "CRLF text is unchanged");
        Check(PlcImportDocument.ToCrLf("A\n\nB\n") == "A\r\n\r\nB\r\n", "empty lines are kept");
        Check(PlcImportDocument.ToCrLf("") == "" && PlcImportDocument.ToCrLf(null) == "", "empty and null give empty text");

        string root = Path.Combine(Path.GetTempPath(), "tia-plc-meta-sd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            UTF8Encoding strict = new UTF8Encoding(false, true);
            string code = "FUNCTION_BLOCK \"FB_Lf\"\nBEGIN\n        NETWORK\n          // Säiliö\nEND_FUNCTION_BLOCK\n";
            string resources = "texts:\n  a: b\n";
            string expectedCode = code.Replace("\n", "\r\n");
            string expectedResources = resources.Replace("\n", "\r\n");

            string inline = Path.Combine(root, "inline");
            Directory.CreateDirectory(inline);
            PlcImportDocument.WriteSimaticSdImportFiles(PlcImportDocument.Resolve(code, resources, null, null), inline, "FB_Lf");
            CheckSdFile(Path.Combine(inline, "FB_Lf.s7dcl"), expectedCode, "inline sd_code");
            CheckSdFile(Path.Combine(inline, "FB_Lf.s7res"), expectedResources, "inline sd_resources");

            string bomInline = Path.Combine(root, "bominline");
            Directory.CreateDirectory(bomInline);
            PlcImportDocument.WriteSimaticSdImportFiles(PlcImportDocument.Resolve("\uFEFF" + code, null, null, null), bomInline, "FB_Lf");
            CheckSdFile(Path.Combine(bomInline, "FB_Lf.s7dcl"), expectedCode, "inline sd_code with a BOM character");
            Check(!File.Exists(Path.Combine(bomInline, "FB_Lf.s7res")), "no .s7res is written without sd_resources");

            string lfFile = Path.Combine(root, "FB_FileLf.s7dcl");
            File.WriteAllBytes(lfFile, strict.GetBytes(code));
            File.WriteAllBytes(Path.ChangeExtension(lfFile, ".s7res"), strict.GetBytes(resources));
            string fromLf = Path.Combine(root, "fromlf");
            Directory.CreateDirectory(fromLf);
            PlcImportDocument.WriteSimaticSdImportFiles(PlcImportDocument.Resolve(null, null, null, lfFile), fromLf, "FB_FileLf");
            CheckSdFile(Path.Combine(fromLf, "FB_FileLf.s7dcl"), expectedCode, "file_path .s7dcl with LF");
            CheckSdFile(Path.Combine(fromLf, "FB_FileLf.s7res"), expectedResources, "file_path .s7res with LF");

            string crlfFile = Path.Combine(root, "FB_FileCrLf.s7dcl");
            byte[] crlfBytes = new UTF8Encoding(true).GetPreamble().Concat(strict.GetBytes(expectedCode)).ToArray();
            File.WriteAllBytes(crlfFile, crlfBytes);
            string fromCrLf = Path.Combine(root, "fromcrlf");
            Directory.CreateDirectory(fromCrLf);
            PlcImportDocument.WriteSimaticSdImportFiles(PlcImportDocument.Resolve(null, null, null, crlfFile), fromCrLf, "FB_FileCrLf");
            Check(File.ReadAllBytes(Path.Combine(fromCrLf, "FB_FileCrLf.s7dcl")).SequenceEqual(crlfBytes),
                "a CRLF file with BOM is imported byte for byte");

            string utf16File = Path.Combine(root, "FB_Utf16.s7dcl");
            File.WriteAllText(utf16File, code, new UnicodeEncoding(false, true));
            string fromUtf16 = Path.Combine(root, "fromutf16");
            Directory.CreateDirectory(fromUtf16);
            PlcImportDocument.WriteSimaticSdImportFiles(PlcImportDocument.Resolve(null, null, null, utf16File), fromUtf16, "FB_Utf16");
            CheckSdFile(Path.Combine(fromUtf16, "FB_Utf16.s7dcl"), expectedCode, "UTF-16 file_path");

            string ansiFile = Path.Combine(root, "FB_Ansi.s7dcl");
            File.WriteAllBytes(ansiFile, new byte[] { (byte)'F', (byte)'B', 0xE4, (byte)'\n' });
            string fromAnsi = Path.Combine(root, "fromansi");
            Directory.CreateDirectory(fromAnsi);
            Throws<InvalidDataException>(delegate
            {
                PlcImportDocument.WriteSimaticSdImportFiles(PlcImportDocument.Resolve(null, null, null, ansiFile), fromAnsi, "FB_Ansi");
            }, "a file_path that is not valid UTF-8 is rejected");

            string scl = Path.Combine(root, "source.scl");
            ExternalSourceFile.Write(scl, "FUNCTION_BLOCK \"A\"\n    VAR\n    END_VAR\nEND_FUNCTION_BLOCK\n");
            CheckSdFile(scl, "FUNCTION_BLOCK \"A\"\r\n    VAR\r\n    END_VAR\r\nEND_FUNCTION_BLOCK\r\n", "tia_import_scl_block source");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // The file is UTF-8 with exactly one BOM, has only CRLF line breaks and holds the expected text.
    private static void CheckSdFile(string path, string expected, string what)
    {
        Check(File.Exists(path), what + ": file is written");
        byte[] bytes = File.ReadAllBytes(path);
        Check(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, what + ": starts with the UTF-8 BOM");
        Check(!(bytes.Length > 5 && bytes[3] == 0xEF && bytes[4] == 0xBB && bytes[5] == 0xBF), what + ": exactly one BOM");
        bool crlfOnly = true;
        for (int i = 3; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n' && bytes[i - 1] != (byte)'\r') crlfOnly = false;
            if (bytes[i] == (byte)'\r' && (i + 1 >= bytes.Length || bytes[i + 1] != (byte)'\n')) crlfOnly = false;
        }
        Check(crlfOnly, what + ": only CRLF line breaks");
        Check(new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3) == expected, what + ": text after the BOM");
    }

    private static void BlockCodeFormatChecks()
    {
        Check((string)Invoke("ResolveBlockCodeFormat", null, "SCL") == "simatic_sd", "auto SCL -> simatic_sd");
        Check((string)Invoke("ResolveBlockCodeFormat", null, "LAD") == "simatic_sd", "auto LAD -> simatic_sd");
        Check((string)Invoke("ResolveBlockCodeFormat", null, "FBD") == "simatic_sd", "auto FBD -> simatic_sd");
        Check((string)Invoke("ResolveBlockCodeFormat", "", "DB") == "simatic_sd", "auto DB -> simatic_sd");
        Check((string)Invoke("ResolveBlockCodeFormat", "auto", "STL") == "source", "auto STL -> source");
        Check((string)Invoke("ResolveBlockCodeFormat", null, "GRAPH") == "xml", "auto GRAPH -> xml");
        Check((string)Invoke("ResolveBlockCodeFormat", "xml", "SCL") == "xml", "explicit xml");
        Check((string)Invoke("ResolveBlockCodeFormat", "source", "LAD") == "source", "explicit source stays source");
        Check((string)Invoke("ResolveBlockCodeFormat", "SCL", "SCL") == "source", "'scl' is an alias of source");
        Check((string)Invoke("ResolveBlockCodeFormat", "simatic_sd", "STL") == "simatic_sd", "explicit simatic_sd is tried alone");
        foreach (string alias in new[] { "sd", "S7DCL", "SimaticSD", "simatic sd" })
            Check((string)Invoke("NormalizeBlockCodeFormatRequest", alias) == "simatic_sd", "'" + alias + "' is an alias of simatic_sd");
        Throws<ArgumentException>(() => Invoke("ResolveBlockCodeFormat", "awl", "SCL"), "unknown format is rejected");

        Func<string, string, bool, bool, string> chain = (format, language, isProtected, withDependencies) =>
            string.Join(",", (List<string>)Invoke("BlockCodeFormatChain", format, language, isProtected, withDependencies));
        Check(chain(null, "SCL", false, false) == "simatic_sd,source,xml", "auto SCL falls back to source, then XML");
        Check(chain(null, "LAD", false, false) == "simatic_sd,xml", "auto LAD falls back to XML");
        Check(chain(null, "UDT", false, false) == "simatic_sd,source,xml", "auto UDT falls back to source, then XML");
        Check(chain(null, "STL", false, false) == "source,xml", "auto STL skips SIMATIC SD");
        Check(chain(null, "GRAPH", false, false) == "xml", "auto GRAPH is XML only");
        Check(chain(null, "SCL", true, false) == "source,xml", "know-how protected skips SIMATIC SD");
        Check(chain(null, "SCL", false, true) == "source,xml", "with_dependencies skips SIMATIC SD");
        Check(chain("simatic_sd", "SCL", false, false) == "simatic_sd", "explicit simatic_sd has no fallback");
        Check(chain("xml", "LAD", false, false) == "xml", "explicit xml has no fallback");
        Check(Invoke("SimaticSdSkipReason", "LAD", false) == null, "LAD has no SD skip reason");
        Check(((string)Invoke("SimaticSdSkipReason", "STL", false)).Contains("not STL"), "STL skip reason names the language");
        Check(((string)Invoke("SimaticSdSkipReason", "SCL", true)).Contains("know-how protected"), "protected skip reason");
        Check((string)Invoke("DescribeCodeFormat", "simatic_sd") == "SIMATIC SD (.s7dcl)", "SD format description");
        Check((string)Invoke("StripExtension", "plc/PLC_1/blocks/Motor.s7res") == "plc/PLC_1/blocks/Motor", "export file base drops the extension");
        Check((string)Invoke("StripExtension", "plc/PLC.1/blocks/Motor") == "plc/PLC.1/blocks/Motor", "a dot in a folder name is kept");
        Check((string)Invoke("StripExtension", "plc/PLC_1/blocks/FB.v2.xml") == "plc/PLC_1/blocks/FB.v2", "only the last extension is dropped");

        Check((string)Invoke("SourceExtensionFor", "SCL") == ".scl", "SCL -> .scl");
        Check((string)Invoke("SourceExtensionFor", "STL") == ".awl", "STL -> .awl");
        Check((string)Invoke("SourceExtensionFor", "DB") == ".db", "DB -> .db");
        Check(Invoke("SourceExtensionFor", "LAD") == null, "LAD has no source");
        Check(Invoke("SourceExtensionFor", "FBD") == null, "FBD has no source");
        Check((string)Invoke("SourceExtensionFor", "UDT") == ".udt", "PLC data type -> .udt");
        Check((string)Invoke("ResolveBlockCodeFormat", null, "UDT") == "simatic_sd", "auto UDT -> simatic_sd");

        var sourceOnly = new BlockExportResult { Name = "FB_Pump", Format = "source", Source = "FUNCTION_BLOCK", SourceFileExtension = ".scl" };
        string json = CallToolResult.Json(sourceOnly).Content[0].Text;
        Check(!json.Contains("XmlContent") && !json.Contains("ExtractedScl"), "source result leaves out XmlContent and ExtractedScl");
        Check(json.Contains("\"Source\"") && json.Contains("\"Format\": \"source\""), "source result carries Source and Format");
        Check(!json.Contains("SourceResources"), "result without .s7res leaves out SourceResources");
        var sdResult = new BlockExportResult { Name = "FB_Pump", Format = "simatic_sd", Source = "FUNCTION_BLOCK", SourceFileExtension = ".s7dcl", SourceResources = "texts:" };
        string sdJson = CallToolResult.Json(sdResult).Content[0].Text;
        Check(sdJson.Contains("\"SourceResources\": \"texts:\"") && sdJson.Contains("\".s7dcl\""), "SIMATIC SD result carries SourceResources");
    }

    private static void CompileChecks()
    {
        Check((bool)Invoke("IsCompileUpToDate", "Success", 0, 0, (int?)0, new string[0]), "no changed compile date -> up to date");
        Check(!(bool)Invoke("IsCompileUpToDate", "Success", 0, 0, (int?)2, new[] { "No block was compiled. All blocks are up-to-date." }),
            "changed compile dates win over the text");
        Check(!(bool)Invoke("IsCompileUpToDate", "Warning", 0, 1, (int?)0, new string[0]), "warnings -> not up to date");
        Check(!(bool)Invoke("IsCompileUpToDate", "Error", 1, 0, (int?)0, new string[0]), "errors -> not up to date");
        Check((bool)Invoke("IsCompileUpToDate", "Success", 0, 0, null, new[] { "No block was compiled. All blocks are up-to-date." }),
            "text fallback when compile dates are unknown");
        Check(!(bool)Invoke("IsCompileUpToDate", "Success", 0, 0, null, new[] { "Compiling finished (errors: 0; warnings: 0)" }),
            "no text hint and unknown dates -> not claimed up to date");

        var t1 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var before = new Dictionary<string, DateTime?> { { "/A", t1 }, { "/B", t1 } };
        var same = new Dictionary<string, DateTime?> { { "/A", t1 }, { "/B", t1 } };
        var changed = new Dictionary<string, DateTime?> { { "/A", t1.AddMinutes(1) }, { "/B", t1 }, { "/C", t1 } };
        Check((int?)Invoke("CountChangedCompileDates", before, same) == 0, "unchanged compile dates");
        Check((int?)Invoke("CountChangedCompileDates", before, changed) == 2, "changed and new blocks are counted");
        var unreadableBefore = new Dictionary<string, DateTime?> { { "/A", t1 }, { "/B", null } };
        var unreadableAfter = new Dictionary<string, DateTime?> { { "/A", t1 }, { "/B", null } };
        Check(Invoke("CountChangedCompileDates", unreadableBefore, unreadableAfter) == null,
            "an unreadable compile date (null -> null) is unknown, not unchanged");
        var allUnreadable = new Dictionary<string, DateTime?> { { "/A", null }, { "/B", null } };
        Check(Invoke("CountChangedCompileDates", allUnreadable, allUnreadable) == null, "no readable compile date -> unknown");
        Check(Invoke("CountChangedCompileDates", before, new Dictionary<string, DateTime?> { { "/A", t1 }, { "/B", null } }) == null,
            "a date that became unreadable is unknown");
        Check((int?)Invoke("CountChangedCompileDates", unreadableBefore, new Dictionary<string, DateTime?> { { "/A", t1.AddMinutes(1) }, { "/B", null } }) == 1,
            "a real change is still reported when another date is unreadable");
        Check(!(bool)Invoke("IsCompileUpToDate", "Success", 0, 0, Invoke("CountChangedCompileDates", allUnreadable, allUnreadable),
                new[] { "Compiling finished (errors: 0; warnings: 0)" }),
            "unreadable compile dates are not reported as up to date");

        var states = new PlcCompileStateResult { PlcName = "PLC_1", TypeCount = 2, InconsistentTypes = 0, UnknownTypes = 1, Types = new List<PlcCompileStateType>() };
        string typesJson = JsonSerializer.Serialize(states);
        Check(typesJson.Contains("\"UnknownTypes\":1") && typesJson.Contains("\"InconsistentTypes\":0"), "type totals separate unknown from inconsistent");

        Check((string)Invoke("FormatCompileStateDate", (DateTime?)t1) == "2026-01-01T10:00:00.0000000Z", "dates are ISO 8601");
        Check(Invoke("FormatCompileStateDate", new object[] { null }) == null, "missing date stays null");

        var hmiReport = new CompilationReport { State = "Success" };
        string hmiJson = JsonSerializer.Serialize(hmiReport);
        using (JsonDocument document = JsonDocument.Parse(hmiJson))
        {
            string fields = string.Join(",", document.RootElement.EnumerateObject().Select(p => p.Name));
            Check(fields == "State,ErrorCount,WarningCount,Messages", "HMI compile report keeps its field set: " + fields);
        }
        var plcReport = new CompilationReport { State = "Success", UpToDate = true, Note = "n" };
        string plcJson = JsonSerializer.Serialize(plcReport);
        Check(plcJson.Contains("\"UpToDate\":true") && plcJson.Contains("\"Note\":\"n\""), "PLC compile report carries UpToDate and Note");

        string stateJson = JsonSerializer.Serialize(new PlcCompileStateResult { PlcName = "PLC_1" });
        Check(!stateJson.Contains("\"Types\"") && stateJson.Contains("\"Blocks\":[]"), "compile state leaves out Types when not requested");
    }

    private static void RegistryChecks()
    {
        var registry = new ToolRegistry();
        var tools = registry.GetTools();
        ToolDefinition setter = tools.Single(tool => tool.Name == "tia_set_block_attribute");
        Check(string.Join(",", setter.InputSchema.Required) == "block_name,attribute_name,value", "setter required fields");
        Check(string.Join(",", setter.InputSchema.Properties["attribute_name"].Enum) == "CyclicTime,PhaseOffset,PriorityNumber", "setter attribute enum");
        Check(string.Join(",", setter.InputSchema.Properties["unit"].Enum) == "ms,us", "setter unit enum");
        Check(tools.Any(tool => tool.Name == "tia_get_compile_state"), "compile state tool is registered");
        ToolDefinition code = tools.Single(tool => tool.Name == "tia_get_block_code");
        Check(string.Join(",", code.InputSchema.Properties["format"].Enum) == "auto,simatic_sd,source,xml", "block code format enum");
        ToolDefinition typeCode = tools.Single(tool => tool.Name == "tia_get_plc_type");
        Check(string.Join(",", typeCode.InputSchema.Properties["format"].Enum) == "auto,simatic_sd,source,xml", "PLC type format enum");
        foreach (string importTool in new[] { "tia_import_block", "tia_import_plc_type" })
        {
            ToolDefinition import = tools.Single(tool => tool.Name == importTool);
            Check(import.InputSchema.Properties.ContainsKey("sd_code") && import.InputSchema.Properties.ContainsKey("sd_resources") &&
                (import.InputSchema.Required == null || !import.InputSchema.Required.Contains("sd_code")), importTool + " takes optional sd_code and sd_resources");
        }
        ToolDefinition exportFiles = tools.Single(tool => tool.Name == "tia_export_project_files");
        Check(Equals(exportFiles.InputSchema.Properties["include_xml"].Default, false) && Equals(exportFiles.InputSchema.Properties["include_scl"].Default, false),
            "project file export writes SIMATIC SD only by default");
        Check((string)code.InputSchema.Properties["format"].Default == "auto", "block code format default");

        // Argument errors are reported before any TIA Portal access.
        using (JsonDocument args = JsonDocument.Parse("{\"block_name\":\"OB\",\"attribute_name\":\"CyclicTime\",\"value\":\"100\",\"unit\":\"ms\"}"))
        {
            CallToolResult result = registry.Execute("tia_set_block_attribute", args.RootElement.Clone());
            Check(result.IsError && result.Content[0].Text.Contains("value must be an integer"), "string value is rejected as non-integer");
        }
        using (JsonDocument args = JsonDocument.Parse("{\"block_name\":\"OB\",\"attribute_name\":\"CyclicTime\",\"value\":1.5,\"unit\":\"ms\"}"))
        {
            CallToolResult result = registry.Execute("tia_set_block_attribute", args.RootElement.Clone());
            Check(result.IsError && result.Content[0].Text.Contains("value must be an integer"), "fractional value is rejected");
        }
    }
}
