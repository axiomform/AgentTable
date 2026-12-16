namespace Agentable.Core;

// Signatures are evidence of the last explicit sync, never a source of data types for generation.
public sealed record ColumnBinding(string Name, int No, ScalarType Type, bool IsKey)
{
    public static ColumnBinding From(TableSchema table, Field field) =>
        new(field.Name, field.No, field.Type, table.Index == field.Name);
}

public sealed record Migration
{
    public string[] Add { get; init; } = [];
    public string[] Drop { get; init; } = [];
    public string[] Convert { get; init; } = [];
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
        var names = table.Fields.Select(f => f.Name).ToArray();
        var missing = table.Fields.ExceptBy(Headers, f => f.Name).ToArray();
        var reserved = table.Reserved.ToHashSet();
        var extra = Headers.Except(names).Select(name =>
        {
            var old = Bindings.GetValueOrDefault(name);
            return new ExtraColumn(name, old, old == null ? null : reserved.Contains(new Reserved(old.No, name)));
        }).ToArray();
        var changed = table.Fields.Where(f => Bindings.TryGetValue(f.Name, out var previous)
            && previous != ColumnBinding.From(table, f))
            .Select(f => new SignatureChange(Bindings[f.Name], ColumnBinding.From(table, f))).ToArray();
        return new(missing, extra, changed, Headers, names,
            Bindings.Values.SingleOrDefault(b => b.IsKey)?.Name, table.Index, Bindings.Count > 0);
    }

    public MigrationPlan Plan(TableSchema table, Migration request)
    {
        if (Bindings.Count == 0 && !request.Adopt)
            throw Conflict("This workbook has no field signatures. Check the headers and run sync with --adopt");
        if (Bindings.Count > 0 && request.Adopt)
            throw Conflict("Cannot use --adopt because the workbook already has field signatures");
        if (request.Adopt && Compare(table).NeedsSync)
            throw Conflict("--adopt requires workbook headers that match the XML fields");
        if (request.Rename.Count == 0 && request.Add.Length + request.Drop.Length + request.Convert.Length == 0
            && !request.Reorder && !request.Rekey && !request.Refresh && !request.Adopt)
            throw Conflict("Specify each migration operation or use --refresh to update the workbook formatting");

        var target = table.Fields.ToDictionary(f => f.Name);
        var reserved = table.Reserved.ToHashSet();
        var map = new Dictionary<string, string>(); // destination -> source
        var converted = new List<string>();
        var dropped = new List<string>();
        bool rekey = false;
        foreach (var from in request.Rename.Keys)
            if (!Headers.Contains(from) || target.ContainsKey(from) || !target.ContainsKey(request.Rename[from]))
                throw Conflict($"--rename {from} must map a removed field to a new field");

        foreach (var from in Headers)
        {
            var to = request.Rename.GetValueOrDefault(from, from);
            if (!target.TryGetValue(to, out var field))
            {
                dropped.Add(from);
                var old = Bindings[from];
                if (!reserved.Contains(new Reserved(old.No, from)))
                    throw Conflict($"To drop {from}, reserve its original number {old.No} and name together in XML. " +
                        "Use --rename to keep the field and its data");
                if (old.IsKey) rekey = true;
                continue;
            }
            if (!map.TryAdd(to, from))
                throw Conflict($"Multiple source columns map to field {to}");
            if (!Bindings.TryGetValue(from, out var previous)) continue;
            if (field.No != previous.No)
                throw Conflict($"Field {from} must keep its original number {previous.No}");
            if (field.Type != previous.Type)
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
            Scalars.Read(target[name], text);
        }

        var order = request.Reorder ? target.Keys.ToArray() : map.Keys.Concat(added).ToArray();
        return new(order, map, request);
    }

    private static void RequireExact(string flag, string[] given, IEnumerable<string> required)
    {
        if (!given.Order().SequenceEqual(required.Order()))
            throw Conflict($"{flag} must specify exactly [{string.Join(", ", required)}], got [{string.Join(", ", given)}]");
    }

    private static TableError Conflict(string reason) => new("MIGRATION", reason);
}

public sealed record MigrationPlan(string[] Order, IReadOnlyDictionary<string, string> SourceByTarget, Migration Operations);
public sealed record MigrationImpact(int RowCount, string[] BeforeOrder, string[] AfterOrder,
    string[] AddedColumns, string[] DroppedColumns, long NonEmptyValuesRemoved, long ConvertedCells,
    long FilledCells, long DefaultedCells);
public sealed record MigrationResult(MigrationPlan Plan, MigrationImpact Impact, string? Backup);

public sealed record ExtraColumn(string Name, ColumnBinding? Before, bool? Reserved);
public sealed record SignatureChange(ColumnBinding Before, ColumnBinding After);
public sealed record LayoutDiff(Field[] Missing, ExtraColumn[] Extra, SignatureChange[] Changed,
    string[] BeforeOrder, string[] AfterOrder, string? BeforeKey, string AfterKey, bool Tracked)
{
    public bool OrderDiffers => !BeforeOrder.SequenceEqual(AfterOrder);
    public bool NeedsSync => Missing.Length + Extra.Length + Changed.Length > 0;
}
