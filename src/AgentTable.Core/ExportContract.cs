using System.Text.Json;

namespace AgentTable.Core;

// Schema previews and production generation use the same target-specific symbols.
public static class ExportContract
{
    public static IReadOnlyList<string> LocalizationSymbols { get; } =
        ["LocalizedText", "LocalizationBundle", "LocalizationReflection"];

    public static IEnumerable<NamedType> Imports(IEnumerable<Field> fields) =>
        fields.Select(f => f.ElementType).OfType<NamedType>().Where(t => t.Shared)
            .DistinctBy(t => t.Name).OrderBy(t => t.Name, StringComparer.Ordinal);

    public static IEnumerable<NamedType> Imports(ExportSchema schema) =>
        Imports(schema.Fields.Concat(schema.LocalTypes.OfType<StructSchema>().SelectMany(t => t.Fields)));

    public static IEnumerable<NamedType> Dependencies(ExportSchema schema)
    {
        HashSet<string> seen = [];
        Queue<NamedType> pending = new(Imports(schema));
        while (pending.TryDequeue(out var next))
        {
            if (!seen.Add(next.Name)) continue;
            yield return next;
            if (next is StructSchema structure)
                foreach (var dependency in Imports(structure.Fields)) pending.Enqueue(dependency);
        }
    }

    public static string Symbol(EnumSchema type, string name) =>
        JsonNamingPolicy.SnakeCaseUpper.ConvertName(type.Name) + "_" + name;

    // Enum constants share the surrounding message or package scope in proto3.
    public static void CheckSymbols(IEnumerable<ExportSchema> schemas, bool localization = false)
    {
        HashSet<string> package = new(StringComparer.OrdinalIgnoreCase);
        if (localization) package.UnionWith(LocalizationSymbols);
        Dictionary<string, NamedType> shared = new(StringComparer.OrdinalIgnoreCase);
        foreach (var schema in schemas)
        {
            Add(package, schema.Name + "Row");
            Add(package, schema.Name + "Table");
            Add(package, schema.Name + "Reflection");
            HashSet<string> local = new(StringComparer.OrdinalIgnoreCase);
            foreach (var type in schema.LocalTypes) Declare(local, type);
            foreach (var type in Dependencies(schema))
            {
                if (shared.TryAdd(type.Name, type))
                {
                    Declare(package, type);
                    Add(package, type.Name + "Reflection");
                }
                else if (shared[type.Name] != type)
                    throw new TableError("PROTO_NAME", $"Conflicting definitions for {type.Name}");
            }
        }

        static void Declare(HashSet<string> scope, NamedType type)
        {
            Add(scope, type.Name);
            if (type is EnumSchema enumeration)
                foreach (var value in enumeration.Values) Add(scope, Symbol(enumeration, value.Name));
        }

        static void Add(HashSet<string> scope, string symbol)
        {
            if (!scope.Add(symbol)) throw new TableError("PROTO_NAME", $"Duplicate generated symbol '{symbol}'");
        }
    }

    public static string ProtoType(Field f) => f.ElementType switch
    {
        ScalarFieldType { Kind: ScalarType.Int } => "int32",
        ScalarFieldType { Kind: ScalarType.UInt } => "uint32",
        ScalarFieldType { Kind: ScalarType.Long } => "int64",
        ScalarFieldType { Kind: ScalarType.ULong } => "uint64",
        _ => f.ElementType.Name
    };
}
