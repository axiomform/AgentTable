namespace AgentTable.Core;

public sealed record ValueChange(int SourceRow, string? BeforePath, string? AfterPath, object? Before, object? After,
    bool DefaultedBefore, bool DefaultedAfter);

public sealed record SchemaValueImpact(int ChangedRows, long ChangedValues, long ChangedDefaults,
    long AddedElements, long RemovedElements, ValueChange[] Examples)
{
    // Field numbers identify corresponding values after a rename. Compare arrays
    // by logical position, including detail rows that were physically out of order.
    public static SchemaValueImpact Compare(TableSchema before, TableSchema after,
        IReadOnlyList<DataRow> original, IReadOnlyList<DataRow> candidate)
    {
        if (original.Count != candidate.Count) throw ChangedRowsError();
        var changedRows = 0;
        long changed = 0, defaulted = 0, added = 0, removed = 0;
        List<ValueChange> samples = [];
        var fields = Match(before.Fields, after.Fields);
        for (int i = 0; i < original.Count; i++)
        {
            var left = original[i];
            var right = candidate[i];
            if (left.SourceRow != right.SourceRow) throw ChangedRowsError();
            var previous = (changed, added, removed);
            var fromDefaults = left.Defaulted?.ToHashSet();
            var toDefaults = right.Defaulted?.ToHashSet();
            Members(fields, "", "", left.Values, right.Values);
            if (previous != (changed, added, removed)) changedRows++;

            void Members(Pair[] pairs, string oldPath, string newPath,
                IReadOnlyDictionary<string, object>? oldValues, IReadOnlyDictionary<string, object>? newValues)
            {
                foreach (var pair in pairs)
                {
                    var a = pair.Before;
                    var b = pair.After;
                    var x = a == null ? null : oldValues?.GetValueOrDefault(a.Name);
                    var y = b == null ? null : newValues?.GetValueOrDefault(b.Name);
                    var source = oldPath + a?.Name;
                    var target = newPath + b?.Name;
                    if (a?.Type is not ArrayFieldType && b?.Type is not ArrayFieldType)
                    {
                        Visit(pair, source, target, x, y);
                        continue;
                    }
                    // Scalar promotion explicitly maps the previous value to slot zero.
                    var array = x as object[] ?? (x == null ? [] : [x]);
                    var next = y as object[] ?? [];
                    var oldLength = x is object[] ? array.Length : 0;
                    added += Math.Max(0, next.Length - oldLength);
                    removed += Math.Max(0, oldLength - next.Length);
                    for (int j = 0; j < Math.Max(array.Length, next.Length); j++)
                        Visit(pair, x is object[] ? $"{source}[{j}]" : source, $"{target}[{j}]",
                            array.ElementAtOrDefault(j), next.ElementAtOrDefault(j));
                }
            }

            void Visit(Pair pair, string source, string target, object? x, object? y)
            {
                if (pair.Children != null)
                {
                    Members(pair.Children, source + ".", target + ".",
                        (IReadOnlyDictionary<string, object>?)x, (IReadOnlyDictionary<string, object>?)y);
                    return;
                }
                var oldDefault = x != null && fromDefaults?.Contains(source) == true;
                var newDefault = y != null && toDefaults?.Contains(target) == true;
                if (Equals(x, y) && oldDefault == newDefault) return;
                changed++;
                if (oldDefault || newDefault) defaulted++;
                if (samples.Count < 10) samples.Add(new(left.SourceRow, x == null ? null : source,
                    y == null ? null : target, x, y, oldDefault, newDefault));
            }
        }
        return new(changedRows, changed, defaulted, added, removed, samples.ToArray());

        static TableError ChangedRowsError() => new("ROUNDTRIP", "A schema edit changed the source row positions");
    }

    private sealed record Pair(Field? Before, Field? After, Pair[]? Children);

    private static Pair[] Match(IReadOnlyList<Field> before, IReadOnlyList<Field> after)
    {
        var from = before.ToDictionary(f => f.No);
        var to = after.ToDictionary(f => f.No);
        return from.Keys.Union(to.Keys).Select(no =>
        {
            var a = from.GetValueOrDefault(no);
            var b = to.GetValueOrDefault(no);
            var left = a?.ElementType as StructSchema;
            var right = b?.ElementType as StructSchema;
            return new Pair(a, b, left == null && right == null ? null : Match(left?.Fields ?? [], right?.Fields ?? []));
        }).ToArray();
    }
}
