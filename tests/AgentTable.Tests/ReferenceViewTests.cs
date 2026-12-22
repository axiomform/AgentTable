using AgentTable.Application;
using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed partial class LocalizationTests
{
    private Workspace Quest(string itemType = "uint")
    {
        File.WriteAllText(Path.Combine(Root, "Reward.struct.xml"), $"""
            <struct name="Reward">
              <field no="1" name="item_id" type="{itemType}" ref="Item.id" default="42"/>
              <field no="2" name="count" type="int"/>
            </struct>
            """);
        File.WriteAllText(Path.Combine(Root, "Quest.table.xml"), """
            <table name="Quest" index="id">
              <field no="1" name="id" type="ulong"/>
              <field no="2" name="rewards" type="Reward[]" layout="sheet"/>
              <field no="3" name="costs" type="Reward[]" maxItems="2"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Quest");
        ws.Add("Quest", new Dictionary<string, string>
        {
            ["id"] = "18446744073709551615", ["costs[0].count"] = "7",
            ["rewards"] = """[{"count":5},{"item_id":42,"count":2}]"""
        });
        using var book = new XLWorkbook(Path.Combine(Root, "Quest.xlsx"));
        var sheet = book.Worksheet("rewards");
        sheet.Cell("B2").Value = 1;
        sheet.Cell("B3").Value = 0;
        book.Save();
        return ws;
    }

    [Fact]
    public void ViewsKeepOneHopRevisionAndRecoverPhysicalOrderForDefaultedReferences()
    {
        Pilot();
        var ws = Quest();
        string[] query = ["row", "list", "Quest", "--with-source", "--resolve", "--locale", Locale, "--select", "rewards"];
        var before = Snapshot();
        var page = Invoke(0, query);
        var row = page.GetProperty("rows")[0];
        var resolved = row.GetProperty("resolved");
        Assert.Equal(2, resolved.GetPropertyCount());
        var first = resolved.GetProperty("rewards[0].item_id");
        Assert.Equal(Key, first.GetProperty("textKey").GetString());
        Assert.Equal("Wolf Fang", first.GetProperty("source").GetString());
        Assert.Equal("Missing", first.GetProperty("translations").GetProperty(Locale).GetProperty("status").GetString());
        Assert.Null(first.GetProperty("translations").GetProperty(Locale).GetProperty("text").GetString());
        var revision = page.GetProperty("revision").GetString()!;
        var token = page.GetProperty("viewRevision").GetString()!;
        Invoke(0, [..query, "--offset", "1", "--limit", "2", "--if-view-match", token]);
        Invoke(3, [..query, "--select", "id", "--if-view-match", token]);
        var refs = Invoke(0, "row", "refs", "Item", "--key", "42");
        Assert.Single(refs.GetProperty("defaults").EnumerateArray());
        var uses = refs.GetProperty("rows");
        Assert.Equal(3, uses.GetArrayLength());
        Assert.Equal("18446744073709551615", uses[0].GetProperty("key").GetString());
        Assert.Equal("costs[0].item_id", uses[0].GetProperty("path").GetString());
        Assert.Equal("rewards[1].item_id", uses[1].GetProperty("path").GetString());
        Assert.Equal("rewards!C2", uses[1].GetProperty("location").GetString());
        Assert.True(uses[1].GetProperty("defaulted").GetBoolean());
        Unchanged(before);
        Translate(ws, new TextEdit("add", Key, Revision, null, "狼牙"));
        Assert.Equal("CONFLICT", Invoke(3, [..query, "--if-view-match", token]).GetProperty("code").GetString());
        Invoke(0, "row", "list", "Quest", "--if-match", revision);
        var item = Invoke(0, "row", "get", "Item", "--key", "42", "--resolve", "--locale", "en", "--locale", Locale);
        var reference = Assert.Single(item.GetProperty("resolved").EnumerateObject()).Value;
        Assert.Equal("狼牙", reference.GetProperty("translations").GetProperty(Locale).GetProperty("text").GetString());
        Assert.False(item.TryGetProperty("sourceRow", out _));
        Invoke(2, "row", "list", "Item", "--locale", Locale);
        Invoke(3, "row", "list", "Item", "--resolve", "--locale", Locale, "--locale", Locale);
        Assert.Equal(["translation", "business"], ws.References("Language", Key).Rows.Select(c => c.Kind));
    }

    [Fact]
    public void ReviewCopyKeepsDetailLinksAndNeverEvaluatesText()
    {
        Pilot();
        var ws = Quest();
        Translate(ws, new TextEdit("add", Key, Revision, null, "=1+1"));
        var before = Snapshot();
        var folder = Directory.CreateTempSubdirectory("agenttable-review-");
        try
        {
            Error("OUTPUT", () => ws.Preview("Quest", Locale, Root));
            var output = Invoke(0, "xlsx", "preview", "Quest", "--locale", Locale, "--out", folder.FullName);
            using var copy = new XLWorkbook(output.GetProperty("path").GetString()!);
            var sheet = copy.Worksheet("rewards");
            Assert.Empty(copy.CustomProperties);
            Assert.Equal(1, sheet.Cell("B2").GetValue<int>());
            Assert.True(sheet.Cell("C2").IsEmpty());
            Assert.Equal("Wolf Fang", sheet.Cell("D2").GetString());
            Assert.False(sheet.Cell("E2").HasFormula);
            Assert.Equal("=1+1", sheet.Cell("E2").GetString());
            Assert.Equal("Current", sheet.Cell("F2").GetString());
            Assert.Equal(5, sheet.Cell("G2").GetValue<int>());
            Error("EXISTS", () => ws.Preview("Quest", Locale, folder.FullName));
            Unchanged(before);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void OrdinaryDisplaysAreBoundAndRenamedWithoutCatalogs()
    {
        var seeded = Seed();
        seeded.Add("Item", new Dictionary<string, string> { ["id"] = "42", ["name"] = "Café #42" });
        Replace("index=\"id\"", "index=\"id\" display=\"name\"");
        Quest("int");
        var usage = Workspace.SchemaReferences(Root, "Item", member: "name");
        Assert.Equal("display", Assert.Single(usage.References).Attribute);
        var edits = new SchemaEdit[] { new FieldEdit(SchemaAction.Rename, new("Item"), "name", To: "label") };
        var plan = Workspace.EditSchema(Root, edits, true);
        var saved = Workspace.EditSchema(Root, edits, false, plan.PlanRevision);
        Assert.Equal("label", new Workspace(Root).Find("Item").Schema.Display);
        var result = Invoke(0, "row", "get", "Quest", "--key", "18446744073709551615", "--resolve", "--select", "rewards[1]");
        Assert.Equal("Café #42", result.GetProperty("resolved").GetProperty("rewards[1].item_id").GetProperty("display").GetString());
        Error("DISPLAY", () => Workspace.EditSchema(Root, [new FieldEdit(SchemaAction.Drop, new("Item"), "label")], true));
        const string unset = """{"operations":[{"op":"table.update","table":"Item","unset":["display"]}]}""";
        Pipe(unset, 0, "schema", "apply", "--stdin", "--dry-run");
        var restore = Workspace.RestoreSchema(Root, saved.Backup!.Id, true);
        Workspace.RestoreSchema(Root, saved.Backup.Id, false, restore.PlanRevision);
        Assert.Equal("name", new Workspace(Root).Find("Item").Schema.Display);
    }

    [Fact]
    public void EmptyIncomingUsesAndPolicyBytesParticipateInViewRevisions()
    {
        var ws = Pilot();
        var unused = ws.References("Language", "unused");
        Assert.Empty(unused.Rows);
        ws.Update("Item", "42", new Dictionary<string, string> { ["extra"] = "unused" });
        Error("CONFLICT", () => ws.References("Language", "unused", ifViewMatch: unused.ViewRevision));
        var query = new[] { "row", "list", "Item", "--resolve", "--where", "id=42" };
        var view = Invoke(0, query);
        var token = view.GetProperty("viewRevision").GetString()!;
        Invoke(0, "row", "list", "Item", "--resolve", "--where", "id=042", "--if-view-match", token);
        File.AppendAllText(Yaml, "\n# policy revision\n");
        Assert.Equal("CONFLICT", Invoke(3, [.. query, "--if-view-match", token]).GetProperty("code").GetString());
        Invoke(0, "row", "list", "Item", "--if-match", view.GetProperty("revision").GetString()!);
        Cell(Xlsx, "B2", "invalid");
        var missing = Invoke(3, "row", "list", "Item", "--resolve");
        Assert.Equal("REF_MISSING", missing.GetProperty("code").GetString());
        Assert.Equal("Data!B2", missing.GetProperty("location").GetString());
    }
}
