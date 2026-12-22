namespace AgentTable.Core;

// A layout-only move uses the current XML types on both sides. Every original path and number must match.
public sealed record ArrayRelayout(TableSchema Source, MigrationPlan Plan)
{
    public static ArrayRelayout Prepare(SheetLayout sheet, TableSchema target, Migration request)
    {
        if (sheet.Bindings.Count == 0) throw Invalid("Adopt the matching workbook before changing array layouts");
        if (request.Adopt || request.Rekey || request.Add.Length + request.Drop.Length + request.Convert.Length +
            request.Rename.Count + request.Fill.Count != 0)
            throw Invalid("Use --relayout separately from field or key changes");
        var moves = request.Relayout.ToHashSet();
        if (moves.Count == 0 || moves.Count != request.Relayout.Length)
            throw Invalid("Specify distinct array names for --relayout");
        foreach (var name in moves)
            if (target.GetField(name).Type is not ArrayFieldType)
                throw Invalid($"{name} is not an array");

        var fields = target.Fields.Select(field =>
        {
            if (!moves.Contains(field.Name)) return field;
            if (field.Layout != ArrayLayout.Sheet)
                return field with { Layout = ArrayLayout.Sheet };
            var indices = sheet.Headers.Where(h => h.StartsWith(field.Name + "[", StringComparison.Ordinal))
                .Select(h => PathPart.Parse(h.Split('.', 2)[0]).Index).ToArray();
            if (indices.Length == 0 || indices.Any(i => i is null or < 0))
                throw Invalid($"No tracked column array named {field.Name}");
            return field with { Layout = ArrayLayout.Columns, MaxItems = indices.Max() + 1 };
        }).ToArray();
        var source = new TableSchema(target.Name, target.Index, fields, target.Reserved, target.LocalTypes,
            target.Comment, target.Targets, target.Rules);
        if (sheet.Compare(source).NeedsSync)
            throw Invalid("Specify every layout change and keep other field names, numbers, types and key unchanged");
        var unchanged = sheet.Headers.Where(h => !moves.Contains(Assignments.Root(h))).ToDictionary(h => h);
        var order = request.Reorder ? target.ByName.Keys.ToArray() :
            unchanged.Keys.Concat(target.ByName.Keys.Except(unchanged.Keys)).GroupBy(DetailSchema.Sheet)
                .OrderBy(group => group.Key == "Data" ? 0 : 1).SelectMany(group => group).ToArray();
        return new(source, new(order, unchanged, request));

        static TableError Invalid(string message) => new("MIGRATION", message);
    }
}
