using AgentTable.Application;
using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed partial class LocalizationTests
{
    [Theory]
    [InlineData("zh-hans", false)]
    [InlineData("zh-Hans-CN", true)]
    [InlineData("pt-BR", true)]
    [InlineData("es-419", true)]
    [InlineData("en-US-extra", false)]
    [InlineData("en", false)]
    [InlineData("en\n", false)]
    public void BindCanonicalLocalesAndRejectSourceAliases(string locale, bool allowed)
    {
        File.WriteAllText(Path.Combine(Root, "Language.table.xml"), SourceXml.Replace(" target=\"client\"", ""));
        File.WriteAllText(Path.Combine(Root, "Chinese.table.xml"), TranslationXml.Replace(Locale, locale));
        if (allowed) Assert.Equal(locale, new Workspace(Root).Find("Chinese").Schema.Locale);
        else Error("LOCALE", () => new Workspace(Root));
    }

    [Fact]
    public void BindRolesPolicyDisplayAndSymbolsBeforeOpeningAnyBooks()
    {
        File.WriteAllText(Yaml, Policy);
        File.WriteAllText(Path.Combine(Root, "Language.table.xml"), SourceXml);
        var translation = Path.Combine(Root, "Chinese.table.xml");
        var duplicate = Path.Combine(Root, "Duplicate.table.xml");
        File.WriteAllText(translation, TranslationXml);
        File.WriteAllText(duplicate, SourceXml.Replace("Language", "Duplicate").Replace("\"en\"", "\"fr\""));
        Error("LOCALIZATION_SCHEMA", () => new Workspace(Root));
        File.WriteAllText(duplicate, TranslationXml.Replace("Chinese", "Duplicate"));
        Error("LOCALE", () => new Workspace(Root));
        File.Delete(duplicate);
        File.WriteAllText(translation, TranslationXml.Replace("source_revision", "revision"));
        Error("LOCALIZATION_SCHEMA", () => new Workspace(Root));
        File.WriteAllText(translation, TranslationXml.Replace("name=\"text\"", "name=\"text\" presence=\"optional\""));
        Error("LOCALIZATION_SCHEMA", () => new Workspace(Root));
        File.WriteAllText(translation, TranslationXml);
        File.WriteAllText(Yaml, Policy.Replace(Locale, "fr"));
        Assert.False(Invoke(0, "workspace", "show").GetProperty("localization").GetProperty("locales")
            .TryGetProperty(Locale, out _));
        Error("LOCALE", () => new Workspace(Root));
        File.WriteAllText(Yaml, Policy.Replace(", localization: none", ""));
        Error("LOCALIZATION_TARGET", () => new Workspace(Root));
        File.WriteAllText(Yaml, Policy.Replace("enabled: \"true\"", "enabled: True"));
        Error("YAML", () => new Workspace(Root));
        File.WriteAllText(Yaml, Policy);
        const string business = """
            <table name="Item" index="id" display="name">
              <field no="1" name="id" type="string"/>
              <field no="2" name="name" type="string" ref="Language.key" target="client"/>
            </table>
            """;
        File.WriteAllText(Xml, business.Replace("Language.key", "Chinese.key"));
        Error("LOCALIZATION_SCHEMA", () => new Workspace(Root));
        File.WriteAllText(Xml, business.Replace("Language.key", "Item.id"));
        Error("DISPLAY", () => new Workspace(Root));
        File.WriteAllText(Xml, business.Replace(" target=\"client\"", ""));
        Error("LOCALIZATION_TARGET", () => new Workspace(Root));
        File.WriteAllText(Xml, business);
        var collision = Path.Combine(Root, "LocalizationZHHans.table.xml");
        File.WriteAllText(collision, business.Replace("Item", "LocalizationZHHans"));
        Error("PROTO_NAME", () => new Workspace(Root));
        File.Delete(collision);
        Invoke(0, "schema", "validate");
        var plan = Invoke(0, "schema", "field", "update", "Item", "name", "--source-max-length", "13", "--dry-run");
        var projection = plan.GetProperty("localization").GetProperty("after")[0];
        Assert.Equal(13, projection.GetProperty("references")[0].GetProperty("sourceMaxLength").GetInt32());
        Assert.Equal("LocalizationZhHans.json", projection.GetProperty("bundles")[1].GetString());
        Assert.Equal(3, projection.GetProperty("symbols").GetArrayLength());
        Assert.Empty(Directory.GetFiles(Root, "*.xlsx"));
    }

    [Fact]
    public void DisabledLocalesAreQueryableAndIndependentButMalformedEvidenceBlocksEveryBuild()
    {
        Pilot();
        File.WriteAllText(Path.Combine(Root, "French.table.xml"), TranslationXml.Replace("Chinese", "French").Replace(Locale, "fr"));
        var ws = new Workspace(Root);
        ws.CreateWorkbook("French");
        var token = ws.TextList(Locale).ViewRevision;
        var status = ws.TextStatus();
        Assert.False(status.Locales.Single(p => p.Locale == "fr").Enabled);
        ws.Add("French", new Dictionary<string, string> { ["key"] = Key, ["text"] = "Croc" });
        ws.TextList(Locale, ifViewMatch: token);
        Error("CONFLICT", () => ws.TextStatus(ifViewMatch: status.ViewRevision));
        var item = Invoke(0, "row", "get", "Item", "--key", "42", "--resolve", "--locale", "fr");
        Assert.Equal("Unconfirmed", item.GetProperty("resolved").GetProperty("name_key").GetProperty("translations")
            .GetProperty("fr").GetProperty("status").GetString());
        Invoke(0, "generate", "--target", "server");
        Cell(Path.Combine(Root, "French.xlsx"), "D2", "broken");
        Assert.Equal("TRANSLATION_EVIDENCE", Invoke(3, "generate", "--target", "server").GetProperty("code").GetString());
        Assert.Empty(Workspace.Validate(Root, 10, "Item").Errors);
    }

    [Fact]
    public void SharedBoundsCheckEveryPresentElementAndOnlyVisibleKeysReachBundles()
    {
        Pilot();
        File.WriteAllText(Path.Combine(Root, "Line.struct.xml"), """
            <struct name="Line">
              <field no="1" name="phrase" type="string" ref="Language.key" default="unused" sourceMaxLength="5" target="client"/>
              <field no="2" name="position_id" type="int"/>
            </struct>
            """);
        File.WriteAllText(Path.Combine(Root, "Dialog.table.xml"), """
            <table name="Dialog" index="id">
              <field no="1" name="id" type="int"/>
              <field no="2" name="a" type="Line[]" maxItems="3"/>
              <field no="3" name="b" type="Line[]" layout="sheet"/>
              <field no="4" name="c" type="string[]" maxItems="2" target="client" ref="Language.key" sourceMaxLength="6"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Dialog");
        ws.Add("Dialog", new Dictionary<string, string>
        {
            ["id"] = "1", ["a[0].position_id"] = "1", ["b[0].position_id"] = "2", ["c[0]"] = "unused"
        });
        var page = ws.References("Language", "unused");
        Assert.Equal(3, page.Total);
        Assert.Equal(2, page.Rows.Count(r => r.Defaulted));
        Assert.Single(page.Defaults);
        var before = Snapshot();
        Error("SOURCE_LENGTH", () => ws.Update("Language", "unused", new Dictionary<string, string> { ["source"] = "123456" }));
        Unchanged(before);
        Cell(Source, "B4", "1234567");
        var errors = Workspace.Validate(Root, 10, "Dialog").Errors;
        Assert.Equal(["Data!B2", "Data!H2", "b!C2"], errors.Select(e => e.Location));
        Assert.All(errors, e => Assert.Equal("SOURCE_LENGTH", e.Code));
        Assert.Empty(Workspace.Validate(Root, 10, "Language").Errors);
        Cell(Source, "B4", "Draft");
        File.WriteAllText(Yaml, Policy.Replace("localization: all", "localization: source"));
        var exports = new Workspace(Root).LoadExports(all: true);
        Assert.Equal([Key, "ui.notice", "unused"], exports.Targets[0].Bundles.Single().Rows.Select(r => r.Key));
        Assert.Empty(exports.Targets[1].Bundles);
        var resolved = Invoke(0, "row", "get", "Dialog", "--key", "1", "--resolve", "--select", "a[0],b,c");
        Assert.Equal(3, resolved.GetProperty("resolved").GetPropertyCount());
    }

    [Fact]
    public void EmptySourceOnlyCatalogCanRetireTheLastProtocol()
    {
        var file = Path.Combine(Root, "Language.table.xml");
        File.WriteAllText(file, SourceXml.Replace(" target=\"client\"", ""));
        Invoke(0, "xlsx", "create", "--all");
        Assert.Empty(Invoke(0, "text", "status").GetProperty("locales").EnumerateArray());
        Invoke(0, "text", "validate");
        string[] args = ["generate", "--proto-out", Path.Combine(Root, "Proto"), "--json-out", Path.Combine(Root, "Data")];
        var result = Invoke(0, args);
        Assert.Equal(0, result[0].GetProperty("rows").GetInt32());
        Assert.Equal("en", result[0].GetProperty("locale").GetString());
        File.WriteAllText(Yaml, "targets:\n  client: {protoOut: NewProto, jsonOut: NewData, localization: source}");
        File.WriteAllText(file, SourceXml);
        var named = Invoke(0, "generate", "--target", "client");
        Assert.True(File.Exists(named[0].GetProperty("proto").GetString()));
        File.WriteAllText(Yaml, """
            targets:
              client: {protoOut: NewProto, jsonOut: NewData, localization: none}
              console: {protoOut: P, jsonOut: D, localization: source}
            """);
        File.WriteAllText(file, SourceXml.Replace("client", "console"));
        Assert.Empty(Invoke(0, "generate", "--target", "client").EnumerateArray());
        Assert.False(File.Exists(named[0].GetProperty("proto").GetString()));
        Assert.False(File.Exists(named[0].GetProperty("json").GetString()));
        Assert.True(File.Exists(result[0].GetProperty("json").GetString()));
    }
}
