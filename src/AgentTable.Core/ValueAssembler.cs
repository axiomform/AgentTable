namespace AgentTable.Core;

public readonly record struct CellInput(string? Text, TableError? Error = null)
{
    public bool Empty => Error == null && string.IsNullOrEmpty(Text);
}

// One assembler per worksheet. Positions refer to schema order and are mapped back to source cells by IO.
public sealed class ValueAssembler(WorkbookLayout layout, bool trackDefaults = false)
{
    private readonly Dictionary<string, Dictionary<object, int>> unique = layout.Columns
        .Where(c => c.Binding.IsKey || c.Field.Unique).ToDictionary(c => c.Name, _ => new Dictionary<object, int>());

    public long DefaultedCells { get; private set; }
    public int RowCount { get; private set; }
    private readonly HashSet<string> invalid = [];
    public IReadOnlySet<string> InvalidColumns => invalid;
    public bool TrackDefaults { get; } = trackDefaults;
    public IReadOnlyDictionary<object, int> Keys(string key) => unique[key];
    public void IncludeDefaults(ValueAssembler detail) => DefaultedCells += detail.DefaultedCells;

    public DataRow? Read(int row, CellInput[] cells, Func<int, TableError, bool> report,
        Action<int, object>? observe = null, bool collectPartial = false)
    {
        RowCount++;
        var valid = true;
        var stop = false;
        List<string>? defaults = null;
        var values = ReadMembers(layout.Roots);
        // Only diagnostic collection can use independent members of a rejected row.
        return valid || collectPartial ? new DataRow(row, values, defaults) : null;

        void Reject(int position, TableError error)
        {
            valid = false;
            invalid.Add(layout.Columns[position].Name);
            stop = report(position, error);
        }

        Dictionary<string, object> ReadMembers(IReadOnlyList<ValueNode> members)
        {
            var result = new Dictionary<string, object>(members.Count);
            foreach (var member in members)
            {
                if (stop) break;
                var value = ReadNode(member);
                if (value != null) result.Add(member.Field.Name, value);
            }
            return result;
        }

        object? ReadNode(ValueNode node)
        {
            if (node.Field.Type is StructSchema) return ReadMembers(node.Children);
            if (node.Field.Type is ArrayFieldType)
            {
                // Determine presence from the original cells before considering any member defaults.
                int length = node.Children.Count;
                while (length > 0 && Empty(node.Children[length - 1])) length--;
                if (length < node.Field.MinItems)
                    Reject(node.Children[length].Start, new("ARRAY_LENGTH",
                        $"Array {node.Path} requires at least {node.Field.MinItems} items, got {length}"));
                List<object> items = new(length);
                var distinct = node.Field.CheckItems ? new ArrayUniqueness(node.Field) : null;
                for (int i = 0; i < length && !stop; i++)
                {
                    var element = node.Children[i];
                    if (Empty(element))
                        Reject(element.Start, new("ARRAY_GAP", $"Missing {element.Path} before a populated element"));
                    else if (ReadNode(element) is { } value)
                    {
                        if (!stop && distinct?.Check(value, i) is { } error)
                            Reject(layout.Find(element.Path + distinct.Suffix).Start, error);
                        items.Add(value);
                    }
                }
                return items.ToArray();
            }

            var cell = cells[node.Start];
            var column = layout.Columns[node.Start];
            if (cell.Error != null)
            {
                Reject(node.Start, cell.Error);
                return null;
            }
            if (cell.Empty && column.Field.Presence == FieldPresence.Optional) return null;
            try
            {
                var value = Scalars.Read(column.Field, cell.Text);
                if (cell.Empty)
                {
                    DefaultedCells++;
                    if (TrackDefaults) (defaults ??= []).Add(node.Path);
                }
                if (column.Binding.IsKey && value is string key && string.IsNullOrWhiteSpace(key))
                    throw new TableError("REQUIRED", "The primary key cannot be blank");
                if (unique.TryGetValue(column.Name, out var seen) && !seen.TryAdd(value, row))
                    throw new TableError("DUPLICATE", $"Value '{value}' for field {column.Name} duplicates the value in row {seen[value]}");
                observe?.Invoke(node.Start, value);
                return value;
            }
            catch (TableError error)
            {
                Reject(node.Start, error);
                return null;
            }
        }

        bool Empty(ValueNode node)
        {
            for (int i = node.Start; i < node.Start + node.Width; i++)
                if (!cells[i].Empty) return false;
            return true;
        }
    }

    public static bool Equal(object left, object right) => (left, right) switch
    {
        (IReadOnlyDictionary<string, object> a, IReadOnlyDictionary<string, object> b) =>
            a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var other) && Equal(pair.Value, other)),
        (object[] a, object[] b) => a.Length == b.Length && a.Zip(b).All(pair => Equal(pair.First, pair.Second)),
        _ => Equals(left, right)
    };
}
