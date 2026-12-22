namespace AgentTable.Core;

public sealed record Migration
{
    public string[] Add { get; init; } = [];
    public string[] Drop { get; init; } = [];
    public string[] Convert { get; init; } = [];
    public string[] Relayout { get; init; } = [];
    public Dictionary<string, string> Rename { get; init; } = [];
    public Dictionary<string, string> Fill { get; init; } = [];
    public bool Reorder { get; init; }
    public bool Rekey { get; init; }
    public bool Refresh { get; init; }
    public bool Adopt { get; init; }
}

public sealed record SheetLayout(string[] Headers, IReadOnlyDictionary<string, ColumnBinding> Bindings)
{
    public LayoutDiff Compare(TableSchema table)
    {
        var names = table.Columns.Select(f => f.Name).ToArray();
        var missing = table.Columns.ExceptBy(Headers, f => f.Name).ToArray();
        var extra = Headers.Except(names).Select(name =>
        {
            var old = Bindings.GetValueOrDefault(name);
            return new ExtraColumn(name, old, old?.Removal(table));
        }).ToArray();
        var changed = table.Columns.Where(f => Bindings.TryGetValue(f.Name, out var previous)
            && previous != f.Binding)
            .Select(f => new SignatureChange(Bindings[f.Name], f.Binding)).ToArray();
        return new(missing, extra, changed, Headers, names,
            Bindings.Values.SingleOrDefault(b => b.IsKey)?.Name, table.Index, Bindings.Count > 0);
    }

    public MigrationPlan Plan(TableSchema table, Migration request)
    {
        if (request.Relayout.Length > 0) return ArrayRelayout.Prepare(this, table, request).Plan;
        if (Bindings.Count == 0 && !request.Adopt)
            throw Conflict("This workbook has no field signatures. Check the headers and run sync with --adopt");
        if (Bindings.Count > 0 && request.Adopt)
            throw Conflict("Cannot use --adopt because the workbook already has field signatures");
        if (request.Adopt && Compare(table).NeedsSync)
            throw Conflict("--adopt requires workbook headers that match the XML fields");
        if (request.Rename.Count == 0 && request.Add.Length + request.Drop.Length + request.Convert.Length == 0
            && !request.Reorder && !request.Rekey && !request.Refresh && !request.Adopt)
            throw Conflict("Specify each migration operation or use --refresh to update the workbook formatting");

        var target = table.ByName;
        var map = new Dictionary<string, string>(); // destination -> source
        var converted = new List<string>();
        var dropped = new List<string>();
        bool rekey = false;
        var renames = new Dictionary<string, string>();
        foreach (var (prefix, replacement) in request.Rename)
        {
            var matches = Headers.Where(name => Within(name, prefix)).ToArray();
            if (matches.Length == 0) throw Conflict($"Unknown source field {prefix}");
            foreach (var from in matches)
            {
                var to = replacement + from[prefix.Length..];
                if (target.ContainsKey(from) || !target.ContainsKey(to) || !renames.TryAdd(from, to))
                    throw Conflict($"--rename {from} must map a removed field to one new field");
            }
        }

        foreach (var from in Headers)
        {
            var to = renames.GetValueOrDefault(from, from);
            if (!target.TryGetValue(to, out var field))
            {
                dropped.Add(from);
                var old = Bindings[from];
                if (old.Removal(table) == ColumnRemoval.Blocked)
                    throw Conflict($"To drop {from}, reserve its original number {old.NumberPath} and name together in XML. " +
                        "Use --rename to keep the field and its data");
                if (old.IsKey) rekey = true;
                continue;
            }
            if (!map.TryAdd(to, from))
                throw Conflict($"Multiple source columns map to field {to}");
            if (!Bindings.TryGetValue(from, out var previous)) continue;
            var promoted = field.Binding.NumberPath == previous.NumberPath + "[0]";
            if (field.Binding.NumberPath != previous.NumberPath && !promoted)
                throw Conflict($"Field {from} must keep its original number path {previous.NumberPath}");
            if (field.Binding.TypePath != previous.TypePath || promoted)
                converted.Add(to);
            if (previous.IsKey != (table.Index == to)) rekey = true;
        }
        var added = target.Keys.Except(map.Keys).ToArray();
        RequireExact("--add", request.Add, added);
        RequireExact("--drop", request.Drop, dropped);
        RequireExact("--convert", request.Convert, converted);
        if (rekey != request.Rekey)
            throw Conflict("Use --rekey if and only if the primary key changes");
        foreach (var (name, text) in request.Fill)
        {
            if (!added.Contains(name)) throw Conflict($"--fill {name} can only set a field added in this migration");
            Scalars.Read(target[name].Field, text);
        }

        var order = request.Reorder ? target.Keys.ToArray() : map.Keys.Concat(added).GroupBy(DetailSchema.Sheet)
            .OrderBy(g => g.Key == "Data" ? 0 : 1).SelectMany(g => g).ToArray();
        return new(order, map, request with
        {
            Rename = renames, Add = added, Drop = dropped.ToArray(), Convert = converted.ToArray()
        });
    }

    private static bool Within(string path, string prefix) => path == prefix ||
        path.StartsWith(prefix + ".", StringComparison.Ordinal) || path.StartsWith(prefix + "[", StringComparison.Ordinal);

    private static void RequireExact(string flag, string[] given, IEnumerable<string> required)
    {
        var remaining = required.ToHashSet();
        foreach (var prefix in given)
        {
            var count = remaining.RemoveWhere(path => Within(path, prefix));
            if (count == 0) throw Conflict($"{flag} {prefix} does not match an outstanding operation");
        }
        if (remaining.Count > 0)
            throw Conflict($"Missing {flag} for [{string.Join(", ", remaining)}]");
    }

    private static TableError Conflict(string reason) => new("MIGRATION", reason);
}

public sealed record MigrationPlan(string[] Order, IReadOnlyDictionary<string, string> SourceByTarget, Migration Operations);
public sealed record MigrationImpact(int RowCount, string[] BeforeOrder, string[] AfterOrder,
    string[] AddedColumns, string[] DroppedColumns, long NonEmptyValuesRemoved, long ConvertedCells,
    long FilledCells, long DefaultedCells, IReadOnlyDictionary<string, int> DetailRowCounts,
    IReadOnlyDictionary<string, long>? RelocatedElements = null);
public sealed record MigrationResult(MigrationPlan Plan, MigrationImpact Impact, string Revision, string? Backup);

public sealed record ExtraColumn(string Name, ColumnBinding? Before, ColumnRemoval? Removal)
{
    public bool? Reserved => Removal == null ? null : Removal == ColumnRemoval.Reserved;
    public bool? RemovedSlot => Removal == null ? null : Removal == ColumnRemoval.ArraySlot;
}
public sealed record SignatureChange(ColumnBinding Before, ColumnBinding After);
public sealed record LayoutDiff(ColumnSchema[] Missing, ExtraColumn[] Extra, SignatureChange[] Changed,
    string[] BeforeOrder, string[] AfterOrder, string? BeforeKey, string AfterKey, bool Tracked)
{
    public bool OrderDiffers => !BeforeOrder.SequenceEqual(AfterOrder);
    public bool NeedsSync => Missing.Length + Extra.Length + Changed.Length > 0;
}
