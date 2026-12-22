using System.Text.Json;
using AgentTable.Application;
using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class QueryTests : CliWorkspace
{
    [Fact]
    public void PageAndCountUseTheSameTypedFiltersAndStableRevision()
    {
        var ws = Seed();
        ws.Apply("Item", Enumerable.Range(2, 102).Select(i => new RowEdit.Add(new Dictionary<string, string>
        {
            ["id"] = i.ToString(), ["name"] = "Item " + i, ["can_sell"] = (i != 5).ToString()
        })).ToArray());
        var files = Snapshot();
        string[] filter = ["--where", "can_sell=true", "--where", "price=0"];
        var first = Invoke(0, ["row", "list", "Item", ..filter, "--select", "id,name"]);
        Assert.Equal(101, first.GetProperty("total").GetInt32());
        Assert.Equal(0, first.GetProperty("offset").GetInt32());
        Assert.Equal(100, first.GetProperty("limit").GetInt32());
        Assert.True(first.GetProperty("hasMore").GetBoolean());
        Assert.Equal(100, first.GetProperty("rows").GetArrayLength());
        Assert.Equal("""{"id":2,"name":"Item 2"}""", first.GetProperty("rows")[0].GetRawText());
        var revision = first.GetProperty("revision").GetString()!;
        var count = Invoke(0, ["row", "count", "Item", ..filter, "--if-match", revision]);
        Assert.Equal(101, count.GetProperty("count").GetInt32());
        Assert.Equal(revision, count.GetProperty("revision").GetString());
        var one = Invoke(0, "row", "get", "Item", "--key", "1", "--with-source", "--select", "price");
        Assert.Equal(revision, one.GetProperty("revision").GetString());
        Assert.Equal(100, one.GetProperty("values").GetProperty("price").GetInt32());
        Assert.False(first.GetProperty("rows")[0].TryGetProperty("revision", out _));
        var last = Invoke(0, ["row", "list", "Item", ..filter, "--offset", "100", "--limit", "1",
            "--select", "id", "--select", "price", "--if-match", revision]);
        Assert.False(last.GetProperty("hasMore").GetBoolean());
        Assert.Equal("""{"id":103,"price":0}""", last.GetProperty("rows")[0].GetRawText());
        var none = Invoke(0, "row", "list", "Item", "--offset", "2147483647", "--limit", "2147483647");
        Assert.False(none.GetProperty("hasMore").GetBoolean());
        Assert.Equal(0, none.GetProperty("rows").GetArrayLength());
        Assert.Equal(103, none.GetProperty("total").GetInt32());
        Unchanged(files);
        Invoke(0, "row", "update", "Item", "--key", "1", "--set", "price=25", "--if-match",
            one.GetProperty("revision").GetString()!);
        Assert.Equal("CONFLICT", Invoke(3, "row", "list", "Item", "--if-match", revision).GetProperty("code").GetString());
        Assert.Equal("CONFLICT", Invoke(3, "row", "get", "Item", "--key", "1", "--if-match", revision).GetProperty("code").GetString());
    }

    [Fact]
    public void SelectNestedValuesAndTrackOnlyActualDefaultsAcrossLayouts()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <struct name="Stack">
                <field no="1" name="value" type="ulong"/>
                <field no="2" name="count" type="int" default="1"/>
              </struct>
              <field no="1" name="id" type="string"/>
              <field no="2" name="title" type="string" default=""/>
              <field no="3" name="costs" type="Stack[]" maxItems="3"/>
              <field no="4" name="drops" type="Stack[]" layout="sheet"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string>
        {
            ["id"] = "007", ["costs[0].value"] = "18446744073709551615",
            ["drops"] = """[{"value":"11","count":1},{"value":"12"}]"""
        });
        using (var book = new XLWorkbook(Xlsx))
        {
            var drops = book.Worksheet("drops");
            drops.Cell("B2").Value = 1;
            drops.Cell("B3").Value = 0;
            book.Worksheet("Data").Row(2).InsertRowsAbove(2);
            book.Save();
        }
        var files = Snapshot();
        var page = Invoke(0, "row", "list", "Item", "--where", "drops[0].count=1", "--with-source");
        var row = Assert.Single(page.GetProperty("rows").EnumerateArray());
        Assert.Equal(4, row.GetProperty("sourceRow").GetInt32());
        Assert.Equal(["title", "costs[0].count", "drops[0].count"], row.GetProperty("defaulted").Deserialize<string[]>()!);
        Assert.Equal(1, row.GetProperty("values").GetProperty("drops")[1].GetProperty("count").GetInt32());
        var selected = Invoke(0, "row", "get", "Item", "--key", "007", "--with-source",
            "--select", "id,costs[0].value,costs[1].count,drops[0],drops[4].count");
        var values = selected.GetProperty("values");
        Assert.Equal("007", values.GetProperty("id").GetString());
        Assert.Equal("18446744073709551615", values.GetProperty("costs[0].value").GetString());
        Assert.Equal("12", values.GetProperty("drops[0]").GetProperty("value").GetString());
        Assert.Equal(JsonValueKind.Null, values.GetProperty("costs[1].count").ValueKind);
        Assert.Equal(JsonValueKind.Null, values.GetProperty("drops[4].count").ValueKind);
        Assert.Equal(["drops[0].count"], selected.GetProperty("defaulted").Deserialize<string[]>()!);
        Assert.Equal(0, Invoke(0, "row", "count", "Item", "--where", "costs[1].count=1").GetProperty("count").GetInt32());
        Unchanged(files);
    }

    [Fact]
    public void RejectInvalidSelectionsAndStillValidateRowsOutsideThePage()
    {
        Seed();
        Invoke(2, "row", "list", "Item", "--offset");
        Invoke(3, "row", "list", "Item", "--offset", "-1");
        Invoke(3, "row", "list", "Item", "--limit", "0");
        Invoke(3, "row", "list", "Item", "--select", "id,id");
        Invoke(3, "row", "list", "Item", "--select", "id,");
        Invoke(3, "row", "list", "Item", "--select", "unknown", "--where", "id=9");
        Invoke(3, "row", "get", "Item", "--key", "1", "--select", "name[0]");
        Invoke(3, "row", "count", "Item", "--where", "unknown=2");
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet("Data").Cell("A4").Value = 2;
            book.Save();
        }
        var error = Invoke(3, "row", "list", "Item", "--limit", "1", "--select", "id");
        Assert.Equal("Data!B4", error.GetProperty("location").GetString());
        Invoke(3, "row", "get", "Item", "--key", "1");
        Invoke(3, "row", "count", "Item", "--where", "id=1");
    }
}
