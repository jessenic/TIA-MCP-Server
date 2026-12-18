using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using TiaOpennessMcp.Protocol;
using TiaOpennessMcp.Tia;
using TiaOpennessMcp.Tools;

// Offline checks for the PLC tag tools (tia_create_plc_tag, tia_update_plc_tag, tia_delete_plc_tag,
// tia_move_plc_tag, tia_apply_plc_tag_batch). Never attaches to TIA Portal: every registry call below either
// fails validation first or reaches the manager's "not attached" guard.
internal static class PlcTagToolTests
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
            Console.WriteLine("PASS: " + _checks + " offline PLC tag tool checks.");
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

    private static void Run()
    {
        TestRegistrations();
        TestAddresses();
        TestTypeWidths();
        TestNameCollision();
        TestReferenceDecision();
        TestCommentChoice();
        TestOperationValidation();
        TestRegistryGuards();
        TestAddressRanges();
        TestDataTypeComparison();
        TestNamespace();
        TestNetEffect();
        TestQuotes();
    }

    private static void TestRegistrations()
    {
        var tools = new ToolRegistry().GetTools();
        var expected = new Dictionary<string, string[]>
        {
            { "tia_create_plc_tag", new[] { "table_name", "tag_name", "data_type", "logical_address" } },
            { "tia_update_plc_tag", new[] { "table_name", "tag_name" } },
            { "tia_delete_plc_tag", new[] { "table_name", "tag_name" } },
            { "tia_move_plc_tag", new[] { "table_name", "tag_name", "target_table_name" } },
            { "tia_apply_plc_tag_batch", new[] { "operations" } }
        };
        foreach (var pair in expected)
        {
            ToolDefinition tool = tools.SingleOrDefault(candidate => candidate.Name == pair.Key);
            Check(tool != null, pair.Key + " is registered");
            Check(tool.InputSchema.Required != null && tool.InputSchema.Required.SequenceEqual(pair.Value),
                pair.Key + " requires exactly " + string.Join(",", pair.Value));
            Check(tool.InputSchema.Properties.ContainsKey("plc_name"), pair.Key + " exposes plc_name");
        }

        foreach (string name in new[] { "tia_create_plc_tag", "tia_update_plc_tag" })
        {
            var properties = tools.Single(tool => tool.Name == name).InputSchema.Properties;
            Check(properties["comment"].AnyOf != null && properties["comment"].AnyOf.Select(p => p.Type).SequenceEqual(new[] { "string", "object" }),
                name + ".comment accepts a string or a language map");
            foreach (string flag in new[] { "external_accessible", "external_visible", "external_writable" })
                Check(properties[flag].Type == "boolean", name + "." + flag + " is boolean");
        }
        ToolProperty deleteOnReferenced = tools.Single(tool => tool.Name == "tia_delete_plc_tag").InputSchema.Properties["on_referenced"];
        Check((string)deleteOnReferenced.Default == "fail" && deleteOnReferenced.Enum.SequenceEqual(new[] { "fail", "ignore" }),
            "tia_delete_plc_tag refuses used tags by default");
        Check((string)tools.Single(tool => tool.Name == "tia_move_plc_tag").InputSchema.Properties["on_referenced"].Default == "ignore",
            "tia_move_plc_tag moves used tags by default");
        Check(tools.Single(tool => tool.Name == "tia_update_plc_tag").InputSchema.Properties.ContainsKey("new_name"),
            "tia_update_plc_tag renames with new_name");
        ToolProperty operations = tools.Single(tool => tool.Name == "tia_apply_plc_tag_batch").InputSchema.Properties["operations"];
        Check(operations.Type == "array" && operations.Items.Type == "object" &&
              operations.Items.Required.SequenceEqual(new[] { "action", "table_name", "tag_name" }) &&
              operations.Items.Properties["action"].Enum.SequenceEqual(new[] { "create", "update", "delete", "move" }),
            "batch operations are objects with action, table_name and tag_name");
        Check(tools.Single(tool => tool.Name == "tia_delete_plc_tag").Description.Contains("tia_rename_plc_tag"),
            "tia_delete_plc_tag points to tia_rename_plc_tag for a new name");
        Check(operations.Items.AdditionalProperties is bool && !(bool)operations.Items.AdditionalProperties,
            "batch operations reject unknown fields in the schema");
        foreach (string name in new[] { "tia_create_plc_tag", "tia_update_plc_tag", "tia_delete_plc_tag", "tia_move_plc_tag", "tia_apply_plc_tag_batch" })
            Check(tools.Single(tool => tool.Name == name).InputSchema.Properties.ContainsKey("dry_run"), name + " has dry_run");
    }

    private static void TestAddresses()
    {
        string error;
        Check(PlcTagToolLogic.NormalizeLogicalAddress("i1.5", out error) == "%I1.5" && error == null, "i1.5 becomes %I1.5");
        Check(PlcTagToolLogic.NormalizeLogicalAddress(" %qw64 ", out error) == "%QW64", "%qw64 is trimmed and upper-cased");
        Check(PlcTagToolLogic.NormalizeLogicalAddress("MD100", out error) == "%MD100", "MD100 gets its %");
        Check(PlcTagToolLogic.NormalizeLogicalAddress("%E0.0", out error) == "%E0.0", "German input mnemonic is accepted");
        foreach (string bad in new[] { "", "   ", "%X1", "%I1.8", "%M10", "%DB1.DBX0.0", "%IW64:P", "Tag" })
        {
            Check(PlcTagToolLogic.NormalizeLogicalAddress(bad, out error) == null && error != null, "'" + bad + "' is rejected");
        }
    }

    private static void TestTypeWidths()
    {
        Check(PlcTagToolLogic.CheckTypeFitsAddress("Bool", "%I1.5") == null, "Bool fits a bit address");
        Check(PlcTagToolLogic.CheckTypeFitsAddress("Bool", "%MW210") != null, "Bool at a word address is rejected (TIA itself accepts it)");
        Check(PlcTagToolLogic.CheckTypeFitsAddress("Int", "%MW210") == null, "Int fits a word address");
        Check(PlcTagToolLogic.CheckTypeFitsAddress("int", "%M210.0").Contains("word address"), "Int at a bit address names the needed width");
        Check(PlcTagToolLogic.CheckTypeFitsAddress("Real", "%MD100") == null && PlcTagToolLogic.CheckTypeFitsAddress("Real", "%MW100") != null,
            "Real needs a dword address");
        Check(PlcTagToolLogic.CheckTypeFitsAddress("Byte", "%IB2") == null && PlcTagToolLogic.CheckTypeFitsAddress("LReal", "%ML8") == null,
            "byte and lword widths");
        Check(PlcTagToolLogic.CheckTypeFitsAddress("\"typeMotor\"", "%M0.0") == null, "unknown (PLC data) types are left to TIA");
        Check(PlcTagToolLogic.CheckTypeFitsAddress(null, "%M0.0") == null && PlcTagToolLogic.CheckTypeFitsAddress("Int", null) == null,
            "nothing to check without both values");
    }

    private static void TestNameCollision()
    {
        var names = new[] { "Start_Button", "M1_Overload", "Konst" };
        Check(PlcTagToolLogic.HasNameCollision(names, "start_button", null), "create collides case-insensitively");
        Check(!PlcTagToolLogic.HasNameCollision(names, "PB3", null), "a free name does not collide");
        Check(!PlcTagToolLogic.HasNameCollision(names, "m1_overload", "M1_Overload"), "a case-only rename of the tag itself is allowed");
        Check(PlcTagToolLogic.HasNameCollision(names, "konst", "M1_Overload"), "rename onto a constant collides");
    }

    private static void TestReferenceDecision()
    {
        Check(PlcTagToolLogic.DecideReferencedTag(0, true, "fail") == "proceed", "unused tag is deleted");
        Check(PlcTagToolLogic.DecideReferencedTag(2, true, "fail") == "refuse", "used tag is refused by default");
        Check(PlcTagToolLogic.DecideReferencedTag(0, false, "fail") == "refuse", "unknown use is refused by default");
        Check(PlcTagToolLogic.DecideReferencedTag(2, true, "ignore") == "proceed" &&
              PlcTagToolLogic.DecideReferencedTag(0, false, "ignore") == "proceed", "ignore proceeds");
    }

    private static void TestCommentChoice()
    {
        var texts = new Dictionary<string, string> { { "en-US", "Fuse" }, { "de-DE", "Motorschutz" } };
        Check(PlcTagToolLogic.PickComment(texts, "de-DE", "en-US") == "Motorschutz", "editing language wins");
        Check(PlcTagToolLogic.PickComment(texts, "fr-FR", "en-US") == "Fuse", "reference language is the fallback");
        Check(PlcTagToolLogic.PickComment(new Dictionary<string, string> { { "sv-SE", "Säkring" } }, "fi-FI", "en-US") == "Säkring",
            "any non-empty text is the last fallback");
        Check(PlcTagToolLogic.PickComment(new Dictionary<string, string>(), "fi-FI", null) == "", "no comment is an empty string");
    }

    private static PlcTagOperation Op(string action, Action<PlcTagOperation> set = null)
    {
        var op = new PlcTagOperation { Action = action, TableName = "Default tag table", TagName = "Start_Button" };
        if (set != null) set(op);
        return op;
    }

    private static void TestOperationValidation()
    {
        var create = Op("Create", o => { o.DataType = "Bool"; o.LogicalAddress = "i0.0"; });
        Check(PlcTagToolLogic.ValidateOperation(create) == null && create.Action == "create" && create.LogicalAddress == "%I0.0" &&
              create.OnReferenced == "fail", "create is normalized");
        Check(PlcTagToolLogic.ValidateOperation(Op("create", o => o.DataType = "Bool")).Contains("logical_address"), "create needs an address");
        Check(PlcTagToolLogic.ValidateOperation(Op("create", o => o.LogicalAddress = "%I0.0")).Contains("data_type"), "create needs a data type");
        Check(PlcTagToolLogic.ValidateOperation(Op("create", o => { o.DataType = "Real"; o.LogicalAddress = "%MW4"; })).Contains("dword"),
            "create checks the type width");
        Check(PlcTagToolLogic.ValidateOperation(Op("update")).Contains("at least one"), "update needs a change");
        Check(PlcTagToolLogic.ValidateOperation(Op("update", o => o.NewName = " X")).Contains("new_name"), "padded new_name is rejected");
        Check(PlcTagToolLogic.ValidateOperation(Op("update", o => o.Comments = new Dictionary<string, string> { { "en-US", "x" } })) == null,
            "a comment alone is an update");
        Check(PlcTagToolLogic.ValidateOperation(Op("update", o => { o.Comment = "x"; o.TargetTableName = "T"; })).Contains("move"),
            "update does not move");
        Check(PlcTagToolLogic.ValidateOperation(Op("delete", o => o.DataType = "Int")).Contains("delete takes only"), "delete takes no edits");
        Check(PlcTagToolLogic.ValidateOperation(Op("delete", o => o.OnReferenced = "force")).Contains("on_referenced"), "on_referenced is checked");
        var move = Op("move", o => o.TargetTableName = "IO");
        Check(PlcTagToolLogic.ValidateOperation(move) == null && move.OnReferenced == "ignore", "move defaults to on_referenced ignore");
        Check(PlcTagToolLogic.ValidateOperation(Op("move")).Contains("target_table_name"), "move needs a target table");
        Check(PlcTagToolLogic.ValidateOperation(Op("move", o => { o.TargetTableName = "IO"; o.Comment = "x"; })).Contains("keeps every"),
            "move takes no edits");
        Check(PlcTagToolLogic.ValidateOperation(Op("rename")).Contains("action must be"), "unknown action is rejected");
        Check(PlcTagToolLogic.ValidateOperation(Op("delete", o => o.GroupPath = "/IO")).Contains("group_path"), "malformed group path");
        Check(PlcTagToolLogic.ValidateOperation(Op("delete", o => o.TableName = "")).Contains("table_name"), "table is required");

        Check(PlcTagToolLogic.ValidateBatch(new List<PlcTagOperation>()).Contains("at least one"), "empty batch is rejected");
        string batchError = PlcTagToolLogic.ValidateBatch(new List<PlcTagOperation> { Op("delete"), Op("update") });
        Check(batchError.StartsWith("operations[1]:"), "batch errors name the operation index");
        Check(!PlcTagToolLogic.ValidateBatch(new List<PlcTagOperation> { Op("update") }, single: true).StartsWith("operations["),
            "single-tag errors have no index");
        Check(PlcTagToolLogic.ValidateBatch(Enumerable.Range(0, 501).Select(i => Op("delete")).ToList()).Contains("500"),
            "batch size is limited");
    }

    private static void TestRegistryGuards()
    {
        var registry = new ToolRegistry();
        ExpectError(registry, "tia_create_plc_tag",
            Json(new { table_name = "T", tag_name = "A", data_type = "Bool", logical_address = "%X1" }), "\"invalid_input\"");
        ExpectError(registry, "tia_create_plc_tag",
            Json(new { table_name = "T", tag_name = "A", data_type = "Bool", logical_address = "%M0.0", comment = 5 }), "comment must be");
        ExpectError(registry, "tia_update_plc_tag",
            Json(new { table_name = "T", tag_name = "A", comment = new { en_US = 1 } }), "must be a string");
        ExpectError(registry, "tia_update_plc_tag",
            Json(new { table_name = "T", tag_name = "A", external_visible = "yes" }), "external_visible must be true or false");
        ExpectError(registry, "tia_update_plc_tag",
            Json(new { table_name = "T", tag_name = 5, comment = "x" }), "tag_name must be a string");
        ExpectError(registry, "tia_apply_plc_tag_batch",
            Json(new { operations = new object[] { new { action = "delete", table_name = "T", tag_name = "A" } }, dry_run = "true" }),
            "dry_run must be true or false");
        ExpectError(registry, "tia_delete_plc_tag", Json(new { table_name = "T", tag_name = "A", dry_run = 1 }), "dry_run must be true or false");
        ExpectError(registry, "tia_apply_plc_tag_batch",
            Json(new { operations = new object[] { new { action = "update", table_name = "T", tag_name = "A", new_name = "B", datatype = "Int" } } }),
            "operations[0]: unknown field 'datatype'");
        ExpectError(registry, "tia_apply_plc_tag_batch",
            Json(new { operations = new object[] { new { action = "delete", table_name = "T", tag_name = "A" }, new { action = "delete", table_name = "T", tag_name = 12 } } }),
            "operations[1].tag_name must be a string");
        ExpectError(registry, "tia_apply_plc_tag_batch",
            Json(new { operations = new object[] { new { action = "update", table_name = "T", tag_name = "A", comment = 12 } } }),
            "operations[0].comment must be");
        ExpectError(registry, "tia_apply_plc_tag_batch", "{}", "operations must be an array");
        ExpectError(registry, "tia_apply_plc_tag_batch", Json(new { operations = new[] { 1 } }), "operations[0] must be an object");
        ExpectError(registry, "tia_apply_plc_tag_batch",
            Json(new { operations = new object[] { new { action = "delete", table_name = "T", tag_name = "A" }, new { action = "drop", table_name = "T", tag_name = "B" } } }),
            "operations[1]: action must be");

        ExpectError(registry, "tia_create_plc_tag",
            Json(new { table_name = "T", tag_name = "A", data_type = "Bool", logical_address = "M0.0", comment = new Dictionary<string, string> { { "fi-FI", "x" } } }),
            "Not attached to TIA Portal");
        ExpectError(registry, "tia_update_plc_tag", Json(new { table_name = "T", tag_name = "A", new_name = "B" }), "Not attached to TIA Portal");
        ExpectError(registry, "tia_delete_plc_tag", Json(new { table_name = "T", tag_name = "A", dry_run = true }), "Not attached to TIA Portal");
        ExpectError(registry, "tia_move_plc_tag", Json(new { table_name = "T", tag_name = "A", target_table_name = "U" }), "Not attached to TIA Portal");
        ExpectError(registry, "tia_apply_plc_tag_batch",
            Json(new { operations = new object[] { new { action = "delete", table_name = "T", tag_name = "A" } }, dry_run = true }),
            "Not attached to TIA Portal");
    }

    private static void TestAddressRanges()
    {
        string error;
        Check(PlcTagToolLogic.NormalizeLogicalAddress("%MW010", out error) == "%MW10", "leading zeros are dropped from a word address");
        Check(PlcTagToolLogic.NormalizeLogicalAddress("i01.5", out error) == "%I1.5", "leading zeros are dropped from a bit address");
        Check(PlcTagToolLogic.NormalizeLogicalAddress("%MW99999999999", out error) == null && error != null, "an absurd byte offset is rejected");
        Check(PlcTagToolLogic.AddressesOverlap("%MW10", "%M11.0"), "%MW10 overlaps %M11.0");
        Check(PlcTagToolLogic.AddressesOverlap("%MW10", "%MD8"), "%MW10 overlaps %MD8");
        Check(PlcTagToolLogic.AddressesOverlap("%MW10", "%MB11"), "%MW10 overlaps %MB11");
        Check(!PlcTagToolLogic.AddressesOverlap("%MW10", "%MB12"), "%MW10 does not overlap %MB12");
        Check(!PlcTagToolLogic.AddressesOverlap("%MW10", "%M9.7"), "%MW10 does not overlap %M9.7");
        Check(PlcTagToolLogic.AddressesOverlap("%M10.7", "%MB10"), "%M10.7 overlaps %MB10");
        Check(!PlcTagToolLogic.AddressesOverlap("%IW10", "%QW10"), "inputs and outputs do not overlap");
        Check(PlcTagToolLogic.AddressesOverlap("%E1.0", "%IB1"), "German E is the input area");
        Check(PlcTagToolLogic.AddressesOverlap("%ML8", "%MD12"), "%ML8 covers bytes 8 to 15");
        Check(!PlcTagToolLogic.AddressesOverlap(null, "%M0.0") && !PlcTagToolLogic.AddressesOverlap("%DB1.DBX0.0", "%M0.0"),
            "addresses that cannot be parsed never overlap");
        Check(PlcTagToolLogic.SameAddress("%MW010", "%MW10") && PlcTagToolLogic.SameAddress("%A0.1", "%Q0.1") &&
              !PlcTagToolLogic.SameAddress("%MW10", "%MD10"), "same address ignores leading zeros and mnemonics, not width");
    }

    private static void TestDataTypeComparison()
    {
        Check(PlcTagToolLogic.SameDataType("TOD", "Time_Of_Day"), "TOD is Time_Of_Day");
        Check(PlcTagToolLogic.SameDataType("int", "Int"), "data types compare ignoring case");
        Check(PlcTagToolLogic.SameDataType("Array[0..7] of Bool", "Array[0..7]  of  Bool"), "whitespace does not matter");
        Check(PlcTagToolLogic.SameDataType("\"typeMotor\"", "typeMotor"), "quotes do not matter");
        Check(!PlcTagToolLogic.SameDataType("Int", "DInt"), "different types differ");
    }

    private static void TestNamespace()
    {
        var names = new PlcTagNamespace(new[]
        {
            new KeyValuePair<string, string>("FB_Conveyor", "program block"),
            new KeyValuePair<string, string>("Axis_1", "technology object"),
            new KeyValuePair<string, string>("K_Max", "user constant in tag table 'Konst'")
        });
        names.SetTag("Motor_Run", "IO", "%Q0.0");
        names.SetTag("Speed", "Drive", "%MW10");
        Check(names.FindCollision("fb_conveyor", null) == "program block", "a tag name clashes with a block");
        Check(names.FindCollision("AXIS_1", null) == "technology object", "a tag name clashes with a technology object");
        Check(names.FindCollision("motor_run", null).Contains("IO"), "a tag name clashes with another tag and names its table");
        Check(names.FindCollision("MOTOR_RUN", "Motor_Run") == null, "a case-only rename of the tag itself is allowed");
        Check(names.FindCollision("k_max", "Motor_Run") != null, "a rename onto a constant clashes");
        names.RenameTag("Motor_Run", "M1_Run");
        Check(names.FindCollision("Motor_Run", null) == null && names.FindCollision("m1_run", null) != null, "a rename frees the old name");
        names.RemoveTag("M1_Run");
        Check(names.FindCollision("M1_Run", null) == null, "a delete frees the name");
        Check(names.FindOverlaps("%M11.0", "Flag").Count == 1 && names.FindOverlaps("%M11.0", "Flag")[0].Contains("Speed"),
            "an overlapping address names the other tag");
        Check(names.FindOverlaps("%MW10", "Speed").Count == 0, "a tag does not overlap itself");
    }

    private static PlcTagStep Step(string action, string tag, string before, string after, string path)
    {
        return new PlcTagStep { Action = action, TagName = tag, BeforeName = before, AfterName = after, AfterTablePath = path };
    }

    private static void TestNetEffect()
    {
        Dictionary<string, string> expected = PlcTagToolLogic.ExpectedTagLocations(new[]
        {
            Step("create", "X", null, "X", "T1"),
            Step("move", "X", "X", "X", "T2")
        });
        Check(expected.Count == 1 && expected["X"] == "T2", "create then move expects the tag in the target table");
        expected = PlcTagToolLogic.ExpectedTagLocations(new[]
        {
            Step("delete", "A", "A", null, null),
            Step("create", "A", null, "A", "T2")
        });
        Check(expected["A"] == "T2", "delete then create expects the new tag");
        expected = PlcTagToolLogic.ExpectedTagLocations(new[]
        {
            Step("update", "A", "A", "B", "T"),
            Step("update", "B", "B", "C", "T")
        });
        Check(expected["A"] == null && expected["B"] == null && expected["C"] == "T", "a rename chain expects only the last name");
        expected = PlcTagToolLogic.ExpectedTagLocations(new[]
        {
            Step("create", "A", null, "A", "T"),
            Step("delete", "A", "A", null, null)
        });
        Check(expected.ContainsKey("A") && expected["A"] == null, "create then delete expects no tag");
    }

    private static void TestQuotes()
    {
        Check(PlcTagToolLogic.ValidateOperation(Op("create", o => { o.TagName = "\"Motor\""; o.DataType = "Bool"; o.LogicalAddress = "%M0.0"; }))
                  .Contains("without double quotes"), "a quoted tag_name is rejected before TIA is touched");
        Check(PlcTagToolLogic.ValidateOperation(Op("update", o => o.NewName = "Pump\"1")).Contains("new_name"), "a quote in new_name is rejected");
        Check(PlcTagToolLogic.ValidateOperation(Op("delete", o => o.TagName = "\"A\"")).Contains("tag_name"), "a quoted lookup name is rejected");
    }

    private static void ExpectError(ToolRegistry registry, string tool, string json, string fragment)
    {
        CallToolResult result = Execute(registry, tool, json);
        Check(result.IsError && FirstText(result).Contains(fragment),
            tool + " " + json + " fails with '" + fragment + "' (got: " + FirstText(result) + ")");
    }

    private static CallToolResult Execute(ToolRegistry registry, string tool, string json)
    {
        TextWriter originalError = Console.Error;
        using (var swallowed = new StringWriter())
        using (JsonDocument document = JsonDocument.Parse(json))
        {
            Console.SetError(swallowed);
            try
            {
                return registry.Execute(tool, document.RootElement.Clone());
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
    }

    private static string Json(object value)
    {
        return JsonSerializer.Serialize(value);
    }

    private static string FirstText(CallToolResult result)
    {
        return result.Content[0].Text;
    }

    private static void Check(bool success, string description)
    {
        if (!success)
            throw new InvalidOperationException("FAIL: " + description);
        _checks++;
    }
}
