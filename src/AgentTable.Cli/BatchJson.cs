using System.Text;
using System.Text.Json;
using AgentTable.Core;

namespace AgentTable.Cli;

internal static class BatchJson
{
    public static RowEdit[] Edits(TableSchema schema, string? file, bool stdin, TextReader input) =>
        Read(file, stdin, input, "operations", (edit, i) =>
            Parse(schema, edit) with { Source = (file, $"operations[{i}]") });

    public static CellRepair[] Repairs(string? file, bool stdin, TextReader input) =>
        Read(file, stdin, input, "repairs", (item, _) =>
        {
            if (item.ValueKind != JsonValueKind.Object || item.GetPropertyCount() != 3)
                throw new TableError("BATCH", "A repair requires location, expect and value");
            return new CellRepair(Literal("location"), Literal("expect"), Literal("value"));

            string Literal(string name) =>
                item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()! : throw new TableError("BATCH", $"Expected a string for {name}");
        });

    internal static T[] Read<T>(string? file, bool stdin, TextReader input, string property, Func<JsonElement, int, T> parse)
    {
        if (stdin == (file != null) || file is "")
            throw new TableError("SELECTION", "Specify exactly one of --file <path> or --stdin");
        int index = -1;
        try
        {
            var text = file == null ? input.ReadToEnd() : new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file));
            using var document = JsonDocument.Parse(text.AsMemory(text.StartsWith('\uFEFF') ? 1 : 0),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 1 ||
                !root.TryGetProperty(property, out var edits) || edits.ValueKind != JsonValueKind.Array ||
                edits.GetArrayLength() == 0)
                throw new TableError("BATCH", $"Expected an object containing only a nonempty {property} array", file);
            var result = new T[edits.GetArrayLength()];
            foreach (var edit in edits.EnumerateArray())
            {
                index++;
                result[index] = parse(edit, index);
            }
            return result;
        }
        catch (TableError ex) when (index >= 0)
        {
            throw new TableError(ex.Code, ex.Message, file, $"{property}[{index}]", ex.Field);
        }
        catch (JsonException ex)
        {
            throw new TableError("BATCH", $"Invalid batch JSON: {ex.Message}", file, $"L{ex.LineNumber + 1}");
        }
        // System.Text.Json also checks escaped surrogate pairs when decoding property names and string values.
        catch (InvalidOperationException ex)
        {
            throw new TableError("BATCH", $"Invalid batch JSON: {ex.Message}", file, index < 0 ? null : $"{property}[{index}]");
        }
        catch (DecoderFallbackException)
        {
            throw new TableError("BATCH", "Batch input must use UTF-8", file);
        }
    }

    private static RowEdit Parse(TableSchema schema, JsonElement edit)
    {
        if (edit.ValueKind != JsonValueKind.Object || !edit.TryGetProperty("op", out var op) ||
            op.ValueKind != JsonValueKind.String)
            throw new TableError("BATCH", "Each operation must be an object with a string op");
        var hasKey = edit.TryGetProperty("key", out var key);
        var hasSet = edit.TryGetProperty("set", out var set);
        var hasClear = edit.TryGetProperty("clear", out var clear);
        var count = edit.GetPropertyCount();
        return op.GetString() switch
        {
            "add" when count == 2 && hasSet => new RowEdit.Add(Values()),
            "update" when hasKey && (hasSet || hasClear) && count == 2 + (hasSet ? 1 : 0) + (hasClear ? 1 : 0) =>
                new RowEdit.Update(Key(), hasSet ? Values() : new Dictionary<string, string>(), hasClear ? Paths() : null),
            "delete" when count == 2 && hasKey => new RowEdit.Delete(Key()),
            _ => throw new TableError("BATCH", "Expected add with set, update with key and set or clear, or delete with key")
        };

        string Key() => Assignments.JsonScalar(schema.Key, key, schema.Index);

        string[] Paths()
        {
            if (clear.ValueKind != JsonValueKind.Array || clear.GetArrayLength() == 0)
                throw new TableError("BATCH", "Expected a nonempty clear array");
            return clear.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } path
                ? path : throw new TableError("BATCH", "Expected a nonempty path in clear")).ToArray();
        }

        Dictionary<string, string> Values()
        {
            if (set.ValueKind != JsonValueKind.Object || set.GetPropertyCount() == 0)
                throw new TableError("BATCH", "Expected a nonempty set object");
            Dictionary<string, string> values = [];
            foreach (var property in set.EnumerateObject())
            {
                var (path, value) = (property.Name, property.Value);
                var field = Assignments.Resolve(schema, path);
                values.Add(path, field.Type is StructSchema or ArrayFieldType
                    ? value.GetRawText() : Assignments.JsonScalar(field, value, path));
            }
            return values;
        }
    }
}
