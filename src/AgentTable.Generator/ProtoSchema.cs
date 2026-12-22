using AgentTable.Core;
using Scriban;
using static AgentTable.Core.ExportContract;

namespace AgentTable.Generator;

internal sealed class ProtoSchema
{
    private static readonly Template SchemaTemplate = LoadTemplate();
    private readonly string package;
    private readonly object[] options;

    internal ProtoSchema(string package, IReadOnlyDictionary<string, string> options)
    {
        WorkspaceSettings.CheckPackage(package);
        this.package = package;
        this.options = options.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
        {
            WorkspaceSettings.CheckOption(p.Key, p.Value);
            return new { name = p.Key, value = p.Value.Replace("\\", "\\\\").Replace("\"", "\\\"") };
        }).ToArray();
    }

    private static Template LoadTemplate()
    {
        const string name = "AgentTable.Generator.Templates.Table.proto.sbn";
        using var source = typeof(ProtoSchema).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded template {name} was not found");
        using var reader = new StreamReader(source);
        var template = Template.Parse(reader.ReadToEnd(), name);
        if (template.HasErrors) throw new InvalidOperationException(string.Join("\n", template.Messages));
        return template;
    }

    internal string Render(ExportSchema schema) => Render(new
    {
        package, options, table = true, name = schema.Name, comment = Comment(schema.Comment),
        imports = Imports(schema).Select(t => t.Name).ToArray(),
        definitions = schema.LocalTypes.Select(Definition).ToArray(),
        reserved = schema.Reserved,
        fields = schema.Fields.Select(Member).ToArray()
    });

    internal string Render(NamedType type) => Render(new
    {
        package, options, table = false,
        imports = type is StructSchema s ? Imports(s.Fields).Select(t => t.Name).ToArray() : [],
        definitions = new[] { Definition(type) }
    });

    internal string RenderLocalization()
    {
        var text = new ScalarFieldType(ScalarType.String);
        var entry = new StructSchema("LocalizedText", [new(1, "key", text), new(2, "text", text)], [], null, true);
        var bundle = new StructSchema("LocalizationBundle",
            [new(1, "locale", text), new(2, "rows", new ArrayFieldType(entry))], [], null, true);
        return Render(new
        {
            package, options, table = false, imports = Array.Empty<string>(),
            definitions = new[] { Definition(entry), Definition(bundle) }
        });
    }

    private static string Render(object model) =>
        SchemaTemplate.Render(model).ReplaceLineEndings("\n").TrimEnd() + "\n";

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
        type = ProtoType(f)
    };

    private static string? Comment(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.ReplaceLineEndings(" ").Trim();
}
