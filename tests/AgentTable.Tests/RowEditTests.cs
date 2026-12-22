using System.Text;
using System.Text.Json;
using AgentTable.Application;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class RowEditTests : CliWorkspace
{
    private JsonElement Apply(string input, int code, params string[] options) =>
        Pipe(input, code, ["row", "apply", "Item", "--stdin", ..options]);

    [Fact]
    public void FileAndStdinUseOneVerifiedReplacementForMixedEdits()
    {
        var ws = Seed();
        foreach (var id in new[] { "2", "3", "4" })
            ws.Add("Item", new Dictionary<string, string> { ["id"] = id, ["name"] = "Item " + id });
        const string batch = """
            {"operations":[
              {"op":"delete","key":1},
              {"op":"update","key":4,"set":{"name":"Item 2","price":20}},
              {"op":"add","set":{"id":5,"name":"=001 空","can_sell":true}},
              {"op":"update","key":2,"set":{"name":"Item 4"}},
              {"op":"delete","key":3}
            ]}
            """;
        var file = Path.Combine(Root, "my changes.json");
        File.WriteAllText(file, batch, Encoding.UTF8);
        var before = Snapshot();
        var preview = Invoke(0, "row", "apply", "Item", "--file", file, "--dry-run");
        Unchanged(before);
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("backup").ValueKind);
        Assert.Equal("""{"added":1,"updated":2,"deleted":2}""", preview.GetProperty("impact").GetRawText());
        var changes = preview.GetProperty("changes");
        Assert.Equal("Café voucher", changes[0].GetProperty("before").GetProperty("name").GetString());
        Assert.Equal(5, changes[1].GetProperty("sourceRow").GetInt32());
        Assert.Equal(3, changes[1].GetProperty("targetRow").GetInt32());
        Assert.Equal(0, changes[1].GetProperty("before").GetProperty("price").GetInt32());
        Assert.Equal(20, changes[1].GetProperty("after").GetProperty("price").GetInt32());
        Assert.Equal(4, changes[2].GetProperty("targetRow").GetInt32());
        var revision = preview.GetProperty("revision").GetString()!;
        var result = Apply(batch, 0, "--if-match", revision).GetProperty("data");
        Assert.Equal(changes.GetRawText(), result.GetProperty("changes").GetRawText());
        Assert.Equal(revision, result.GetProperty("revision").GetString());
        var backup = Assert.Single(Snapshot().Keys.Except(before.Keys));
        Assert.Equal(backup, result.GetProperty("backup").GetString());
        Assert.Equal(before[Xlsx], File.ReadAllBytes(backup));
        Assert.Equal(["Item 4", "Item 2", "=001 空"], ws.Read("Item").Rows.Select(r => (string)r.Values["name"]));
        using var book = new XLWorkbook(Xlsx);
        Assert.False(book.Worksheet("Data").Cell("B4").HasFormula);
        Assert.True(book.Worksheet("Data").Cell("C4").IsEmpty());
        var current = Snapshot();
        Assert.Equal("CONFLICT", Apply(batch, 3, "--if-match", revision).GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Unchanged(current);
    }

    [Fact]
    public void BatchUsesTypedPathsForBothLayoutsAndPreservesOtherOwners()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <struct name="Reward">
                <field no="1" name="value" type="long"/>
                <field no="2" name="count" type="int" default="4"/>
              </struct>
              <field no="1" name="id" type="ulong"/>
              <field no="2" name="costs" type="Reward[]" maxItems="2"/>
              <field no="3" name="drops" type="Reward[]" layout="sheet"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        Apply("""
            {"operations":[
              {"op":"add","set":{"id":"1","drops":[{"value":"5"}]}},
              {"op":"add","set":{"id":"18446744073709551615","drops":[{"value":"7"},{"value":"8"}]}},
              {"op":"add","set":{"id":"3","drops":[{"value":"9"}]}}
            ]}
            """, 0);
        var before = Snapshot();
        const string edits = """
            {"operations":[
              {"op":"delete","key":"1"},
              {"op":"update","key":"18446744073709551615","set":{"drops[1].count":8,"costs":[{"value":"9007199254740993"}]}},
              {"op":"update","key":"3","set":{"drops[1]":{"value":"-9223372036854775808"}}},
              {"op":"add","set":{"id":"4","drops[0].value":"100"}}
            ]}
            """;
        var preview = Apply(edits, 0, "--dry-run").GetProperty("data");
        Unchanged(before);
        var result = Apply(edits, 0).GetProperty("data");
        Assert.Equal(preview.GetProperty("changes").GetRawText(), result.GetProperty("changes").GetRawText());
        var after = result.GetProperty("changes")[1].GetProperty("after");
        Assert.Equal(8, after.GetProperty("drops")[1].GetProperty("count").GetInt32());
        Assert.Equal("9007199254740993", after.GetProperty("costs")[0].GetProperty("value").GetString());
        Assert.Equal(4, after.GetProperty("costs")[0].GetProperty("count").GetInt32());
        Assert.Equal(3, ws.Read("Item").Rows.Count);
        using var book = new XLWorkbook(Xlsx);
        var drops = book.Worksheet("drops");
        Assert.Equal("18446744073709551615", drops.Cell("A2").GetString());
        Assert.Equal("9", drops.Cell("C4").GetString());
        Assert.Equal("-9223372036854775808", drops.Cell("C5").GetString());
        Assert.Equal("4", drops.Cell("A6").GetString());
    }

    [Fact]
    public void SingleWritesCanPreviewAndRequireTheReviewedInputs()
    {
        Seed();
        foreach (string[] action in new string[][]
        {
            ["add", "Item", "--set", "id=2", "--set", "name=Second"],
            ["update", "Item", "--key", "2", "--set", "price=25"],
            ["delete", "Item", "--key", "2"]
        })
        {
            var before = Snapshot();
            var preview = Invoke(0, ["row", ..action, "--dry-run"]);
            Assert.Equal(JsonValueKind.Null, preview.GetProperty("backup").ValueKind);
            var revision = preview.GetProperty("revision").GetString()!;
            Assert.Equal("CONFLICT", Invoke(3, ["row", ..action, "--if-match", "stale"]).GetProperty("code").GetString());
            Unchanged(before);
            var result = Invoke(0, ["row", ..action, "--if-match", revision]);
            Assert.Equal(preview.GetProperty("before").GetRawText(), result.GetProperty("before").GetRawText());
            Assert.Equal(preview.GetProperty("after").GetRawText(), result.GetProperty("after").GetRawText());
            Assert.Equal(before[Xlsx], File.ReadAllBytes(result.GetProperty("backup").GetString()!));
        }
    }

    [Fact]
    public void InvalidBatchesNeverPublishPartialChanges()
    {
        Seed();
        var before = Snapshot();
        foreach (var second in new[]
        {
            """{"op":"delete","key":1}""",
            """{"op":"update","key":2,"set":{"price":1}}""",
            """{"op":"add","set":{"id":2,"name":"Café voucher"}}""",
            """{"op":"add","set":{"id":2,"name":"Other","price":-1}}""",
            """{"op":"add","set":{"id":2,"price":10}}""",
            """{"op":"add","set":{"id":2,"name":"A","name":"B"}}""",
            """{"op":"add","set":{"id":2,"name":"Other","price":"12"}}""",
            """{"op":"add","set":{"id":2,"name":null}}""",
            """{"op":"delete","key":2,"set":{}}""",
            """{"op":"update","key":2,"unexpected":true}""",
            """{"op":"drop","key":2}"""
        })
        {
            var batch = """{"operations":[{"op":"update","key":1,"set":{"price":5}},""" + second + "]}";
            Apply(batch, 3, "--dry-run");
            Apply(batch, 3);
            Unchanged(before);
        }
        foreach (var invalid in new[] { "", "[", "null", "[]", "{}", """{"operations":[]}""",
            """{"operations":[{"op":"delete","key":1}],"extra":true}""" })
            Apply(invalid, 3);
        Invoke(3, "row", "apply", "Item");
        Invoke(3, "row", "apply", "Item", "--file", Xml, "--stdin");
        Invoke(4, "row", "apply", "Item", "--file", Path.Combine(Root, "missing.json"));
        Unchanged(before);
    }

    [Fact]
    public void BatchDiagnosticsRetainTheInputOperationOrPhysicalCell()
    {
        var ws = new Workspace(Root);
        ws.CreateSchema("Item", ".", "id", ["id:int", "costs:int[]:2"]);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["costs[0]"] = "5" });
        const string repeated = """
            {"operations":[{"op":"update","key":1,"set":{"costs":[8]}},{"op":"delete","key":1}]}
            """;
        var file = Path.Combine(Root, "edits.json");
        File.WriteAllText(file, repeated);
        var before = Snapshot();
        var duplicate = Invoke(3, "row", "apply", "Item", "--file", file);
        Assert.Equal("DUPLICATE", duplicate.GetProperty("code").GetString());
        Assert.Equal(file, duplicate.GetProperty("file").GetString());
        Assert.Equal("operations[1]", duplicate.GetProperty("location").GetString());
        Assert.Equal("id", duplicate.GetProperty("field").GetString());
        const string invalid = """
            {"operations":[{"op":"add","set":{"id":2}},{"op":"update","key":1,"set":{"costs":["x"]}}]}
            """;
        var error = Apply(invalid, 3, "--dry-run").GetProperty("diagnostics")[0];
        Assert.Equal("operations[1]", error.GetProperty("location").GetString());
        Assert.Equal("costs[0]", error.GetProperty("field").GetString());
        var cell = Apply(invalid.Replace("\"x\"", "1.5"), 3).GetProperty("diagnostics")[0];
        Assert.Equal(Xlsx, cell.GetProperty("file").GetString());
        Assert.Equal("Data!B2", cell.GetProperty("location").GetString());
        Unchanged(before);
    }

    [Fact]
    public void InvalidUnicodeIsRejectedWithoutPublishingOrReplacingText()
    {
        Seed();
        var file = Path.Combine(Root, "bad.json");
        File.WriteAllBytes(file, [0xff, 0xfe, 0xff]);
        var before = Snapshot();
        var fileError = Invoke(3, "row", "apply", "Item", "--file", file);
        Assert.Equal("BATCH", fileError.GetProperty("code").GetString());
        foreach (var invalid in new[]
        {
            """{"operations":[{"op":"update","key":1,"set":{"name":"\uD800"}}]}""",
            """{"operations":[{"op":"update","key":1,"set":{"\uDC01":"text"}}]}""",
            """{"operations":[{"op":"\uD800","key":1}]}"""
        })
        {
            var error = Apply(invalid, 3).GetProperty("diagnostics")[0];
            Assert.Equal("BATCH", error.GetProperty("code").GetString());
        }
        const string repair = """{"repairs":[{"location":"Data!B2","expect":"\uD800","value":"A"}]}""";
        var diagnostic = Pipe(repair, 3, "row", "repair", "Item", "--stdin").GetProperty("diagnostics")[0];
        Assert.Equal("BATCH", diagnostic.GetProperty("code").GetString());
        Assert.Equal("repairs[0]", diagnostic.GetProperty("location").GetString());
        const string valid = """{"operations":[{"op":"update","key":1,"set":{"name":"\ud83e\udd84"}}]}""";
        var changes = Apply(valid, 0, "--dry-run").GetProperty("data").GetProperty("changes");
        Assert.Equal("\U0001F984", changes[0].GetProperty("after").GetProperty("name").GetString());
        Unchanged(before);
    }

    [Fact]
    public void EarlierDeletesDoNotShiftFailureCoordinatesOrPublishAnyRows()
    {
        var ws = Seed();
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "2", ["name"] = "B" });
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "3", ["name"] = "C" });
        var before = Snapshot();
        var error = Apply("""
            {"operations":[
              {"op":"delete","key":1},
              {"op":"update","key":3,"set":{"name":"B"}}
            ]}
            """, 3).GetProperty("diagnostics")[0];
        Assert.Equal("DUPLICATE", error.GetProperty("code").GetString());
        Assert.Equal("Data!B4", error.GetProperty("location").GetString());
        var range = Invoke(3, "row", "update", "Item", "--key", "2", "--set", "price=-5");
        Assert.Equal("Data!C3", range.GetProperty("location").GetString());
        Unchanged(before);
    }

    [Fact]
    public void BusyBatchCanPreviewButCannotPublish()
    {
        Seed();
        File.WriteAllText(Path.Combine(Root, "~$Item.xlsx"), "locked");
        var before = Snapshot();
        const string batch = """{"operations":[{"op":"delete","key":1}]}""";
        Apply(batch, 0, "--dry-run");
        Assert.Equal("BUSY", Apply(batch, 3).GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Unchanged(before);
    }
}
