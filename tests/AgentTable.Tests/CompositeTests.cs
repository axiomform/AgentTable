using System.Text.Json;
using AgentTable.Application;
using AgentTable.Cli;
using AgentTable.Core;
using AgentTable.Generator;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class CompositeTests : TestWorkspace
{
    private string Stack => Path.Combine(Root, "Types", "ItemStack.struct.xml");
    private string Rarity => Path.Combine(Root, "Types", "Rarity.enum.xml");

    private Workspace Create()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Stack)!);
        File.WriteAllText(Rarity, """
            <enum name="Rarity">
              <value no="0" name="UNSPECIFIED"/>
              <value no="2" name="RARE" comment="Rare"/>
              <reserved no="1" name="REMOVED"/>
            </enum>
            """);
        File.WriteAllText(Stack, """
            <struct name="ItemStack" comment="Stack">
              <field no="1" name="item_id" type="ulong"/>
              <field no="2" name="count" type="int" min="1" default="1"/>
              <field no="3" name="rarity" type="Rarity" default="UNSPECIFIED"/>
              <reserved no="4" name="obsolete"/>
            </struct>
            """);
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <field no="1" name="id" type="int"/>
              <field no="2" name="cost" type="ItemStack"/>
              <field no="3" name="enemy_ids" type="int[]" min="1" minItems="1" maxItems="3"/>
              <field no="4" name="rewards" type="ItemStack[]" maxItems="2"/>
              <field no="5" name="flags" type="Flag[]" maxItems="2"/>
              <field no="6" name="info" type="Info"/>
              <struct name="Info">
                <field no="1" name="label" type="string" default=""/>
                <field no="2" name="flag" type="Flag" default="OFF"/>
              </struct>
              <enum name="Flag">
                <value no="0" name="OFF"/>
                <value no="1" name="ON"/>
              </enum>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        return ws;
    }

    private static Dictionary<string, string> Values => new()
    {
        ["id"] = "7",
        ["cost.item_id"] = "18446744073709551615",
        ["enemy_ids"] = "[4,8]",
        ["rewards"] = """[{"item_id":"100","count":5,"rarity":"RARE"},{"item_id":"101"}]""",
        ["flags"] = """["ON","OFF"]""",
        ["info"] = """{"label":"=0001"}"""
    };

    private JsonElement Run(params string[] args)
    {
        var output = new StringWriter();
        var result = CliApp.Run(["-w", Root, "--json", ..args], output, TextWriter.Null);
        Assert.True(result == 0, output.ToString());
        return JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("data");
    }

    [Fact]
    public void CliRoundTripsExpandedColumnsAndSharedTypes()
    {
        var ws = Create();
        Assert.Equal(2, Run("schema", "types").GetArrayLength());
        var description = Run("schema", "show", "Item");
        Assert.Equal("ItemStack[]", description.GetProperty("fields")[3].GetProperty("type").GetString());
        Assert.Equal("4[1].2", description.GetProperty("columns")[11].GetProperty("numberPath").GetString());
        Run(["row", "add", "Item", ..Values.SelectMany(p => new[] { "--set", $"{p.Key}={p.Value}" })]);
        var row = Run("row", "get", "Item", "--key", "7");
        Assert.Equal("18446744073709551615", row.GetProperty("cost").GetProperty("item_id").GetString());
        Assert.Equal("UNSPECIFIED", row.GetProperty("cost").GetProperty("rarity").GetString());
        Assert.Equal(1, row.GetProperty("rewards")[1].GetProperty("count").GetInt32());
        Assert.Equal("RARE", row.GetProperty("rewards")[0].GetProperty("rarity").GetString());
        Assert.Equal("=0001", row.GetProperty("info").GetProperty("label").GetString());
        Assert.Equal("OFF", row.GetProperty("info").GetProperty("flag").GetString());
        Assert.Equal(["ON", "OFF"], row.GetProperty("flags").Deserialize<string[]>()!);
        Assert.Equal([4, 8], row.GetProperty("enemy_ids").Deserialize<int[]>()!);
        using (var book = new XLWorkbook(Xlsx))
        {
            var sheet = book.Worksheet("Data");
            Assert.Equal("rewards[1].count", sheet.Cell("L1").GetString());
            Assert.True(sheet.Cell("L2").IsEmpty());
            Assert.Equal(XLDataType.Text, sheet.Cell("B2").DataType);
            Assert.False(sheet.Cell("P2").HasFormula);
            Assert.True(sheet.Cell("J2").HasDataValidation);
        }
        Assert.Equal(1, Run("row", "list", "Item", "--where", "rewards[1].count=1", "--where", "flags[1]=OFF").GetProperty("rows").GetArrayLength());
        Assert.Equal(0, Run("row", "list", "Item", "--where", "enemy_ids[2]=1").GetProperty("rows").GetArrayLength());
        Run("row", "update", "Item", "--key", "7", "--set", "rewards[1].count=6");
        Assert.Equal(6, Run("row", "get", "Item", "--key", "7").GetProperty("rewards")[1].GetProperty("count").GetInt32());
        Run("row", "update", "Item", "--key", "7", "--set", "rewards=[]", "--set", "info={}", "--set", "enemy_ids=[1]");
        var updated = Run("row", "get", "Item", "--key", "7");
        Assert.Equal(0, updated.GetProperty("rewards").GetArrayLength());
        Assert.Equal("", updated.GetProperty("info").GetProperty("label").GetString());
        Assert.Equal([1], updated.GetProperty("enemy_ids").Deserialize<int[]>()!);
        Assert.False(ws.Diff("Item").NeedsSync);
        Assert.Equal(4, ws.Sync("Item", new() { Refresh = true }, true).Impact.DefaultedCells);
    }

    [Fact]
    public void RevisionIncludesOnlyRelevantSharedXmlAndFollowsTransitiveDependencies()
    {
        var ws = Create();
        ws.Add("Item", Values);
        var unrelated = Path.Combine(Root, "Other.enum.xml");
        File.WriteAllText(unrelated, "<enum name='Other'><value no='0' name='OFF'/></enum>");
        var revision = ws.Sync("Item", new() { Refresh = true }, true).Revision;
        Assert.Equal(revision, new Workspace(Root).Sync("Item", new() { Refresh = true }, true).Revision);
        File.AppendAllText(Rarity, "\n");
        var files = Snapshot();
        Error("CONFLICT", () => new Workspace(Root).Sync("Item", new() { Refresh = true }, false, revision));
        Error("CONFLICT", () => ws.Sync("Item", new() { Refresh = true }, false, revision));
        Unchanged(files);
    }

    [Fact]
    public void GenerateImportsSharedTypesOnceAndStagesAllOutputs()
    {
        Create().Add("Item", Values);
        Run("schema", "create", "Stage", "--field", "id:int", "--field", "drops:ItemStack[]:2", "--field", "tier:Rarity");
        Run("xlsx", "create", "Stage");
        Run("row", "add", "Stage", "--set", "id=2", "--set", "tier=RARE");
        var ws = new Workspace(Root);
        var inputs = Snapshot();
        var output = Path.Combine(Root, "Generated");
        var results = ConfigGenerator.Generate(ws.LoadExports(output, output));
        Assert.Equal(2, results.Count);
        Assert.Equal(4, Directory.GetFiles(output, "*.proto").Length);
        Assert.Equal([".agenttable-manifest.json", "Item.json", "Stage.json"],
            Directory.GetFiles(output, "*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal));
        string Read(string file) => File.ReadAllText(Path.Combine(output, file));
        var item = Read("Item.proto");
        Assert.Contains("import \"ItemStack.proto\";", item);
        Assert.DoesNotContain("import \"Rarity.proto\";", item);
        Assert.Contains("message Info {", item);
        Assert.Contains("enum Flag {", item);
        Assert.Contains("ItemStack cost = 2;", item);
        Assert.Contains("repeated int32 enemy_ids = 3;", item);
        Assert.Contains("repeated ItemStack rewards = 4;", item);
        Assert.Contains("repeated Flag flags = 5;", item);
        Assert.Contains("import \"Rarity.proto\";", Read("ItemStack.proto"));
        Assert.Contains("reserved \"obsolete\";", Read("ItemStack.proto"));
        Assert.Contains("optional Rarity rarity = 3;", Read("ItemStack.proto"));
        Assert.Contains("reserved \"RARITY_REMOVED\";", Read("Rarity.proto"));
        Assert.Contains("RARITY_RARE = 2;", Read("Rarity.proto"));
        Assert.Contains("\"itemId\": \"18446744073709551615\"", Read("Item.json"));
        Assert.Contains("\"rarity\": \"RARITY_RARE\"", Read("Item.json"));
        Assert.Contains("\"flag\": \"FLAG_OFF\"", Read("Item.json"));
        Assert.Contains("\"drops\": []", Read("Stage.json"));
        Assert.All(inputs, p => Assert.Equal(p.Value, File.ReadAllBytes(p.Key)));
        var file = Path.Combine(output, "Rarity.proto");
        File.WriteAllText(file, "original");
        var blocked = Path.Combine(Root, "other");
        Directory.CreateDirectory(Path.Combine(blocked, "Stage.json"));
        Error("OUTPUT", () => ConfigGenerator.Generate(ws.LoadExports(output, blocked)));
        Assert.Equal("original", File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void ValidationReportsOriginalCoordinatesAndDoesNotCreatePhantomElements()
    {
        var ws = Create();
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["cost.item_id"] = "10", ["enemy_ids[0]"] = "1" });
        Assert.Empty(Assert.IsType<object[]>(ws.Get("Item", "1").Values["rewards"]));
        using (var book = new XLWorkbook(Xlsx))
        {
            var sheet = book.Worksheet(1);
            sheet.Cell("D2").Value = "rare";
            sheet.Cell("G2").Value = -1;
            sheet.Cell("L2").Value = 3;
            sheet.Cell("M2").FormulaA1 = "2+2";
            book.Save();
        }
        var files = Snapshot();
        var errors = Workspace.Validate(Root, 10).Errors;
        Assert.Equal(["ENUM_VALUE", "ARRAY_GAP", "RANGE", "ARRAY_GAP", "REQUIRED", "FORMULA"], errors.Select(e => e.Code));
        Assert.Equal(["Data!D2", "Data!F2", "Data!G2", "Data!H2", "Data!K2", "Data!M2"], errors.Select(e => e.Location));
        Assert.Equal("rewards[1].item_id", errors[4].Field);
        Assert.Equal(3, Workspace.Validate(Root, 3).Errors.Count);
        Unchanged(files);
    }

    [Fact]
    public void InvalidCompositeWritesNeverPublish()
    {
        var ws = Create();
        ws.Add("Item", Values);
        var files = Snapshot();
        foreach (var (path, text, code) in new[]
        {
            ("rewards[1]", "{}", "ASSIGNMENT"),
            ("rewards", "[{}]", "ASSIGNMENT"), ("rewards", "[null]", "ASSIGNMENT"),
            ("rewards", """[{"count":1}]""", "REQUIRED"), ("rewards", "[", "ASSIGNMENT"),
            ("cost", """{"item_id":"12","bad":1}""", "ASSIGNMENT"),
            ("cost", """{"item_id":"1","item_id":"2"}""", "ASSIGNMENT"),
            ("cost", """{"item_id":1}""", "ASSIGNMENT"),
            ("info", """{"label":"\uD800"}""", "ASSIGNMENT"),
            ("info", """{"\uDC01":"test"}""", "ASSIGNMENT"),
            ("enemy_ids", "[]", "ARRAY_LENGTH"), ("enemy_ids", "[1,2,3,4]", "ARRAY_LENGTH"),
            ("enemy_ids[0]", "", "ARRAY_GAP"), ("enemy_ids[3]", "1", "UNKNOWN_FIELD"),
            ("cost.rarity", "rare", "ENUM_VALUE"), ("flags", "[1]", "ASSIGNMENT"),
            ("flags[0]", "1", "ENUM_VALUE"), ("rewards[0].count", "-1", "RANGE")
        })
            Error(code, () => ws.Update("Item", "7", new Dictionary<string, string> { [path] = text }));
        Error("ASSIGNMENT", () => ws.Update("Item", "7", new Dictionary<string, string>
            { ["rewards"] = "[]", ["rewards[0].count"] = "11" }));
        Unchanged(files);
    }

    private Dictionary<string, byte[]> Snapshot() =>
        Directory.GetFiles(Root, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

    private void Unchanged(Dictionary<string, byte[]> files)
    {
        Assert.Equal(files.Keys.Order(), Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order());
        Assert.All(files, p => Assert.Equal(p.Value, File.ReadAllBytes(p.Key)));
    }

    [Fact]
    public void ArrayResizeIsExplicitAndDoesNotChangeProtocolNumbers()
    {
        var ws = Create();
        ws.Add("Item", Values);
        var output = Path.Combine(Root, "Generated");
        string Protocol() => File.ReadAllText(Assert.Single(ConfigGenerator.Generate(ws.LoadExports(output, output))).Proto);
        var protocol = Protocol();
        ws = Replace("name=\"rewards\" type=\"ItemStack[]\" maxItems=\"2\"",
            "name=\"rewards\" type=\"ItemStack[]\" maxItems=\"1\"");
        var before = Snapshot();
        Assert.Equal(["rewards[1].item_id", "rewards[1].count", "rewards[1].rarity"],
            ws.Diff("Item").Extra.Select(e => e.Name));
        var extra = Run("xlsx", "diff", "Item")[0].GetProperty("diff").GetProperty("extra");
        Assert.False(extra[0].GetProperty("reserved").GetBoolean());
        Assert.True(extra[0].GetProperty("removedSlot").GetBoolean());
        foreach (bool preview in new[] { true, false })
            Error("MIGRATION", () => ws.Sync("Item", new() { Drop = ["rewards[1].item_id"] }, preview));
        var trim = new Migration { Drop = ["rewards[1]"] };
        var impact = ws.Sync("Item", trim, true).Impact;
        Assert.Equal(1, impact.NonEmptyValuesRemoved);
        Assert.Equal(3, impact.DroppedColumns.Length);
        Unchanged(before);
        var applied = ws.Sync("Item", trim, false);
        Assert.Equal(JsonSerializer.Serialize(impact), JsonSerializer.Serialize(applied.Impact));
        Assert.Equal(before[Xlsx], File.ReadAllBytes(applied.Backup!));
        Assert.Single(Assert.IsType<object[]>(ws.Get("Item", "7").Values["rewards"]));
        Assert.Equal(protocol, Protocol());
        ws = Replace("maxItems=\"1\"", "maxItems=\"3\"");
        var grow = new Migration { Add = ["rewards"], Reorder = true };
        Assert.Equal(6, ws.Sync("Item", grow, true).Impact.AddedColumns.Length);
        ws.Sync("Item", grow, false);
        Assert.False(ws.Diff("Item").NeedsSync);
        Assert.Single(Assert.IsType<object[]>(ws.Get("Item", "7").Values["rewards"]));
        Assert.Equal(protocol, Protocol());
    }

    [Fact]
    public void SharedMemberChangesKeepNumbersReservationsAndSourceCoordinates()
    {
        var ws = Create();
        ws.Add("Item", Values);
        var original = File.ReadAllText(Stack);
        File.WriteAllText(Stack, original.Replace("no=\"2\"", "no=\"9\""));
        ws = new Workspace(Root);
        Assert.Equal(3, ws.Diff("Item").Changed.Length);
        Error("MIGRATION", () => ws.Sync("Item", new() { Refresh = true }, false));
        var changed = original.Replace("name=\"count\" type=\"int\" min=\"1\"",
            "name=\"amount\" type=\"uint\" max=\"2\"");
        File.WriteAllText(Stack, changed);
        ws = new Workspace(Root);
        var request = new Migration
        {
            Rename = new()
            {
                ["rewards[0].count"] = "rewards[0].amount", ["rewards[1].count"] = "rewards[1].amount",
                ["cost.count"] = "cost.amount"
            },
            Convert = ["cost.amount", "rewards[0].amount", "rewards[1].amount"],
            Reorder = true
        };
        var before = Snapshot();
        foreach (bool preview in new[] { true, false })
        {
            var error = Error("RANGE", () => ws.Sync("Item", request, preview));
            Assert.Equal("rewards[0].count", error.Field);
            Assert.Equal("Data!I2", error.Location);
        }
        Unchanged(before);
        File.WriteAllText(Stack, changed.Replace("max=\"2\"", "max=\"20\""));
        ws = new Workspace(Root);
        Assert.Equal(1, ws.Sync("Item", request, true).Impact.ConvertedCells);
        ws.Sync("Item", request, false);
        Assert.False(ws.Diff("Item").NeedsSync);
        Assert.Single(ws.Query("Item", new Dictionary<string, string> { ["rewards[0].amount"] = "5" }, 1).Rows);
        var removal = original.Replace("<field no=\"2\" name=\"count\" type=\"int\" min=\"1\" default=\"1\"/>", "");
        File.WriteAllText(Stack, removal);
        var drop = new Migration { Drop = ["cost.amount", "rewards[0].amount", "rewards[1].amount"] };
        Error("MIGRATION", () => new Workspace(Root).Sync("Item", drop, true));
        File.WriteAllText(Stack, removal.Replace("</struct>", "<reserved no='2' name='amount'/></struct>"));
        ws = new Workspace(Root);
        Assert.Equal(1, ws.Sync("Item", drop, true).Impact.NonEmptyValuesRemoved);
        ws.Sync("Item", drop, false);
        Assert.False(ws.Diff("Item").NeedsSync);
    }

    [Fact]
    public void ScalarPromotionNeedsExplicitMappingAndConversion()
    {
        var ws = Seed();
        ws = Replace("type=\"int\" min=\"0\" default=\"0\"", "type=\"long[]\" maxItems=\"2\"");
        var promote = new Migration { Rename = new() { ["price"] = "price[0]" }, Add = ["price[1]"] };
        var before = Snapshot();
        Error("MIGRATION", () => ws.Sync("Item", promote, false));
        promote = promote with { Convert = ["price[0]"] };
        Assert.Equal(1, ws.Sync("Item", promote, true).Impact.ConvertedCells);
        Unchanged(before);
        ws.Sync("Item", promote, false);
        Assert.Equal(100L, Assert.Single(Assert.IsType<object[]>(ws.Get("Item", "1").Values["price"])));
    }

    [Fact]
    public void TrackedStructMembersCannotDisagreeAcrossOccurrences()
    {
        var ws = Create();
        using (var book = new XLWorkbook(Xlsx))
        {
            const string key = "AgentTable.v1.rewards[1].count";
            book.CustomProperties.Delete(key);
            book.CustomProperties.Add(key, "4[1].8:+ItemStack.int:False");
            book.Save();
        }
        var before = Snapshot();
        Error("BINDING", () => ws.Diff("Item"));
        Error("BINDING", () => ws.Sync("Item", new() { Refresh = true }, false));
        Unchanged(before);
    }

    [Fact]
    public void LongDetailArraysAndEnumCatalogsSurviveIndexedUpdatesAndGeneration()
    {
        var declarations = Enumerable.Range(0, 500).Select(n => $"<value no='{n}' name='TIER{n}'/>");
        File.WriteAllText(Path.Combine(Root, "Quality.enum.xml"), $"<enum name='Quality'>{string.Join("", declarations)}</enum>");
        var field = new string('f', 100);
        var member = new string('m', 100);
        var nested = new string('n', 100);
        File.WriteAllText(Xml, $"""
            <table name="Item" index="id">
              <struct name="Outer"><field no="1" name="{member}" type="Inner"/></struct>
              <struct name="Inner"><field no="1" name="{nested}" type="Quality" default="TIER499"/></struct>
              <field no="1" name="id" type="int"/>
              <field no="2" name="tiers" type="Quality[]" layout="sheet"/>
              <field no="3" name="amounts" type="int[]" layout="sheet"/>
              <field no="4" name="{field}" type="Outer"/>
            </table>
            """);
        Run("xlsx", "create", "Item");
        var tiers = JsonSerializer.Serialize(Enumerable.Range(0, 500).Select(n => $"TIER{n}"));
        var amounts = JsonSerializer.Serialize(Enumerable.Range(1, 4000));
        Run("row", "add", "Item", "--set", "id=10", "--set", $"tiers={tiers}", "--set", $"amounts={amounts}");
        Run("row", "update", "Item", "--key", "10", "--set", "amounts[3123]=5555");
        var result = Run("row", "list", "Item", "--where", "tiers[499]=TIER499").GetProperty("rows")[0];
        Assert.Equal(4000, result.GetProperty("amounts").GetArrayLength());
        Assert.Equal(5555, result.GetProperty("amounts")[3123].GetInt32());
        Assert.Equal(4000, result.GetProperty("amounts")[3999].GetInt32());
        var output = Path.Combine(Root, "Generated");
        Run("generate", "--proto-out", output, "--json-out", output);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "Item.json")));
        var record = json.RootElement.GetProperty("rows")[0];
        Assert.Equal("QUALITY_TIER499", record.GetProperty("tiers")[499].GetString());
        Assert.Equal("QUALITY_TIER499", record.GetProperty(field).GetProperty(member).GetProperty(nested).GetString());
    }

    [Fact]
    public void TrackedEnumNumbersCannotBeReassignedOrSilentlyRemoved()
    {
        var ws = Create();
        ws.Add("Item", Values);
        var original = File.ReadAllText(Rarity);
        var rare = """<value no="2" name="RARE" comment="Rare"/>""";
        foreach (var change in new[] { "", """<value no="3" name="RARE"/>""", """<value no="2" name="NEW"/>""" })
        {
            File.WriteAllText(Rarity, original.Replace(rare, change));
            ws = new Workspace(Root);
            var before = Snapshot();
            Error("ENUM_HISTORY", () => ws.Read("Item"));
            Error("ENUM_HISTORY", () => ws.Sync("Item", new() { Refresh = true }, false));
            Unchanged(before);
        }
        File.WriteAllText(Rarity, original.Replace(rare, """<reserved no="2" name="RARE"/>"""));
        ws = new Workspace(Root);
        Assert.Equal("Data!J2", Error("ENUM_VALUE", () => ws.Read("Item")).Location);
        File.WriteAllText(Rarity, original);
        new Workspace(Root).Update("Item", "7", new Dictionary<string, string> { ["rewards[0].rarity"] = "UNSPECIFIED" });
        File.WriteAllText(Rarity, original.Replace(rare, """<reserved no="2" name="RARE"/>"""));
        new Workspace(Root).Sync("Item", new() { Refresh = true }, false);
        Assert.Empty(Workspace.Validate(Root).Errors);
    }
}
