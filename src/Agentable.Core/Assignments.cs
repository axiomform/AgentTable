using System.Text.Json;

namespace Agentable.Core;

public static class Assignments
{
    // Composite literals replace the entire subtree, including trailing array slots and omitted defaults.
    public static IReadOnlyDictionary<string, string?> Expand(WorkbookLayout layout,
        IReadOnlyDictionary<string, string> assignments)
    {
        Dictionary<string, string?> cells = [];
        foreach (var (path, text) in assignments)
        {
            var node = layout.Find(path);
            if (node.Children.Count == 0)
            {
                Add(path, text);
                continue;
            }
            try
            {
                using var json = JsonDocument.Parse(text);
                if (!Write(node, json.RootElement) && path.EndsWith(']'))
                    throw new TableError("ASSIGNMENT", $"Empty array element at {path}", field: path);
            }
            catch (JsonException ex)
            {
                throw new TableError("ASSIGNMENT", $"Invalid JSON for {path}: {ex.Message}", field: path);
            }
        }
        return cells;

        void Add(string path, string? text)
        {
            if (!cells.TryAdd(path, text))
                throw new TableError("ASSIGNMENT", $"Overlapping assignments for {path}", field: path);
        }

        void Clear(ValueNode node)
        {
            for (int i = node.Start; i < node.Start + node.Width; i++) Add(layout.Columns[i].Name, null);
        }

        // An all-blank array element cannot survive a round trip in the expanded worksheet.
        bool Write(ValueNode node, JsonElement literal)
        {
            TableError Invalid(string reason) => new("ASSIGNMENT", $"Invalid {node.Path}: {reason}", field: node.Path);
            if (node.Field.Type is ArrayFieldType)
            {
                if (literal.ValueKind != JsonValueKind.Array) throw Invalid("expected a JSON array");
                var length = literal.GetArrayLength();
                if (length > node.Children.Count || length < node.Field.MinItems)
                    throw new TableError("ARRAY_LENGTH", $"Invalid array length {length} for {node.Path}", field: node.Path);
                for (int i = 0; i < length; i++)
                    if (!Write(node.Children[i], literal[i])) throw Invalid($"empty array element at index {i}");
                for (int i = length; i < node.Children.Count; i++) Clear(node.Children[i]);
                return length != 0;
            }
            if (node.Field.Type is StructSchema)
            {
                if (literal.ValueKind != JsonValueKind.Object) throw Invalid("expected a JSON object");
                Dictionary<string, JsonElement> members = [];
                foreach (var property in literal.EnumerateObject())
                    if (!members.TryAdd(property.Name, property.Value)) throw Invalid($"duplicate member '{property.Name}'");
                bool populated = false;
                foreach (var child in node.Children)
                {
                    if (members.Remove(child.Field.Name, out var value)) populated |= Write(child, value);
                    else Clear(child);
                }
                if (members.Count > 0) throw Invalid($"unknown member '{members.Keys.First()}'");
                return populated;
            }

            var token = literal.ValueKind;
            var text = node.Field.Scalar switch
            {
                null or ScalarType.String when token == JsonValueKind.String => literal.GetString()!,
                ScalarType.Bool when token is JsonValueKind.True or JsonValueKind.False => literal.GetRawText(),
                ScalarType.Int or ScalarType.UInt or ScalarType.Long or ScalarType.ULong or ScalarType.Float or ScalarType.Double
                    when token == JsonValueKind.Number => literal.GetRawText(),
                _ => throw Invalid($"expected {node.Field.TypeName}")
            };
            if (text.Length == 0 && node.Field.Default != "")
                throw Invalid("empty text would be read as a missing value or a different default");
            Add(node.Path, text);
            return text.Length > 0;
        }
    }

    public static Func<DataRow, bool> Predicate(WorkbookLayout layout, string path, string text)
    {
        if (!layout.ByName.TryGetValue(path, out var column))
            throw new TableError("UNKNOWN_FIELD", $"Expected a scalar or enum path, got '{path}'", field: path);
        var expected = Scalars.Parse(column.Field, text);
        var parts = path.Split('.').Select(PathPart.Parse).ToArray();
        return row =>
        {
            object value = row.Values;
            foreach (var part in parts)
            {
                value = ((IReadOnlyDictionary<string, object>)value)[part.Name];
                if (part.Index is not int index) continue;
                var array = (object[])value;
                if (index >= array.Length) return false;
                value = array[index];
            }
            return Equals(expected, value);
        };
    }
}
