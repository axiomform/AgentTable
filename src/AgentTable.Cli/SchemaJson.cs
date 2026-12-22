using System.Globalization;
using System.Text.Json;
using AgentTable.Core;

namespace AgentTable.Cli;

// Consume each property exactly once. Keep XML literals as strings so that empty
// strings, numeric spelling, spaces and 64-bit defaults are not reinterpreted.
internal sealed class SchemaJson
{
    private readonly Dictionary<string, JsonElement> members;

    private SchemaJson(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid("Expected an object");
        members = value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
    }

    public static SchemaEdit[] Read(string? file, bool stdin, TextReader input) =>
        BatchJson.Read(file, stdin, input, "operations", (value, i) =>
            new SchemaJson(value).Parse().Select(e => e with { SourceIndex = i }).ToArray())
            .SelectMany(e => e).ToArray();

    private static TableError Invalid(string message) => new("BATCH", message);

    private string? Optional(string key)
    {
        if (!members.Remove(key, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String) throw Invalid($"Expected a string for '{key}'");
        return value.GetString();
    }

    private string Text(string key) => Optional(key) ?? throw Invalid($"Missing '{key}'");

    private static int Number(string key, JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 0
            ? number : throw Invalid($"Expected a nonnegative integer for '{key}'");

    private int? Integer(string key) => members.Remove(key, out var value) ? Number(key, value) : null;

    private static bool Boolean(string key, JsonElement value) =>
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() :
            throw Invalid($"Expected a boolean for '{key}'");

    private bool Flag(string key) => members.Remove(key, out var value) && Boolean(key, value);

    private JsonElement[]? Array(string key)
    {
        if (!members.Remove(key, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            throw Invalid($"Expected a nonempty array for '{key}'");
        return value.EnumerateArray().ToArray();
    }

    private string[]? Unset() => Array("unset")?.Select(e => e.ValueKind == JsonValueKind.String
        ? e.GetString()! : throw Invalid("Expected attribute names in 'unset'")).ToArray();

    private string? UpdatedComment()
    {
        if (members.ContainsKey("comment")) return Text("comment");
        if (Unset() is ["comment"]) return null;
        throw Invalid("Set a comment or unset only comment");
    }

    private void Finish()
    {
        if (members.Count != 0) throw Invalid($"Unexpected property '{members.Keys.First()}'");
    }

    private SchemaJson Object(string key) => members.Remove(key, out var value) ? new(value) : throw Invalid($"Missing '{key}'");

    private Dictionary<string, string> Attributes(bool rule = false)
    {
        Dictionary<string, string> result = [];
        foreach (var (key, value) in members.ToArray())
        {
            if (!rule && !FieldEdit.Attributes.Contains(key)) throw Invalid($"Unknown field attribute '{key}'");
            result[key] = key switch
            {
                "minItems" or "maxItems" or "minLength" or "maxLength" or "sourceMaxLength" => Numeric(),
                "min" or "max" when rule => Numeric(),
                "unique" or "uniqueItems" => Boolean(key, value) ? "true" : "false",
                _ => Text(key)
            };
            members.Remove(key);
            string Numeric() => Number(key, value).ToString(CultureInfo.InvariantCulture);
        }
        if (result.Count == 0) throw Invalid("Expected nonempty attributes");
        return result;
    }

    private FieldEdit AddField(SchemaOwner scope)
    {
        var name = Text("name");
        var no = Integer("no");
        var fill = Optional("fill");
        if (!members.ContainsKey("type")) throw Invalid("A new field requires type");
        return new(SchemaAction.Add, scope, name, Attributes(), No: no, Fill: fill);
    }

    private SchemaEdit Field(SchemaAction action)
    {
        var scope = new SchemaOwner(Optional("table"), Optional("owner"));
        if (scope.Table == null && scope.Type == null) throw Invalid("Expected a table or type owner");
        if (action == SchemaAction.Add) return AddField(scope);
        var name = Text("field");
        return action switch
        {
            SchemaAction.Update => new FieldEdit(action, scope, name,
                members.ContainsKey("set") ? Object("set").Attributes() : null, Unset(),
                Convert: Flag("convert"), Drop: Flag("drop"), Relayout: Flag("relayout"), Promote: Flag("promote")),
            SchemaAction.Rename => new FieldEdit(action, scope, name, To: Text("to")),
            _ => new FieldEdit(action, scope, name)
        };
    }

    private EnumEdit Symbol(SchemaAction action, SchemaOwner scope)
    {
        var name = Text("name");
        return action switch
        {
            SchemaAction.Add => new(action, scope, name, Integer("no") ?? throw Invalid("Missing enum number"), Optional("comment")),
            SchemaAction.Update => new(action, scope, name, Comment: UpdatedComment()),
            SchemaAction.Drop => new(action, scope, name),
            _ => throw Invalid("Enum symbols cannot be renamed")
        };
    }

    private SchemaEdit[] Type(SchemaAction action)
    {
        var scope = new SchemaOwner(Optional("table"), Text("name"));
        if (action == SchemaAction.Update) return [new TypeEdit(action, scope, Comment: UpdatedComment())];
        if (action == SchemaAction.Rename) return [new TypeEdit(action, scope, To: Text("to"))];
        if (action == SchemaAction.Drop) return [new TypeEdit(action, scope)];
        var kind = Text("kind");
        List<SchemaEdit> result = [new TypeEdit(action, scope, kind, Comment: Optional("comment"), Directory: Optional("dir"))];
        foreach (var child in Array(kind == "struct" ? "fields" : "values") ?? [])
        {
            var item = new SchemaJson(child);
            result.Add(kind == "struct" ? item.AddField(scope) : item.Symbol(SchemaAction.Add, scope));
            item.Finish();
        }
        return result.ToArray();
    }

    private RuleEdit Rule(SchemaAction action)
    {
        var global = Optional("global");
        var scope = global ?? Text("table");
        int? index = action == SchemaAction.Add ? null : Integer("index") ?? throw Invalid("Missing rule index");
        var expect = action == SchemaAction.Add ? null : Text("expect");
        var directory = action == SchemaAction.Add && global != null ? Optional("dir") : null;
        if (action == SchemaAction.Drop) return new(action, scope, global != null, Index: index, Expect: expect);
        if (action == SchemaAction.Rename) throw Invalid("Rules cannot be renamed");
        var rule = Object("rule");
        return new(action, scope, global != null, rule.Text("type"), rule.Attributes(true), index, expect, directory);
    }

    private SchemaEdit[] Parse()
    {
        var op = Text("op");
        if (op == "table.update")
        {
            var table = Text("table");
            string? display = null;
            if (members.ContainsKey("set"))
            {
                var set = Object("set");
                display = set.Text("display");
                set.Finish();
            }
            else if (Unset() is not ["display"]) throw Invalid("Set or unset only display");
            Finish();
            return [new DisplayEdit(table, display)];
        }
        if (op == "table.rekey")
        {
            var edit = new RekeyEdit(Text("table"), Text("field"));
            Finish();
            return [edit];
        }
        var parts = op.Split('.');
        if (parts.Length != 2) throw Invalid($"Unknown operation '{op}'");
        var action = parts[1] switch
        {
            "add" => SchemaAction.Add,
            "update" => SchemaAction.Update,
            "rename" => SchemaAction.Rename,
            "drop" => SchemaAction.Drop,
            _ => throw Invalid($"Unknown operation '{op}'")
        };
        SchemaEdit[] result = parts[0] switch
        {
            "field" => [Field(action)],
            "type" => Type(action),
            "enum" => [Symbol(action, new(Optional("table"), Text("enum")))],
            "rule" => [Rule(action)],
            _ => throw Invalid($"Unknown operation '{op}'")
        };
        Finish();
        return result;
    }
}
