namespace AgentTable.Core;

public sealed record ColumnUse(string Table, string Path, string Sheet, string[] Columns);

// Translate explicit declaration edits to every physical occurrence. Never match
// columns by similarity, order or a suspected rename in a layout diff.
public sealed class SchemaMigration(IReadOnlyList<SchemaEdit> edits, IReadOnlyList<FieldFill> fills)
{
    private readonly Dictionary<(SchemaOwner Owner, string Name), string> renames = edits.OfType<FieldEdit>()
        .Where(e => e.Action == SchemaAction.Rename).ToDictionary(e => (e.Owner, e.Name), e => e.To!);
    private readonly HashSet<(SchemaOwner Owner, string Name)> promoted = edits.OfType<FieldEdit>()
        .Where(e => e.Promote).Select(e => (e.Owner, e.Name)).ToHashSet();
    private readonly HashSet<(SchemaOwner Owner, string Name)> removals = edits.OfType<FieldEdit>()
        .Where(e => e.Action == SchemaAction.Drop || e.Drop).Select(e => (e.Owner, e.Name)).ToHashSet();
    private readonly Dictionary<(SchemaOwner Owner, string Name), string> literals =
        fills.ToDictionary(f => (f.Owner, f.Name), f => f.Literal);

    private static SchemaOwner Scope(string table, string type) =>
        new(type[0] == '+' ? null : table, type[1..]);

    private static IEnumerable<(SchemaOwner Owner, PathPart Part, string Type)> Parts(string table, ColumnSchema column)
    {
        var names = column.Name.Split('.');
        var types = column.Binding.TypePath.Split('.');
        for (int i = 0; i < names.Length; i++)
            yield return (i == 0 ? new(table) : Scope(table, types[i - 1]), PathPart.Parse(names[i]), types[i]);
    }

    public static IEnumerable<ColumnUse> Uses(TableSchema table, SchemaOwner owner, string? field)
    {
        var groups = new Dictionary<string, List<string>>();
        foreach (var column in table.Columns)
        {
            var parts = Parts(table.Name, column).ToArray();
            for (int i = 0; i < parts.Length; i++)
            {
                var current = parts[i];
                if (field != null ? current.Owner != owner || current.Part.Name != field :
                    owner.Type == null ? current.Owner != owner :
                    current.Type[0] is not ('+' or '@') || Scope(table.Name, current.Type) != owner) continue;
                var path = string.Join('.', column.Name.Split('.').Take(i + 1));
                if (!groups.TryGetValue(path, out var group)) groups.Add(path, group = []);
                group.Add(column.Name);
                break;
            }
        }
        return groups.Select(g => new ColumnUse(table.Name, g.Key, DetailSchema.Sheet(g.Key), g.Value.ToArray()));
    }

    private string Destination(string table, ColumnSchema column)
    {
        return string.Join('.', Parts(table, column).Select(p =>
        {
            var key = (p.Owner, p.Part.Name);
            var name = renames.GetValueOrDefault(key, p.Part.Name);
            return name + (p.Part.Index switch
            {
                -1 => "[]",
                int index => $"[{index}]",
                null when promoted.Contains(key) => "[0]",
                _ => ""
            });
        }));
    }

    public Migration? Request(TableSchema source, TableSchema target)
    {
        var table = source.Name;
        var moves = edits.OfType<FieldEdit>().Where(e => e.Relayout && e.Owner == new SchemaOwner(table))
            .Select(e => e.Name).ToArray();
        if (moves.Length != 0) return new() { Relayout = moves };

        Dictionary<string, string> rename = [];
        List<string> drop = [], convert = [];
        var remaining = target.ByName.Keys.ToHashSet();
        var refresh = false;
        foreach (var column in source.Columns)
        {
            var name = Destination(table, column);
            if (!target.ByName.TryGetValue(name, out var next))
            {
                if (!Parts(table, column).Any(p => removals.Contains((p.Owner, p.Part.Name))))
                    throw new TableError("MIGRATION", $"Removing '{column.Name}' requires an explicit drop", field: column.Name);
                drop.Add(column.Name);
                continue;
            }
            if (!remaining.Remove(name))
                throw new TableError("MIGRATION", $"Multiple columns target '{name}'", field: name);
            if (column.Name != name) rename.Add(column.Name, name);
            if (column.Binding.TypePath != next.Binding.TypePath || column.Binding.NumberPath != next.Binding.NumberPath)
                convert.Add(name);
            if (column.Field.Type is EnumSchema before && next.Field.Type is EnumSchema after &&
                !before.Values.Select(v => (v.No, v.Name)).SequenceEqual(after.Values.Select(v => (v.No, v.Name))))
                refresh = true;
        }

        var added = target.Columns.Where(c => remaining.Contains(c.Name)).ToArray();
        Dictionary<string, string> fill = [];
        HashSet<string> existing = [];
        if (literals.Count > 0)
            foreach (var column in source.Columns)
            {
                var numbers = column.Binding.NumberPath;
                for (int i = 0; i < numbers.Length; i++)
                    if (numbers[i] == ']') existing.Add(numbers[..(i + 1)]);
            }
        foreach (var column in added)
        {
            // A concurrent capacity increase introduces slots that did not exist in
            // the original sheet. A member fill cannot populate any of those slots.
            var numbers = column.Binding.NumberPath;
            var end = numbers.LastIndexOf(']');
            if (end >= 0 && !existing.Contains(numbers[..(end + 1)])) continue;
            var leaf = Parts(table, column).Last();
            if (literals.TryGetValue((leaf.Owner, leaf.Part.Name), out var value)) fill.Add(column.Name, value);
        }
        var rekey = edits.OfType<RekeyEdit>().Any(e => e.Table == table);
        if (!refresh && !rekey && rename.Count + drop.Count + convert.Count + added.Length == 0) return null;
        return new Migration
        {
            Add = added.Select(c => c.Name).ToArray(), Rename = rename, Drop = drop.ToArray(), Convert = convert.ToArray(),
            Fill = fill, Refresh = refresh, Rekey = rekey
        };
    }
}
