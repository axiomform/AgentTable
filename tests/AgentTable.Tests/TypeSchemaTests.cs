using AgentTable.Application;
using AgentTable.Core;
using AgentTable.IO;

namespace AgentTable.Tests;

public sealed class TypeSchemaTests : TestWorkspace
{
    [Theory]
    [InlineData("<field no='2' name='ids' type='int[]'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='ids' type='int[]' maxItems='0'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='ids' type='int[]' minItems='2' maxItems='1'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='ids' type='int[]' maxItems='3' default='0'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='ids' type='int[]' maxItems='2147483647'/>", "SCHEMA_SIZE")]
    [InlineData("<field no='2' name='ids' type='int[][]' maxItems='1'/>", "UNKNOWN_TYPE")]
    [InlineData("<field no='2' name='ids' type='int' maxItems='1'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='ids' type='int' layout='sheet'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='data' type='int[]' layout='sheet'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='ids' type='int[]' layout='sheet' maxItems='1048576'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='ids' type='int[]' layout='json'/>", "XML")]
    [InlineData("<struct name='T'><field no='1' name='v' type='int[]' layout='sheet'/></struct>", "CONSTRAINT")]
    [InlineData("<struct name='T'><field no='1' name='position' type='int'/></struct><field no='2' name='ids' type='T[]' layout='sheet'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='grade' type='Grade' default='1'/>", "ENUM_VALUE")]
    [InlineData("<field no='2' name='grade' type='Grade' min='0'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='points' type='Point[]' maxItems='8192'/>", "SCHEMA_SIZE")]
    [InlineData("<field no='2' name='p' type='Point' unique='true'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='p' type='Point' default='{}'/>", "CONSTRAINT")]
    [InlineData("<field no='2' name='p' type='POINT'/>", "UNKNOWN_TYPE")]
    [InlineData("<struct name='Vec'><field no='1' name='v' type='Vec[]' maxItems='2'/></struct>", "TYPE_CYCLE")]
    [InlineData("<struct name='Vec'><field no='1' name='v' type='int' unique='true'/></struct>", "CONSTRAINT")]
    [InlineData("<struct name='Empty'/>", "SCHEMA_SIZE")]
    [InlineData("<enum name='Point'><value no='0' name='NONE'/></enum>", "DUPLICATE_TYPE")]
    [InlineData("<enum name='Rank'><value no='1' name='LOW'/></enum>", "ENUM_ZERO")]
    [InlineData("<enum name='Rank'><value no='0' name='low'/></enum>", "ENUM_NAME")]
    [InlineData("<enum name='Rank'><value no='0' name='LOW'/><value no='0' name='HIGH'/></enum>", "ENUM_DUPLICATE")]
    [InlineData("<enum name='Rank'><value no='0' name='LOW'/><reserved no='1' name='LOW'/></enum>", "ENUM_DUPLICATE")]
    [InlineData("<enum name='Rank'><value no='0' name='LOW' extra='1'/></enum>", "XML")]
    public void RejectInvalidSchemasBeforeWorkbookCreation(string declaration, string code)
    {
        File.WriteAllText(Xml, $"""
            <table name="Item" index="id">
              <field no="1" name="id" type="int" />
              <struct name="Point">
                <field no="1" name="x" type="float" />
                <field no="2" name="y" type="float" />
              </struct>
              <enum name="Grade">
                <value no="0" name="UNSPECIFIED"/>
                <value no="1" name="FIRST"/>
              </enum>
              {declaration}
            </table>
            """);
        Assert.Equal(Xml, Error(code, () => new Workspace(Root)).File);
        Assert.False(File.Exists(Xlsx));
    }

    [Fact]
    public void SharedTypesAreDiscoveredIndependentlyOfTablesAndRejectCrossFileCycles()
    {
        var first = Path.Combine(Root, "Alpha.struct.xml");
        var second = Path.Combine(Root, "Beta.struct.xml");
        File.WriteAllText(first, "<struct name='Alpha'><field no='1' name='value' type='Beta'/></struct>");
        File.WriteAllText(second, "<struct name='Beta'><field no='1' name='value' type='Alpha'/></struct>");
        var error = Error("TYPE_CYCLE", () => new Workspace(Root));
        Assert.Equal(first, error.File);
        File.WriteAllText(second, "<struct name='Beta'><field no='1' name='value' type='Missing'/></struct>");
        Assert.Equal(second, Error("UNKNOWN_TYPE", () => new Workspace(Root)).File);
        Assert.Single(Workspace.Validate(Root, 10).Errors);
        File.WriteAllText(second, "<struct name='Beta'><field no='1' name='value' type='string'/></struct>");
        var temp = Directory.CreateDirectory(Path.Combine(Root, ".agenttable"));
        File.WriteAllText(Path.Combine(temp.FullName, "Ignored.enum.xml"), "bad");
        File.WriteAllText(Path.Combine(Root, "~$Alpha.struct.xml"), "bad");
        var ws = new Workspace(Root);
        Assert.Empty(ws.Tables);
        Assert.Equal(2, ws.SharedTypes.Count);
        ws.CreateSchema("Item", ".", "id", ["id:int", "levels:Alpha[]:2"]);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["levels[0].value.value"] = "'001" });
        Assert.Single(ws.Query("Item", new Dictionary<string, string> { ["levels[0].value.value"] = "'001" }, 10).Rows);
        Assert.Equal(["id", "levels[0].value.value", "levels[1].value.value"],
            ws.Diff("Item").BeforeOrder);
        File.WriteAllText(Path.Combine(Root, "Beta.enum.xml"), "<enum name='Beta'><value no='0' name='NONE'/></enum>");
        Error("DUPLICATE_TYPE", () => new Workspace(Root));
    }

    [Fact]
    public void EnumsHaveExactSymbolsAndCannotBePrimaryKeys()
    {
        File.WriteAllText(Path.Combine(Root, "Grade.enum.xml"), "<enum name='Grade'><value no='0' name='FIRST'/></enum>");
        var ws = new Workspace(Root);
        Error("INVALID_INDEX", () => ws.CreateSchema("Item", ".", "id", ["id:Grade"]));
        Error("INVALID_INDEX", () => ws.CreateSchema("Item", ".", "id", ["id:int[]:1"]));
        Error("DUPLICATE_TYPE", () => ws.CreateSchema("Grade", ".", "id", []));
        Assert.False(File.Exists(Xml));
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <field no="1" name="id" type="int"/>
              <field no="2" name="grade" type="Grade" default="FIRST" unique="true"/>
            </table>
            """);
        ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1" });
        Assert.Equal("FIRST", ws.Get("Item", "1").Values["grade"]);
        Error("DUPLICATE", () => ws.Add("Item", new Dictionary<string, string> { ["id"] = "2", ["grade"] = "FIRST" }));
        Error("ENUM_VALUE", () => ws.Update("Item", "1", new Dictionary<string, string> { ["grade"] = "0" }));
        Error("ENUM_VALUE", () => ws.Query("Item", new Dictionary<string, string> { ["grade"] = "first" }, 5));
    }

    [Fact]
    public void SharedXmlUsesTheSameFileAndContentRules()
    {
        var path = Path.Combine(Root, "Quality.enum.xml");
        File.WriteAllText(path, "<enum name='Other'><value no='0' name='NONE'/></enum>");
        Assert.Equal(path, Error("XML", () => new Workspace(Root)).File);
        File.WriteAllText(path, "<!DOCTYPE enum><enum name='Quality'><value no='0' name='NONE'/></enum>");
        Error("XML", () => new Workspace(Root));
        File.WriteAllText(path, "<enum name='Quality'><value no='0' name='NONE'/></enum>");
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <field no="1" name="id" type="int"/>
              <struct name="Quality"><field no="1" name="id" type="int"/></struct>
            </table>
            """);
        Assert.Equal(Xml, Error("DUPLICATE_TYPE", () => new Workspace(Root)).File);
    }

    [Fact]
    public void LocalDefinitionsSurviveXmlSerialization()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <enum name="State">
                <value no="0" name="NONE"/>
                <reserved no="1" name="REMOVED"/>
              </enum>
              <struct name="Level">
                <field no="1" name="state" type="State" default="NONE"/>
                <reserved no="2" name="old"/>
              </struct>
              <field no="1" name="id" type="int"/>
              <field no="2" name="levels" type="Level[]" minItems="1" maxItems="2"/>
            </table>
            """);
        var folder = Directory.CreateDirectory(Path.Combine(Root, "Generated"));
        var copy = Path.Combine(folder.FullName, "Item.table.xml");
        var schema = new SchemaXml().Load(Xml);
        new SchemaXml().Create(copy, schema);
        var actual = new SchemaXml().Load(copy);
        Assert.Equal(schema.Layout.Columns.Select(c => c.Binding), actual.Layout.Columns.Select(c => c.Binding));
        Assert.Equal(1, actual.Fields[1].MinItems);
        Assert.Equal("NONE", ((StructSchema)actual.LocalTypes[1]).Fields[0].Default);
        Assert.Equal("REMOVED", Assert.Single(actual.LocalTypes[0].Reserved).Name);
    }
}
