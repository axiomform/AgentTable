using System.Text;
using System.Text.Json;
using Agentable.Core;

namespace Agentable.Cli;

internal static class BatchJson
{
    public static RowEdit[] Read(TableSchema schema, string? file, bool stdin, TextReader input)
    {
        if (stdin == (file != null) || file is "")
            throw new TableError("SELECTION", "Specify exactly one of --file <path> or --stdin");
        try
        {
            var text = file == null ? input.ReadToEnd() : new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file));
            using var document = JsonDocument.Parse(text.AsMemory(text.StartsWith('\uFEFF') ? 1 : 0),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 1 ||
                !root.TryGetProperty("operations", out var edits) || edits.ValueKind != JsonValueKind.Array ||
                edits.GetArrayLength() == 0)
                throw new TableError("BATCH", "Expected an object containing only a nonempty operations array", file);
            var result = new RowEdit[edits.GetArrayLength()];
            int index = 0;
            foreach (var edit in edits.EnumerateArray())
            {
                try { result[index] = Parse(schema, edit); }
                catch (TableError ex)
                {
                    throw new TableError(ex.Code, ex.Message, file, $"operations[{index}]", ex.Field);
                }
                index++;
            }
            return result;
        }
        catch (JsonException ex)
        {
            throw new TableError("BATCH", $"Invalid batch JSON: {ex.Message}", file, $"L{ex.LineNumber + 1}");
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
        var count = edit.GetPropertyCount();
        return op.GetString() switch
        {
            "add" when count == 2 && hasSet => new RowEdit.Add(Values()),
            "update" when count == 3 && hasSet && hasKey => new RowEdit.Update(Key(), Values()),
            "delete" when count == 2 && hasKey => new RowEdit.Delete(Key()),
            _ => throw new TableError("BATCH", "Expected add with set, update with key and set, or delete with key")
        };

        string Key() => Assignments.JsonScalar(schema.Key, key, schema.Index);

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
