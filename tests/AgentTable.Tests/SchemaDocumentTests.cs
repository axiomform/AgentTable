using System.Text;
using System.Xml.Linq;
using AgentTable.Application;
using AgentTable.Core;
using AgentTable.IO;

namespace AgentTable.Tests;

public sealed class SchemaDocumentTests : CliWorkspace
{
    private static readonly SchemaOwner Item = new("Item");
    private static readonly SchemaOwner Stack = new(null, "Stack");

    private SchemaDocuments Original()
    {
        _ = new Workspace(Root);
        return new SchemaDocuments(Root, Directory.GetFiles(Root, "*.xml").ToDictionary(p => p, File.ReadAllBytes));
    }

    [Fact]
    public void RenamesFollowBoundPathsInSharedTypesAndRulesAndKeepUnrelatedTokens()
    {
        File.WriteAllText(Xml, """
            <!-- maintenance note -->
            <table name="Item" index="id">
              <field no="1" name="id" type="int"/>
              <field no="2" name="next" type="int" ref="Item.id" presence="optional"/>
              <field no="3" name="cost" type="Stack"/>
              <field no="4" name="items" type="Stack[]" maxItems="2" uniqueBy="id, count"/>
              <rules>
                <unique fields="id, cost.id"/>
                <sequence field="cost.count" start="1" groupBy="id, cost.id"/>
              </rules>
            </table>
            """.ReplaceLineEndings("\r\n"), new UTF8Encoding(true));
        var stack = Path.Combine(Root, "Stack.struct.xml");
        var global = Path.Combine(Root, "Resource.rules.xml");
        File.WriteAllText(stack, """
            <struct name="Stack">
              <field no="1" name="id" type="int" ref="Item.id"/>
              <field no="2" name="count" type="int" comment="id, cost.id"/>
            </struct>
            """);
        File.WriteAllText(Path.Combine(Root, "Other.table.xml"), """
            <table name="Other" index="id"><field no="1" name="id" type="int"/></table>
            """);
        File.WriteAllText(global, """
            <rules name="Resource"><uniqueAcross><field ref="Item.id"/><field ref="Other.id"/></uniqueAcross></rules>
            """);
        var before = Snapshot();
        var source = Original();
        Assert.Equal(3, source.References(Stack, "id").Length);
        Assert.Equal(2, source.References(Stack, null).Length);
        var result = source.Apply([
            new FieldEdit(SchemaAction.Rename, Item, "id", To: "key"),
            new FieldEdit(SchemaAction.Rename, Stack, "id", To: "item_id"),
            new FieldEdit(SchemaAction.Rename, Stack, "count", To: "amount"),
            new FieldEdit(SchemaAction.Rename, Item, "cost", To: "price"),
            new TypeEdit(SchemaAction.Rename, Stack, To: "Reward")
        ]);
        Assert.True(result.Files[Xml].AsSpan().StartsWith(Encoding.UTF8.Preamble));
        var text = Encoding.UTF8.GetString(result.Files[Xml]);
        Assert.Contains("<!-- maintenance note -->\r\n", text);
        Assert.Contains("index=\"key\"", text);
        Assert.Contains("type=\"Reward[]\"", text);
        Assert.Contains("uniqueBy=\"item_id, amount\"", text);
        Assert.Contains("field=\"price.amount\"", text);
        Assert.Contains("groupBy=\"key, price.item_id\"", text);
        Assert.Contains("fields=\"key, price.item_id\"", text);
        Assert.DoesNotContain(stack, result.Files.Keys);
        var renamed = Encoding.UTF8.GetString(result.Files[Path.Combine(Root, "Reward.struct.xml")]);
        Assert.Contains("Item.key", renamed);
        Assert.Contains("id, cost.id", renamed);
        Assert.Contains("Item.key", Encoding.UTF8.GetString(result.Files[global]));
        Assert.Contains("Other.id", Encoding.UTF8.GetString(result.Files[global]));
        Unchanged(before);
    }

    [Fact]
    public void AddMembersSkipsReservedRangeAndPreservesCommentsAndFieldNumbers()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <field no="1" name="id" type="int" />
              <!-- retain the explanation -->
              <field no="2" name="label" type="string" default="" />
              <reserved no="18999" name="last" />
            </table>
            """);
        var result = Original().Apply([
            new FieldEdit(SchemaAction.Drop, Item, "label"),
            new FieldEdit(SchemaAction.Add, Item, "value", new Dictionary<string, string>
                { ["type"] = "string", ["comment"] = " <safe> & \"quoted\" " })
        ]);
        var table = XElement.Parse(Encoding.UTF8.GetString(result.Files[Xml]));
        var reserved = table.Elements("reserved").First();
        Assert.Equal("label", (string?)reserved.Attribute("name"));
        Assert.Equal(2, (int)reserved.Attribute("no")!);
        Assert.Single(table.Nodes().OfType<XComment>());
        var value = table.Elements("field").Last();
        Assert.Equal(20000, (int)value.Attribute("no")!);
        Assert.Equal(" <safe> & \"quoted\" ", (string?)value.Attribute("comment"));
    }

    [Fact]
    public void RuleIndexesAreRelativeToTheOriginalDocument()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <field no="1" name="id" type="int"/>
              <rules>
                <sequence field="id" start="1"/>
                <rowCount min="1"/>
              </rules>
            </table>
            """);
        var ws = new Workspace(Root);
        var keys = ws.RuleKeys(Xml);
        var drop = new RuleEdit(SchemaAction.Drop, "Item", false, Index: 0, Expect: keys[0]);
        Error("CONFLICT", () => Original().Apply([drop with { Expect = keys[1] }]));
        Error("SCHEMA_EDIT", () => Original().Apply([drop, drop]));
        var result = Original().Apply([drop, drop with { Index = 1, Expect = keys[1] }]);
        Assert.DoesNotContain("<rules", Encoding.UTF8.GetString(result.Files[Xml]));
    }
}
