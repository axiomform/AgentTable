using AgentTable.Application;
using AgentTable.Core;
using ClosedXML.Excel;
using System.Text.Json;

namespace AgentTable.Tests;

public sealed partial class LocalizationTests : CliWorkspace
{
    private const string Key = "item.wolf_fang.name";
    private const string Revision = "ed822643355cf269cd7a6276a2bd48a3b399503a26bdfd9652b3ad878e4b1142";
    private const string Confirmation = "a2256ebb1dc9ff6a561ff4d44a8250824bee25a1fbbc4ee0d255caf60bee4a58";
    private const string Locale = "zh-Hans";
    private string Yaml => Path.Combine(Root, "agenttable.yaml");
    private string Chinese => Path.Combine(Root, "Chinese.xlsx");
    private string Source => Path.Combine(Root, "Language.xlsx");
    private const string SourceXml = """
        <table name="Language" index="key" kind="localizationSource" locale="en" display="source">
          <field no="1" name="key" type="string"/>
          <field no="2" name="source" type="string"/>
          <field no="3" name="context" type="string" presence="optional"/>
          <field no="4" name="standalone" type="bool" presence="optional" target="client"/>
        </table>
        """;
    private const string TranslationXml = """
        <table name="Chinese" index="key" kind="localizationTranslation" locale="zh-Hans">
          <field no="1" name="key" type="string" ref="Language.key"/>
          <field no="2" name="text" type="string"/>
          <field no="3" name="source_revision" type="string" presence="optional"/>
          <field no="4" name="confirmation" type="string" presence="optional"/>
          <field no="5" name="notes" type="string" presence="optional"/>
        </table>
        """;
    private const string Policy = """
        package: game.config
        options:
          csharp_namespace: Game.Config
        localization:
          locales:
            zh-Hans: {enabled: "true"}
        targets:
          client: {protoOut: Client/Proto, jsonOut: Client/Data, localization: all}
          server: {protoOut: Server/Proto, jsonOut: Server/Data, localization: none}
        """;

    private Workspace Pilot()
    {
        File.WriteAllText(Yaml, Policy);
        File.WriteAllText(Path.Combine(Root, "Language.table.xml"), SourceXml);
        File.WriteAllText(Path.Combine(Root, "Chinese.table.xml"), TranslationXml);
        File.WriteAllText(Xml, """
            <table name="Item" index="id" display="name_key">
              <field no="1" name="id" type="uint"/>
              <field no="4" name="name_key" type="string" ref="Language.key" target="client" sourceMaxLength="10"/>
              <field no="5" name="extra" type="string" ref="Language.key" target="client" presence="optional"/>
            </table>
            """);
        var ws = new Workspace(Root);
        foreach (var table in ws.Tables) ws.CreateWorkbook(table.Schema.Name);
        ws.Apply("Language", [
            new RowEdit.Add(new Dictionary<string, string> { ["key"] = Key, ["source"] = "Wolf Fang", ["context"] = "Material name" }),
            new RowEdit.Add(new Dictionary<string, string> { ["key"] = "ui.notice", ["source"] = "Got {item} ×{count} {{ok}}", ["standalone"] = "true" }),
            new RowEdit.Add(new Dictionary<string, string> { ["key"] = "unused", ["source"] = "Draft" })
        ]);
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "42", ["name_key"] = Key });
        return ws;
    }

    private static TextWrite Translate(Workspace ws, params TextEdit[] edits)
    {
        var preview = ws.ApplyText(Locale, edits, true);
        Assert.Null(preview.Backup);
        var saved = ws.ApplyText(Locale, edits, false, preview.Revision);
        Assert.True(File.Exists(saved.Backup));
        Assert.Equal(preview.Changes, saved.Changes);
        return saved;
    }

    private static void Cell(string path, string address, string text)
    {
        using var book = new XLWorkbook(path);
        book.Worksheet("Data").Cell(address).Value = text;
        book.Save();
    }

    [Fact]
    public void ConfirmationBindsBothReviewedValuesAndAllowsOtherDrafts()
    {
        var ws = Pilot();
        var list = ws.TextList(Locale);
        Assert.Equal(Revision, list.Rows[0].SourceRevision);
        Assert.Equal(3, ws.TextStatus().Locales.Single().Missing);
        const string add = """
            {"operations":[{"op":"add","key":"item.wolf_fang.name","sourceRevision":"ed822643355cf269cd7a6276a2bd48a3b399503a26bdfd9652b3ad878e4b1142","text":"狼牙"}]}
            """;
        string[] args = ["text", "apply", "--locale", Locale, "--stdin"];
        var original = Snapshot();
        var preview = Pipe(add, 0, [..args, "--dry-run"]).GetProperty("data");
        Assert.Equal(list.Revision, preview.GetProperty("revision").GetString());
        Pipe(add, 2, args);
        Pipe(add.Replace("\"op\"", "\"bad\":null,\"op\""), 3, [..args, "--dry-run"]);
        Unchanged(original);
        var result = Pipe(add, 0, [..args, "--if-match", list.Revision]).GetProperty("data");
        Assert.Equal(original[Chinese], File.ReadAllBytes(result.GetProperty("backup").GetString()!));
        Assert.Equal(Confirmation, ws.Get("Chinese", Key).Values["confirmation"]);
        Assert.Equal("Current", ws.TextList(Locale).Rows[0].Status);
        Error("CONFLICT", () => ws.TextList(Locale, ifViewMatch: list.ViewRevision));
        Error("TRANSLATION_EVIDENCE", () => ws.Update("Chinese", Key, new Dictionary<string, string> { ["confirmation"] = Confirmation }));
        Error("TRANSLATION_EVIDENCE", () => ws.Update("Chinese", Key, new Dictionary<string, string>(), clear: ["source_revision"]));
        Cell(Source, "C2", "Changed context");
        var changed = ws.TextList(Locale, "Changed").Rows.Single();
        Assert.Single(changed.Reasons);
        Assert.Equal(Key, changed.Key);
        Error("CONFLICT", () => ws.ApplyText(Locale, [new("confirm", Key, Revision, "狼牙", null)], true));
        Cell(Chinese, "B2", "牙");
        Assert.Equal(2, ws.TextList(Locale, "Changed").Rows.Single().Reasons.Count);
        Cell(Source, "C2", "Material name");
        Assert.Equal("Unconfirmed", ws.TextList(Locale).Rows[0].Status);
        Error("CONFLICT", () => ws.ApplyText(Locale, [new("confirm", Key, Revision, "狼牙", null)], true));
        Translate(ws, new TextEdit("confirm", Key, Revision, "牙", null));
        Cell(Chinese, "D2", "bad");
        var error = Assert.Single(Workspace.Validate(Root, 10).Errors);
        Assert.Equal(("TRANSLATION_EVIDENCE", "Data!D2", "bad"), (error.Code, error.Location, error.Actual));
        Error("TRANSLATION_EVIDENCE", () => ws.Repair("Chinese", [new("Data!D2", "bad", Confirmation)], true));
        ws.Repair("Chinese", [new("Data!D2", "bad", "")]);
        Assert.Equal("Unconfirmed", ws.TextList(Locale).Rows[0].Status);
    }

    [Fact]
    public void InvalidTemplatesBoundsBatchesAndLocksLeaveFilesIntact()
    {
        var ws = Pilot();
        var notice = ws.TextList(Locale).Rows[1];
        ws.Add("Chinese", new Dictionary<string, string> { ["key"] = notice.Key, ["text"] = "{item} {other}", ["notes"] = "keep" });
        Assert.Equal(["Missing parameters: count", "Unexpected parameters: other", "Missing source_revision", "Missing confirmation"],
            ws.TextList(Locale, "Invalid").Rows.Single().Reasons);
        Assert.Empty(Workspace.Validate(Root).Errors);
        var before = Snapshot();
        var failure = Error("SOURCE_LENGTH", () => ws.Update("Language", Key, new Dictionary<string, string> { ["source"] = "Too long now" }));
        Assert.Equal("Data!B2", failure.Location);
        Assert.Contains("Language.xlsx", failure.Message);
        var syntax = Error("SOURCE_TEMPLATE", () => ws.Update("Language", Key, new Dictionary<string, string> { ["source"] = "🐺{0}" }));
        Assert.Contains("offset 2", syntax.Message);
        TextEdit add = new("add", Key, Revision, null, "狼牙");
        TextEdit update = new("update", notice.Key, notice.SourceRevision, "{item} {other}", "{count} {item} {item}");
        Error("DUPLICATE", () => ws.ApplyText(Locale, [add, add], true));
        Error("TRANSLATION_INVALID", () => ws.ApplyText(Locale, [add, update with { Text = "{Count}" }], true));
        Unchanged(before);
        var lockPath = Path.Combine(Root, "~$Chinese.xlsx");
        File.WriteAllText(lockPath, "");
        var preview = ws.ApplyText(Locale, [add, update], true);
        Error("BUSY", () => ws.ApplyText(Locale, [add, update], false, preview.Revision));
        File.Delete(lockPath);
        Unchanged(before);
        Translate(ws, add, update);
        Assert.Equal("keep", ws.Get("Chinese", notice.Key).Values["notes"]);
    }

    [Fact]
    public void PublishedBundlesUseSourceOrderAndRetireOnlyManagedLocales()
    {
        var ws = Pilot();
        var notice = ws.TextList(Locale).Rows[1];
        var errors = RunJson(3, "text", "validate", "--target", "client", "--all-errors", "--max-errors", "2").GetProperty("diagnostics");
        Assert.Equal(2, errors.GetArrayLength());
        Assert.Equal("Data!A2", errors[0].GetProperty("location").GetString());
        Assert.Equal("TRANSLATION_MISSING", Invoke(3, "generate", "--all-targets").GetProperty("code").GetString());
        Assert.False(Directory.Exists(Path.Combine(Root, "Server")));
        Assert.Single(Invoke(0, "generate", "--target", "server").EnumerateArray());
        Translate(ws, new("add", notice.Key, notice.SourceRevision, null, "= {count} {item}"), new("add", Key, Revision, null, "狼牙"));
        Invoke(3, "text", "validate", "--enabled");
        Invoke(0, "text", "validate", "--target", "client");
        var batch = Invoke(0, "generate", "--all-targets");
        Assert.Equal(4, batch.GetArrayLength());
        Assert.Equal("en", batch[1].GetProperty("locale").GetString());
        Assert.Equal(Locale, batch[2].GetProperty("locale").GetString());
        var protocol = batch[1].GetProperty("proto").GetString()!;
        Assert.Equal(protocol, batch[2].GetProperty("proto").GetString());
        Assert.Contains("message LocalizationBundle", File.ReadAllText(protocol));
        var path = batch[2].GetProperty("json").GetString()!;
        var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(path)).GetProperty("rows");
        Assert.Equal([Key, "ui.notice"], rows.EnumerateArray().Select(r => r.GetProperty("key").GetString()!));
        Assert.Equal(2, rows[0].GetPropertyCount());
        Assert.Equal("狼牙", rows[0].GetProperty("text").GetString());
        var before = Snapshot();
        Invoke(0, "generate", "--all-targets");
        Unchanged(before);
        File.WriteAllText(Yaml, Policy.Replace("true", "false"));
        File.AppendAllText(path, "changed");
        Invoke(3, "generate", "--target", "client");
        Assert.EndsWith("changed", File.ReadAllText(path));
        File.WriteAllBytes(path, before[path]);
        Invoke(0, "generate", "--target", "client");
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(protocol));
    }

    [Fact]
    public void StructuralErrorsPrecedeCoverageAndKeepRepairableLiterals()
    {
        Pilot();
        Cell(Source, "B2", "{{ok}} {bad:0}");
        Cell(Source, "B3", " ");
        string[] command = ["text", "validate", "--enabled", "--all-errors"];
        var all = RunJson(3, command).GetProperty("diagnostics");
        Assert.Equal(2, all.GetArrayLength());
        Assert.Equal("SOURCE_TEMPLATE", all[0].GetProperty("code").GetString());
        Assert.Equal("Data!B2", all[0].GetProperty("location").GetString());
        Assert.Equal("{{ok}} {bad:0}", all[0].GetProperty("actual").GetString());
        Assert.Equal("REQUIRED", all[1].GetProperty("code").GetString());
        Assert.Single(RunJson(3, [.. command, "--max-errors", "1"]).GetProperty("diagnostics").EnumerateArray());
        Invoke(2, [.. command, "--max-errors", "0"]);
        Invoke(2, "text", "validate", "--enabled", "--max-errors", "1");
    }

    [Fact]
    public void StaleEvidenceOrViewTokensCannotAuthorizeTranslationWrites()
    {
        var ws = Pilot();
        Translate(ws, new TextEdit("add", Key, Revision, null, "狼牙"));
        var page = ws.TextList(Locale, "Current", limit: 1);
        var confirm = new TextEdit("confirm", Key, Revision, "狼牙", null);
        var preview = ws.ApplyText(Locale, [confirm], true, page.Revision);
        Error("CONFLICT", () => ws.ApplyText(Locale, [confirm], false, page.ViewRevision));
        ws.Update("Chinese", Key, new Dictionary<string, string> { ["text"] = "  '001 " });
        var current = ws.Get("Chinese", Key);
        Assert.Equal(Confirmation, current.Values["confirmation"]);
        Assert.Equal("  '001 ", current.Values["text"]);
        var before = Snapshot();
        Error("CONFLICT", () => ws.ApplyText(Locale, [confirm], false, preview.Revision));
        Error("CONFLICT", () => ws.ApplyText(Locale, [confirm], true));
        Unchanged(before);
        var changed = ws.TextList(Locale, "Unconfirmed");
        Assert.Equal(Key, changed.Rows.Single().Key);
        Error("CONFLICT", () => ws.TextList(Locale, "Current", ifViewMatch: changed.ViewRevision));
        Error("SELECTION", () => ws.TextList(Locale, "Changed,Changed"));
        var update = new TextEdit("update", Key, Revision, "  '001 ", "'001");
        Translate(ws, update);
        Assert.Equal("'001", ws.TextList(Locale, "Current").Rows.Single().Text);
    }
}
