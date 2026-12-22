namespace AgentTable.Core;

public sealed record ColumnSchema(Field Field, ColumnBinding Binding)
{
    public string Name => Binding.Name;
}

// Each row on a detail sheet stores one element. The [] marker belongs to layout paths only.
public sealed class DetailSchema
{
    public const int MaxRows = 1_048_575;
    public static readonly Field Position = new(0, "position", new ScalarFieldType(ScalarType.Int),
        Min: "0", Max: (MaxRows - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
    public Field Field { get; }
    public WorkbookLayout Layout { get; }
    public IReadOnlyList<ColumnSchema> Columns { get; }

    public DetailSchema(Field field)
    {
        Field = field;
        Layout = LayoutCompiler.Compile([field.AsElement()], "");
        if (Layout.Columns.Count + 2 > LayoutCompiler.MaxColumns)
            throw new TableError("SCHEMA_SIZE", $"Worksheet {field.Name} needs space for owner_key and position");
        Columns = Layout.Columns.Select(c =>
        {
            var name = c.Name.Insert(field.Name.Length, "[]");
            var binding = c.Binding with
            {
                Name = name, NumberPath = c.Binding.NumberPath.Insert(field.No.ToString().Length, "[]")
            };
            return new ColumnSchema(c.Field with { Name = name }, binding);
        }).ToArray();
    }

    public static string Sheet(string path)
    {
        var marker = path.IndexOf("[]", StringComparison.Ordinal);
        return marker < 0 ? "Data" : path[..marker];
    }

    public static string Header(string path)
    {
        var marker = path.IndexOf("[]", StringComparison.Ordinal);
        if (marker < 0) return path;
        return marker + 2 == path.Length ? "value" : path[(marker + 3)..];
    }
}

// A node covers a contiguous range in schema order, regardless of physical Excel column order.
public sealed record ValueNode(string Path, Field Field, int Start, int Width, IReadOnlyList<ValueNode> Children);

public sealed class WorkbookLayout(IReadOnlyList<ValueNode> roots, IReadOnlyList<ColumnSchema> columns,
    IReadOnlyDictionary<string, ValueNode> nodes)
{
    public IReadOnlyList<ValueNode> Roots { get; } = roots;
    public IReadOnlyList<ColumnSchema> Columns { get; } = columns;
    public IReadOnlyDictionary<string, ColumnSchema> ByName { get; } = columns.ToDictionary(c => c.Name);
    public ValueNode Find(string path) => nodes.TryGetValue(path, out var node)
        ? node : throw new TableError("UNKNOWN_FIELD", $"Unknown field path '{path}'", field: path);
}

public static class LayoutCompiler
{
    public const int MaxColumns = 16384;
    public const int MaxDepth = 16;

    public static WorkbookLayout Compile(IReadOnlyList<Field> fields, string index)
    {
        List<ColumnSchema> columns = [];
        Dictionary<string, ValueNode> nodes = [];
        var roots = fields.Select(f => Visit(f, f.Name, f.No.ToString(), "", 0)).ToArray();
        return new(roots, columns, nodes);

        ValueNode Visit(Field field, string path, string numbers, string parents, int depth)
        {
            if (depth > MaxDepth)
                throw new TableError("TYPE_DEPTH", $"Nesting exceeds {MaxDepth} levels", field: path);
            var start = columns.Count;
            List<ValueNode> children = [];
            switch (field.Type)
            {
                case ArrayFieldType:
                    if (field.MaxItems > MaxColumns) throw TooWide();
                    var element = field.AsElement();
                    for (int i = 0; i < field.MaxItems; i++)
                        children.Add(Visit(element, $"{path}[{i}]", $"{numbers}[{i}]", parents, depth + 1));
                    break;
                case StructSchema structure:
                    var prefix = parents + TypeToken(structure) + ".";
                    foreach (var member in structure.Fields)
                        children.Add(Visit(member, $"{path}.{member.Name}", $"{numbers}.{member.No}", prefix, depth + 1));
                    break;
                default:
                    if (columns.Count == MaxColumns) throw TooWide();
                    var binding = new ColumnBinding(path, numbers, parents + TypeToken(field.Type), path == index);
                    columns.Add(new(field with { Name = path }, binding));
                    break;
            }
            var node = new ValueNode(path, field, start, columns.Count - start, children);
            nodes.Add(path, node);
            return node;
        }

        static TableError TooWide() => new("SCHEMA_SIZE", $"Expanded worksheet exceeds {MaxColumns} columns");
    }

    internal static string TypeToken(FieldType type) =>
        type is NamedType named ? (named.Shared ? "+" : "@") + named.Name : type.Name;
}
