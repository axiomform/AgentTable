using System.Globalization;
using System.Text.Json;
using AgentTable.Cli;

namespace AgentTable.Tests;

public abstract class CliWorkspace : TestWorkspace
{
    protected JsonElement Invoke(int expected, params string[] args)
    {
        var result = RunJson(expected, args);
        return expected == 0 ? result.GetProperty("data") : result.GetProperty("diagnostics")[0];
    }

    protected JsonElement RunJson(int expected, params string[] args) => Pipe("", expected, args);

    protected JsonElement Pipe(string input, int expected, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int code = CliApp.Run(["-w", Root, "--json", .. args], stdout, stderr, new StringReader(input));
        Assert.True(expected == code, $"Exit {code} for {string.Join(' ', args)}\n{stderr}\n{stdout}");
        Assert.Empty(stderr.ToString());
        var result = JsonSerializer.Deserialize<JsonElement>(stdout.ToString());
        Assert.Equal(expected == 0, result.GetProperty("success").GetBoolean());
        return result;
    }

    protected Dictionary<string, byte[]> Snapshot() =>
        Directory.GetFiles(Root, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

    protected void Unchanged(Dictionary<string, byte[]> files)
    {
        Assert.Equal(files.Keys.Order(), Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order());
        Assert.All(files, p => Assert.Equal(p.Value, File.ReadAllBytes(p.Key)));
    }
}

public sealed class CliTests : CliWorkspace
{
    [Fact]
    public void BatchExamplesInHelpCanBePreviewedFromStandardInput()
    {
        static string Example(string command)
        {
            var output = new StringWriter();
            Assert.Equal(0, CliApp.Run(["row", command, "--help"], output, TextWriter.Null));
            var help = output.ToString();
            return help[help.IndexOf('{')..(help.LastIndexOf('}') + 1)];
        }

        var ws = Seed();
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "3", ["name"] = "Third" });
        var before = Snapshot();
        var apply = Pipe(Example("apply"), 0, "row", "apply", "Item", "--stdin", "--dry-run");
        Assert.Equal(3, apply.GetProperty("data").GetProperty("changes").GetArrayLength());
        Unchanged(before);

        Replace("min=\"0\" default=\"0\"", "max=\"50\" default=\"0\"");
        before = Snapshot();
        var fix = Pipe(Example("repair"), 0, "row", "repair", "Item", "--stdin", "--dry-run");
        Assert.Equal("40", fix.GetProperty("data").GetProperty("changes")[0].GetProperty("after").GetString());
        Unchanged(before);
    }

    [Fact]
    public void HelpUsesEnglishAndRestoresTheCallersCulture()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            var culture = CultureInfo.GetCultureInfo("zh-CN");
            CultureInfo.CurrentUICulture = culture;
            var output = new StringWriter();
            Assert.Equal(0, CliApp.Run(["--help"], output, TextWriter.Null));
            Assert.Contains("Usage:", output.ToString());
            Assert.Contains("Show version information", output.ToString());
            Assert.Equal(culture, CultureInfo.CurrentUICulture);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void CommandsUseExistingDirectoriesWithoutManagingAgentInstructions()
    {
        Assert.Equal("ARGUMENT", Invoke(2, "init").GetProperty("code").GetString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
        Invoke(0, "schema", "create", "Item");
        var guide = Path.Combine(Root, "AGENTS.md");
        Assert.False(File.Exists(guide));
        File.WriteAllText(guide, "existing guide");
        Invoke(0, "xlsx", "create", "Item");
        Invoke(0, "validate");
        Assert.Equal("existing guide", File.ReadAllText(guide));
    }

    [Fact]
    public void UnsignedTypesUseXmlSpelling()
    {
        Invoke(0, "schema", "create", "Item", "--field", "id:uint", "--field", "value:ulong");
        var fields = Invoke(0, "schema", "show", "Item").GetProperty("fields");
        Assert.Equal("uint", fields[0].GetProperty("type").GetString());
        Assert.Equal("ulong", fields[1].GetProperty("type").GetString());
    }

    [Fact]
    public void JsonPreservesSignedAndUnsigned64BitValuesInKeysAndBothArrayLayouts()
    {
        Invoke(0, "schema", "create", "Item", "--field", "id:ulong", "--field", "numbers:long[]:2",
            "--field", "links:ulong[]:sheet");
        Invoke(0, "xlsx", "create", "Item");
        const string key = "18446744073709551615";
        const string numbers = """["-9223372036854775808","9007199254740993"]""";
        const string links = """["18446744073709551615","1"]""";
        var result = Invoke(0, "row", "add", "Item", "--set", "id=" + key, "--set", "numbers=" + numbers,
            "--set", "links=" + links);
        Assert.Equal(key, result.GetProperty("key").GetString());
        var row = Invoke(0, "row", "get", "Item", "--key", key);
        Assert.Equal(key, row.GetProperty("id").GetString());
        Assert.Equal(numbers, row.GetProperty("numbers").GetRawText());
        Assert.Equal(links, row.GetProperty("links").GetRawText());
        Assert.Equal("ASSIGNMENT", Invoke(3, "row", "update", "Item", "--key", key, "--set",
            "links=[9007199254740993]").GetProperty("code").GetString());
    }

    [Fact]
    public void FullCommandLineWorkflow()
    {
        Invoke(0, "schema", "create", "Item", "--dir", "Game/Café",
            "--field", "id:int", "--field", "name:string", "--field", "sell_price:long");
        Assert.Equal(1, Invoke(0, "schema", "list").GetArrayLength());
        Assert.Equal(3, Invoke(0, "schema", "show", "Item").GetProperty("fields").GetArrayLength());
        Invoke(0, "schema", "validate");
        Invoke(0, "xlsx", "create", "--all");
        Assert.Equal(0, Invoke(0, "xlsx", "create", "--all").GetArrayLength());
        Invoke(0, "row", "add", "Item", "--set", "id=12", "--set", "name=Café voucher A=2", "--set", "sell_price=100");
        Assert.Equal("Café voucher A=2", Invoke(0, "row", "get", "Item", "--key", "12").GetProperty("name").GetString());
        Invoke(0, "row", "update", "Item", "--key", "12", "--set", "sell_price=999");
        Assert.Equal(1, Invoke(0, "row", "list", "Item", "--where", "sell_price=999", "--limit", "1").GetProperty("rows").GetArrayLength());
        Assert.Equal(0, Invoke(0, "row", "list", "Item", "--where", "sell_price=100").GetProperty("rows").GetArrayLength());
        Invoke(0, "validate");
        string proto = Path.Combine(Root, "SDK with space");
        string data = Path.Combine(Root, "Café data");
        Invoke(0, "generate", "--proto-out", proto, "--json-out", data);
        Assert.EndsWith("Item.proto", Assert.Single(Directory.GetFiles(proto, "*.proto")));
        Assert.Contains("\"sellPrice\": \"999\"", File.ReadAllText(Path.Combine(data, "Item.json")));
        Invoke(0, "row", "delete", "Item", "--key", "12");
        Assert.Equal("ROW_NOT_FOUND", Invoke(3, "row", "get", "Item", "--key", "12").GetProperty("code").GetString());
    }

    [Fact]
    public void DiffDescribesBothLayoutsWithoutInferringRenames()
    {
        Seed();
        var original = File.ReadAllBytes(Xlsx);
        File.WriteAllText(Xml, """
            <table name="Item" index="name">
              <field no="2" name="name" type="string"/>
              <field no="1" name="id" type="int"/>
              <field no="3" name="sell_price" type="long"/>
              <reserved no="4" name="can_sell"/>
              <field no="5" name="kind" type="string" default=""/>
            </table>
            """);
        var diff = Invoke(0, "xlsx", "diff", "--all")[0].GetProperty("diff");
        Assert.True(diff.GetProperty("tracked").GetBoolean());
        Assert.Equal("id", diff.GetProperty("beforeKey").GetString());
        Assert.Equal("name", diff.GetProperty("afterKey").GetString());
        Assert.Equal(["id", "name", "price", "can_sell"], diff.GetProperty("beforeOrder").Deserialize<string[]>()!);
        Assert.Equal(["name", "id", "sell_price", "kind"], diff.GetProperty("afterOrder").Deserialize<string[]>()!);
        var extra = diff.GetProperty("extra");
        Assert.Equal("price", extra[0].GetProperty("name").GetString());
        Assert.Equal(3, extra[0].GetProperty("before").GetProperty("no").GetInt32());
        Assert.False(extra[0].GetProperty("reserved").GetBoolean());
        Assert.True(extra[1].GetProperty("reserved").GetBoolean());
        var missing = diff.GetProperty("missing");
        Assert.Equal("sell_price", missing[0].GetProperty("name").GetString());
        Assert.False(missing[0].GetProperty("hasDefault").GetBoolean());
        Assert.True(missing[1].GetProperty("hasDefault").GetBoolean());
        var key = diff.GetProperty("changed")[0];
        Assert.Equal("name", key.GetProperty("name").GetString());
        Assert.False(key.GetProperty("before").GetProperty("isKey").GetBoolean());
        Assert.True(key.GetProperty("after").GetProperty("isKey").GetBoolean());
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
    }

    [Fact]
    public void DiffShowsIllegalRenumberingAndTypeChanges()
    {
        Seed();
        Replace("no=\"3\" name=\"price\" type=\"int\"", "no=\"7\" name=\"price\" type=\"ulong\"");
        var diff = Invoke(0, "xlsx", "diff", "Item")[0].GetProperty("diff");
        var change = Assert.Single(diff.GetProperty("changed").EnumerateArray());
        Assert.Equal("int", change.GetProperty("before").GetProperty("type").GetString());
        Assert.Equal("ulong", change.GetProperty("after").GetProperty("type").GetString());
        Assert.Equal(3, change.GetProperty("before").GetProperty("no").GetInt32());
        Assert.Equal(7, change.GetProperty("after").GetProperty("no").GetInt32());
        Assert.False(diff.GetProperty("orderDiffers").GetBoolean());
    }

    [Fact]
    public void PreviewAndApplyReportTheSamePhysicalChangesAndEffectiveDefaults()
    {
        Seed();
        Invoke(0, "row", "add", "Item", "--set", "id=2", "--set", "name=  ", "--set", "can_sell=false");
        Invoke(0, "row", "add", "Item", "--set", "id=3", "--set", "name=C", "--set", "price=0");
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <field no="5" name="kind" type="string"/>
              <field no="3" name="cost" type="long" default="0"/>
              <field no="1" name="id" type="int"/>
              <field no="6" name="active" type="bool" default="false"/>
              <reserved no="4" name="can_sell"/>
              <reserved no="2" name="name"/>
            </table>
            """);
        string[] args = ["xlsx", "sync", "Item", "--drop", "can_sell", "--drop", "name", "--rename", "price=cost",
            "--convert", "cost", "--add", "active", "--add", "kind", "--reorder", "--fill", "kind=A=B"];
        var original = File.ReadAllBytes(Xlsx);
        var preview = Invoke(0, [.. args, "--dry-run"]);
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("backup").ValueKind);
        var impact = preview.GetProperty("impact");
        Assert.Equal(3, impact.GetProperty("rowCount").GetInt32());
        Assert.Equal(["id", "name", "price", "can_sell"], impact.GetProperty("beforeOrder").Deserialize<string[]>()!);
        Assert.Equal(["kind", "cost", "id", "active"], impact.GetProperty("afterOrder").Deserialize<string[]>()!);
        Assert.Equal(["kind", "active"], impact.GetProperty("addedColumns").Deserialize<string[]>()!);
        Assert.Equal(["name", "can_sell"], impact.GetProperty("droppedColumns").Deserialize<string[]>()!);
        Assert.Equal(4, impact.GetProperty("nonEmptyValuesRemoved").GetInt32());
        Assert.Equal(2, impact.GetProperty("convertedCells").GetInt32());
        Assert.Equal(3, impact.GetProperty("filledCells").GetInt32());
        Assert.Equal(4, impact.GetProperty("defaultedCells").GetInt32());
        var result = Invoke(0, args);
        Assert.Equal(impact.GetRawText(), result.GetProperty("impact").GetRawText());
        Assert.Equal(original, File.ReadAllBytes(result.GetProperty("backup").GetString()!));
        Assert.Equal("A=B", Invoke(0, "row", "get", "Item", "--key", "2").GetProperty("kind").GetString());
    }

    [Fact]
    public void RevisionBindsPreviewToTheWorkbookAndTableXml()
    {
        var workspace = Seed();
        string[] sync = ["xlsx", "sync", "Item", "--refresh"];
        string Preview() => Invoke(0, [.. sync, "--dry-run"]).GetProperty("revision").GetString()!;
        var original = Preview();
        Assert.Equal(64, original.Length);
        Assert.Equal(original, Preview());
        workspace.Update("Item", "1", new Dictionary<string, string> { ["price"] = "101" });
        var edited = Preview();
        Assert.NotEqual(original, edited);
        var latest = File.ReadAllBytes(Xlsx);
        var backups = Directory.GetFiles(Root, "*.xlsx", SearchOption.AllDirectories);
        Assert.Equal("CONFLICT", Invoke(3, [.. sync, "--if-match", original]).GetProperty("code").GetString());
        Replace("default=\"0\"", "default=\"1\"");
        Assert.Equal("CONFLICT", Invoke(3, [.. sync, "--if-match", edited]).GetProperty("code").GetString());
        Error("CONFLICT", () => workspace.Sync("Item", new() { Refresh = true }, false, edited));
        Assert.Equal(latest, File.ReadAllBytes(Xlsx));
        Assert.Equal(backups.Order(), Directory.GetFiles(Root, "*.xlsx", SearchOption.AllDirectories).Order());
        Assert.Empty(Directory.GetFiles(Root, "*.tmp", SearchOption.AllDirectories));
        var revision = Preview();
        var applied = Invoke(0, [.. sync, "--if-match", revision]);
        Assert.Equal(revision, applied.GetProperty("revision").GetString());
        Assert.Equal(latest, File.ReadAllBytes(applied.GetProperty("backup").GetString()!));
    }

    [Fact]
    public void MigrationsAreExplicitAndReadOnlyOnFailure()
    {
        Seed();
        Replace("name=\"price\"", "name=\"sell_price\"");
        var original = File.ReadAllBytes(Xlsx);
        Assert.True(Invoke(0, "xlsx", "diff", "Item")[0].GetProperty("diff").GetProperty("needsSync").GetBoolean());
        Invoke(3, "xlsx", "sync", "Item");
        Invoke(3, "xlsx", "sync", "Item", "--drop", "price");
        Invoke(2, "xlsx", "sync", "Item", "--all");
        Invoke(3, "xlsx", "sync", "Item", "--rename", "price=sell_price", "--rename", "price=other");
        Invoke(0, "xlsx", "sync", "Item", "--rename", "price=sell_price", "--dry-run");
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
        Invoke(0, "xlsx", "sync", "Item", "--rename", "price=sell_price");
        Assert.Equal(100, Invoke(0, "row", "get", "Item", "--key", "1").GetProperty("sell_price").GetInt32());
    }

    [Fact]
    public void CliPreviewsAnArrayLayoutMoveWithoutChangingData()
    {
        Invoke(0, "schema", "create", "Item", "--field", "id:int", "--field", "ids:int[]:sheet");
        Invoke(0, "xlsx", "create", "Item");
        Invoke(0, "row", "add", "Item", "--set", "id=1", "--set", "ids=[5,7]");
        var row = Invoke(0, "row", "get", "Item", "--key", "1");
        var before = File.ReadAllBytes(Xlsx);
        Replace("layout=\"sheet\"", "maxItems=\"2\"");
        var preview = Invoke(0, "xlsx", "sync", "Item", "--relayout", "ids", "--dry-run");
        Assert.Equal(2, preview.GetProperty("impact").GetProperty("relocatedElements").GetProperty("ids").GetInt32());
        Assert.Equal(before, File.ReadAllBytes(Xlsx));
        var applied = Invoke(0, "xlsx", "sync", "Item", "--relayout", "ids");
        Assert.Equal(preview.GetProperty("impact").GetRawText(), applied.GetProperty("impact").GetRawText());
        Assert.Equal(row.GetRawText(), Invoke(0, "row", "get", "Item", "--key", "1").GetRawText());
    }

    [Fact]
    public void AllErrorsUsesOneDiagnosticArrayAndRespectsTheWorkspaceLimit()
    {
        Seed();
        Invoke(0, "schema", "create", "Missing");
        Replace("min=\"0\" default=\"0\"", "max=\"50\" default=\"0\"");
        File.WriteAllText(Path.Combine(Root, "Other.table.xml"), "<other/>");
        Assert.Equal(1, RunJson(3, "validate").GetProperty("diagnostics").GetArrayLength());
        var all = RunJson(3, "validate", "--all-errors");
        Assert.False(all.TryGetProperty("data", out _));
        var diagnostics = all.GetProperty("diagnostics");
        Assert.Equal(3, diagnostics.GetArrayLength());
        Assert.Equal("XML", diagnostics[0].GetProperty("code").GetString());
        Assert.Equal("Data!C2", diagnostics[1].GetProperty("location").GetString());
        Assert.Equal("XLSX_MISSING", diagnostics[2].GetProperty("code").GetString());
        var bounded = RunJson(3, "validate", "--all-errors", "--max-errors", "2").GetProperty("diagnostics");
        Assert.Equal(2, bounded.GetArrayLength());
        Assert.Equal(diagnostics[1].GetRawText(), bounded[1].GetRawText());
    }

    [Fact]
    public void ValidateRejectsInvalidLimitsAndPreservesSuccessfulOutput()
    {
        Assert.Equal("EMPTY", Invoke(3, "validate", "--all-errors").GetProperty("code").GetString());
        Invoke(2, "validate", "--max-errors", "2");
        Invoke(2, "validate", "--all-errors", "--max-errors");
        foreach (var value in new[] { "0", "-1", "lots", "2147483648" })
            Assert.Equal("ARGUMENT", Invoke(2, "validate", "--all-errors", "--max-errors", value).GetProperty("code").GetString());
        Seed();
        Assert.Equal(Invoke(0, "validate").GetRawText(), Invoke(0, "validate", "--all-errors").GetRawText());
    }

    [Fact]
    public void FileErrorsKeepTheirExitCodeAlongsideDataErrors()
    {
        Seed();
        Invoke(0, "schema", "create", "Missing");
        using var locked = File.Open(Xlsx, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var diagnostics = RunJson(4, "validate", "--all-errors").GetProperty("diagnostics");
        Assert.Equal("IO", diagnostics[0].GetProperty("code").GetString());
        Assert.Equal(Xlsx, diagnostics[0].GetProperty("file").GetString());
        Assert.Equal("XLSX_MISSING", diagnostics[1].GetProperty("code").GetString());
    }

    [Fact]
    public void RefuseMissingOutputsAndInvalidSourceBeforePublishing()
    {
        Seed();
        string output = Path.Combine(Root, "generated");
        Invoke(2, "generate", "--proto-out", output);
        Invoke(2, "generate", "--json-out", output);
        Invoke(2, "row", "delete", "Item");
        Invoke(3, "row", "update", "Item", "--key", "1", "--set", "price=1+2");
        Invoke(3, "row", "update", "Item", "--key", "1", "--set", "name=A", "--set", "name=B");
        Invoke(0, "schema", "create", "Missing");
        Assert.Equal("XLSX_MISSING", Invoke(3, "generate", "--proto-out", output, "--json-out", output)
            .GetProperty("code").GetString());
        Assert.False(Directory.Exists(output));
    }
}
