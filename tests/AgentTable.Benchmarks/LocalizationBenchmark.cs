using AgentTable.Application;
using AgentTable.Core;
using ClosedXML.Excel;
using System.Text.Json;

internal static class LocalizationBenchmark
{
    internal static void Run(string directory, int rows, int repeats,
        Func<string, int, string[], int?, JsonElement> measure)
    {
        File.WriteAllText(Path.Combine(directory, "agenttable.yaml"), """
            localization:
              locales:
                de: {enabled: true}
                es: {enabled: true}
                zh-Hans: {enabled: true}
            """);
        File.WriteAllText(Path.Combine(directory, "Language.table.xml"), """
            <table name="Language" index="key" kind="localizationSource" locale="en" display="source">
              <field no="1" name="key" type="string"/>
              <field no="2" name="source" type="string"/>
              <field no="3" name="context" type="string" presence="optional"/>
              <field no="4" name="standalone" type="bool" presence="optional"/>
            </table>
            """);
        File.WriteAllText(Path.Combine(directory, "Quest.table.xml"), """
            <table name="Quest" index="id">
              <field no="1" name="id" type="int"/>
              <field no="2" name="title" type="string" ref="Language.key"/>
              <field no="3" name="lines" type="string[]" maxItems="2" ref="Language.key"/>
            </table>
            """);
        string[] locales = ["de", "es", "zh-Hans"];
        for (int i = 0; i < locales.Length; i++)
            File.WriteAllText(Path.Combine(directory, $"Text{i}.table.xml"), $"""
                <table name="Text{i}" index="key" kind="localizationTranslation" locale="{locales[i]}">
                  <field no="1" name="key" type="string" ref="Language.key"/>
                  <field no="2" name="text" type="string"/>
                  <field no="3" name="source_revision" type="string" presence="optional"/>
                  <field no="4" name="confirmation" type="string" presence="optional"/>
                </table>
                """);
        var workspace = new Workspace(directory);
        foreach (var table in workspace.Tables) workspace.CreateWorkbook(table.Schema.Name);
        var range = Enumerable.Range(0, rows);
        workspace.Apply("Language", range.Select(i => new RowEdit.Add(new Dictionary<string, string>
        {
            ["key"] = $"message.{i}", ["source"] = $"Source {i} {{count}}"
        })).ToArray());
        workspace.Apply("Quest", range.Select(i => new RowEdit.Add(new Dictionary<string, string>
        {
            ["id"] = i.ToString(), ["title"] = $"message.{i}", ["lines[0]"] = $"message.{i % 10}", ["lines[1]"] = "message.1"
        })).ToArray());
        var entries = workspace.TextList("de", limit: rows).Rows;
        foreach (var locale in locales)
        {
            var edits = entries.Select(e => new TextEdit("add", e.Key, e.SourceRevision, null, $"{locale} {e.Key} {{count}}")).ToArray();
            var plan = workspace.ApplyText(locale, edits, true);
            workspace.ApplyText(locale, edits, false, plan.Revision);
        }

        var path = workspace.Find("Text0").Xlsx;
        using (var book = new XLWorkbook(path))
        {
            book.Worksheet("Data").Range("D2:D101").Clear(XLClearOptions.Contents);
            book.Save();
        }
        var original = File.ReadAllBytes(path);
        var list = workspace.TextList("de");
        var operations = list.Rows.Select(e => new { op = "confirm", key = e.Key, sourceRevision = e.SourceRevision, expect = e.Text });
        var batch = Path.Combine(Path.GetDirectoryName(directory)!, "confirm.json");
        File.WriteAllText(batch, JsonSerializer.Serialize(new { operations }));
        for (int run = 1; run <= repeats; run++)
        {
            foreach (var size in new[] { 10, rows })
            {
                var page = measure($"resolve{size}", run,
                    ["row", "list", "Quest", "--resolve", "--locale", "zh-Hans", "--limit", size.ToString()], 3);
                if (page.GetProperty("rows").GetArrayLength() != size ||
                    page.GetProperty("rows")[0].GetProperty("resolved").GetPropertyCount() != 3)
                    throw new InvalidDataException("Unexpected resolved rows.");
            }
            var status = measure("status", run, ["text", "status"], 4);
            if (status.GetProperty("locales")[0].GetProperty("unconfirmed").GetInt32() != 100)
                throw new InvalidDataException("Unexpected translation progress.");
            var saved = measure("confirm100", run,
                ["text", "apply", "--locale", "de", "--file", batch, "--if-match", list.Revision], 2);
            if (saved.GetProperty("impact").GetProperty("confirmed").GetInt32() != 100 ||
                !File.ReadAllBytes(saved.GetProperty("backup").GetString()!).SequenceEqual(original))
                throw new InvalidDataException("Unexpected confirmation or backup.");
            var generated = measure("generate", run, ["generate", "--proto-out", "protocol", "--json-out", "data"], 5);
            if (generated.GetArrayLength() != 5 || generated.EnumerateArray().Any(f => f.GetProperty("rows").GetInt32() != rows))
                throw new InvalidDataException("Unexpected localized generation.");
            File.WriteAllBytes(path, original);
        }
    }
}
