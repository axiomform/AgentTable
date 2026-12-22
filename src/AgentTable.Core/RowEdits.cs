namespace AgentTable.Core;

public abstract record RowEdit
{
    public (string? File, string Location)? Source { get; init; }

    public sealed record Add(IReadOnlyDictionary<string, string> Set) : RowEdit;
    public sealed record Update(string Key, IReadOnlyDictionary<string, string> Set, IReadOnlyList<string>? Clear = null) : RowEdit;
    public sealed record Delete(string Key) : RowEdit;
}

public sealed record RowChange(string Op, object Key, int? SourceRow, int? TargetRow,
    IReadOnlyDictionary<string, object>? Before, IReadOnlyDictionary<string, object>? After);

public sealed record RowImpact(int Added, int Updated, int Deleted);
public sealed record RowWrite(string Revision, string? Backup, RowImpact Impact, IReadOnlyList<RowChange> Changes);

public sealed record CellRepair(string Location, string Expect, string Value);
public sealed record CellChange(string Location, string Field, string Before, string After);
public sealed record RepairResult(string Revision, string? Backup, IReadOnlyList<CellChange> Changes);

// Resolve all keys against the original rows. Only the final state must satisfy non-key uniqueness.
public sealed record PlannedRow(RowEdit Edit, object Key, DataRow? Original)
{
    public static PlannedRow[] Prepare(TableData table, IReadOnlyList<RowEdit> edits)
    {
        if (edits.Count == 0) throw new TableError("EMPTY_BATCH", "Specify at least one row operation");
        var schema = table.Schema;
        var rows = table.Rows.ToDictionary(r => r.Values[schema.Index]);
        HashSet<object> seen = [];
        var plan = new PlannedRow[edits.Count];
        for (int i = 0; i < edits.Count; i++)
        {
            try { plan[i] = Resolve(edits[i]); }
            catch (TableError ex) when (edits[i].Source is { } source)
            {
                throw new TableError(ex.Code, ex.Message, source.File, source.Location, ex.Field);
            }
        }
        return plan;

        PlannedRow Resolve(RowEdit edit)
        {
            var text = edit switch
            {
                RowEdit.Add add => add.Set.GetValueOrDefault(schema.Index) ??
                    throw new TableError("REQUIRED", $"Missing primary key {schema.Index}", field: schema.Index),
                RowEdit.Update update => update.Key,
                RowEdit.Delete delete => delete.Key,
                _ => throw new TableError("OPERATION", "Unknown row operation")
            };
            var key = Scalars.Read(schema.Key, text);
            if (!seen.Add(key))
                throw new TableError("DUPLICATE", $"Multiple operations for key '{key}'", field: schema.Index);
            rows.TryGetValue(key, out var original);
            if (edit is RowEdit.Add && original != null)
                throw new TableError("DUPLICATE", $"Key '{key}' already exists in row {original.SourceRow}", field: schema.Index);
            if (edit is not RowEdit.Add && original == null)
                throw new TableError("ROW_NOT_FOUND", $"Table {schema.Name} has no row with primary key '{text}'", field: schema.Index);
            var set = edit is RowEdit.Add addition ? addition.Set : (edit as RowEdit.Update)?.Set;
            if (set != null)
                foreach (var (path, value) in set)
                {
                    if (value.Length != 0) continue;
                    var field = Assignments.Resolve(schema, path);
                    if (field.Presence == FieldPresence.Optional || field.Default is { Length: > 0 })
                        throw new TableError("ASSIGNMENT", $"Omit {path} on add or clear it explicitly on update", field: path);
                }
            if (edit is RowEdit.Update change)
            {
                if (change.Set.Count == 0 && change.Clear is not { Count: > 0 })
                    throw new TableError("SET", "Specify at least one field to set or clear");
                if (change.Set.ContainsKey(schema.Index) || change.Clear?.Contains(schema.Index) == true)
                    throw new TableError("IMMUTABLE_KEY", "The update command cannot change the primary key", field: schema.Index);
                if (change.Clear is { Count: > 0 })
                {
                    var values = change.Set.ToDictionary();
                    foreach (var path in change.Clear)
                    {
                        var field = Assignments.Resolve(schema, path);
                        if (!values.TryAdd(path, ""))
                            throw new TableError("ASSIGNMENT", $"Overlapping assignments for {path}", field: path);
                        if (field.Type is StructSchema or ArrayFieldType)
                            throw new TableError("ASSIGNMENT", "Only scalar and enum cells can be cleared", field: path);
                        if (field.Presence == FieldPresence.Required && field.Default == null)
                            throw new TableError("REQUIRED", $"Cannot clear required field {path}", field: path);
                        Assignments.CheckElement(original!, path);
                    }
                    edit = change with { Set = values };
                }
            }
            return new(edit, key, original);
        }
    }

    public RowChange Describe(DataRow? target)
    {
        if (Edit is RowEdit.Delete)
            return new("delete", Key, Original!.SourceRow, null, Original.Values, null);
        if (target == null) throw new TableError("ROUNDTRIP", $"Edited row with key '{Key}' is missing");
        if (Edit is RowEdit.Add) return new("add", Key, null, target.SourceRow, null, target.Values);

        var change = (RowEdit.Update)Edit;
        foreach (var path in change.Clear ?? []) Assignments.CheckElement(target, path);
        var roots = change.Set.Keys.Select(Assignments.Root).Distinct().ToArray();
        return new("update", Key, Original!.SourceRow, target.SourceRow,
            roots.Where(Original.Values.ContainsKey).ToDictionary(name => name, name => Original.Values[name]),
            roots.Where(target.Values.ContainsKey).ToDictionary(name => name, name => target.Values[name]));
    }
}
