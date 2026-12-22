using System.Text.Json;
using AgentTable.Application;
using AgentTable.IO;

namespace AgentTable.Tests;

public sealed class WorkspaceSettingsTests : CliWorkspace
{
    private string Settings => Path.Combine(Root, "agenttable.yaml");
    private const string Config = """
        package: axiom_form.game.config
        targets:
          client:
            protoOut: ./Generated/client/protocol
            jsonOut: ./Generated/client/data
          tools-2: { protoOut: "tool exports", jsonOut: tool exports }
        """;

    [Fact]
    public void OnlyReadRootSettingsAndResolveConfiguredPathsFromTheWorkspace()
    {
        var sub = Directory.CreateDirectory(Path.Combine(Root, "Items")).FullName;
        File.WriteAllText(Path.Combine(sub, "agenttable.yaml"), "package: invalid..name");
        var defaults = Invoke(0, "workspace", "show");
        Assert.Equal("config", defaults.GetProperty("package").GetString());
        Assert.Empty(defaults.GetProperty("options").EnumerateObject());
        Assert.Empty(defaults.GetProperty("targets").EnumerateObject());
        File.WriteAllText(Settings, Config);
        var before = Snapshot();
        var info = Invoke(0, "workspace", "show");
        Assert.Equal("axiom_form.game.config", info.GetProperty("package").GetString());
        var targets = info.GetProperty("targets");
        Assert.Equal(Path.Combine(Root, "Generated", "client", "protocol"),
            targets.GetProperty("client").GetProperty("protoOut").GetString());
        Assert.Equal(Path.Combine(Root, "tool exports"), targets.GetProperty("tools-2").GetProperty("jsonOut").GetString());
        Unchanged(before);
    }

    [Theory]
    [InlineData("package: bad..name", "PACKAGE")]
    [InlineData("package: 'bad; option other'", "PACKAGE")]
    [InlineData("package: ''", "PACKAGE")]
    [InlineData("package: 2bad", "PACKAGE")]
    [InlineData("package: a\npackage: b", "YAML")]
    [InlineData("package: a\n---\npackage: b", "YAML")]
    [InlineData("options: GameSDK", "YAML")]
    [InlineData("options: { csharp_namespace: Game, CSharp_Namespace: Other }", "YAML")]
    [InlineData("options: { csharp_namespace: [Game] }", "YAML")]
    [InlineData("options: { csharp_namespace: &ns Game }", "YAML")]
    [InlineData("options: { 'bad; option other': Game }", "PROTO_OPTION")]
    [InlineData("options: { 2bad: Game }", "PROTO_OPTION")]
    [InlineData("options: { csharp_namespace: '' }", "PROTO_OPTION")]
    [InlineData("options: { csharp_namespace: \"Game\\nOther\" }", "PROTO_OPTION")]
    [InlineData("targets: { client: { options: {}, protoOut: p, jsonOut: j } }", "YAML")]
    [InlineData("targets: [client, server]", "YAML")]
    [InlineData("package: &p game.config", "YAML")]
    [InlineData("unknown: hello", "YAML")]
    [InlineData("targets: { client: { package: override, protoOut: p, jsonOut: j } }", "YAML")]
    [InlineData("targets: { client: { protoOut: p, jsonOut: j, jsonOut: k } }", "YAML")]
    [InlineData("targets: { client: { protoOut: x } }", "YAML")]
    [InlineData("targets: { 'a,b': { protoOut: p, jsonOut: j } }", "YAML")]
    [InlineData("targets: { a: { protoOut: '', jsonOut: j } }", "OUTPUT")]
    [InlineData("targets: { a: { protoOut: p, jsonOut: j }, A: { protoOut: a, jsonOut: b } }", "YAML")]
    [InlineData("targets: { a: { protoOut: x, jsonOut: y }, b: { protoOut: sub/../y/, jsonOut: z } }", "OUTPUT")]
    public void RejectInvalidConfigurationBeforeReadingSchemasOrCreatingDirectories(string content, string code)
    {
        File.WriteAllText(Settings, content);
        var before = Snapshot();
        var error = Invoke(3, "validate", "--all-errors");
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.Equal(Settings, error.GetProperty("file").GetString());
        Assert.StartsWith("L", error.GetProperty("location").GetString());
        Assert.Equal(code, Invoke(3, "generate", "--all-targets").GetProperty("code").GetString());
        Assert.Empty(Directory.GetDirectories(Root));
        Unchanged(before);
    }

    [Fact]
    public void CSharpNamespacePreservesCaseWithoutChangingThePackageOrData()
    {
        Seed();
        var output = Path.Combine(Root, "out");
        var proto = Path.Combine(output, "Item.proto");
        var json = Path.Combine(output, "Item.json");
        File.WriteAllText(Settings, "package: gamesdk");
        Generate();
        var original = File.ReadAllText(proto);
        var data = File.ReadAllBytes(json);

        File.WriteAllText(Settings, "package: gamesdk\noptions:\n  csharp_namespace: GameSDK");
        var settings = Invoke(0, "workspace", "show");
        Assert.Equal("gamesdk", settings.GetProperty("package").GetString());
        Assert.Equal("GameSDK", settings.GetProperty("options").GetProperty("csharp_namespace").GetString());
        Generate();
        const string package = "package gamesdk;\n";
        Assert.Equal(original.Replace(package, package + "\noption csharp_namespace = \"GameSDK\";\n"), File.ReadAllText(proto));
        Assert.Equal(data, File.ReadAllBytes(json));

        File.WriteAllText(Settings, "package: gamesdk\noptions: {}");
        Generate();
        Assert.Equal(original, File.ReadAllText(proto));

        void Generate() => Invoke(0, "generate", "--proto-out", output, "--json-out", output);
    }

    [Fact]
    public void PackageOnlyWorkspaceAndExplicitTargetSelection()
    {
        Seed();
        File.WriteAllText(Settings, "package: game.config");
        var output = Path.Combine(Root, "outside");
        Invoke(3, "generate", "--all-targets");
        Invoke(3, "generate", "--target", "client");
        Invoke(0, "generate", "--proto-out", output, "--json-out", output);
        var proto = File.ReadAllText(Path.Combine(output, "Item.proto"));
        Assert.Contains("package game.config;", proto);
        Assert.DoesNotContain("csharp_namespace", proto);
        File.WriteAllText(Settings, Config);
        var before = Snapshot();
        Invoke(3, "generate");
        Invoke(3, "generate", "--proto-out", output, "--json-out", output);
        Invoke(3, "generate", "--target", "Client");
        Invoke(3, "generate", "--target", "client", "--all-targets");
        Invoke(3, "generate", "--all-targets", "--proto-out", output, "--json-out", output);
        Invoke(2, "generate", "--target", "client", "--json-out", output);
        Invoke(3, "generate", "--target", "client", "--proto-out", Path.Combine(Root, "tool exports"), "--json-out", output);
        Unchanged(before);
        var temp = Path.Combine(Root, "overrides");
        Invoke(0, "generate", "--target", "tools-2", "--proto-out", temp, "--json-out", temp);
        Assert.True(File.Exists(Path.Combine(temp, "Item.proto")));
        Assert.True(File.Exists(Path.Combine(temp, "Item.json")));
        Assert.False(Directory.Exists(Path.Combine(Root, "tool exports")));
        Assert.False(Directory.Exists(Path.Combine(Root, "Generated")));
    }

    [Theory]
    [InlineData("", "target='client'", "")]
    [InlineData("target='client'", "", "<field no='2' name='value' type='int' target='tools-2'/>")]
    [InlineData("target='client'", "", "<struct name='Inner'><field no='2' name='v' type='int' target='tools-2'/></struct>")]
    [InlineData("", "", "<field no='2' name='v' type='int' target='client,client'/>")]
    [InlineData("", "", "<field no='2' name='v' type='int' target='client,'/>")]
    [InlineData("target=''", "", "")]
    [InlineData("target='other'", "", "")]
    [InlineData("", "", "<struct name='Inner'><field no='1' name='v' type='int' target='client'/></struct><field no='2' name='inner' type='Inner'/>")]
    public void ValidateTargetScopesBeforeOpeningTheWorkbook(string table, string key, string extra)
    {
        File.WriteAllText(Settings, Config);
        File.WriteAllText(Xml, $"<table name='Item' index='id' {table}><field no='1' name='id' type='int' {key}/>{extra}</table>");
        foreach (var diagnostic in new[] { Invoke(3, "schema", "validate"), Invoke(3, "validate", "--table", "Item") })
        {
            Assert.Equal("TARGET", diagnostic.GetProperty("code").GetString());
            Assert.Equal(Xml, diagnostic.GetProperty("file").GetString());
        }
        Assert.False(File.Exists(Xlsx));
    }

    [Fact]
    public void TargetMetadataRequiresConfiguredNamesAndRoundTripsWithoutChangingTheLayout()
    {
        Seed();
        var original = File.ReadAllBytes(Xlsx);
        var raw = File.ReadAllText(Xml).Replace("index=\"id\"", "index=\"id\" target=\"client, tools-2\"")
            .Replace("name=\"price\"", "name=\"price\" target=\"tools-2\"");
        File.WriteAllText(Xml, raw);
        Assert.Equal("TARGET", Invoke(3, "schema", "validate").GetProperty("code").GetString());
        File.WriteAllText(Settings, Config);
        var schema = Invoke(0, "schema", "show", "Item");
        Assert.Equal(["client", "tools-2"], schema.GetProperty("targets").Deserialize<string[]>()!);
        Assert.Equal("tools-2", schema.GetProperty("fields")[2].GetProperty("targets")[0].GetString());
        var ws = new Workspace(Root);
        Assert.False(ws.Diff("Item").NeedsSync);
        var codec = new SchemaXml(targetNames: ws.Settings.Targets.Keys);
        var copy = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "Generated")).FullName, "Item.table.xml");
        codec.Create(copy, ws.Find("Item").Schema);
        var actual = codec.Load(copy);
        Assert.Equal(["client", "tools-2"], actual.Targets);
        Assert.Equal(["tools-2"], actual.GetField("price").Targets);
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
    }
}
