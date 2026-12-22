using System.Text.Json;
using AgentTable.Application;
using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class SchemaChangeTests : CliWorkspace
{
    private static readonly SchemaOwner Item = new("Item");
    private static readonly SchemaOwner Stack = new(null, "Stack");

    private SchemaChangeResult Apply(params SchemaEdit[] edits)
    {
        var before = Snapshot();
        var preview = Workspace.EditSchema(Root, edits, true);
        Assert.Null(preview.Backup);
        Unchanged(before);
        var result = Workspace.EditSchema(Root, edits, false, preview.PlanRevision);
        Assert.NotNull(result.Backup);
        Assert.Equal(JsonSerializer.Serialize(preview), JsonSerializer.Serialize(result with { Backup = null }));
        foreach (var file in preview.Files.Where(f => f.Action is "delete" or "replace"))
            Assert.Equal(before[file.Path], File.ReadAllBytes(Path.Combine(result.Backup!.Directory,
                Path.GetRelativePath(Root, file.Path))));
        Assert.Empty(Directory.GetFiles(Root, "*.tmp", SearchOption.AllDirectories));
        return result;
    }

    private TableError Reject(string code, params SchemaEdit[] edits)
    {
        var before = Snapshot();
        var error = Error(code, () => Workspace.EditSchema(Root, edits, true));
        Unchanged(before);
        return error;
    }

    [Fact]
    public void JointSchemaAndWorkbookEditBindsActionsAndRestoresExactly()
    {
        Seed();
        var before = Snapshot();
        var quantity = new FieldEdit(SchemaAction.Add, Item, "quantity",
            new Dictionary<string, string> { ["min"] = "1", ["type"] = "int" }, Fill: "7");
        var edits = new SchemaEdit[]
        {
            quantity,
            new FieldEdit(SchemaAction.Drop, Item, "can_sell"),
            new FieldEdit(SchemaAction.Rename, Item, "price", To: "sell_price"),
            new FieldEdit(SchemaAction.Update, Item, "price", new Dictionary<string, string> { ["type"] = "long" },
                Convert: true)
        };
        var revision = Workspace.EditSchema(Root, edits, true).PlanRevision;
        Error("ARGUMENT", () => Workspace.EditSchema(Root, edits, false));
        Error("CONFLICT", () => Workspace.EditSchema(Root, [quantity with { Fill = "8" }, .. edits[1..]], false, revision));
        Unchanged(before);
        var report = Apply(edits);
        Assert.Equal(revision, report.PlanRevision);
        var table = Assert.Single(report.Tables);
        Assert.Equal(1, table.Impact!.ConvertedCells);
        Assert.Equal(1, table.Impact.FilledCells);
        Assert.Equal(["can_sell"], table.Impact.DroppedColumns);
        var export = Assert.Single(report.Exports).Changes.Single(d => d.After?.Name == "sell_price");
        Assert.Equal("sellPrice", export.After!.JsonName);
        Assert.Equal("decimalString", export.After.JsonType);
        Assert.Equal("int64", export.After.ProtoType);
        var current = new Workspace(Root);
        Assert.Equal(new Reserved(4, "can_sell"), Assert.Single(current.Find("Item").Schema.Reserved));
        Assert.Equal(7, current.Get("Item", "1").Values["quantity"]);
        Assert.Equal(100L, current.Get("Item", "1").Values["sell_price"]);
        var saved = Snapshot();
        var undo = Workspace.RestoreSchema(Root, report.Backup!.Id, true);
        Unchanged(saved);
        var restored = Workspace.RestoreSchema(Root, report.Backup.Id, false, undo.PlanRevision);
        Assert.NotNull(restored.Backup);
        Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(f.Key)));
    }

    [Fact]
    public void RuleAndDefaultChangesValidateValuesAndLeavePhysicalBlanksAlone()
    {
        var workspace = Seed();
        workspace.Add("Item", new Dictionary<string, string> { ["id"] = "2", ["name"] = "Second" });
        workspace.Add("Item", new Dictionary<string, string> { ["id"] = "3", ["name"] = "Third", ["price"] = "0" });
        var bytes = File.ReadAllBytes(Xlsx);
        var update = new FieldEdit(SchemaAction.Update, Item, "price", new Dictionary<string, string> { ["max"] = "99" });
        Assert.Equal("Data!C2", Reject("RANGE", update).Location);
        Reject("ROW_COUNT", new RuleEdit(SchemaAction.Add, "Item", false, "rowCount", new Dictionary<string, string>
            { ["min"] = "4" }));
        var result = Apply(update with { Set = new Dictionary<string, string> { ["default"] = "20" } });
        var table = Assert.Single(result.Tables);
        Assert.Null(table.Plan);
        Assert.Equal(1, table.Values!.ChangedDefaults);
        Assert.Equal(1, table.Values.ChangedRows);
        Assert.Equal(3, Assert.Single(table.Values.Examples).SourceRow);
        Assert.Equal(bytes, File.ReadAllBytes(Xlsx));
        Assert.Equal(20, new Workspace(Root).Get("Item", "2").Values["price"]);
        Assert.Equal(0, new Workspace(Root).Get("Item", "3").Values["price"]);
        Assert.Equal("read", result.Files.Single(f => f.Path == Xlsx).Action);
        Assert.False(File.Exists(Path.Combine(result.Backup!.Directory, "Item.xlsx")));
    }

    [Fact]
    public void InputVersionCoversDiscoveryYamlXmlAndWorkbookBytes()
    {
        Seed();
        var yaml = Path.Combine(Root, "agenttable.yaml");
        File.WriteAllText(yaml, "package: test.one");
        var extra = Path.Combine(Root, "Extra.enum.xml");
        SchemaEdit[] edits = [new FieldEdit(SchemaAction.Rename, Item, "price", To: "cost")];
        var revision = Workspace.EditSchema(Root, edits, true).PlanRevision;
        foreach (var path in new[] { yaml, Xml, Xlsx, extra })
        {
            var original = File.Exists(path) ? File.ReadAllBytes(path) : null;
            var changed = original?.ToArray() ?? [1, 2];
            changed[^1]++;
            File.WriteAllBytes(path, changed);
            var bytes = Snapshot();
            Error("CONFLICT", () => Workspace.EditSchema(Root, edits, false, revision));
            Unchanged(bytes);
            if (original == null) File.Delete(path);
            else File.WriteAllBytes(path, original);
        }
    }

    private Workspace RelatedTables()
    {
        File.WriteAllText(Path.Combine(Root, "Stack.struct.xml"), """
            <struct name="Stack">
              <field no="1" name="item_id" type="int" ref="Item.id"/>
              <field no="2" name="count" type="int" default="1"/>
            </struct>
            """);
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <field no="1" name="id" type="int"/>
              <field no="2" name="cost" type="Stack"/>
            </table>
            """);
        File.WriteAllText(Path.Combine(Root, "Shop.table.xml"), """
            <table name="Shop" index="id">
              <field no="1" name="id" type="int"/>
              <field no="2" name="items" type="Stack[]" maxItems="2" uniqueBy="item_id"/>
              <field no="3" name="drops" type="Stack[]" layout="sheet"/>
            </table>
            """);
        File.WriteAllText(Path.Combine(Root, "Resource.rules.xml"), """
            <rules name="Resource"><uniqueAcross><field ref="Item.id"/><field ref="Shop.id"/></uniqueAcross></rules>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.CreateWorkbook("Shop");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["cost.item_id"] = "1" });
        ws.Add("Shop", new Dictionary<string, string>
        {
            ["id"] = "2", ["items[0].item_id"] = "1", ["drops[0].item_id"] = "1", ["drops[0].count"] = "5"
        });
        return ws;
    }

    [Fact]
    public void SharedTypeChangesAcrossGlobalPeersSeeAllFinalCandidates()
    {
        RelatedTables();
        var refs = Workspace.SchemaReferences(Root, "Stack");
        Assert.Equal(["cost", "items[0]", "items[1]", "drops[]"], refs.Uses.Select(u => u.Path));
        Assert.Equal(4, Workspace.SchemaReferences(Root, "Stack", member: "count").Uses.Length);
        var result = Apply(
            new FieldEdit(SchemaAction.Rename, Stack, "item_id", To: "item_key"),
            new FieldEdit(SchemaAction.Rename, Item, "id", To: "key"),
            new FieldEdit(SchemaAction.Add, Stack, "bonus", new Dictionary<string, string> { ["type"] = "int" }, Fill: "7"));
        Assert.Equal(2, result.Tables.Count(t => t.Impact != null));
        Assert.Equal(3, result.Tables.Sum(t => t.Impact!.FilledCells));
        Assert.Equal(0, result.Tables.Sum(t => t.Values!.AddedElements));
        var ws = new Workspace(Root);
        Assert.Equal("Item.key", ws.Rules.Single().Rules.Single().Fields.First().ToString());
        var shop = ws.Read("Shop");
        Assert.Equal("item_key", shop.Schema.GetField("items").UniqueBy!.Names.Single());
        Assert.Single(Assert.IsType<object[]>(shop.Rows.Single().Values["items"]));
        Assert.Equal(7, Assignments.Selector(shop.Schema, "drops[0].bonus")(shop.Rows.Single()));
        Assert.Empty(Workspace.Validate(Root, 20).Errors);
    }

    [Fact]
    public void RejectedSharedChangesKeepOriginalDetailCoordinatesAndLockProtectsWholeGroup()
    {
        RelatedTables();
        var failure = Reject("RANGE", new FieldEdit(SchemaAction.Rename, Stack, "count", To: "amount"),
            new FieldEdit(SchemaAction.Update, Stack, "count", new Dictionary<string, string> { ["max"] = "4" }));
        Assert.Equal("drops!D2", failure.Location);
        Assert.Equal("drops[].count", failure.Field);
        File.WriteAllText(Path.Combine(Root, "~$Shop.xlsx"), "locked");
        var before = Snapshot();
        SchemaEdit[] edits = [new TypeEdit(SchemaAction.Rename, Stack, To: "Reward")];
        var plan = Workspace.EditSchema(Root, edits, true);
        Error("BUSY", () => Workspace.EditSchema(Root, edits, false, plan.PlanRevision));
        Unchanged(before);
    }

    [Fact]
    public void RejectUntrackedOrAlreadyOutOfSyncWorkbooks()
    {
        Seed();
        var edit = new FieldEdit(SchemaAction.Rename, Item, "price", To: "cost");
        var other = Replace("</table>", "<field no='5' name='missing' type='string'/></table>");
        Assert.True(other.Diff("Item").NeedsSync);
        Reject("SYNC_REQUIRED", edit);
        Replace("<field no='5' name='missing' type='string'/>", "");
        using (var book = new XLWorkbook(Xlsx))
        {
            foreach (var name in book.CustomProperties.Select(p => p.Name).ToArray()) book.CustomProperties.Delete(name);
            book.Save();
        }
        Reject("MIGRATION", edit);
    }
}
