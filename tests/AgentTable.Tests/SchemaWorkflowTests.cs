using System.Text.Json;
using AgentTable.Application;
using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class SchemaWorkflowTests : SchemaCliWorkspace
{
    private JsonElement Rejected(string code, params string[] command)
    {
        var original = Snapshot();
        var error = Invoke(3, ["schema", .. command, "--dry-run"]);
        Assert.Equal(code, error.GetProperty("code").GetString());
        Unchanged(original);
        return error;
    }

    [Fact]
    public void AddingAFilledMemberDuringGrowthNeverPopulatesNewSlots()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <struct name="Reward"><field no="1" name="count" type="int" default="1"/></struct>
              <field no="1" name="id" type="int"/>
              <field no="2" name="rewards" type="Reward[]" maxItems="1"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["rewards[0].count"] = "3" });
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "2" });
        var result = Batch("""
            {"operations":[
              {"op":"field.update","table":"Item","field":"rewards","set":{"maxItems":3}},
              {"op":"field.add","table":"Item","name":"extra","type":"Reward[]","maxItems":2},
              {"op":"field.add","table":"Item","owner":"Reward","name":"bonus","type":"int","fill":"9"}
            ]}
            """);
        var table = result.GetProperty("tables")[0];
        Assert.Equal(1, table.GetProperty("impact").GetProperty("filledCells").GetInt32());
        Assert.Equal(0, table.GetProperty("values").GetProperty("addedElements").GetInt32());
        var rows = new Workspace(Root).Read("Item").Rows;
        Assert.Single(Assert.IsType<object[]>(rows[0].Values["rewards"]));
        Assert.Empty(Assert.IsType<object[]>(rows[1].Values["rewards"]));
        Assert.All(rows, row => Assert.Empty(Assert.IsType<object[]>(row.Values["extra"])));
    }

    [Fact]
    public void NestedFillsCannotMaskAnErasedOuterElement()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <struct name="Child"><field no="1" name="id" type="int" default="0"/></struct>
              <struct name="Reward">
                <field no="1" name="code" type="int"/>
                <field no="2" name="sub" type="Child[]" maxItems="1"/>
              </struct>
              <field no="1" name="id" type="int"/>
              <field no="2" name="rewards" type="Reward[]" maxItems="2"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["rewards[0].code"] = "10" });
        var error = Batch("""
            {"operations":[
              {"op":"field.drop","table":"Item","owner":"Reward","field":"code"},
              {"op":"field.add","table":"Item","owner":"Child","name":"bonus","type":"int","fill":"9"}
            ]}
            """, 3);
        Assert.Equal("EMPTY_ELEMENT", error.GetProperty("code").GetString());
        Assert.Equal("rewards[0]", error.GetProperty("field").GetString());
    }

    [Fact]
    public void PromotionCapacityAndRelayoutRequireTheirOwnApprovals()
    {
        Seed();
        Rejected("SCHEMA_EDIT", "field", "update", "Item", "price", "--type", "int[]", "--max-items", "2",
            "--unset", "default", "--convert");
        Change("field", "update", "Item", "price", "--type", "int[]", "--max-items", "2",
            "--unset", "default", "--convert", "--promote");
        Invoke(0, "row", "update", "Item", "--key", "1", "--set", "price[1]=90");
        Rejected("SCHEMA_EDIT", "field", "update", "Item", "price", "--max-items", "1");
        Rejected("SCHEMA_EDIT", "field", "update", "Item", "price", "--layout", "sheet");
        Change("field", "update", "Item", "price", "--layout", "sheet", "--unset", "maxItems", "--relayout");
        Rejected("ARRAY_LENGTH", "field", "update", "Item", "price", "--max-items", "1");
        Change("field", "update", "Item", "price", "--layout", "columns", "--max-items", "2", "--relayout");
        var result = Change("field", "update", "Item", "price", "--max-items", "1", "--drop");
        Assert.Equal(1, result.GetProperty("tables")[0].GetProperty("impact").GetProperty("nonEmptyValuesRemoved").GetInt32());
        Assert.Equal(1, result.GetProperty("tables")[0].GetProperty("values").GetProperty("removedElements").GetInt32());
        Assert.Equal(100, Invoke(0, "row", "get", "Item", "--key", "1").GetProperty("price")[0].GetInt32());
        Assert.Empty(new Workspace(Root).Find("Item").Schema.Reserved);
    }

    [Fact]
    public void RekeyPreservesDetailOwnersAndRequiresIncomingRelationshipsToBeExplicit()
    {
        Invoke(0, "schema", "create", "Item", "--field", "id:int", "--field", "code:int", "--field", "drops:int[]:sheet");
        Invoke(0, "xlsx", "create", "Item");
        Invoke(0, "row", "add", "Item", "--set", "id=1", "--set", "code=2", "--set", "drops=[3,4]");
        Invoke(0, "row", "add", "Item", "--set", "id=2", "--set", "code=1", "--set", "drops=[5]");
        Change("field", "add", "Item", "ref_id", "--type", "int", "--ref", "Item.id", "--fill", "1");
        Rejected("REF_FIELD", "rekey", "Item", "code");
        Batch("""
            {"operations":[
              {"op":"table.rekey","table":"Item","field":"code"},
              {"op":"field.update","table":"Item","field":"ref_id","set":{"ref":"Item.code"}}
            ]}
            """);
        Assert.Equal("[3,4]", Invoke(0, "row", "get", "Item", "--key", "2").GetProperty("drops").GetRawText());
        Assert.Equal("[5]", Invoke(0, "row", "get", "Item", "--key", "1").GetProperty("drops").GetRawText());
        Change("field", "update", "Item", "ref_id", "--unset", "ref");
        Change("rekey", "Item", "id");
        Assert.Equal("[5]", Invoke(0, "row", "get", "Item", "--key", "2").GetProperty("drops").GetRawText());
    }

    [Fact]
    public void DroppedSharedTypeCannotSilentlyRebindToALocalDeclaration()
    {
        Invoke(0, "schema", "create", "Item");
        Change("type", "add", "Point", "--kind", "struct", "--field", "x:int");
        Change("field", "add", "Item", "pos", "--type", "Point");
        var error = Batch("""
            {"operations":[
              {"op":"type.drop","name":"Point"},
              {"op":"type.add","kind":"struct","table":"Item","name":"Point","fields":[{"name":"x","type":"string"}]}
            ]}
            """, 3);
        Assert.Equal("UNKNOWN_TYPE", error.GetProperty("code").GetString());
    }

    [Fact]
    public void DefaultsReferencesAndTargetProjectionsAreCheckedWithoutRewritingWorkbooks()
    {
        Seed();
        File.WriteAllText(Path.Combine(Root, "agenttable.yaml"), """
            targets:
              client: {protoOut: client, jsonOut: client}
              server: {protoOut: server, jsonOut: server}
            """);
        var bytes = File.ReadAllBytes(Xlsx);
        var plan = Change("field", "update", "Item", "price", "--target", "server");
        var target = Assert.Single(plan.GetProperty("exports").EnumerateArray());
        Assert.Equal("client", target.GetProperty("target").GetString());
        Assert.Equal(JsonValueKind.Null, target.GetProperty("changes")[0].GetProperty("after").ValueKind);
        Assert.Equal(bytes, File.ReadAllBytes(Xlsx));
        Rejected("TARGET", "field", "update", "Item", "id", "--target", "server");
        var invalid = Rejected("REF_MISSING", "field", "update", "Item", "price", "--ref", "Item.id");
        Assert.Equal("Data!C2", invalid.GetProperty("location").GetString());
        Assert.False(Directory.Exists(Path.Combine(Root, "server")));
        Assert.False(Directory.Exists(Path.Combine(Root, "client")));
        Change("field", "add", "Item", "total", "--type", "long", "--default", "9007199254740993");
        Rejected("PRECISION", "field", "update", "Item", "total", "--type", "double", "--convert");
        using var book = new XLWorkbook(Xlsx);
        Assert.True(book.Worksheet("Data").Cell("E2").Value.IsBlank);
    }

    [Fact]
    public void ConvertingAnInheritedDoubleCannotRecoverDigitsThatChangeTheEffectiveDefault()
    {
        Seed();
        Change("field", "add", "Item", "score", "--type", "double", "--default", "9007199254740993");
        var row = Invoke(0, "row", "get", "Item", "--key", "1");
        Assert.Equal(9007199254740992d, row.GetProperty("score").GetDouble());
        Rejected("PRECISION", "field", "update", "Item", "score", "--type", "long", "--convert");
        Change("field", "update", "Item", "score", "--type", "long", "--default", "9007199254740992", "--convert");
        Assert.Equal("9007199254740992", Invoke(0, "row", "get", "Item", "--key", "1").GetProperty("score").GetString());
        using var book = new XLWorkbook(Xlsx);
        Assert.True(book.Worksheet("Data").Cell("E2").Value.IsBlank);
    }

    [Theory]
    [InlineData("float", "int", "16777217")]
    [InlineData("double", "long", "9007199254740993")]
    [InlineData("double", "ulong", "18446744073709551615")]
    public void ConversionChecksOriginalTypedValuesEvenWhenStoredAsText(string from, string to, string literal)
    {
        Invoke(0, "schema", "create", "Item", "--field", "id:int", "--field", "score:" + from);
        Invoke(0, "xlsx", "create", "Item");
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet("Data").Cell("A2").Value = 1;
            book.Worksheet("Data").Cell("B2").Value = literal;
            book.Save();
        }
        var error = Rejected("PRECISION", "field", "update", "Item", "score", "--type", to, "--convert");
        Assert.Equal("score", error.GetProperty("field").GetString());
        Assert.Equal("Data!B2", error.GetProperty("location").GetString());
    }

    [Fact]
    public void EnumRetirementChecksDefaultsCellsAndReservedPairs()
    {
        Seed();
        Batch("""
            {"operations":[
              {"op":"type.add","kind":"enum","name":"Grade","values":[{"name":"NONE","no":0},{"name":"HIGH","no":1}]},
              {"op":"field.add","table":"Item","name":"grade","type":"Grade","default":"HIGH"}
            ]}
            """);
        Rejected("ENUM_VALUE", "enum", "drop", "Grade", "HIGH");
        Change("field", "update", "Item", "grade", "--default", "NONE");
        Invoke(0, "row", "update", "Item", "--key", "1", "--set", "grade=HIGH");
        var error = Rejected("ENUM_VALUE", "enum", "drop", "Grade", "HIGH");
        Assert.Equal("Data!E2", error.GetProperty("location").GetString());
        Invoke(0, "row", "update", "Item", "--key", "1", "--clear", "grade");
        Change("enum", "drop", "Grade", "HIGH");
        Rejected("ENUM_DUPLICATE", "enum", "add", "Grade", "OTHER", "--no", "1");
        Rejected("ENUM_DUPLICATE", "enum", "add", "Grade", "HIGH", "--no", "3");
    }

    [Fact]
    public void RestoreChecksNewExportDependenciesForEachTarget()
    {
        File.WriteAllText(Path.Combine(Root, "Grade.enum.xml"),
            """<enum name="Grade"><value no="0" name="CLASS_NONE"/></enum>""");
        Invoke(0, "schema", "create", "Item", "--field", "id:int", "--field", "grade:Grade");
        var renamed = Change("type", "rename", "Grade", "Rank");
        var id = renamed.GetProperty("backup").GetProperty("id").GetString()!;
        Change("type", "add", "GradeClass", "--kind", "enum", "--value", "NONE=0");
        Invoke(0, "schema", "create", "Shop", "--field", "id:int", "--field", "grade:GradeClass");
        Assert.Contains("GRADE_CLASS_NONE", Rejected("PROTO_NAME", "restore", id).GetProperty("message").GetString());

        File.WriteAllText(Path.Combine(Root, "agenttable.yaml"), """
            targets:
              client: {protoOut: client, jsonOut: client}
              server: {protoOut: server, jsonOut: server}
            """);
        Change("field", "update", "Shop", "grade", "--target", "server");
        Rejected("PROTO_NAME", "restore", id);
        Change("field", "drop", "Shop", "grade");
        Change("restore", id);
        Assert.Equal("Grade", new Workspace(Root).Find("Item").Schema.GetField("grade").TypeName);
    }

    [Fact]
    public void InvalidGlobalKeysBlockTheWholeBatchIncludingIndependentChanges()
    {
        Seed();
        Invoke(0, "schema", "create", "Shop");
        Invoke(0, "xlsx", "create", "Shop");
        Invoke(0, "row", "add", "Shop", "--set", "id=1");
        var error = Batch("""
            {"operations":[
              {"op":"rule.add","global":"Resources","dir":"Validation","rule":{"type":"uniqueAcross","fields":"Item.id,Shop.id"}},
              {"op":"field.add","table":"Item","name":"amount","type":"int","fill":"10"}
            ]}
            """, 3);
        Assert.Equal("DUPLICATE_ACROSS", error.GetProperty("code").GetString());
        Assert.False(Directory.Exists(Path.Combine(Root, "Validation")));
    }
}
