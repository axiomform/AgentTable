using System.Text.Json;
using Agentable.Core;
using Scriban;

namespace Agentable.Generator;

internal static class ProtoSchema
{
    private static readonly Template SchemaTemplate = LoadTemplate();

    private static Template LoadTemplate()
    {
        const string name = "Agentable.Generator.Templates.Table.proto.sbn";
        using var source = typeof(ProtoSchema).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded template {name} was not found");
        using var reader = new StreamReader(source);
        var template = Template.Parse(reader.ReadToEnd(), name);
        if (template.HasErrors) throw new InvalidOperationException(string.Join("\n", template.Messages));
        return template;
    }

    private static IEnumerable<NamedType> Imports(IEnumerable<Field> fields) =>
        fields.Select(f => f.ElementType).OfType<NamedType>().Where(t => t.Shared)
            .DistinctBy(t => t.Name).OrderBy(t => t.Name, StringComparer.Ordinal);

    private static IEnumerable<NamedType> Imports(ExportSchema schema) =>
        Imports(schema.Fields.Concat(schema.LocalTypes.OfType<StructSchema>().SelectMany(t => t.Fields)));

    internal static IEnumerable<NamedType> Dependencies(ExportSchema schema)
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

    internal static string Render(ExportSchema schema, string package) => Render(new
    {
        package, table = true, name = schema.Name, comment = Comment(schema.Comment),
        imports = Imports(schema).Select(t => t.Name).ToArray(),
        definitions = schema.LocalTypes.Select(Definition).ToArray(),
        reserved = schema.Reserved,
        fields = schema.Fields.Select(Member).ToArray()
    });

    internal static string Render(NamedType type, string package) => Render(new
    {
        package, table = false,
        imports = type is StructSchema s ? Imports(s.Fields).Select(t => t.Name).ToArray() : [],
        definitions = new[] { Definition(type) }
    });

    private static string Render(object model) =>
        SchemaTemplate.Render(model).ReplaceLineEndings("\n").TrimEnd() + "\n";

    internal static string Symbol(EnumSchema type, string name) =>
        JsonNamingPolicy.SnakeCaseUpper.ConvertName(type.Name) + "_" + name;

    // Enum constants share the surrounding message or package scope in proto3.
    internal static void CheckSymbols(IEnumerable<ExportSchema> schemas)
    {
        HashSet<string> package = new(StringComparer.OrdinalIgnoreCase);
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

    private static object Definition(NamedType type)
    {
        var enumeration = type as EnumSchema;
        return new
        {
            indent = type.Shared ? "" : "  ",
            kind = enumeration != null ? "enum" : "message",
            name = type.Name,
            comment = Comment(type.Comment),
            reserved = enumeration == null ? type.Reserved :
                type.Reserved.Select(r => new Reserved(r.No, Symbol(enumeration, r.Name))).ToArray(),
            fields = enumeration == null ? ((StructSchema)type).Fields.Select(Member).ToArray() :
                enumeration.Values.Select(v => new
                {
                    no = v.No, name = Symbol(enumeration, v.Name), comment = Comment(v.Comment), label = "", type = ""
                }).ToArray()
        };
    }

    private static object Member(Field f) => new
    {
        no = f.No, name = f.Name, comment = Comment(f.Comment),
        label = f.Type is ArrayFieldType ? "repeated " : f.Type is StructSchema ? "" : "optional ",
        type = f.ElementType switch
        {
            ScalarFieldType { Kind: ScalarType.Int } => "int32",
            ScalarFieldType { Kind: ScalarType.UInt } => "uint32",
            ScalarFieldType { Kind: ScalarType.Long } => "int64",
            ScalarFieldType { Kind: ScalarType.ULong } => "uint64",
            _ => f.ElementType.Name
        }
    };

    private static string? Comment(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.ReplaceLineEndings(" ").Trim();
}
