using System.Text.Json;
using AgentTable.Application;
using AgentTable.Core;
using AgentTable.Generator;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class DetailTests : TestWorkspace
{
    private Workspace Create()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <enum name="Tier">
                <value no="0" name="LOW"/>
                <value no="1" name="HIGH"/>
              </enum>
              <struct name="Stack">
                <field no="1" name="item_id" type="ulong"/>
                <field no="2" name="count" type="int" min="1" default="1"/>
                <field no="3" name="tier" type="Tier" default="LOW"/>
              </struct>
              <field no="1" name="id" type="int"/>
              <field no="2" name="next_id" type="int"/>
              <field no="3" name="drops" type="Stack[]" layout="sheet"/>
              <field no="4" name="labels" type="string[]" layout="sheet" maxItems="3"/>
              <field no="5" name="tiers" type="Tier[]" layout="sheet"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        return ws;
    }

    private Workspace Filled()
    {
        var ws = Create();
        ws.Add("Item", new Dictionary<string, string>
        {
            ["id"] = "1", ["next_id"] = "2",
            ["drops"] = """[{"item_id":"18446744073709551615"},{"item_id":"12","count":5,"tier":"HIGH"}]""",
            ["labels"] = """["=first","'002"," last "]""", ["tiers"] = """["HIGH","LOW"]"""
        });
        ws.Add("Item", new Dictionary<string, string>
        {
            ["id"] = "2", ["next_id"] = "1",
            ["drops[0].item_id"] = "20", ["drops[0].count"] = "7",
            ["labels[0]"] = "second"
        });
        return ws;
    }

    private static object[] ArrayOf(Workspace ws, string name, string key = "1") =>
        Assert.IsType<object[]>(ws.Get("Item", key).Values[name]);

    [Fact]
    public void DetailSheetsReadEditFilterReplaceAndDeleteOneOwner()
    {
        var ws = Filled();
        using (var book = new XLWorkbook(Xlsx))
        {
            Assert.Equal(["Data", "drops", "labels", "tiers"], book.Worksheets.Select(s => s.Name));
            var drops = book.Worksheet("drops");
            Assert.Equal(["owner_key", "position", "item_id", "count", "tier"],
                drops.Row(1).CellsUsed().Select(c => c.GetString()));
            Assert.Equal("value", book.Worksheet("labels").Cell("C1").GetString());
            Assert.Equal("18446744073709551615", drops.Cell("C2").GetString());
            Assert.True(drops.Cell("D2").IsEmpty());
            Assert.Equal(1, drops.Cell("B3").GetDouble());
            Assert.False(book.Worksheet("labels").Cell("C2").HasFormula);
        }
        Assert.False(ws.Diff("Item").NeedsSync);
        Assert.Equal(["=first", "'002", " last "], ArrayOf(ws, "labels"));
        Assert.Equal(["HIGH", "LOW"], ArrayOf(ws, "tiers"));
        Assert.Empty(ArrayOf(ws, "tiers", "2"));
        Assert.Equal(1, Assert.Single(ws.Query("Item", new Dictionary<string, string>
            { ["drops[1].count"] = "5", ["labels[1]"] = "'002" }, 10).Rows).Values["id"]);
        ws.Update("Item", "1", new Dictionary<string, string>
        {
            ["drops[0].tier"] = "HIGH", ["drops[1]"] = """{"item_id":"13"}""",
            ["drops[2].item_id"] = "14", ["tiers"] = "[]", ["labels"] = """["new"]"""
        });
        Assert.Equal(3, ArrayOf(ws, "drops").Length);
        Assert.Empty(ArrayOf(ws, "tiers"));
        Assert.Equal("new", Assert.Single(ArrayOf(ws, "labels")));
        Assert.Equal("second", Assert.Single(ArrayOf(ws, "labels", "2")));
        Assert.Single(ws.Query("Item", new Dictionary<string, string> { ["drops[1].count"] = "1", ["drops[2].item_id"] = "14" }, 10).Rows);
        var output = Path.Combine(Root, "Generated");
        var result = Assert.Single(ConfigGenerator.Generate(ws.LoadExports(output, output)));
        using var json = JsonDocument.Parse(File.ReadAllText(result.Json));
        var dropsJson = json.RootElement.GetProperty("rows")[0].GetProperty("drops");
        Assert.Equal("18446744073709551615", dropsJson[0].GetProperty("itemId").GetString());
        Assert.Equal("TIER_HIGH", dropsJson[0].GetProperty("tier").GetString());
        Assert.False(dropsJson[0].TryGetProperty("position", out _));
        Assert.DoesNotContain("owner_key", File.ReadAllText(result.Proto));
        ws.Delete("Item", "1");
        Assert.Equal(2, Assert.Single(ws.Read("Item").Rows).Values["id"]);
        Assert.Single(ArrayOf(ws, "drops", "2"));
        using var saved = new XLWorkbook(Xlsx);
        Assert.Equal(2, saved.Worksheet("drops").Cell("A2").GetDouble());
        Assert.Equal(7, saved.Worksheet("drops").Cell("D2").GetDouble());
    }

    [Fact]
    public void PositionControlsOrderAndInvalidDetailsPointToSourceCells()
    {
        var ws = Filled();
        using (var book = new XLWorkbook(Xlsx))
        {
            var sheet = book.Worksheet("drops");
            sheet.Cell("B2").Value = 1;
            sheet.Cell("B3").Value = 0;
            book.Save();
        }
        Assert.Single(ws.Query("Item", new Dictionary<string, string> { ["drops[0].item_id"] = "12" }, 10).Rows);
        using (var book = new XLWorkbook(Xlsx))
        {
            var sheet = book.Worksheet("drops");
            sheet.Cell("B2").Value = 0;
            sheet.Cell("A4").Value = 9;
            sheet.Cell("C4").FormulaA1 = "1+1";
            sheet.Cell("D4").Value = -1;
            sheet.Cell("E4").Value = "other";
            book.Worksheet("labels").Cell("B2").Value = 2;
            book.Worksheet("tiers").Cell("B3").Value = 3;
            book.Save();
        }
        var result = Workspace.Validate(Root, 100);
        Assert.Equal(["DUPLICATE_POSITION", "ORPHAN", "FORMULA", "RANGE", "ENUM_VALUE", "DUPLICATE_POSITION",
            "ARRAY_GAP", "ARRAY_GAP"], result.Errors.Select(e => e.Code));
        Assert.Equal(["drops!B3", "drops!A4", "drops!C4", "drops!D4", "drops!E4", "labels!B4", "labels!B3", "tiers!B3"],
            result.Errors.Select(e => e.Location));
        Assert.Equal("drops[].item_id", result.Errors[2].Field);
        Assert.Equal(2, Workspace.Validate(Root, 2).Errors.Count);
    }

    [Fact]
    public void RekeyUsesOriginalOwnersWhenKeysSwap()
    {
        Filled();
        var ws = Replace("index=\"id\"", "index=\"next_id\"");
        var original = File.ReadAllBytes(Xlsx);
        var request = new Migration { Rekey = true };
        var preview = ws.Sync("Item", request, true);
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
        Assert.Equal(3, preview.Impact.DetailRowCounts["drops"]);
        var actual = ws.Sync("Item", request, false);
        Assert.Equal(original, File.ReadAllBytes(actual.Backup!));
        Assert.Equal(JsonSerializer.Serialize(preview.Impact), JsonSerializer.Serialize(actual.Impact));
        Assert.Equal("second", Assert.Single(ArrayOf(ws, "labels", "1")));
        Assert.Equal(2, ArrayOf(ws, "drops", "2").Length);
        Assert.Single(ArrayOf(ws, "drops", "1"));
    }

    private Dictionary<string, byte[]> Snapshot() =>
        Directory.GetFiles(Root, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

    private void Unchanged(Dictionary<string, byte[]> files)
    {
        Assert.Equal(files.Keys.Order(), Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order());
        Assert.All(files, p => Assert.Equal(p.Value, File.ReadAllBytes(p.Key)));
    }

    [Fact]
    public void DetailMigrationRenamesSheetsAddsMembersAndPreservesCoordinates()
    {
        Filled();
        var ws = Replace("name=\"drops\"", "name=\"rewards\"");
        var rename = new Migration { Rename = new() { ["drops"] = "rewards" } };
        Assert.Equal(3, ws.Diff("Item").Extra.Length);
        var before = Snapshot();
        Assert.Equal(3, ws.Sync("Item", rename, true).Plan.Operations.Rename.Count);
        Unchanged(before);
        ws.Sync("Item", rename, false);
        Assert.False(ws.Diff("Item").NeedsSync);
        Assert.Equal(2, ArrayOf(ws, "rewards").Length);
        ws = Replace("<field no=\"1\" name=\"item_id\"", """
            <field no="4" name="note" type="string" default="" />
            <field no="1" name="item_id"
            """);
        var add = new Migration { Add = ["rewards[].note"], Reorder = true };
        Assert.Equal("rewards[].note", Assert.Single(ws.Diff("Item").Missing).Name);
        var preview = ws.Sync("Item", add, true);
        // Three new notes, one missing count and two missing tiers.
        Assert.Equal(6, preview.Impact.DefaultedCells);
        ws.Sync("Item", add, false);
        using (var saved = new XLWorkbook(Xlsx))
        {
            var sheet = saved.Worksheet("rewards");
            Assert.Equal("note", sheet.Cell("C1").GetString());
            Assert.True(sheet.Cell("C2").IsEmpty());
            Assert.Equal("18446744073709551615", sheet.Cell("D2").GetString());
        }
        ws = Replace("name=\"count\" type=\"int\" min=\"1\"", "name=\"amount\" type=\"int\" max=\"3\"");
        var member = new Migration { Rename = new() { ["rewards[].count"] = "rewards[].amount" } };
        before = Snapshot();
        foreach (bool dryRun in new[] { true, false })
        {
            var error = Error("RANGE", () => ws.Sync("Item", member, dryRun));
            Assert.Equal("rewards!E3", error.Location);
            Assert.Equal("rewards[].count", error.Field);
        }
        Unchanged(before);
    }

    [Fact]
    public void AddingAndDroppingSheetsRequiresExplicitStepsAndChecksDroppedCells()
    {
        Filled();
        var ws = Replace("</table>", "<field no='6' name='rates' type='float[]' layout='sheet'/></table>");
        var add = new Migration { Add = ["rates"] };
        Assert.Equal("rates[]", Assert.Single(ws.Sync("Item", add, true).Impact.AddedColumns));
        ws.Sync("Item", add, false);
        Assert.Empty(ArrayOf(ws, "rates"));
        ws.Update("Item", "1", new Dictionary<string, string> { ["rates"] = "[1.25,2.5]" });
        ws = Replace("<field no='6' name='rates' type='float[]' layout='sheet'/>", "<reserved no='6' name='rates'/>");
        var drop = new Migration { Drop = ["rates"] };
        var before = Snapshot();
        Error("MIGRATION", () => ws.Sync("Item", new() { Refresh = true }, false));
        Assert.Equal(2, ws.Sync("Item", drop, true).Impact.NonEmptyValuesRemoved);
        Unchanged(before);
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet("rates").Cell("B3").FormulaA1 = "1+1";
            book.Save();
        }
        var invalid = Snapshot();
        foreach (bool dryRun in new[] { true, false })
        {
            var error = Error("FORMULA", () => ws.Sync("Item", drop, dryRun));
            Assert.Equal("rates!B3", error.Location);
        }
        Unchanged(invalid);
        File.WriteAllBytes(Xlsx, before[Xlsx]);
        var applied = ws.Sync("Item", drop, false);
        Assert.Equal(2, applied.Impact.NonEmptyValuesRemoved);
        Assert.Equal(before[Xlsx], File.ReadAllBytes(applied.Backup!));
        using var saved = new XLWorkbook(Xlsx);
        Assert.False(saved.TryGetWorksheet("rates", out _));
        Assert.False(ws.Diff("Item").NeedsSync);
    }

    [Fact]
    public void RejectedDetailWritesAndLocksNeverPublish()
    {
        var ws = Filled();
        var before = Snapshot();
        foreach (var (member, text, code) in new[]
        {
            ("drops[4].count", "1", "ARRAY_GAP"),
            ("drops[2].count", "1", "REQUIRED"),
            ("drops[0].tier", "MISSING", "ENUM_VALUE"),
            ("drops", """[{"item_id":"1","count":-1}]""", "RANGE"),
            ("labels", """["a","b","c","d"]""", "ARRAY_LENGTH"),
            ("tiers", """[null]""", "ASSIGNMENT"),
            ("drops[]", "[]", "UNKNOWN_FIELD"),
            ("drops[].count", "1", "UNKNOWN_FIELD"),
            ("labels[3]", "x", "UNKNOWN_FIELD"),
            ("labels[0]", "", "REQUIRED")
        })
            Error(code, () => ws.Update("Item", "1", new Dictionary<string, string> { [member] = text }));
        Error("ASSIGNMENT", () => ws.Update("Item", "1", new Dictionary<string, string>
            { ["drops"] = "[]", ["drops[0].count"] = "11" }));
        Unchanged(before);
        File.WriteAllText(Path.Combine(Root, "~$Item.xlsx"), "lock");
        var locked = Snapshot();
        Error("BUSY", () => ws.Update("Item", "1", new Dictionary<string, string> { ["drops"] = "[]" }));
        Error("BUSY", () => ws.Delete("Item", "1"));
        Unchanged(locked);
    }

    [Fact]
    public void ManualDetailLayoutsCanBeAdoptedOnlyAfterAllValuesValidate()
    {
        var ws = new Workspace(Root);
        ws.CreateSchema("Item", ".", "id", ["id:ulong", "values:long[]:sheet"]);
        using (var book = new XLWorkbook())
        {
            var detail = book.AddWorksheet("values");
            var data = book.AddWorksheet("Data");
            data.Cell("A1").Value = "id";
            data.Cell("A2").Value = "18446744073709551615";
            detail.Cell("A1").Value = "owner_key";
            detail.Cell("B1").Value = "position";
            detail.Cell("C1").Value = "value";
            detail.Cell("A8").Value = 1234567890123456d;
            detail.Cell("B8").Value = 0;
            detail.Cell("C8").Value = "-9223372036854775808";
            book.SaveAs(Xlsx);
        }
        Assert.False(ws.Diff("Item").Tracked);
        var adopt = new Migration { Adopt = true };
        var invalid = Snapshot();
        Assert.Equal("values!A8", Error("PRECISION", () => ws.Sync("Item", adopt, true)).Location);
        Unchanged(invalid);
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet("values").Cell("A8").Value = "18446744073709551615";
            book.Save();
        }
        ws.Sync("Item", adopt, true);
        ws.Sync("Item", adopt, false);
        Assert.True(ws.Diff("Item").Tracked);
        Assert.Equal(long.MinValue, Assert.Single(ArrayOf(ws, "values", "18446744073709551615")));
    }

    [Fact]
    public void RelayoutPreservesOrderedValuesPhysicalBlanksAndGeneratedOutputsInBothDirections()
    {
        var ws = Filled();
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet("drops").Cell("B2").Value = 1;
            book.Worksheet("drops").Cell("B3").Value = 0;
            book.Save();
        }
        var output = Path.Combine(Root, "Generated");
        var original = Assert.Single(ConfigGenerator.Generate(ws.LoadExports(output, output)));
        var proto = File.ReadAllBytes(original.Proto);
        var json = File.ReadAllBytes(original.Json);
        var xml = File.ReadAllText(Xml);
        File.WriteAllText(Xml, xml.Replace("type=\"Stack[]\" layout=\"sheet\"", "type=\"Stack[]\" maxItems=\"2\"")
            .Replace("type=\"string[]\" layout=\"sheet\"", "type=\"string[]\" layout=\"columns\""));
        ws = new Workspace(Root);
        var before = Snapshot();
        Assert.True(ws.Diff("Item").NeedsSync);
        Error("MIGRATION", () => ws.Sync("Item", new() { Relayout = ["labels"] }, true));
        Error("MIGRATION", () => ws.Sync("Item", new() { Relayout = ["labels", "drops"], Drop = ["drops"] }, false));
        Error("MIGRATION", () => ws.Sync("Item", new() { Refresh = true }, false));
        var request = new Migration { Relayout = ["drops", "labels"] };
        var preview = ws.Sync("Item", request, true);
        Assert.Equal(3, preview.Impact.RelocatedElements!["drops"]);
        Assert.Equal(4, preview.Impact.RelocatedElements["labels"]);
        Assert.Equal(0, preview.Impact.NonEmptyValuesRemoved);
        Unchanged(before);
        var result = ws.Sync("Item", request, false);
        Assert.Equal(JsonSerializer.Serialize(preview.Impact), JsonSerializer.Serialize(result.Impact));
        Assert.Equal(before[Xlsx], File.ReadAllBytes(result.Backup!));
        Assert.False(ws.Diff("Item").NeedsSync);
        using (var book = new XLWorkbook(Xlsx))
        {
            Assert.False(book.TryGetWorksheet("drops", out _));
            var data = book.Worksheet("Data");
            Assert.Equal("drops[1].item_id", data.Cell("F1").GetString());
            Assert.Equal("18446744073709551615", data.Cell("F2").GetString());
            Assert.True(data.Cell("G2").IsEmpty());
        }
        ConfigGenerator.Generate(ws.LoadExports(output, output));
        Assert.Equal(proto, File.ReadAllBytes(original.Proto));
        Assert.Equal(json, File.ReadAllBytes(original.Json));
        File.WriteAllText(Xml, xml);
        ws = new Workspace(Root);
        request = request with { Reorder = true };
        before = Snapshot();
        ws.Sync("Item", request, true);
        Unchanged(before);
        ws.Sync("Item", request, false);
        Assert.False(ws.Diff("Item").NeedsSync);
        Assert.False(ws.Diff("Item").OrderDiffers);
        ConfigGenerator.Generate(ws.LoadExports(output, output));
        Assert.Equal(proto, File.ReadAllBytes(original.Proto));
        Assert.Equal(json, File.ReadAllBytes(original.Json));
        using var restored = new XLWorkbook(Xlsx);
        Assert.True(restored.Worksheet("drops").Cell("D3").IsEmpty());
        Assert.Equal("18446744073709551615", restored.Worksheet("drops").Cell("C3").GetString());
        Assert.False(restored.Worksheet("labels").Cell("C2").HasFormula);
    }

    [Fact]
    public void RelayoutRejectsSmallCapacityAndChangedMemberNumbersWithoutWrites()
    {
        Filled();
        var xml = File.ReadAllText(Xml);
        var request = new Migration { Relayout = ["drops"] };
        var columns = xml.Replace("type=\"Stack[]\" layout=\"sheet\"", "type=\"Stack[]\" maxItems=\"1\"");
        File.WriteAllText(Xml, columns);
        var ws = new Workspace(Root);
        var before = Snapshot();
        foreach (var preview in new[] { true, false })
            Assert.Equal("drops!B3", Error("ARRAY_LENGTH", () => ws.Sync("Item", request, preview)).Location);
        Unchanged(before);
        File.WriteAllText(Xml, columns.Replace("no=\"1\" name=\"item_id\"", "no=\"8\" name=\"item_id\""));
        ws = new Workspace(Root);
        before = Snapshot();
        Error("MIGRATION", () => ws.Sync("Item", request, false));
        Unchanged(before);
    }

    [Fact]
    public void RelayoutRejectsAnElementWhoseOnlyEvidenceIsTheDetailLink()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <struct name="Point"><field no="1" name="x" type="int" default="0"/></struct>
              <field no="1" name="id" type="int"/>
              <field no="2" name="points" type="Point[]" layout="sheet"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["points"] = "[{}]" });
        Assert.Single(ArrayOf(ws, "points"));
        ws = Replace("layout=\"sheet\"", "maxItems=\"1\"");
        var before = Snapshot();
        foreach (var preview in new[] { true, false })
        {
            var error = Error("EMPTY_ELEMENT", () => ws.Sync("Item", new() { Relayout = ["points"] }, preview));
            Assert.Equal("points!2:2", error.Location);
        }
        Unchanged(before);
    }
}
