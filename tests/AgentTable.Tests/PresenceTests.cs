using System.Text.Json;
using AgentTable.Application;
using ClosedXML.Excel;
using Config;
using Google.Protobuf;

namespace AgentTable.Tests;

public sealed class PresenceTests : CliWorkspace
{
    private Workspace Create()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <enum name="Tier"><value no="0" name="LOW"/></enum>
              <struct name="Part">
                <field no="1" name="tier" type="Tier" presence="optional"/>
                <field no="2" name="cost" type="int" default="5"/>
              </struct>
              <field no="1" name="id" type="int" presence="required"/>
              <field no="2" name="code" type="string" presence="optional" unique="true" minLength="2"/>
              <field no="3" name="price" type="int" default="0"/>
              <field no="4" name="part" type="Part"/>
              <field no="5" name="parts" type="Part[]" maxItems="2"/>
              <field no="6" name="drops" type="Part[]" layout="sheet"/>
              <field no="7" name="name" type="string"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        Invoke(0, "row", "add", "Item", "--set", "id=1", "--set", "name=One", "--set", "code=AA", "--set", "price=8",
            "--set", "part.tier=LOW", "--set", "parts[0].tier=LOW", "--set", "drops[0].tier=LOW", "--set", "drops[0].cost=4");
        return ws;
    }

    [Fact]
    public void OmittedFieldsRemainAbsentWhenQueriedEditedAndExported()
    {
        var ws = Create();
        var fields = Invoke(0, "schema", "show", "Item").GetProperty("fields");
        Assert.Equal("required", fields[0].GetProperty("presence").GetString());
        Assert.Equal("optional", fields[1].GetProperty("presence").GetString());
        Assert.Equal("required", fields[2].GetProperty("presence").GetString());
        foreach (var id in new[] { "2", "3" })
            Invoke(0, "row", "add", "Item", "--set", $"id={id}", "--set", "name=Other");
        Assert.Equal("LENGTH", Invoke(3, "row", "update", "Item", "--key", "3", "--set", "code=A").GetProperty("code").GetString());
        Assert.Equal("DUPLICATE", Invoke(3, "row", "update", "Item", "--key", "3", "--set", "code=AA").GetProperty("code").GetString());
        Assert.Equal(1, Invoke(0, "row", "count", "Item", "--where", "code=AA").GetProperty("count").GetInt32());
        var row = ws.Get("Item", "2", true);
        Assert.DoesNotContain("code", row.Values.Keys);
        Assert.Equal(["price", "part.cost"], row.Defaulted);
        var selected = Invoke(0, "row", "get", "Item", "--key", "2", "--select", "part.tier");
        Assert.Equal(JsonValueKind.Null, selected.GetProperty("part.tier").ValueKind);

        var before = Snapshot();
        string[] update = ["row", "update", "Item", "--key", "1", "--clear", "code", "--clear", "price",
            "--clear", "part.tier", "--clear", "drops[0].tier", "--set", "name=Updated"];
        var preview = Invoke(0, [..update, "--dry-run"]);
        Unchanged(before);
        var result = Invoke(0, [..update, "--if-match", preview.GetProperty("revision").GetString()!]);
        Assert.Equal(before[Xlsx], File.ReadAllBytes(result.GetProperty("backup").GetString()!));
        var after = result.GetProperty("after");
        Assert.Equal(preview.GetProperty("after").GetRawText(), after.GetRawText());
        Assert.False(after.TryGetProperty("code", out _));
        Assert.False(after.GetProperty("part").TryGetProperty("tier", out _));
        Assert.False(after.GetProperty("drops")[0].TryGetProperty("tier", out _));
        Assert.Equal(0, after.GetProperty("price").GetInt32());
        Assert.Equal("Updated", after.GetProperty("name").GetString());
        using var book = new XLWorkbook(Xlsx);
        Assert.True(book.Worksheet("Data").Cell("C2").IsEmpty());
        Assert.True(book.Worksheet("drops").Cell("C2").IsEmpty());
        var output = Path.Combine(Root, "out");
        Invoke(0, "generate", "--proto-out", output, "--json-out", output);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "Item.json")));
        var json = doc.RootElement.GetProperty("rows")[0];
        Assert.False(json.TryGetProperty("code", out _));
        Assert.False(json.GetProperty("drops")[0].TryGetProperty("tier", out _));
        Assert.Equal(0, json.GetProperty("price").GetInt32());
    }

    [Fact]
    public void BatchClearSupportsMixedEditsWithoutErasingArrayElements()
    {
        Create();
        var before = Snapshot();
        foreach (var fields in new[]
        {
            """ "clear":["code","code"] """, """ "clear":["id"] """, """ "clear":["name"] """,
            """ "clear":["part"] """, """ "clear":["parts[0].tier"] """, """ "clear":["drops[1].tier"] """,
            """ "clear":["code"],"set":{"code":"BB"} """, """ "clear":["part.tier"],"set":{"part":{"cost":5}} """,
            """ "clear":[] """, """ "clear":[null] """, """ "clear":"code" """, """ "set":{"code":null} """
        })
        {
            var json = """{"operations":[{"op":"update","key":1,""" + fields + "}]}";
            Pipe(json, 3, "row", "apply", "Item", "--stdin", "--dry-run");
            Pipe(json, 3, "row", "apply", "Item", "--stdin");
        }
        Invoke(3, "row", "update", "Item", "--key", "1", "--set", "code=");
        Unchanged(before);
        Pipe("""{"operations":[{"op":"update","key":1,"clear":["code"]}]}""", 0, "row", "apply", "Item", "--stdin");
        var result = Pipe("""
            {"operations":[{"op":"update","key":1,"clear":["parts[0].tier"],"set":{"code":"ZZ","parts[0].cost":7}}]}
            """, 0, "row", "apply", "Item", "--stdin");
        var change = result.GetProperty("data").GetProperty("changes")[0];
        Assert.False(change.GetProperty("before").TryGetProperty("code", out _));
        Assert.Equal("ZZ", change.GetProperty("after").GetProperty("code").GetString());
        Assert.False(change.GetProperty("after").GetProperty("parts")[0].TryGetProperty("tier", out _));
    }

    [Theory]
    [InlineData("id", "int", "presence='optional'")]
    [InlineData("id", "int", "presence='nullable'")]
    [InlineData("name", "string", "presence='optional' default=''")]
    [InlineData("name", "Part", "presence='optional'")]
    [InlineData("name", "int[]", "presence='optional' maxItems='1'")]
    public void InvalidPresenceFailsBeforeOpeningWorkbooks(string name, string type, string attrs)
    {
        File.WriteAllText(Xml, $"""
            <table name="Item" index="id">
              <struct name="Part"><field no="1" name="n" type="int"/></struct>
              {(name == "id" ? "" : "<field no='1' name='id' type='int'/>")}
              <field no="2" name="{name}" type="{type}" {attrs}/>
            </table>
            """);
        Assert.Equal(Xml, Invoke(3, "schema", "validate").GetProperty("file").GetString());
    }

    [Fact]
    public void CompiledProtoDistinguishesExplicitZeroFalseAndDefaultFromAbsence()
    {
        File.WriteAllText(Path.Combine(Root, "Example.table.xml"), """
            <table name="Example" index="id">
              <field no="1" name="id" type="int"/>
              <field no="2" name="count" type="uint" presence="optional"/>
              <field no="7" name="active" type="bool" presence="optional"/>
              <field no="8" name="title" type="string" default=""/>
            </table>
            """);
        Invoke(0, "xlsx", "create", "Example");
        Invoke(0, "row", "add", "Example", "--set", "id=1");
        Invoke(0, "row", "add", "Example", "--set", "id=2", "--set", "count=0", "--set", "active=false");
        var dir = Path.Combine(Root, "out");
        Invoke(0, "generate", "--proto-out", dir, "--json-out", dir);
        var rows = JsonParser.Default.Parse<ExampleTable>(File.ReadAllText(Path.Combine(dir, "Example.json"))).Rows;
        Assert.False(rows[0].HasActive || rows[0].HasCount);
        Assert.True(rows[1].HasActive && rows[1].HasCount);
        Assert.All(rows, row => Assert.True(row.HasTitle));
    }
}
