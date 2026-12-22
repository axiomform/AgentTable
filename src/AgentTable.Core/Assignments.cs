using System.Text.Json;

namespace AgentTable.Core;

public static class Assignments
{
    public static Field Resolve(TableSchema table, string path)
    {
        if (!table.Details.TryGetValue(Root(path), out var detail)) return table.Layout.Find(path).Field;
        if (path == detail.Field.Name) return detail.Field;
        return detail.Layout.Find(DetailPath(detail, path).Normalized).Field;
    }

    public static string JsonScalar(Field field, JsonElement literal, string path)
    {
        var token = literal.ValueKind;
        var text = field.Scalar switch
        {
            null or ScalarType.String when token == JsonValueKind.String => literal.GetString()!,
            ScalarType.Long or ScalarType.ULong when token == JsonValueKind.String => literal.GetString()!,
            ScalarType.Long or ScalarType.ULong => throw Invalid($"expected a decimal string for {field.TypeName}"),
            ScalarType.Bool when token is JsonValueKind.True or JsonValueKind.False => literal.GetRawText(),
            ScalarType.Int or ScalarType.UInt or ScalarType.Float or ScalarType.Double
                when token == JsonValueKind.Number => literal.GetRawText(),
            _ => throw Invalid($"expected {field.TypeName}")
        };
        if (text.Length == 0 && field.Default != "")
            throw Invalid("empty text would be read as a missing value or a different default");
        return text;

        TableError Invalid(string reason) => new("ASSIGNMENT", $"Invalid {path}: {reason}", field: path);
    }

    public static string Root(string path)
    {
        var separator = path.IndexOfAny(['[', '.']);
        return separator < 0 ? path : path[..separator];
    }

    public sealed record DetailEdits(bool Replace, SortedDictionary<int, IReadOnlyDictionary<string, string?>> Elements);

    public static DetailEdits ExpandDetail(DetailSchema detail, IReadOnlyDictionary<string, string> assignments)
    {
        var name = detail.Field.Name;
        var replace = assignments.TryGetValue(name, out var text);
        var result = new DetailEdits(replace, []);
        if (replace)
        {
            if (assignments.Count > 1) throw new TableError("ASSIGNMENT", $"Overlapping assignments for {name}", field: name);
            try
            {
                using var json = JsonDocument.Parse(text!);
                if (json.RootElement.ValueKind != JsonValueKind.Array)
                    throw new TableError("ASSIGNMENT", $"Expected a JSON array for {name}", field: name);
                var length = json.RootElement.GetArrayLength();
                if (length < detail.Field.MinItems || length > (detail.Field.MaxItems ?? DetailSchema.MaxRows))
                    throw new TableError("ARRAY_LENGTH", $"Invalid array length {length} for {name}", field: name);
                foreach (var element in json.RootElement.EnumerateArray())
                {
                    var entry = new Dictionary<string, string> { [name] = element.GetRawText() };
                    result.Elements.Add(result.Elements.Count, Expand(detail.Layout, entry, jsonLiterals: true));
                }
            }
            catch (JsonException ex)
            {
                throw new TableError("ASSIGNMENT", $"Invalid JSON for {name}: {ex.Message}", field: name);
            }
        }
        else
        {
            Dictionary<int, Dictionary<string, string>> grouped = [];
            foreach (var (path, value) in assignments)
            {
                var (index, normalized) = DetailPath(detail, path);
                if (!grouped.TryGetValue(index, out var item)) grouped[index] = item = [];
                item.Add(normalized, value);
            }
            foreach (var (index, item) in grouped) result.Elements.Add(index, Expand(detail.Layout, item));
        }
        return result;
    }

    private static (int Index, string Normalized) DetailPath(DetailSchema detail, string path)
    {
        var head = path.Split('.', 2)[0];
        var part = PathPart.Parse(head);
        if (part.Index is not int index || index < 0 || index >= detail.Field.MaxItems)
            throw new TableError("UNKNOWN_FIELD", $"Expected a valid array index in '{path}'", field: path);
        return (index, part.Name + path[head.Length..]);
    }

    // Composite literals replace the entire subtree, including trailing array slots and omitted defaults.
    public static IReadOnlyDictionary<string, string?> Expand(WorkbookLayout layout,
        IReadOnlyDictionary<string, string> assignments, bool jsonLiterals = false)
    {
        Dictionary<string, string?> cells = [];
        foreach (var (path, text) in assignments)
        {
            var node = layout.Find(path);
            if (node.Children.Count == 0 && !jsonLiterals)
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
            // Reading an escaped name or value can reject unpaired surrogates after parsing.
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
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

            var text = JsonScalar(node.Field, literal, node.Path);
            Add(node.Path, text);
            return text.Length > 0;
        }
    }

    public static Func<DataRow, bool> Predicate(TableSchema table, string path, string text)
    {
        var field = Resolve(table, path);
        if (field.Type is StructSchema or ArrayFieldType)
            throw new TableError("UNKNOWN_FIELD", $"Expected a scalar or enum path, got '{path}'", field: path);
        var expected = Scalars.Parse(field, text);
        var get = Accessor(path);
        return row => Equals(expected, get(row));
    }

    public static Func<DataRow, object?> Selector(TableSchema table, string path)
    {
        Resolve(table, path);
        return Accessor(path);
    }

    // Clearing a member must neither create a new element nor erase its last physical cell.
    internal static void CheckElement(DataRow row, string path)
    {
        var end = path.LastIndexOf(']');
        if (end >= 0 && Accessor(path[..(end + 1)])(row) == null)
            throw new TableError("ASSIGNMENT", $"Clearing {path} requires an existing element that remains present", field: path);
    }

    private static Func<DataRow, object?> Accessor(string path)
    {
        var parts = path.Split('.').Select(PathPart.Parse).ToArray();
        return row =>
        {
            object value = row.Values;
            foreach (var part in parts)
            {
                if (!((IReadOnlyDictionary<string, object>)value).TryGetValue(part.Name, out var member)) return null;
                value = member;
                if (part.Index is not int index) continue;
                var array = (object[])value;
                if (index >= array.Length) return null;
                value = array[index];
            }
            return value;
        };
    }
}
