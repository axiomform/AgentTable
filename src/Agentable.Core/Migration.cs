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
        var changed = table.Fields.Where(f => Bindings.TryGetValue(f.Name, out var previous)
            && previous != ColumnBinding.From(table, f)).Select(f => f.Name).ToArray();
        return new(names.Except(Headers).ToArray(), Headers.Except(names).ToArray(),
            changed, !Headers.SequenceEqual(names), Bindings.Count > 0);
    }

    public MigrationPlan Plan(TableSchema table, Migration request)
    {
        if (Bindings.Count == 0 && !request.Adopt)
            throw Conflict("工作簿没有历史签名，请先核对表头后显式使用 --adopt");
        if (Bindings.Count > 0 && request.Adopt)
            throw Conflict("已存在字段签名，不能 --adopt");
        if (request.Adopt && Compare(table).NeedsSync)
            throw Conflict("--adopt 仅适用于字段完全匹配的工作簿");
        if (request.Rename.Count == 0 && request.Add.Length + request.Drop.Length + request.Convert.Length == 0
            && !request.Reorder && !request.Rekey && !request.Refresh && !request.Adopt)
            throw Conflict("请逐项指定迁移操作，或使用 --refresh 刷新展示信息");

        var target = table.Fields.ToDictionary(f => f.Name);
        var map = new Dictionary<string, string>(); // destination -> source
        var converted = new List<string>();
        var dropped = new List<string>();
        bool rekey = false;
        foreach (var from in request.Rename.Keys)
            if (!Headers.Contains(from) || target.ContainsKey(from) || !target.ContainsKey(request.Rename[from]))
                throw Conflict($"--rename {from} 必须从已移除的旧字段指向新增字段");

        foreach (var from in Headers)
        {
            var to = request.Rename.GetValueOrDefault(from, from);
            if (!target.TryGetValue(to, out var field))
            {
                dropped.Add(from);
                if (Bindings.TryGetValue(from, out var old) && table.Fields.Any(f => f.No == old.No))
                    throw Conflict($"字段 {from} 的编号 {old.No} 仍在使用，请核对 --rename");
                if (old?.IsKey == true) rekey = true;
                continue;
            }
            if (!map.TryAdd(to, from))
                throw Conflict($"字段 {to} 存在多个来源");
            if (!Bindings.TryGetValue(from, out var previous)) continue;
            if (field.No != previous.No)
                throw Conflict($"禁止修改 {from} 的编号 {previous.No}");
            if (field.Type != previous.Type)
                converted.Add(to);
            if (previous.IsKey != (table.Index == to)) rekey = true;
        }
        var added = target.Keys.Except(map.Keys).ToArray();
        RequireExact("--add", request.Add, added);
        RequireExact("--drop", request.Drop, dropped);
        RequireExact("--convert", request.Convert, converted);
        if (rekey != request.Rekey)
            throw Conflict("主键身份变更必须且只能显式使用 --rekey");
        foreach (var (name, text) in request.Fill)
        {
            if (!added.Contains(name)) throw Conflict($"--fill {name} 只允许填充本次新增的字段");
            Scalars.Read(target[name], text);
        }

        var order = request.Reorder ? target.Keys.ToArray() : map.Keys.Concat(added).ToArray();
        return new(order, map, request);
    }

    private static void RequireExact(string flag, string[] given, IEnumerable<string> required)
    {
        if (!given.Order().SequenceEqual(required.Order()))
            throw Conflict($"{flag} 需逐个指定 [{string.Join(", ", required)}]，收到 [{string.Join(", ", given)}]");
    }

    private static TableError Conflict(string reason) => new("MIGRATION", reason);
}

public sealed record MigrationPlan(string[] Order, IReadOnlyDictionary<string, string> SourceByTarget, Migration Operations);

public sealed record LayoutDiff(string[] Missing, string[] Extra, string[] Changed, bool OrderDiffers, bool Tracked)
{
    public bool NeedsSync => Missing.Length + Extra.Length + Changed.Length > 0;
}
