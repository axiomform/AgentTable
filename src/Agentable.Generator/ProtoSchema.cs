using Agentable.Core;
using Scriban;

namespace Agentable.Generator;

public static class ProtoSchema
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

    public static string Render(TableSchema schema)
    {
        var model = new
        {
            name = schema.Name,
            comment = Comment(schema.Comment),
            reserved = schema.Reserved,
            fields = schema.Fields.Select(f => new
            {
                no = f.No,
                name = f.Name,
                comment = Comment(f.Comment),
                type = f.Type switch
                {
                    ScalarType.Int => "int32",
                    ScalarType.UInt => "uint32",
                    ScalarType.Long => "int64",
                    ScalarType.ULong => "uint64",
                    _ => f.TypeName
                }
            }).ToArray()
        };
        return SchemaTemplate.Render(model).ReplaceLineEndings("\n").TrimEnd() + "\n";
    }

    private static string? Comment(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.ReplaceLineEndings(" ").Trim();
}
