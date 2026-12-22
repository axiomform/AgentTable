using System.Text;
using System.Text.Json;
using AgentTable.Application;
using AgentTable.Cli;
using AgentTable.Core;

namespace AgentTable.Tests;

public abstract class SchemaCliWorkspace : CliWorkspace
{
    protected JsonElement Change(params string[] args)
    {
        var before = Snapshot();
        var plan = Invoke(0, ["schema", .. args, "--dry-run"]);
        Unchanged(before);
        var result = Invoke(0, ["schema", .. args, "--if-match", plan.GetProperty("planRevision").GetString()!]);
        Assert.Equal(plan.GetProperty("planRevision").GetString(), result.GetProperty("planRevision").GetString());
        if (args[0] != "recover")
        {
            var backup = result.GetProperty("backup");
            Assert.True(Directory.Exists(backup.GetProperty("directory").GetString()));
        }
        return result;
    }

    protected JsonElement Batch(string json, int code = 0)
    {
        var before = Snapshot();
        var preview = Pipe(json, code, "schema", "apply", "--stdin", "--dry-run");
        Unchanged(before);
        if (code != 0) return preview.GetProperty("diagnostics")[0];
        var token = preview.GetProperty("data").GetProperty("planRevision").GetString()!;
        return Pipe(json, 0, "schema", "apply", "--stdin", "--if-match", token).GetProperty("data");
    }

}

public sealed class SchemaCliTests : SchemaCliWorkspace
{
    [Fact]
    public void FieldCommandsPreserveIdentityAndDistinguishEmptyDefaultsFromAbsence()
    {
        Seed();
        var before = Snapshot();
        Assert.Equal("ARGUMENT", Invoke(2, "schema", "field", "drop", "Item", "name").GetProperty("code").GetString());
        Assert.Equal("REQUIRED", Invoke(3, "schema", "field", "add", "Item", "code", "--type", "string",
            "--dry-run").GetProperty("code").GetString());
        Assert.Equal("SCHEMA_EDIT", Invoke(3, "schema", "field", "update", "Item", "price", "--type", "long",
            "--dry-run").GetProperty("code").GetString());
        Unchanged(before);
        Change("field", "add", "Item", "description", "--type", "string", "--no", "12", "--default", "");
        Assert.Equal("", Invoke(0, "row", "get", "Item", "--key", "1").GetProperty("description").GetString());
        Change("field", "update", "Item", "description", "--unset", "default", "--presence", "optional",
            "--max-length", "8", "--pattern", "[a-z]*");
        Assert.False(Invoke(0, "row", "get", "Item", "--key", "1").TryGetProperty("description", out _));
        Change("field", "rename", "Item", "description", "summary");
        var current = new Workspace(Root);
        Assert.Equal(12, current.Find("Item").Schema.GetField("summary").No);
        var saved = Change("field", "drop", "Item", "summary");
        Assert.Equal(new Reserved(12, "summary"), new Workspace(Root).Find("Item").Schema.Reserved.Single());
        Change("restore", saved.GetProperty("backup").GetProperty("id").GetString()!);
        Assert.Equal(12, new Workspace(Root).Find("Item").Schema.GetField("summary").No);
        var result = Change("field", "update", "Item", "price", "--type", "long", "--convert");
        var value = result.GetProperty("tables")[0].GetProperty("values").GetProperty("examples")[0];
        Assert.Equal(100, value.GetProperty("before").GetInt32());
        Assert.Equal("100", value.GetProperty("after").GetString());
    }

    [Fact]
    public void BatchAcceptsEquivalentPayloadsAndProtectsPreviewedOperations()
    {
        Seed();
        const string first = """
            {"operations":[
              {"op":"field.add","table":"Item","name":"label","type":"string","fill":"  =A2  ","maxLength":10},
              {"op":"field.update","table":"Item","field":"price","set":{"min":"0","max":"200"}},
              {"op":"field.rename","table":"Item","field":"price","to":"cost"},
              {"op":"rule.add","table":"Item","rule":{"type":"rowCount","min":1,"max":4}}
            ]}
            """;
        var file = Path.Combine(Root, "batch input.json");
        File.WriteAllText(file, first, new UTF8Encoding(true));
        var before = Snapshot();
        var preview = Invoke(0, "schema", "apply", "--file", file, "--dry-run");
        var revision = preview.GetProperty("planRevision").GetString()!;
        var changed = Pipe(first.Replace("A2", "A3"), 3, "schema", "apply", "--stdin", "--if-match", revision);
        Assert.Equal("CONFLICT", changed.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Unchanged(before);
        Pipe(first.Replace("\"min\":\"0\",\"max\":\"200\"", "\"max\":\"200\", \"min\":\"0\""), 0,
            "schema", "apply", "--stdin", "--if-match", revision);
        var result = Invoke(0, "row", "get", "Item", "--key", "1");
        Assert.Equal("  =A2  ", result.GetProperty("label").GetString());
        Assert.Equal(100, result.GetProperty("cost").GetInt32());
        Assert.False(result.TryGetProperty("price", out _));
        Assert.Equal("rowCount", Invoke(0, "schema", "show", "Item").GetProperty("rules")[0].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("""{"operations":[]}""")]
    [InlineData("""{"operations":[{"op":"field.drop","table":"Item","field":"name","force":true}]}""")]
    [InlineData("""{"operations":[{"op":"field.drop","op":"field.add","table":"Item","name":"x","type":"int"}]}""")]
    [InlineData("""{"operations":[{"op":"field.update","table":"Item","field":"price","set":{"no":4}}]}""")]
    [InlineData("""{"operations":[{"op":"field.update","table":"Item","field":"price","set":{"default":null}}]}""")]
    [InlineData("""{"operations":[{"op":"field.update","table":"Item","field":"price","set":{"default":3}}]}""")]
    [InlineData("""{"operations":[{"op":"field.add","table":"Item","name":"x","type":"int","unique":"false"}]}""")]
    [InlineData("""{"operations":[{"op":"field.add","table":"Item","name":"x","type":"int","fill":42}]}""")]
    [InlineData("""{"operations":[{"op":"rule.drop","table":"Item","index":0}]}""")]
    [InlineData("""{"operations":[{"op":"enum.rename","enum":"Status","name":"OK","to":"VALID"}]}""")]
    [InlineData("""{"operations":[{"op":"type.add","name":"Bad","kind":"enum","values":[{"name":"OK","no":0,"unused":2}]}]}""")]
    [InlineData("""{"operations":[{"op":"xml.write","file":"Item.table.xml"}]}""")]
    public void BatchesRejectUnknownDuplicateAndMistypedMembers(string json)
    {
        Seed();
        Assert.Equal("BATCH", Batch(json, 3).GetProperty("code").GetString());
    }

    [Fact]
    public void RepeatingAnAttributeCannotRewriteUnrelatedXmlFormatting()
    {
        File.WriteAllText(Xml, "<table name='Item' index='id'><field name='id' no='1' type='int' min='0'/></table>");
        var original = File.ReadAllBytes(Xml);
        var error = Invoke(3, "schema", "field", "update", "Item", "id", "--min", "0", "--dry-run");
        Assert.Equal("SCHEMA_EDIT", error.GetProperty("code").GetString());
        var batch = Batch("""
            {"operations":[
              {"op":"field.update","table":"Item","field":"id","set":{"min":"0"}},
              {"op":"type.add","name":"Point","kind":"struct","fields":[{"name":"x","type":"int"}]}
            ]}
            """);
        var file = batch.GetProperty("files").EnumerateArray().Single(f => f.GetProperty("path").GetString() == Xml);
        Assert.Equal("read", file.GetProperty("action").GetString());
        Assert.DoesNotContain(batch.GetProperty("changes").EnumerateArray(), e => e.GetProperty("file").GetString() == Xml);
        Assert.Equal(original, File.ReadAllBytes(Xml));
    }

    [Theory]
    [InlineData("""{"op":"table.rekey","table":"Item","field":"bad\u0001key"}""", "FIELD_NAME")]
    [InlineData("""{"op":"type.add","kind":"enum","name":"Grade","dir":"dir\u0000name"}""", "DIRECTORY")]
    public void InvalidKeysAndDirectoriesIdentifyTheOperation(string operation, string code)
    {
        Seed();
        var error = Batch("{\"operations\":[" + operation + "]}", 3);
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.Equal("operations[0]", error.GetProperty("location").GetString());
    }

    [Fact]
    public void RequiresExactlyOneBatchInputAndKeepsOperationPositions()
    {
        Seed();
        var before = Snapshot();
        var file = Path.Combine(Root, "does-not-exist.json");
        Assert.Equal("SELECTION", Invoke(3, "schema", "apply", "--dry-run").GetProperty("code").GetString());
        Assert.Equal("SELECTION", Invoke(3, "schema", "apply", "--dry-run", "--stdin", "--file", file)
            .GetProperty("code").GetString());
        var error = Batch("""
            {"operations":[
              {"op":"type.add","kind":"struct","name":"Reward","fields":[{"name":"id","type":"int"}]},
              {"op":"field.update","table":"Item","field":"price","set":{"max":"10"},"unset":["max"]}
            ]}
            """, 3);
        Assert.Equal("operations[1]", error.GetProperty("location").GetString());
        Unchanged(before);
    }

    [Fact]
    public void TypesAndMembersCanBeManagedBeforeWorkbookCreation()
    {
        Invoke(0, "schema", "create", "Item");
        Change("type", "add", "Rarity", "--kind", "enum", "--dir", "Types", "--value", "NONE=0", "--value", "RARE=2");
        Change("enum", "add", "Rarity", "EPIC", "--no", "3");
        Change("enum", "update", "Rarity", "EPIC", "--comment", "Epic tier");
        Change("type", "add", "Stack", "--kind", "struct", "--field", "count:int", "--field", "rarity:Rarity");
        Change("field", "update", "Stack", "rarity", "--shared", "--default", "NONE");
        Change("field", "add", "Stack", "amount", "--shared", "--type", "long", "--presence", "optional");
        Change("type", "update", "Stack", "--comment", "Stack definition");
        Change("type", "add", "Info", "--table", "Item", "--kind", "struct", "--field", "cost:Stack");
        Change("field", "add", "Item", "info", "--type", "Info");
        Change("field", "rename", "Item", "cost", "reward", "--local", "Info");
        Assert.Equal("info.reward", Invoke(0, "schema", "refs", "Stack").GetProperty("uses")[0].GetProperty("path").GetString());
        Change("type", "rename", "Info", "Metadata", "--table", "Item");
        Change("type", "rename", "Stack", "Reward");
        Assert.False(File.Exists(Path.Combine(Root, "Stack.struct.xml")));
        Assert.True(File.Exists(Path.Combine(Root, "Reward.struct.xml")));
        Assert.False(File.Exists(Xlsx));
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["info.reward.count"] = "4" });
        Change("type", "rename", "Rarity", "Grade");
        Change("enum", "drop", "Grade", "EPIC");
        Assert.True(File.Exists(Path.Combine(Root, "Types", "Grade.enum.xml")));
        var grade = new Workspace(Root).SharedTypes.OfType<EnumSchema>().Single();
        Assert.Equal(new Reserved(3, "EPIC"), Assert.Single(grade.Reserved));
        var before = Snapshot();
        Assert.Equal("UNKNOWN_TYPE", Invoke(3, "schema", "type", "drop", "Grade", "--dry-run").GetProperty("code").GetString());
        Assert.Equal("ENUM_ZERO", Invoke(3, "schema", "enum", "drop", "Grade", "NONE", "--dry-run").GetProperty("code").GetString());
        Unchanged(before);
        Batch("""
            {"operations":[
              {"op":"field.drop","table":"Item","field":"info"},
              {"op":"type.drop","table":"Item","name":"Metadata"},
              {"op":"type.drop","name":"Reward"},
              {"op":"type.drop","name":"Grade"}
            ]}
            """);
        Assert.Empty(new Workspace(Root).SharedTypes);
        Assert.False(File.Exists(Path.Combine(Root, "Types", "Grade.enum.xml")));
        Invoke(0, "validate");
    }

    [Fact]
    public void GlobalAndTableRuleCommandsGuardOriginalContents()
    {
        Seed();
        Invoke(0, "schema", "create", "Shop");
        Invoke(0, "xlsx", "create", "Shop");
        Invoke(0, "row", "add", "Shop", "--set", "id=2");
        Change("rule", "add", "Item", "--type", "unique", "--fields", "name,price");
        Change("rule", "add", "Item", "--type", "sequence", "--field", "id", "--start", "1", "--group-by", "name");
        var rules = Invoke(0, "schema", "show", "Item").GetProperty("rules");
        var digest = rules[1].GetProperty("digest").GetString()!;
        Assert.Equal(1, rules[1].GetProperty("index").GetInt32());
        Assert.Equal("CONFLICT", Invoke(3, "schema", "rule", "drop", "Item", "0", "--expect", digest, "--dry-run")
            .GetProperty("code").GetString());
        Change("rule", "update", "Item", "1", "--expect", digest, "--type", "rowCount", "--min", "1");
        Change("rule", "drop", "Item", "0", "--expect", rules[0].GetProperty("digest").GetString()!);
        Change("rule", "add", "Resources", "--global", "--dir", "Rules", "--type", "uniqueAcross", "--fields", "Item.id,Shop.id");
        var resource = Path.Combine(Root, "Rules", "Resources.rules.xml");
        Assert.True(File.Exists(resource));
        string Key() => Invoke(0, "schema", "rules")[0].GetProperty("rules")[0].GetProperty("digest").GetString()!;
        Change("rule", "update", "Resources", "0", "--global", "--expect", Key(), "--type", "uniqueAcross",
            "--fields", "Shop.id,Item.id");
        Change("rule", "drop", "Resources", "0", "--global", "--expect", Key());
        Assert.False(File.Exists(resource));
        Assert.Equal(0, Invoke(0, "schema", "rules").GetArrayLength());
    }

    [Fact]
    public void TemporaryRecoveryUsesTheJournalWithoutOpeningPartiallyMigratedXml()
    {
        Seed();
        var before = Snapshot();
        var result = Change("field", "drop", "Item", "name");
        var backup = result.GetProperty("backup").GetProperty("directory").GetString()!;
        var journal = Path.Combine(Root, ".agenttable", "transactions", "pending.json");
        File.Copy(Path.Combine(backup, "manifest.json"), journal);
        File.WriteAllBytes(Xml, before[Xml]);
        Assert.Equal("RECOVERY_REQUIRED", Invoke(3, "schema", "list").GetProperty("code").GetString());
        var recovery = Change("recover");
        Assert.Equal(Xlsx, recovery.GetProperty("files")[0].GetProperty("path").GetString());
        Assert.False(File.Exists(journal));
        Assert.Equal(before[Xlsx], File.ReadAllBytes(Xlsx));
        Invoke(0, "validate");
    }

    [Fact]
    public void HelpExampleAndCliFieldCommandHaveTheSameBatchSemantics()
    {
        Seed();
        var output = new StringWriter();
        Assert.Equal(0, CliApp.Run(["schema", "apply", "--help"], output, TextWriter.Null));
        var help = output.ToString();
        var example = help[help.IndexOf('{')..(help.LastIndexOf('}') + 1)];
        Batch(example);
        var preview = Invoke(0, "schema", "field", "update", "Item", "weight", "--max", "20", "--dry-run");
        Pipe("""{"operations":[{"op":"field.update","table":"Item","field":"weight","set":{"max":"20"}}]}""", 0,
            "schema", "apply", "--stdin", "--if-match", preview.GetProperty("planRevision").GetString()!);
    }
}
