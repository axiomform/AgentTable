using System.Globalization;

namespace AgentTable.Core;

// Resolve member names once. A rule can descend through a single struct, never through an array.
public sealed class MemberPaths
{
    public IReadOnlyList<string> Names { get; }
    private readonly string[][] parts;

    public MemberPaths(IReadOnlyList<Field> fields, IReadOnlyList<string> names, int minimum = 1)
    {
        if (names.Count < minimum || names.Distinct().Count() != names.Count || names.Any(string.IsNullOrWhiteSpace))
            throw new TableError("CONSTRAINT", $"Expected at least {minimum} distinct nonempty field paths");
        Names = names;
        parts = names.Select(name => name.Split('.')).ToArray();
        foreach (var name in names) Resolve(fields, name);
    }

    public static Field Resolve(IReadOnlyList<Field> fields, string name)
    {
        var path = name.Split('.');
        for (int i = 0; i < path.Length; i++)
        {
            var field = fields.FirstOrDefault(f => f.Name == path[i]);
            if (i == path.Length - 1 && field?.Type is ScalarFieldType or EnumSchema) return field;
            if (field?.Type is not StructSchema structure) break;
            fields = structure.Fields;
        }
        throw new TableError("CONSTRAINT", $"Expected a scalar or enum member path, got '{name}'", field: name);
    }

    internal static object? Get(object value, string[] path)
    {
        foreach (var part in path)
        {
            if (!((IReadOnlyDictionary<string, object>)value).TryGetValue(part, out var member)) return null;
            value = member;
        }
        return value;
    }

    // Never join literals into a composite key. Values can contain any delimiter.
    internal object? Key(object value)
    {
        if (parts.Length == 1) return Get(value, parts[0]);
        var values = new object[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (Get(value, parts[i]) is not { } member) return null;
            values[i] = member;
        }
        return new TupleKey(values);
    }

    private sealed class TupleKey(object[] values)
    {
        private readonly object[] items = values;
        public override bool Equals(object? obj) => obj is TupleKey key && items.SequenceEqual(key.items);
        public override int GetHashCode()
        {
            HashCode hash = new();
            foreach (var item in items) hash.Add(item);
            return hash.ToHashCode();
        }
        public override string ToString() => string.Join(", ", items.Select(Scalars.Text));
    }
}

// One instance per logical array, independent of the physical representation.
public sealed class ArrayUniqueness(Field array)
{
    private readonly Dictionary<object, int> first = [];
    public string Suffix => array.UniqueBy == null ? "" : "." + array.UniqueBy.Names[0];

    public TableError? Check(object item, int position)
    {
        var key = array.UniqueBy == null ? item : array.UniqueBy.Key(item);
        if (key == null || first.TryAdd(key, position)) return null;
        var members = array.UniqueBy == null ? "" : $" ({string.Join(", ", array.UniqueBy.Names)})";
        return new("DUPLICATE_ITEMS", $"Value '{key}'{members} at {array.Name}[{position}] duplicates element {first[key]}",
            field: array.UniqueBy?.Names.Count > 1 ? null : array.Name);
    }
}

public sealed record RuleFailure(string Code, string Message, int? Row = null, string? Field = null);

public abstract record TableRule
{
    public abstract IEnumerable<RuleFailure> Check(IReadOnlyList<DataRow> rows, int count);
    public virtual bool CanCheck(IReadOnlySet<string> invalid) => true;

    public sealed record Unique(MemberPaths Fields) : TableRule
    {
        public override IEnumerable<RuleFailure> Check(IReadOnlyList<DataRow> rows, int count)
        {
            Dictionary<object, int> seen = [];
            foreach (var row in rows)
            {
                var key = Fields.Key(row.Values);
                if (key != null && !seen.TryAdd(key, row.SourceRow))
                    yield return new("DUPLICATE_COMBINATION",
                        $"Combination ({string.Join(", ", Fields.Names)}) = ({key}) duplicates row {seen[key]}", row.SourceRow);
            }
        }
    }

    public sealed record RowCount : TableRule
    {
        public int? Min { get; }
        public int? Max { get; }

        public RowCount(int? min, int? max)
        {
            if ((min == null && max == null) || min < 0 || max < 0 || min > max)
                throw new TableError("CONSTRAINT", "rowCount requires min or max with 0 <= min <= max");
            (Min, Max) = (min, max);
        }

        public override IEnumerable<RuleFailure> Check(IReadOnlyList<DataRow> rows, int count)
        {
            if (count < Min || count > Max)
                yield return new("ROW_COUNT", $"Row count {count} is outside the allowed range [{Min}, {Max}]");
        }
    }

    public sealed record Sequence : TableRule
    {
        public string Field { get; }
        public MemberPaths? GroupBy { get; }
        public string Start { get; }
        public string Step { get; }
        private readonly string[] path;
        private readonly Int128 startValue, stepValue;

        public Sequence(IReadOnlyList<Field> fields, string field, string start, string step, MemberPaths? groupBy)
        {
            var member = MemberPaths.Resolve(fields, field);
            if (member.Scalar is not (ScalarType.Int or ScalarType.UInt or ScalarType.Long or ScalarType.ULong))
                throw new TableError("CONSTRAINT", "sequence requires an integer field", field: field);
            if (groupBy?.Names.Contains(field) == true)
                throw new TableError("CONSTRAINT", "A sequence cannot be grouped by its own field", field: field);
            (Field, Start, Step, GroupBy) = (field, start, step, groupBy);
            path = field.Split('.');
            startValue = Integer(Scalars.Parse(member, start));
            stepValue = Integer(Scalars.Parse(member, step));
            if (stepValue < 1) throw new TableError("CONSTRAINT", "The sequence step must be positive", field: field);
        }

        private static Int128 Integer(object value) => value switch
        {
            int n => n, uint n => n, long n => n, ulong n => n,
            _ => throw new InvalidOperationException("Expected an integer")
        };

        // A rejected sequence or group value can hide a member and create a spurious gap.
        public override bool CanCheck(IReadOnlySet<string> invalid) =>
            !invalid.Contains(Field) && GroupBy?.Names.Any(invalid.Contains) != true;

        public override IEnumerable<RuleFailure> Check(IReadOnlyList<DataRow> rows, int count)
        {
            Dictionary<object, List<(Int128 Value, int Row)>> groups = [];
            foreach (var row in rows)
            {
                var group = GroupBy == null ? "" : GroupBy.Key(row.Values);
                if (group == null || MemberPaths.Get(row.Values, path) is not { } value) continue;
                if (!groups.TryGetValue(group, out var items)) groups.Add(group, items = []);
                items.Add((Integer(value), row.SourceRow));
            }
            foreach (var (group, items) in groups)
            {
                // Sorting a copy leaves workbook order intact. Int128 also holds ulong.MaxValue + step.
                items.Sort();
                var expected = startValue;
                var suffix = GroupBy == null ? "" : $" in group ({group})";
                foreach (var (value, row) in items)
                {
                    if (value != expected)
                        yield return new("SEQUENCE",
                            $"Expected {Field} = {expected.ToString(CultureInfo.InvariantCulture)}{suffix}, got {value}", row, Field);
                    expected = value + stepValue;
                }
            }
        }
    }
}
