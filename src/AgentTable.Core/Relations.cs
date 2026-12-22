namespace AgentTable.Core;

// Retain only cells used by a relationship. Detail rows keep their physical addresses even when
// owner/position sorting changes the logical order or an unrelated cell invalidates the row.
public sealed record SourceValue(object Value, string Location, string Field, string? Actual);

public sealed class RelationIndex(string file, IReadOnlySet<string> columns, bool collectReferences, string? target)
{
    public string File { get; } = file;
    public IReadOnlyDictionary<object, int>? Keys { get; set; }
    internal Dictionary<string, List<SourceValue>> Columns { get; } = columns.ToDictionary(n => n, _ => new List<SourceValue>());
    internal List<(FieldReference Target, SourceValue Cell, int? Bound)> References { get; } = [];
    internal Dictionary<int, SourceValue> SourceTexts { get; } = [];

    private bool Follows(FieldReference? reference) =>
        collectReferences && reference != null && (target == null || reference.Table == target);

    public bool Tracks(Field field) => Follows(field.Ref) || columns.Contains(field.Name);

    public void Add(Field field, SourceValue cell, int row)
    {
        if (Follows(field.Ref)) References.Add((field.Ref!, cell, field.SourceMaxLength));
        if (field.Name == "source") SourceTexts[row] = cell;
        if (Columns.TryGetValue(field.Name, out var values)) values.Add(cell);
    }
}

// Collect the required indexes first, then resolve references in discovery order. For a write,
// replace the edited table's index with the candidate and check only relationships it participates in.
public sealed class Relations
{
    private readonly Dictionary<string, RelationIndex> indexes = [];
    private readonly HashSet<string> sources;
    private readonly HashSet<string> targets;
    private readonly IReadOnlyList<UniqueAcross> rules;
    private readonly Dictionary<string, HashSet<string>> columns;
    private readonly string? editing;
    public IReadOnlySet<object>? DeletedKeys { private get; set; }

    public Relations(IEnumerable<TableSchema> schemas, IReadOnlyList<UniqueAcross> rules, string? editing = null)
    {
        this.rules = rules;
        this.editing = editing;
        sources = [];
        targets = [];
        var scope = schemas.ToArray();
        foreach (var table in scope)
        foreach (var target in table.ReferencedTables)
        {
            if (editing != null && table.Name != editing && target != editing) continue;
            sources.Add(table.Name);
            targets.Add(target);
        }
        columns = rules.SelectMany(rule => rule.Fields).GroupBy(f => f.Table)
            .ToDictionary(group => group.Key, group => group.Select(f => f.Name).ToHashSet());
        foreach (var field in scope.SelectMany(t => t.Columns).Select(c => c.Field).Where(f => f.SourceMaxLength != null))
        {
            var name = field.Ref!.Table;
            if (!targets.Contains(name)) continue;
            if (!columns.TryGetValue(name, out var fields)) columns[name] = fields = [];
            fields.Add("source");
        }
    }

    public RelationIndex? Begin(string table, string file)
    {
        if (!sources.Contains(table) && !targets.Contains(table) && !columns.ContainsKey(table)) return null;
        return indexes[table] = new(file, columns.GetValueOrDefault(table) ?? [], sources.Contains(table),
            table == editing ? null : editing);
    }

    public void Discard(string table) => indexes.Remove(table);

    public IEnumerable<TableError> Check()
    {
        foreach (var (name, source) in indexes)
        foreach (var (target, cell, bound) in source.References)
        {
            if (!indexes.TryGetValue(target.Table, out var destination) || destination.Keys == null) continue;
            if (destination.Keys.TryGetValue(cell.Value, out var row))
            {
                if (bound != null && destination.SourceTexts.TryGetValue(row, out var text) &&
                    text.Value is string literal && literal.Length > bound)
                    yield return new("SOURCE_LENGTH",
                        $"Source '{cell.Value}' at {destination.File} {text.Location} has length {literal.Length}, limit {bound}",
                        source.File, cell.Location, cell.Field, cell.Actual);
                continue;
            }
            var removed = target.Table == editing && DeletedKeys?.Contains(cell.Value) == true;
            if (editing != null && name != editing && DeletedKeys != null && !removed) continue;
            if (removed || (editing != null && name != editing))
                yield return new("REF_IN_USE", $"{target} value '{cell.Value}' is referenced by {name}.{cell.Field}",
                    source.File, cell.Location, cell.Field, cell.Actual);
            else
                yield return new("REF_MISSING", $"Value '{cell.Value}' does not exist in {target}",
                    source.File, cell.Location, cell.Field, cell.Actual);
        }

        foreach (var rule in rules)
        {
            Dictionary<object, (FieldReference Field, SourceValue Cell)> seen = [];
            // Attribute write failures to the candidate even when it is listed first in XML.
            foreach (var field in rule.Fields.OrderBy(f => f.Table == editing))
            {
                if (!indexes.TryGetValue(field.Table, out var index)) continue;
                foreach (var cell in index.Columns[field.Name])
                {
                    if (seen.TryAdd(cell.Value, (field, cell))) continue;
                    var first = seen[cell.Value];
                    yield return new("DUPLICATE_ACROSS",
                        $"Value '{cell.Value}' in {field} duplicates {first.Field} at {first.Cell.Location}",
                        index.File, cell.Location, cell.Field, cell.Actual);
                }
            }
        }
    }
}
