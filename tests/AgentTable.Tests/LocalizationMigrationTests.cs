using AgentTable.Application;
using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed partial class LocalizationTests
{
    [Fact]
    public void IsolatedMappingPreservesOriginalTextsPhysicalBlanksAndDialogueIdentity()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id" display="title">
              <field no="1" name="id" type="int"/>
              <field no="2" name="title" type="string" default="Lost"/>
              <field no="3" name="description" type="string" presence="optional"/>
              <field no="4" name="lines" type="string[]" layout="sheet"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string>
        {
            ["id"] = "42", ["lines[0]"] = "'001", ["lines[1]"] = "= Exit "
        });
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet("Data").Row(2).InsertRowsAbove(1);
            book.Worksheet("lines").Cell("B2").Value = 1;
            book.Worksheet("lines").Cell("B3").Value = 0;
            book.Save();
        }
        var original = ws.Get("Item", "42", true);
        var baseline = Snapshot();
        var copy = Directory.CreateTempSubdirectory("agenttable-migration-");
        try
        {
            var work = copy.FullName;
            foreach (var path in new[] { Xml, Xlsx }) File.Copy(path, Path.Combine(work, Path.GetFileName(path)));
            File.WriteAllText(Path.Combine(work, "Language.table.xml"), SourceXml.Replace(" target=\"client\"", ""));
            File.WriteAllText(Path.Combine(work, "Chinese.table.xml"), TranslationXml);
            var pilot = new Workspace(work);
            pilot.CreateWorkbook("Language");
            pilot.CreateWorkbook("Chinese");
            Dictionary<string, string> reviewed = new()
            {
                ["title.lost"] = "Lost", ["guard.intro"] = "= Exit ", ["guard.exit"] = "'001"
            };
            RowEdit[] source = reviewed.Select(p => new RowEdit.Add(new Dictionary<string, string>
                { ["key"] = p.Key, ["source"] = p.Value })).ToArray();
            var planned = pilot.Apply("Language", source, true);
            pilot.Apply("Language", source, false, planned.Revision);

            var (row, revision) = pilot.GetWithRevision("Item", "42", true);
            Assert.True(ValueAssembler.Equal(original.Values, row.Values));
            Assert.Equal(["title"], row.Defaulted);
            Assert.Equal([reviewed["guard.intro"], reviewed["guard.exit"]], (object[])row.Values["lines"]);
            RowEdit[] updates = [new RowEdit.Update("42", new Dictionary<string, string>
                { ["lines[0]"] = "guard.intro", ["lines[1]"] = "guard.exit" })];
            var preview = pilot.Apply("Item", updates, true, revision);
            pilot.Apply("Item", updates, false, preview.Revision);
            var owner = new SchemaOwner("Item");
            SchemaEdit[] bind = [
                new FieldEdit(SchemaAction.Rename, owner, "title", To: "title_key"),
                new FieldEdit(SchemaAction.Update, owner, "title", new Dictionary<string, string>
                    { ["ref"] = "Language.key", ["default"] = "title.lost", ["sourceMaxLength"] = "8" }),
                new FieldEdit(SchemaAction.Update, owner, "lines", new Dictionary<string, string> { ["ref"] = "Language.key" })
            ];
            var plan = Workspace.EditSchema(work, bind, true);
            Assert.Contains(plan.Exports.Single().Changes, d => d.After?.Name == "lines" &&
                d.After.LocalizedKey == "Language.key" && d.After.ProtoType == d.Before?.ProtoType);
            Workspace.EditSchema(work, bind, false, plan.PlanRevision);
            pilot = new Workspace(work);
            Assert.Equal(2, pilot.Find("Item").Schema.GetField("title_key").No);
            var resolved = pilot.ResolveRows("Item", "42", new Dictionary<string, string>(), [], true, [], 0, 1, null, null).Rows.Single();
            Assert.Equal(original.SourceRow, resolved.Row.SourceRow);
            Assert.Equal(["title_key"], resolved.Row.Defaulted);
            Assert.False(resolved.Row.Values.ContainsKey("description"));
            Assert.Equal(original.Values["title"], resolved.Resolved["title_key"].Source);
            Assert.Equal(((object[])original.Values["lines"])[0], resolved.Resolved["lines[0]"].Source);
            Assert.Equal(((object[])original.Values["lines"])[1], resolved.Resolved["lines[1]"].Source);
            Assert.Equal("lines!C3", pilot.References("Language", "guard.intro").Rows.Single().Location);
            Assert.Equal("lines!C2", pilot.References("Language", "guard.exit").Rows.Single().Location);
            using var saved = new XLWorkbook(pilot.Find("Item").Xlsx);
            Assert.True(saved.Worksheet("Data").Cell("B3").IsEmpty());
            Assert.Empty(Workspace.Validate(work, 10).Errors);
            Assert.Equal(3, pilot.TextStatus().Locales.Single().Missing);
            Unchanged(baseline);
        }
        finally { copy.Delete(true); }
    }
}
