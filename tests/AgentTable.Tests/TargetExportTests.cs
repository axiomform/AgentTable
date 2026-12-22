using System.Security.Cryptography;
using System.Text.Json;
using AgentTable.Application;

namespace AgentTable.Tests;

public sealed class TargetExportTests : CliWorkspace
{
    private const string Manifest = ".agenttable-manifest.json";
    private string Client(string file) => Path.Combine(Root, "client", file);
    private string Server(string file) => Path.Combine(Root, "server", file);
    private void Configure() => File.WriteAllText(Path.Combine(Root, "agenttable.yaml"), """
        package: game.config
        options: { csharp_namespace: GameSDK.Config }
        targets:
          client: {protoOut: client, jsonOut: client}
          server: {protoOut: server, jsonOut: server}
        """);

    private void Create()
    {
        Configure();
        File.WriteAllText(Path.Combine(Root, "Rate.enum.xml"), """
            <enum name="Rate">
              <value no="0" name="LOW"/>
              <value no="1" name="HIGH"/>
            </enum>
            """);
        File.WriteAllText(Path.Combine(Root, "Drop.struct.xml"), """
            <struct name="Drop">
              <field no="1" name="item_id" type="ulong"/>
              <field no="2" name="rate" type="Rate" target="server" default="LOW" comment="Private rate"/>
              <reserved no="3" name="removed"/>
            </struct>
            """);
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <struct name="Info">
                <field no="1" name="label" type="string" target="client" default="Label"/>
                <field no="2" name="active" type="bool" default="false"/>
              </struct>
              <struct name="Rules">
                <field no="1" name="secret" type="int" default="100"/>
              </struct>
              <field no="1" name="id" type="int"/>
              <field no="2" name="rules" type="Rules" target="server"/>
              <field no="3" name="drops" type="Drop[]" layout="sheet"/>
              <field no="4" name="extras" type="Drop[]" maxItems="2"/>
              <field no="5" name="info" type="Info" target="client, server"/>
              <reserved no="6" name="old_name"/>
            </table>
            """);
        File.WriteAllText(Path.Combine(Root, "Shop.table.xml"), """
            <table name="Shop" index="id" target="server">
              <field no="1" name="id" type="int"/>
              <field no="2" name="offer" type="Drop"/>
            </table>
            """);
        Invoke(0, "xlsx", "create", "--all");
        Invoke(0, "row", "add", "Item", "--set", "id=10",
            "--set", """drops=[{"item_id":"9007199254740993","rate":"HIGH"}]""",
            "--set", "extras[0].item_id=11");
    }

    [Fact]
    public void BothFormatsUseTheSameReachableTypesAndFieldsForEachTarget()
    {
        Create();
        var sources = Snapshot();
        var result = Invoke(0, "generate", "--all-targets");
        Assert.Equal(["client", "server", "server"], result.EnumerateArray().Select(x => x.GetProperty("target").GetString()));
        Assert.Equal(Client("Drop.proto"), Assert.Single(result[0].GetProperty("sharedProtocols").EnumerateArray()).GetString());
        Assert.False(File.Exists(Client("Shop.json")));
        Assert.False(File.Exists(Client("Shop.proto")));
        Assert.False(File.Exists(Client("Rate.proto")));
        Assert.True(File.Exists(Server("Shop.json")));
        foreach (var file in new[] { Client("Item.proto"), Client("Drop.proto"), Server("Item.proto"),
                     Server("Shop.proto"), Server("Drop.proto"), Server("Rate.proto") })
            Assert.Contains("option csharp_namespace = \"GameSDK.Config\";", File.ReadAllLines(file));
        Assert.Contains("RATE_HIGH = 1;", File.ReadAllText(Server("Rate.proto")));
        var item = File.ReadAllText(Client("Item.proto"));
        Assert.Contains("package game.config;", item);
        Assert.Contains("reserved \"old_name\";", item);
        Assert.Contains("repeated Drop drops = 3;", item);
        Assert.Contains("optional string label = 1;", item);
        Assert.DoesNotContain("Rules", item);
        var client = File.ReadAllText(Client("Drop.proto"));
        Assert.Contains("reserved 3;", client);
        Assert.DoesNotContain("rate", client, StringComparison.OrdinalIgnoreCase);
        var server = File.ReadAllText(Server("Drop.proto"));
        Assert.Contains("import \"Rate.proto\";", server);
        Assert.Contains("optional Rate rate = 2;", server);
        Assert.DoesNotContain("label", File.ReadAllText(Server("Item.proto")));
        Assert.Contains("message Rules", File.ReadAllText(Server("Item.proto")));
        var clientRow = Row(Client("Item.json"));
        var serverRow = Row(Server("Item.json"));
        Assert.False(clientRow.TryGetProperty("rules", out _));
        Assert.Equal(100, serverRow.GetProperty("rules").GetProperty("secret").GetInt32());
        Assert.Equal("Label", clientRow.GetProperty("info").GetProperty("label").GetString());
        Assert.False(serverRow.GetProperty("info").TryGetProperty("label", out _));
        Assert.False(serverRow.GetProperty("info").GetProperty("active").GetBoolean());
        foreach (var field in new[] { "drops", "extras" })
        {
            var drop = clientRow.GetProperty(field)[0];
            Assert.False(drop.TryGetProperty("rate", out _));
            Assert.Equal(field == "drops" ? "9007199254740993" : "11", drop.GetProperty("itemId").GetString());
            Assert.Equal(field == "drops" ? "RATE_HIGH" : "RATE_LOW", serverRow.GetProperty(field)[0].GetProperty("rate").GetString());
        }
        Assert.All(sources, p => Assert.Equal(p.Value, File.ReadAllBytes(p.Key)));
        var before = Snapshot();
        Invoke(0, "generate", "--target", "client");
        Invoke(0, "generate", "--all-targets");
        Unchanged(before);

        static JsonElement Row(string path) => JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(path)).GetProperty("rows")[0];
    }

    [Fact]
    public void ValidateEvenExcludedTablesAndStageEveryTargetBeforePublishing()
    {
        Create();
        var shop = Path.Combine(Root, "Shop.xlsx");
        var workbook = File.ReadAllBytes(shop);
        File.Delete(shop);
        Assert.Equal("XLSX_MISSING", Invoke(3, "generate", "--target", "client").GetProperty("code").GetString());
        Assert.False(Directory.Exists(Client("")));
        File.WriteAllBytes(shop, workbook);
        Invoke(0, "generate", "--target", "client");
        Invoke(0, "row", "update", "Item", "--key", "10", "--set", "info.label=Changed");
        Directory.CreateDirectory(Server("Shop.json"));
        var before = Snapshot();
        Assert.Equal("OUTPUT", Invoke(3, "generate", "--all-targets").GetProperty("code").GetString());
        Unchanged(before);
    }

    [Fact]
    public void EmptyTargetRetiresOnlyItsUnmodifiedTablesAndSharedProtocols()
    {
        Create();
        Invoke(0, "generate", "--all-targets");
        File.WriteAllText(Client("Unrelated.json"), "mine");
        var server = File.ReadAllBytes(Server(Manifest));
        var xml = File.ReadAllText(Xml).Replace("index=\"id\"", "index=\"id\" target=\"server\"")
            .Replace(" target=\"client, server\"", "").Replace(" target=\"client\"", "");
        File.WriteAllText(Xml, xml);
        Assert.False(new Workspace(Root).Diff("Item").NeedsSync);
        var stale = Client("Drop.proto");
        var original = File.ReadAllBytes(stale);
        File.WriteAllBytes(stale, [.. original[..^1], 32]);
        var before = Snapshot();
        var error = Invoke(3, "generate", "--all-targets");
        Assert.Equal("CONFLICT", error.GetProperty("code").GetString());
        Assert.Equal(stale, error.GetProperty("file").GetString());
        Unchanged(before);
        File.WriteAllBytes(stale, original);
        Assert.Empty(Invoke(0, "generate", "--target", "client").EnumerateArray());
        Assert.Equal([Manifest, "Unrelated.json"], Directory.GetFiles(Client("")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("mine", File.ReadAllText(Client("Unrelated.json")));
        Assert.Equal(server, File.ReadAllBytes(Server(Manifest)));
        Assert.True(File.Exists(Server("Item.json")));
    }

    [Fact]
    public void RetireTransitiveDependenciesAndRebuildImportsWhenOnlyMemberVisibilityChanges()
    {
        Create();
        var path = Path.Combine(Root, "Drop.struct.xml");
        var restricted = File.ReadAllText(path);
        File.WriteAllText(path, restricted.Replace(" target=\"server\"", ""));
        Invoke(0, "generate", "--all-targets");
        Assert.True(File.Exists(Client("Rate.proto")));
        Assert.Contains("Rate.proto", File.ReadAllText(Client("Drop.proto")));
        File.WriteAllText(path, restricted);
        Assert.False(new Workspace(Root).Diff("Item").NeedsSync);
        Invoke(0, "generate", "--all-targets");
        Assert.False(File.Exists(Client("Rate.proto")));
        Assert.DoesNotContain("Rate.proto", File.ReadAllText(Client("Drop.proto")));
        Assert.DoesNotContain("\"rate\"", File.ReadAllText(Client("Item.json")));
        Assert.True(File.Exists(Server("Rate.proto")));
        Assert.Contains("\"rate\"", File.ReadAllText(Server("Item.json")));
    }

    [Fact]
    public void ProtectUnmanagedFilesAndRecoverMissingManagedFiles()
    {
        Seed();
        Configure();
        Directory.CreateDirectory(Server(""));
        File.WriteAllText(Server("Item.json"), "external data");
        var before = Snapshot();
        Assert.Equal("CONFLICT", Invoke(3, "generate", "--all-targets").GetProperty("code").GetString());
        Unchanged(before);
        File.Delete(Server("Item.json"));
        Invoke(0, "generate", "--all-targets");
        var complete = Snapshot();
        File.Delete(Client("Item.json"));
        File.Delete(Server("Item.proto"));
        Invoke(0, "generate", "--all-targets");
        Unchanged(complete);
    }

    [Fact]
    public void ChangedFilesAndMalformedOrForeignManifestsPreventAllPublication()
    {
        Seed();
        Configure();
        Invoke(0, "generate", "--all-targets");
        var data = Server("Item.json");
        var original = File.ReadAllBytes(data);
        File.WriteAllText(data, "edited");
        Reject("CONFLICT");
        File.WriteAllBytes(data, original);
        var outside = Path.Combine(Root, "Unrelated.json");
        File.WriteAllText(outside, "keep");
        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(outside)));
        foreach (var manifest in new[]
        {
            "bad", "null", "{}", """{"target":"server","files":null}""",
            """{"target":"client","files":{}}""",
            JsonSerializer.Serialize(new { target = "server", files = new Dictionary<string, string> { ["../Unrelated.json"] = hash } }),
            JsonSerializer.Serialize(new { target = "server", files = new Dictionary<string, string> { ["Item.xlsx"] = hash } })
        })
        {
            File.WriteAllText(Server(Manifest), manifest);
            Reject("MANIFEST");
        }

        void Reject(string code)
        {
            var before = Snapshot();
            Assert.Equal(code, Invoke(3, "generate", "--all-targets").GetProperty("code").GetString());
            Unchanged(before);
        }
    }
}
