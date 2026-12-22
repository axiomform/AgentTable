using System.Text.Json;
using AgentTable.Application;
using AgentTable.Core;
using AgentTable.IO;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class ConstraintTests : CliWorkspace
{
    private Workspace Create(string fields, string rules = "")
    {
        File.WriteAllText(Xml, $"""
            <table name="Item" index="id">
              <field no="1" name="id" type="int"/>
              {fields}
              {rules}
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        return ws;
    }

    [Theory]
    [InlineData("type='int' pattern='[0-9]+'")]
    [InlineData("type='string' pattern='['")]
    [InlineData("type='string' pattern='x)|(?:y'")]
    [InlineData("type='string' pattern='(?=abc)'")]
    [InlineData("type='string' pattern='[A-Z]+' default='wrong'")]
    [InlineData("type='int' uniqueItems='true'")]
    [InlineData("type='int[]' maxItems='2' uniqueItems='1'")]
    [InlineData("type='int[]' maxItems='2' uniqueBy='id'")]
    [InlineData("type='Part[]' maxItems='2' uniqueItems='true'")]
    [InlineData("type='Part[]' maxItems='2' uniqueBy='x' uniqueItems='false'")]
    [InlineData("type='Part[]' maxItems='2' uniqueBy='x, x'")]
    [InlineData("type='Part[]' maxItems='2' uniqueBy='unknown'")]
    [InlineData("type='Part[]' maxItems='2' uniqueBy='codes[0]'")]
    public void RejectInvalidFieldConstraintsInXml(string declaration)
    {
        File.WriteAllText(Xml, $"""
            <table name="Item" index="id">
              <struct name="Part">
                <field no="1" name="x" type="int"/>
                <field no="2" name="codes" type="int[]" maxItems="2"/>
              </struct>
              <field no="1" name="id" type="int"/>
              <field no="2" name="value" {declaration}/>
            </table>
            """);
        var error = Invoke(3, "schema", "validate");
        Assert.Equal(Xml, error.GetProperty("file").GetString());
        Assert.Equal("L7", error.GetProperty("location").GetString());
    }

    [Theory]
    [InlineData("<unique fields='id'/>")]
    [InlineData("<unique fields='id, id'/>")]
    [InlineData("<unique fields='name,,id'/>")]
    [InlineData("<unique fields='id,other'/>")]
    [InlineData("<unique fields='id,tags[0]'/>")]
    [InlineData("<unique fields='id,tags'/>")]
    [InlineData("<sequence field='name' start='1'/>")]
    [InlineData("<sequence field='id'/>")]
    [InlineData("<sequence field='id' start='1' step='0'/>")]
    [InlineData("<sequence field='id' start='1' step='-1'/>")]
    [InlineData("<sequence field='id' start='2147483648'/>")]
    [InlineData("<sequence field='id' start='1' groupBy='name,name'/>")]
    [InlineData("<sequence field='id' start='1' groupBy='tags'/>")]
    [InlineData("<rowCount/>")]
    [InlineData("<rowCount min='2' max='1'/>")]
    [InlineData("<rowCount min='1'/><rowCount max='2'/>")]
    [InlineData("<rowCount min='1'/></rules><rules><rowCount min='1'/>")]
    [InlineData("<rowCount max='2' target='client'/>")]
    [InlineData("<rowCount max='1'><rowCount min='0'/></rowCount>")]
    [InlineData("<unknown/>")]
    public void RejectInvalidTableRulesInXml(string rule)
    {
        File.WriteAllText(Xml, $"""
            <table name="Item" index="id">
              <field no="1" name="id" type="int"/>
              <field no="2" name="name" type="string"/>
              <field no="3" name="tags" type="string[]" maxItems="3"/>
              <rules>
                {rule}
              </rules>
            </table>
            """);
        var error = Invoke(3, "schema", "validate");
        Assert.Equal(Xml, error.GetProperty("file").GetString());
        Assert.Equal("L6", error.GetProperty("location").GetString());
    }

    [Fact]
    public void FullPatternMatchesAndArrayDuplicatesUseOriginalCellsAndSupportRepair()
    {
        var ws = Create("""
            <field no="2" name="code" type="string" pattern="A|ABC" presence="optional"/>
            <field no="3" name="tags" type="string[]" pattern="[a-z]+" maxItems="2" uniqueItems="true"/>
            <field no="4" name="numbers" type="int[]" layout="sheet" uniqueItems="true"/>
            """);
        for (int id = 1; id <= 2; id++)
            Invoke(0, "row", "add", "Item", "--set", $"id={id}", "--set", "code=ABC", "--set", """tags=["a","b"]""",
                "--set", "numbers=[1,2]");
        using (var book = new XLWorkbook(Xlsx))
        {
            var data = book.Worksheet("Data");
            data.Cell("B2").Value = "ABCx";
            data.Cell("D2").Value = "a";
            data.Cell("C3").Value = "T";
            var sheet = book.Worksheet("numbers");
            sheet.Cell("B2").Value = 1;
            sheet.Cell("B3").Value = 0;
            sheet.Cell("C2").Value = "02";
            book.Save();
        }
        var before = Snapshot();
        var errors = Workspace.Validate(Root, 20).Errors;
        Assert.Equal(["PATTERN", "DUPLICATE_ITEMS", "PATTERN", "DUPLICATE_ITEMS"], errors.Select(e => e.Code));
        Assert.Equal(["Data!B2", "Data!D2", "Data!C3", "numbers!C2"], errors.Select(e => e.Location));
        Assert.Equal(["ABCx", "a", "T", "02"], errors.Select(e => e.Actual));
        Assert.Equal(errors.Take(2).Select(e => e.Location), Workspace.Validate(Root, 2).Errors.Select(e => e.Location));
        var repairs = errors.Zip(new[] { "A", "b", "t", "3" },
            (e, replacement) => new CellRepair(e.Location!, e.Actual!, replacement)).ToArray();
        var preview = ws.Repair("Item", repairs, true);
        Unchanged(before);
        ws.Repair("Item", repairs, ifMatch: preview.Revision);
        Assert.Empty(Workspace.Validate(Root).Errors);
    }

    [Theory]
    [InlineData("layout='sheet'")]
    [InlineData("maxItems='2'")]
    public void UniqueByUsesTypedNestedMembersAndPerOwnerKeys(string layout)
    {
        var ws = Create($"""
            <struct name="Detail">
              <field no="1" name="code" type="string" presence="optional"/>
            </struct>
            <struct name="Part">
              <field no="1" name="detail" type="Detail"/>
              <field no="2" name="level" type="int" default="1"/>
            </struct>
            <field no="2" name="parts" type="Part[]" uniqueBy="detail.code, level" {layout}/>
            """);
        const string values = """parts=[{"detail":{"code":"A"}},{"detail":{"code":"A"},"level":2}]""";
        for (int id = 1; id <= 2; id++)
            Invoke(0, "row", "add", "Item", "--set", $"id={id}", "--set", values);
        var before = Snapshot();
        foreach (var dryRun in new[] { true, false })
        {
            var failure = Error("DUPLICATE_ITEMS", () =>
                ws.Update("Item", "2", new Dictionary<string, string> { ["parts[1].level"] = "01" }, dryRun));
            Assert.Equal(layout.StartsWith("max", StringComparison.Ordinal) ? "Data!D3" : "parts!C5", failure.Location);
            Assert.Null(failure.Actual);
            Unchanged(before);
        }
        Invoke(0, "row", "add", "Item", "--set", "id=3", "--set", """parts=[{"level":1},{"level":1}]""");
        var copy = Directory.CreateDirectory(Path.Combine(Root, "Generated"));
        var path = Path.Combine(copy.FullName, "Item.table.xml");
        new SchemaXml().Create(path, ws.Find("Item").Schema);
        Assert.Equal(["detail.code", "level"], new SchemaXml().Load(path).Fields[1].UniqueBy!.Names);
    }

    [Fact]
    public void GroupedSequenceAndCombinationUseFinalStateWithoutReordering()
    {
        var ws = Create("""
            <struct name="Stage">
              <field no="1" name="code" type="string" presence="optional"/>
              <field no="2" name="number" type="ulong"/>
            </struct>
            <field no="2" name="chapter" type="string"/>
            <field no="3" name="stage" type="Stage"/>
            """, """
            <rules>
              <unique fields="chapter, stage.code"/>
              <sequence field="stage.number" start="18446744073709551613" step="2" groupBy="chapter"/>
              <rowCount min="2" max="4"/>
            </rules>
            """);
        Assert.Equal("ROW_COUNT", Invoke(3, "validate").GetProperty("code").GetString());
        var rules = Invoke(0, "schema", "show", "Item").GetProperty("rules");
        Assert.Equal(["unique", "sequence", "rowCount"], rules.EnumerateArray().Select(r => r.GetProperty("type").GetString()));
        Assert.Equal("18446744073709551613", rules[1].GetProperty("start").GetString());
        var copy = Directory.CreateDirectory(Path.Combine(Root, "Generated"));
        var path = Path.Combine(copy.FullName, "Item.table.xml");
        new SchemaXml().Create(path, ws.Find("Item").Schema);
        Assert.Equal(3, new SchemaXml().Load(path).Rules.Count);
        const string batch = """
            {"operations":[
              {"op":"add","set":{"id":1,"chapter":"a,b","stage":{"code":"c","number":"18446744073709551615"}}},
              {"op":"add","set":{"id":2,"chapter":"a","stage":{"code":"b,c","number":"18446744073709551613"}}},
              {"op":"add","set":{"id":3,"chapter":"a,b","stage":{"code":"d","number":"18446744073709551613"}}}
            ]}
            """;
        Pipe(batch, 0, "row", "apply", "Item", "--stdin");
        Assert.Equal([1, 2, 3], ws.Read("Item").Rows.Select(r => (int)r.Values["id"]));
        var before = Snapshot();
        var error = Invoke(3, "row", "update", "Item", "--key", "3", "--set", "stage.code=c");
        Assert.Equal("DUPLICATE_COMBINATION", error.GetProperty("code").GetString());
        Assert.Equal("Data!4:4", error.GetProperty("location").GetString());
        Assert.Contains("row 2", error.GetProperty("message").GetString());
        var gap = Error("SEQUENCE", () => ws.Delete("Item", "3"));
        Assert.Equal("Data!D2", gap.Location);
        var both = """{"operations":[{"op":"delete","key":1},{"op":"delete","key":3}]}""";
        Assert.Equal("ROW_COUNT", Pipe(both, 3, "row", "apply", "Item", "--stdin").GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Unchanged(before);
        Pipe("""
            {"operations":[
              {"op":"update","key":1,"set":{"stage.number":"18446744073709551613"},"clear":["stage.code"]},
              {"op":"update","key":3,"set":{"stage.number":"18446744073709551615"},"clear":["stage.code"]}
            ]}
            """, 0, "row", "apply", "Item", "--stdin");
        Assert.Empty(Workspace.Validate(Root).Errors);
    }

    [Fact]
    public void MigrationAndGenerationRejectInvalidSequencesAtOriginalLocations()
    {
        Create("""
            <field no="2" name="rank" type="int"/>
            """);
        Invoke(0, "row", "add", "Item", "--set", "id=1", "--set", "rank=-1");
        Invoke(0, "row", "add", "Item", "--set", "id=2", "--set", "rank=-1");
        var ws = Replace("</table>", "<rules><sequence field='rank' start='-1'/></rules></table>");
        var before = Snapshot();
        var failure = Error("SEQUENCE", () => ws.Count("Item", new Dictionary<string, string>()));
        Assert.Equal("Data!B3", failure.Location);
        Assert.Equal("-1", failure.Actual);
        var output = Path.Combine(Root, "out");
        Assert.Equal("SEQUENCE", Invoke(3, "generate", "--proto-out", output, "--json-out", output).GetProperty("code").GetString());
        Assert.False(Directory.Exists(output));
        Unchanged(before);

        ws = Replace("rank", "step_no");
        before = Snapshot();
        var move = new Migration { Rename = new Dictionary<string, string> { ["rank"] = "step_no" } };
        foreach (var preview in new[] { true, false })
        {
            var error = Error("SEQUENCE", () => ws.Sync("Item", move, preview));
            Assert.Equal("Data!B3", error.Location);
            Assert.Equal("rank", error.Field);
            Unchanged(before);
        }
    }

    [Fact]
    public void IndependentRulesUseValidMembersInOtherwiseInvalidRows()
    {
        Create("""
            <struct name="Part">
              <field no="1" name="item" type="int"/>
              <field no="2" name="count" type="int"/>
            </struct>
            <field no="2" name="group" type="int"/>
            <field no="3" name="value" type="int"/>
            <field no="4" name="number" type="int"/>
            <field no="5" name="other" type="int"/>
            <field no="6" name="items" type="Part[]" layout="sheet" uniqueBy="item"/>
            """, """
            <rules>
              <unique fields="group,value"/>
              <sequence field="number" start="1"/>
              <rowCount min="2" max="2"/>
            </rules>
            """);
        using (var book = new XLWorkbook(Xlsx))
        {
            var sheet = book.Worksheet("Data");
            var items = book.Worksheet("items");
            for (int row = 2; row <= 3; row++)
            {
                sheet.Cell(row, 1).Value = row;
                sheet.Cell(row, 2).Value = 1;
                sheet.Cell(row, 3).Value = 2;
                sheet.Cell(row, 4).Value = row == 2 ? 1 : 3;
                sheet.Cell(row, 5).Value = 0;
                items.Cell(row, 1).Value = 2;
                items.Cell(row, 2).Value = row - 2;
                items.Cell(row, 3).Value = 42;
                items.Cell(row, 4).Value = 1;
            }
            sheet.Cell("E2").Value = "bad";
            items.Cell("D2").Value = "bad";
            book.Save();
        }
        var failures = Workspace.Validate(Root, 10).Errors;
        Assert.Equal(["TYPE_MISMATCH", "TYPE_MISMATCH", "DUPLICATE_ITEMS", "DUPLICATE_COMBINATION", "SEQUENCE"],
            failures.Select(e => e.Code));
        Assert.Equal(["Data!E2", "items!D2", "items!C3", "Data!3:3", "Data!D3"], failures.Select(e => e.Location));

        using (var book = new XLWorkbook(Xlsx))
        {
            var sheet = book.Worksheet("Data");
            sheet.Cell("D2").Value = "invalid sequence value";
            sheet.Cell("A3").Value = "invalid key";
            book.Save();
        }
        var errors = Workspace.Validate(Root, 20).Errors;
        Assert.DoesNotContain(errors, e => e.Code is "SEQUENCE" or "ROW_COUNT");
        Assert.Contains(errors, e => e.Code == "DUPLICATE_COMBINATION");
    }
}
