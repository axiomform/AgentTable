using System.Text.Json;
using AgentTable.Application;
using AgentTable.Core;
using AgentTable.Generator;
using Config;
using Google.Protobuf;

namespace AgentTable.Tests;

public sealed class GeneratorTests : TestWorkspace
{
    [Fact]
    public void FileOptionsKeepLiteralNamesAndValuesInOrdinalOrder()
    {
        File.WriteAllText(Path.Combine(Root, "agenttable.yaml"), """
            options:
              php_namespace: 'GameSDK\Config'
              vendor_Name2: '{{ package }}"; option other = "value'
              go_package: example.org/gamesdk/config;configpb
            """);
        var dir = Path.Combine(Root, "out");
        var item = Assert.Single(ConfigGenerator.Generate(Seed().LoadExports(dir, dir)));
        var lines = File.ReadAllLines(item.Proto);
        Assert.Contains("package config;", lines);
        Assert.Equal([
            """option go_package = "example.org/gamesdk/config;configpb";""",
            """option php_namespace = "GameSDK\\Config";""",
            """option vendor_Name2 = "{{ package }}\"; option other = \"value";"""
        ], lines.Where(line => line.StartsWith("option ", StringComparison.Ordinal)));
    }

    [Fact]
    public void InvalidOptionNameInExportBatchFailsBeforeStaging()
    {
        var dir = Path.Combine(Root, "out");
        var batch = Seed().LoadExports(dir, dir);
        var options = new Dictionary<string, string> { ["bad; option other"] = "value" };
        Error("PROTO_OPTION", () => ConfigGenerator.Generate(batch with { Options = options }));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void ConflictingEnumSymbolsCannotBePublished()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <enum name="ItemKind"><value no="0" name="UNKNOWN"/></enum>
              <enum name="Item"><value no="0" name="KIND_UNKNOWN"/></enum>
              <field no="1" name="id" type="int"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        var dir = Path.Combine(Root, "out");
        Error("PROTO_NAME", () => ConfigGenerator.Generate(ws.LoadExports(dir, dir)));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void ScribanSchemaAndJsonMatchCompiledContract()
    {
        File.WriteAllText(Path.Combine(Root, "Example.table.xml"), """
            <table name="Example" index="id" comment="Example">
              <reserved no="9" name="old_field"/>
              <field no="1" name="id" type="int" comment="ID"/>
              <field no="2" name="count" type="uint"/>
              <field no="3" name="sell_price" type="long"/>
              <field no="4" name="uid" type="ulong"/>
              <field no="5" name="rate" type="float"/>
              <field no="6" name="weight" type="double"/>
              <field no="7" name="active" type="bool" default="false"/>
              <field no="8" name="title" type="string" default=""/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Example");
        ws.Add("Example", new Dictionary<string, string>
        {
            ["id"] = "-42",
            ["count"] = "4294967295",
            ["sell_price"] = "-9223372036854775808",
            ["uid"] = "18446744073709551615",
            ["rate"] = "1.25",
            ["weight"] = "1.2345678901234567"
        });
        var proto = Path.Combine(Root, "sdk", "proto");
        var json = Path.Combine(Root, "data");
        var inputs = Directory.GetFiles(Root).ToDictionary(f => f, File.ReadAllBytes);
        var result = Assert.Single(ConfigGenerator.Generate(ws.LoadExports(proto, json)));
        Assert.Equal([Path.Combine(proto, ".agenttable-manifest.json"), result.Proto], Directory.GetFiles(proto).Order(StringComparer.Ordinal));
        Assert.Equal([Path.Combine(json, ".agenttable-manifest.json"), result.Json], Directory.GetFiles(json).Order(StringComparer.Ordinal));
        var expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Example.proto"));
        Assert.Equal(expected.ReplaceLineEndings("\n"), File.ReadAllText(result.Proto));

        var text = File.ReadAllText(result.Json);
        using var document = JsonDocument.Parse(text);
        Assert.Equal("18446744073709551615", document.RootElement.GetProperty("rows")[0].GetProperty("uid").GetString());
        var row = Assert.Single(JsonParser.Default.Parse<ExampleTable>(text).Rows);
        Assert.Equal(-42, row.Id);
        Assert.Equal(uint.MaxValue, row.Count);
        Assert.Equal(long.MinValue, row.SellPrice);
        Assert.Equal(ulong.MaxValue, row.Uid);
        Assert.Equal(1.25f, row.Rate);
        Assert.Equal(1.2345678901234567, row.Weight);
        Assert.True(row.HasActive && row.HasTitle);
        Assert.False(row.Active);
        Assert.Equal("", row.Title);
        ConfigGenerator.Generate(ws.LoadExports(proto, json));
        Assert.Equal(text, File.ReadAllText(result.Json));
        Assert.All(inputs, x => Assert.Equal(x.Value, File.ReadAllBytes(x.Key)));
    }

    [Fact]
    public void EmptyTableAndUtf8AreValidAndOutputIsStaged()
    {
        var ws = Seed();
        var dir = Path.Combine(Root, "out");
        var item = Assert.Single(ConfigGenerator.Generate(ws.LoadExports(dir, dir)));
        Assert.Contains("Café voucher", File.ReadAllText(item.Json));
        Assert.Contains("\"canSell\": false", File.ReadAllText(item.Json));
        Assert.DoesNotContain("// \n", File.ReadAllText(item.Proto));
        ws.Delete("Item", "1");
        ConfigGenerator.Generate(ws.LoadExports(dir, dir));
        Assert.Contains("\"rows\": []", File.ReadAllText(item.Json));
        File.WriteAllText(item.Proto, "original");
        var other = Directory.CreateDirectory(Path.Combine(Root, "other", "Item.json"));
        Error("OUTPUT", () => ConfigGenerator.Generate(ws.LoadExports(dir, other.Parent!.FullName)));
        Assert.Equal("original", File.ReadAllText(item.Proto));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }
}
