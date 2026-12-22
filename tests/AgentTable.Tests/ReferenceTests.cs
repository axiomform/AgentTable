using System.Text.Json;
using AgentTable.Application;
using AgentTable.Core;
using AgentTable.IO;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class ReferenceTests : CliWorkspace
{
    private string OtherXml => Path.Combine(Root, "Shop.table.xml");
    private string Shop => Path.Combine(Root, "Shop.xlsx");
    private string Stack => Path.Combine(Root, "Stack.struct.xml");
    private string Rules => Path.Combine(Root, "Resource.rules.xml");
    private const string ItemXml = """
        <table name="Item" index="id">
          <field no="1" name="id" type="int"/>
          <field no="2" name="code" type="string" unique="true" presence="optional"/>
        </table>
        """;

    private Workspace Create(string shopFields, string? rules = null)
    {
        File.WriteAllText(Xml, ItemXml);
        File.WriteAllText(OtherXml, $"""
            <table name="Shop" index="id">
              <field no="1" name="id" type="int"/>
              {shopFields}
            </table>
            """);
        if (rules != null) File.WriteAllText(Rules, rules);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.CreateWorkbook("Shop");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "10", ["code"] = "A" });
        return ws;
    }

    [Theory]
    [InlineData("Item", "int", "XML")]
    [InlineData("Item.id.x", "int", "XML")]
    [InlineData("Item.", "int", "XML")]
    [InlineData("Unknown.id", "int", "REF_TABLE")]
    [InlineData("item.id", "int", "REF_TABLE")]
    [InlineData("Item.ID", "int", "REF_FIELD")]
    [InlineData("Item.code", "string", "REF_FIELD")]
    [InlineData("Item.id", "long", "REF_TYPE")]
    [InlineData("Item.id", "string", "REF_TYPE")]
    [InlineData("Item.id", "bool", "REF_TYPE")]
    [InlineData("Item.id", "float[]", "REF_TYPE")]
    public void UnusedSharedMembersAreBoundWithoutReadingExcel(string target, string type, string code)
    {
        File.WriteAllText(Xml, ItemXml);
        File.WriteAllText(Stack, $"""
            <struct name="Stack">
              <field no="1" name="target" type="{type}" ref="{target}" {(type.EndsWith("[]", StringComparison.Ordinal) ? "maxItems='2'" : "")}/>
            </struct>
            """);
        var failure = Invoke(3, "schema", "validate");
        Assert.Equal(code, failure.GetProperty("code").GetString());
        Assert.Equal(Stack, failure.GetProperty("file").GetString());
        Assert.Equal("L2", failure.GetProperty("location").GetString());
    }

    [Fact]
    public void SelfReferencesUseFinalBatchIndexesAndPreventOrphanDeletes()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <field no="1" name="id" type="ulong"/>
              <field no="2" name="other_id" type="ulong" ref="Item.id" presence="optional"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        const string batch = """
            {"operations":[
              {"op":"add","set":{"id":"1","other_id":"18446744073709551615"}},
              {"op":"add","set":{"id":"18446744073709551615","other_id":"1"}}
            ]}
            """;
        Pipe(batch, 0, "row", "apply", "Item", "--stdin");
        Invoke(0, "validate", "--table", "item");
        var before = Snapshot();
        var error = Error("REF_IN_USE", () => ws.Delete("Item", "1"));
        Assert.Equal("Data!B3", error.Location);
        Assert.Equal("1", error.Actual);
        Unchanged(before);
        Pipe("""
            {"operations":[
              {"op":"delete","key":"1"},
              {"op":"update","key":"18446744073709551615","clear":["other_id"]}
            ]}
            """, 0, "row", "apply", "Item", "--stdin");
        Assert.Single(ws.Read("Item").Rows);
        Assert.Empty(Workspace.Validate(Root).Errors);
    }

    [Fact]
    public void CyclesAndOptionalReferencesKeepZeroDistinctAndCheckReverseEdges()
    {
        var ws = Create("""<field no="2" name="item_id" type="int" ref="Item.id" presence="optional"/>""");
        ws.Add("Shop", new Dictionary<string, string> { ["id"] = "1" });
        ws = Replace("</table>", "<field no='3' name='shop_id' type='int' presence='optional' ref='Shop.id'/></table>");
        ws.Sync("Item", new() { Add = ["shop_id"] }, false);
        ws.Update("Item", "10", new Dictionary<string, string> { ["shop_id"] = "1" });
        var missing = Invoke(3, "row", "update", "Shop", "--key", "1", "--set", "item_id=0");
        Assert.Equal("REF_MISSING", missing.GetProperty("code").GetString());
        Assert.Equal("Data!B2", missing.GetProperty("location").GetString());
        Invoke(0, "row", "update", "Shop", "--key", "1", "--set", "item_id=10");
        Assert.Equal(2, ws.LoadAll().Count);
        Invoke(0, "validate");
        var before = Snapshot();
        foreach (var dryRun in new[] { true, false })
        {
            Assert.Equal(Xlsx, Error("REF_IN_USE", () => ws.Delete("Shop", "1", dryRun)).File);
            Assert.Equal(Shop, Error("REF_IN_USE", () => ws.Delete("Item", "10", dryRun)).File);
            Unchanged(before);
        }
        Invoke(0, "row", "update", "Shop", "--key", "1", "--clear", "item_id");
        Invoke(0, "row", "delete", "Item", "--key", "10");
        Invoke(0, "validate");
    }

    [Fact]
    public void ReferencesInBothLayoutsKeepExactLocationsAndCanBeRepairedTogether()
    {
        File.WriteAllText(Stack, """
            <struct name="Stack">
              <field no="1" name="item_id" type="int" ref="Item.id"/>
              <field no="2" name="count" type="int" default="1"/>
            </struct>
            """);
        var ws = Create("""
            <field no="2" name="cost" type="Stack"/>
            <field no="3" name="ids" type="int[]" maxItems="2" ref="Item.id"/>
            <field no="4" name="items" type="Stack[]" layout="sheet"/>
            <field no="5" name="default_id" type="int" default="10" ref="Item.id"/>
            """);
        var schema = Invoke(0, "schema", "show", "Shop");
        Assert.Equal("Item.id", schema.GetProperty("fields")[2].GetProperty("ref").GetString());
        Assert.Equal("Item.id", Invoke(0, "schema", "types")[0].GetProperty("fields")[0].GetProperty("ref").GetString());
        Invoke(0, "row", "add", "Shop", "--set", "id=1", "--set", "cost.item_id=10",
            "--set", "ids=[10,10]", "--set", "items[0].item_id=10", "--set", "items[1].item_id=10");
        using (var book = new XLWorkbook(Shop))
        {
            var sheet = book.Worksheet("Data");
            sheet.Cell("B2").Value = "030";
            sheet.Cell("E2").Value = 20;
            var details = book.Worksheet("items");
            details.Cell("B2").Value = 1;
            details.Cell("B3").Value = 0;
            details.Cell("C2").Value = 22;
            book.Save();
        }
        var before = Snapshot();
        var errors = Workspace.Validate(Root, int.MaxValue).Errors;
        Assert.All(errors, error => Assert.Equal("REF_MISSING", error.Code));
        Assert.Equal(["Data!B2", "Data!E2", "items!C2"], errors.Select(e => e.Location));
        Assert.Equal(["cost.item_id", "ids[1]", "items[].item_id"], errors.Select(e => e.Field));
        Assert.Equal(["030", "20", "22"], errors.Select(e => e.Actual));
        Assert.Equal(2, Workspace.Validate(Root, 2, "shop").Errors.Count);
        Assert.Single(Invoke(0, "validate", "--table", "Item").EnumerateArray());
        Error("REF_MISSING", () => ws.LoadAll());
        var repairs = errors.Select(e => new CellRepair(e.Location!, e.Actual!, "10")).ToArray();
        Error("REF_MISSING", () => ws.Repair("Shop", repairs[..1]));
        var preview = ws.Repair("Shop", repairs, true);
        Unchanged(before);
        var result = ws.Repair("Shop", repairs, false, preview.Revision);
        Assert.Equal(before[Shop], File.ReadAllBytes(result.Backup!));
        Assert.Empty(Workspace.Validate(Root).Errors);
        Assert.Equal(2, ws.LoadAll().Count);
        Assert.Equal("Data!B2", Error("REF_IN_USE", () => ws.Delete("Item", "10")).Location);

        File.WriteAllText(OtherXml, File.ReadAllText(OtherXml).Replace("default=\"10\"", "default=\"20\""));
        var missing = Assert.Single(Workspace.Validate(Root, 10).Errors);
        Assert.Equal("", missing.Actual);
        Assert.Equal("default_id", missing.Field);
    }

    [Fact]
    public void SelectedValidationReadsOnlyDirectIndexesAndSuppressesUnreliableReferences()
    {
        var ws = Create("""<field no="2" name="item_id" type="int" ref="Item.id"/>""");
        ws.Add("Shop", new Dictionary<string, string> { ["id"] = "1", ["item_id"] = "10" });
        File.WriteAllText(Xml, ItemXml.Replace("unique=\"true\"", "pattern=\"X\" ref=\"Unused.id\""));
        File.WriteAllText(Path.Combine(Root, "Bad.table.xml"), "<notATable/>");
        File.WriteAllText(Rules, "<invalid/>");
        Assert.Equal("Shop", Invoke(0, "validate", "--table", "Shop", "--all-errors")[0].GetProperty("table").GetString());
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet(1).Cell("A2").Value = "invalid";
            book.Save();
        }
        var before = Snapshot();
        Assert.Equal("TYPE_MISMATCH", Assert.Single(Workspace.Validate(Root, 100, "Shop").Errors).Code);
        Assert.DoesNotContain(Workspace.Validate(Root, 100).Errors, e => e.Code == "REF_MISSING");
        Unchanged(before);
        File.WriteAllText(Xlsx, "not a workbook");
        Assert.Equal("XLSX", Assert.Single(Workspace.Validate(Root, 100, "Shop").Errors).Code);
    }

    [Fact]
    public void RevisionsCoverOutgoingIncomingAndSharedDependenciesButExcludeUnrelatedTables()
    {
        File.WriteAllText(Stack, """
            <struct name="Stack"><field no="1" name="item_id" type="int" ref="Item.id"/></struct>
            """);
        var ws = Create("""<field no="2" name="cost" type="Stack"/>""");
        ws.CreateSchema("Other", ".", "id", ["id:int"]);
        ws.CreateWorkbook("Other");
        var initial = ws.Count("Shop", new Dictionary<string, string>()).Revision;
        var itemRevision = ws.Count("Item", new Dictionary<string, string>()).Revision;
        ws.Add("Other", new Dictionary<string, string> { ["id"] = "1" });
        var add = new Dictionary<string, string> { ["id"] = "1", ["cost.item_id"] = "10" };
        Assert.Equal(initial, ws.Add("Shop", add, true, initial).Revision);
        ws.Add("Shop", add, false, initial);
        var before = Snapshot();
        Error("CONFLICT", () => ws.Delete("Item", "10", false, itemRevision));
        Unchanged(before);
        var preview = ws.Delete("Shop", "1", true);
        ws.Update("Item", "10", new Dictionary<string, string> { ["code"] = "B" });
        before = Snapshot();
        Error("CONFLICT", () => ws.Delete("Shop", "1", false, preview.Revision));
        Unchanged(before);
        var otherPreview = ws.Update("Item", "10", new Dictionary<string, string> { ["code"] = "Z" }, true);
        File.WriteAllText(Stack, File.ReadAllText(Stack).Replace("<struct ", "<struct  "));
        before = Snapshot();
        foreach (var current in new[] { ws, new Workspace(Root) })
            Error("CONFLICT", () => current.Update("Item", "10", new Dictionary<string, string> { ["code"] = "Z" },
                false, otherPreview.Revision));
        Unchanged(before);
    }

    [Fact]
    public void InvalidReferencesRejectSyncAtTheOriginalCellAndBlockEvenHiddenExports()
    {
        File.WriteAllText(Path.Combine(Root, "agenttable.yaml"), """
            targets:
              client: {protoOut: proto, jsonOut: data}
              server: {protoOut: proto-s, jsonOut: data-s}
            """);
        var ws = Create("""<field no="2" name="item" type="int" target="server"/>""");
        ws.Add("Shop", new Dictionary<string, string> { ["id"] = "1", ["item"] = "20" });
        Invoke(0, "generate", "--target", "client");
        File.WriteAllText(OtherXml, File.ReadAllText(OtherXml).Replace("target=", "ref=\"Item.id\" target="));
        var before = Snapshot();
        Assert.Equal("REF_MISSING", Invoke(3, "generate", "--target", "client").GetProperty("code").GetString());
        Unchanged(before);
        File.WriteAllText(OtherXml, File.ReadAllText(OtherXml).Replace("name=\"item\"", "name=\"item_id\""));
        before = Snapshot();
        foreach (var preview in new[] { true, false })
        {
            var error = Error("REF_MISSING", () => new Workspace(Root).Sync("Shop",
                new Migration { Rename = new Dictionary<string, string> { ["item"] = "item_id" } }, preview));
            Assert.Equal("Data!B2", error.Location);
            Assert.Equal("item", error.Field);
            Unchanged(before);
        }
    }

    private const string Global = """
        <rules name="Resource">
          <uniqueAcross>
            <field ref="Item.id"/>
            <field ref="Shop.id"/>
          </uniqueAcross>
          <uniqueAcross>
            <field ref="Item.code"/>
            <field ref="Shop.code"/>
          </uniqueAcross>
        </rules>
        """;

    [Fact]
    public void GlobalRulesAreDiscoveredAndCheckedWithoutAddingTablesOrOutputs()
    {
        var ws = Create("""<field no="2" name="code" type="string" unique="true" presence="optional"/>""", Global);
        var nested = Directory.CreateDirectory(Path.Combine(Root, "Rules"));
        var path = Path.Combine(nested.FullName, "Resource.rules.xml");
        File.Move(Rules, path);
        File.WriteAllText(Path.Combine(Root, "~$Bad.rules.xml"), "<bad/>");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "Generated")).FullName, "Bad.rules.xml"), "<bad/>");
        ws = new Workspace(Root);
        var info = Assert.Single(Invoke(0, "schema", "rules").EnumerateArray());
        Assert.Equal("Resource", info.GetProperty("name").GetString());
        Assert.Equal(path, info.GetProperty("xml").GetString());
        var rules = info.GetProperty("rules");
        Assert.Equal("uniqueAcross", rules[1].GetProperty("type").GetString());
        Assert.Equal(["Item.code", "Shop.code"], rules[1].GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(2, Invoke(0, "schema", "list").GetArrayLength());
        ws.Add("Shop", new Dictionary<string, string> { ["id"] = "20", ["code"] = "a" });
        ws.Add("Shop", new Dictionary<string, string> { ["id"] = "21" });
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "11" });
        var output = Path.Combine(Root, "out");
        Assert.Equal(2, Invoke(0, "generate", "--proto-out", output, "--json-out", output).GetArrayLength());
        Assert.False(File.Exists(Path.Combine(output, "Resource.json")));
        var before = Snapshot();
        foreach (var preview in new[] { true, false })
        {
            var failure = Error("DUPLICATE_ACROSS", () =>
                ws.Update("Item", "10", new Dictionary<string, string> { ["code"] = "a" }, preview));
            Assert.Equal(Xlsx, failure.File);
            Assert.Equal("Data!B2", failure.Location);
            Assert.Contains("Shop.code", failure.Message);
            Error("DUPLICATE_ACROSS", () => ws.Add("Shop", new Dictionary<string, string> { ["id"] = "10" }, preview));
            Unchanged(before);
        }

        var delete = ws.Delete("Item", "11", true);
        File.WriteAllText(path, Global.Replace("<rules ", "<rules  "));
        before = Snapshot();
        Error("CONFLICT", () => new Workspace(Root).Delete("Item", "11", false, delete.Revision));
        Unchanged(before);
        using (var book = new XLWorkbook(Shop))
        {
            book.Worksheet("Data").Cell("A2").Value = 10;
            book.Worksheet("Data").Cell("B2").Value = "A";
            book.Save();
        }
        before = Snapshot();
        Invoke(0, "validate", "--table", "Shop");
        var diagnostics = Workspace.Validate(Root, 100).Errors;
        Assert.Equal(["DUPLICATE_ACROSS", "DUPLICATE_ACROSS"], diagnostics.Select(e => e.Code));
        Assert.Equal(["Data!A2", "Data!B2"], diagnostics.Select(e => e.Location));
        Assert.All(diagnostics, e => Assert.Equal(Shop, e.File));
        Assert.Equal("DUPLICATE_ACROSS", Invoke(3, "generate", "--proto-out", output, "--json-out", output)
            .GetProperty("code").GetString());
        Unchanged(before);
        new Workspace(Root).Repair("Shop", [new("Data!A2", "10", "20"), new("Data!B2", "A", "a")]);
        Assert.Empty(Workspace.Validate(Root).Errors);
        File.WriteAllText(Rules, Global);
        Assert.Equal("DUPLICATE_RULES", Invoke(3, "schema", "validate").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("<rules name='Other'/>", "XML")]
    [InlineData("<rules name='Resource'/>", "XML")]
    [InlineData("<rules name='Resource' target='client'/>", "XML")]
    [InlineData("<rules name='Resource'><unique fields='id,name'/></rules>", "XML")]
    [InlineData("<rules name='Resource'><uniqueAcross><field ref='Item.id'/></uniqueAcross></rules>", "XML")]
    [InlineData("<rules name='Resource'><uniqueAcross><field ref='Item.id'/><field ref='Item.id'/></uniqueAcross></rules>", "CONSTRAINT")]
    [InlineData("<rules name='Resource'><uniqueAcross><field ref='Item.id'/><field ref='Shop.id'/></uniqueAcross></rules>", "REF_TYPE")]
    [InlineData("<rules name='Resource'><uniqueAcross><field ref='Item.code'/><field ref='Shop.code'/></uniqueAcross></rules>", "REF_FIELD")]
    [InlineData("<rules name='Resource'><uniqueAcross><field ref='Item.id'/><field ref='A.id'/></uniqueAcross></rules>", "REF_TABLE")]
    public void GlobalSchemaRejectsBadDefinitionsBeforeReadingData(string xml, string code)
    {
        File.WriteAllText(Xml, ItemXml);
        File.WriteAllText(OtherXml, """
            <table name="Shop" index="id">
              <field no="1" name="id" type="long"/>
              <field no="2" name="code" type="string"/>
            </table>
            """);
        File.WriteAllText(Rules, xml);
        var failure = Invoke(3, "schema", "validate");
        Assert.Equal(code, failure.GetProperty("code").GetString());
        Assert.Equal(Rules, failure.GetProperty("file").GetString());
    }

    [Fact]
    public void AFailedReferenceBindingNeverProducesPerCellErrors()
    {
        Create("""<field no="2" name="item_id" type="int" ref="Item.id"/>""");
        Invoke(0, "row", "add", "Shop", "--set", "id=1", "--set", "item_id=10");
        File.WriteAllText(OtherXml, File.ReadAllText(OtherXml).Replace("type=\"int\" ref", "type=\"long\" ref"));
        var failure = Assert.Single(Workspace.Validate(Root, 100).Errors);
        Assert.Equal("REF_TYPE", failure.Code);
        File.WriteAllText(Xml, "<invalid/>");
        Assert.Equal("XML", Assert.Single(Workspace.Validate(Root, 100).Errors).Code);
    }

    [Fact]
    public void RelatedChecksIgnoreUnrelatedFieldsButProtectDefaultedDetailReferences()
    {
        File.WriteAllText(Stack, """
            <struct name="Stack">
              <field no="1" name="item_id" type="int" ref="Item.id" default="10"/>
              <field no="2" name="count" type="int"/>
            </struct>
            """);
        var ws = Create("""
            <field no="2" name="code" type="string" unique="true" presence="optional"/>
            <field no="3" name="items" type="Stack[]" layout="sheet"/>
            <field no="4" name="unrelated" type="int"/>
            """, Global);
        Invoke(0, "row", "add", "Shop", "--set", "id=1", "--set", "items[0].count=3", "--set", "unrelated=7");
        using (var book = new XLWorkbook(Shop))
        {
            book.Worksheet("Data").Cell("C2").Value = "invalid";
            book.Save();
        }
        var before = Snapshot();
        var error = Error("REF_IN_USE", () => ws.Delete("Item", "10"));
        Assert.Equal("items!C2", error.Location);
        Assert.Equal("", error.Actual);
        Error("DUPLICATE_ACROSS", () => ws.Add("Item", new Dictionary<string, string> { ["id"] = "1" }));
        Unchanged(before);
        var add = new Dictionary<string, string> { ["id"] = "2" };
        var revision = ws.Add("Item", add, true).Revision;
        ws.Add("Item", add, false, revision);
        Assert.Equal(before[Shop], File.ReadAllBytes(Shop));
        Assert.Equal("TYPE_MISMATCH", Assert.Single(Workspace.Validate(Root).Errors).Code);
    }

    [Fact]
    public void RelayoutReportsTheOldSheetWhenTheReferenceIsInvalid()
    {
        Create("""<field no="2" name="items" type="int[]" layout="sheet" ref="Item.id"/>""");
        Invoke(0, "row", "add", "Shop", "--set", "id=1", "--set", "items=[10]");
        using (var book = new XLWorkbook(Shop))
        {
            book.Worksheet("items").Cell("C2").Value = 404;
            book.Save();
        }
        File.WriteAllText(OtherXml, File.ReadAllText(OtherXml).Replace("layout=\"sheet\"", "maxItems=\"2\""));
        var before = Snapshot();
        foreach (var preview in new[] { true, false })
        {
            var error = Error("REF_MISSING", () =>
                new Workspace(Root).Sync("Shop", new Migration { Relayout = ["items"] }, preview));
            Assert.Equal("items!C2", error.Location);
            Assert.Equal("items[]", error.Field);
            Unchanged(before);
        }
    }

    [Fact]
    public void SameLengthPeerChangeBlocksConditionalEditsAndInFlightPublication()
    {
        var ws = Create("""<field no="2" name="item_id" type="int" ref="Item.id"/>""");
        var add = new Dictionary<string, string> { ["id"] = "1", ["item_id"] = "10" };
        var preview = ws.Add("Shop", add, true);
        var xml = new SchemaXml();
        var schema = xml.Load(OtherXml);
        var snapshot = xml.Snapshot(OtherXml, schema, [(Xml, xml.Load(Xml), Xlsx)]);
        using var stale = new Workbook(Shop, schema, snapshot, preview.Revision);

        var bytes = File.ReadAllBytes(Xlsx);
        bytes[^1] ^= 1;
        File.WriteAllBytes(Xlsx, bytes);
        var before = Snapshot();
        Error("CONFLICT", () => new Workspace(Root).Add("Shop", add, false, preview.Revision));
        Error("CONFLICT", () => stale.Save(Path.Combine(Root, ".agenttable", "backups")));
        Unchanged(before);
    }

    [Fact]
    public void RekeyChecksIncomingValuesBeforeAnyWorkbookReplacement()
    {
        var ws = Create("""<field no="2" name="item_id" type="int" ref="Item.id"/>""");
        ws.Add("Shop", new Dictionary<string, string> { ["id"] = "1", ["item_id"] = "10" });
        File.WriteAllText(Xml, ItemXml.Replace("index=\"id\"", "index=\"new_id\"").Replace("</table>",
            "<field no='3' name='new_id' type='int'/></table>"));
        File.WriteAllText(OtherXml, File.ReadAllText(OtherXml).Replace("Item.id", "Item.new_id"));
        ws = new Workspace(Root);
        var before = Snapshot();
        static Migration Rekey(string fill) => new()
        {
            Rekey = true, Add = ["new_id"], Fill = new Dictionary<string, string> { ["new_id"] = fill }
        };
        foreach (var preview in new[] { true, false })
        {
            var error = Error("REF_IN_USE", () => ws.Sync("Item", Rekey("11"), preview));
            Assert.Equal(Shop, error.File);
            Assert.Equal("Data!B2", error.Location);
            Unchanged(before);
        }
        var plan = ws.Sync("Item", Rekey("10"), true);
        Unchanged(before);
        var applied = ws.Sync("Item", Rekey("10"), false, plan.Revision);
        Assert.Equal(before[Xlsx], File.ReadAllBytes(applied.Backup!));
        Assert.Equal(before[Shop], File.ReadAllBytes(Shop));
        Assert.Empty(Workspace.Validate(Root).Errors);
    }
}
