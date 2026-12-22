using System.Text.Json.Serialization;

namespace AgentTable.Core;

public sealed record ExportMember(string Owner, int? No, string Name, string Kind, string? Comment = null,
    string? ProtoType = null, string? JsonName = null, string? JsonType = null, string? Default = null,
    bool OmitsAbsent = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LocalizedKey = null);
public sealed record ExportDelta(ExportMember? Before, ExportMember? After);

public sealed record ExportImpact(string? Target, string Table, ExportDelta[] Changes)
{
    public static IEnumerable<ExportImpact> Compare(IEnumerable<TableSchema> before, IEnumerable<TableSchema> after,
        IEnumerable<string> targets)
    {
        var source = after.FirstOrDefault(t => t.IsSource)?.Name;
        foreach (var name in targets.Cast<string?>().DefaultIfEmpty())
        {
            var old = Project(before, name);
            var current = Project(after, name);
            ExportContract.CheckSymbols(current.Values);
            foreach (var table in old.Keys.Union(current.Keys))
            {
                var a = Describe(old.GetValueOrDefault(table), source);
                var b = Describe(current.GetValueOrDefault(table), source);
                var changes = a.Keys.Union(b.Keys).Select(key => new ExportDelta(a.GetValueOrDefault(key),
                    b.GetValueOrDefault(key))).Where(d => d.Before != d.After).ToArray();
                if (changes.Length > 0) yield return new(name, table, changes);
            }
        }

        static Dictionary<string, ExportSchema> Project(IEnumerable<TableSchema> tables, string? name)
        {
            var projection = new ExportProjection(name);
            return tables.Select(projection.Project).OfType<ExportSchema>().ToDictionary(t => t.Name);
        }
    }

    private static Dictionary<(string Owner, int? No), ExportMember> Describe(ExportSchema? schema, string? source)
    {
        Dictionary<(string, int?), ExportMember> result = [];
        if (schema == null) return result;
        var row = schema.Name + "Row";
        Members(row, schema.Fields, schema.Reserved);
        foreach (var type in schema.LocalTypes.Concat(ExportContract.Dependencies(schema)))
        {
            var owner = type.Shared ? type.Name : row + "." + type.Name;
            var enumeration = type as EnumSchema;
            result.Add((owner, null), new(owner, null, type.Name, enumeration == null ? "struct" : "enum", type.Comment));
            if (type is StructSchema structure) Members(owner, structure.Fields, type.Reserved);
            else
            {
                foreach (var item in enumeration!.Values)
                    result.Add((owner, item.No), new(owner, item.No, ExportContract.Symbol(enumeration, item.Name),
                        "value", item.Comment));
                foreach (var item in type.Reserved)
                    result.Add((owner, item.No), new(owner, item.No, ExportContract.Symbol(enumeration, item.Name), "reserved"));
            }
        }
        return result;

        void Members(string owner, IReadOnlyList<Field> fields, IReadOnlyList<Reserved> reserved)
        {
            foreach (var f in fields)
            {
                var json = f.ElementType switch
                {
                    StructSchema => "object",
                    EnumSchema => "symbol",
                    ScalarFieldType { Kind: ScalarType.Long or ScalarType.ULong } => "decimalString",
                    ScalarFieldType { Kind: ScalarType.Bool } => "boolean",
                    ScalarFieldType { Kind: ScalarType.String } => "string",
                    _ => "number"
                };
                var repeated = f.Type is ArrayFieldType;
                result.Add((owner, f.No), new(owner, f.No, f.Name, "field", f.Comment,
                    (repeated ? "repeated " : "") + ExportContract.ProtoType(f), f.JsonName,
                    repeated ? json + "[]" : json, f.Default, f.Presence == FieldPresence.Optional,
                    source != null && f.Ref?.Table == source ? f.Ref.ToString() : null));
            }
            foreach (var r in reserved) result.Add((owner, r.No), new(owner, r.No, r.Name, "reserved"));
        }
    }
}
