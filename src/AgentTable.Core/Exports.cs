using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace AgentTable.Core;

public sealed record OutputDirectories(string ProtoOut, string JsonOut)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Localization { get; init; }

    public static string Resolve(string value, string root)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) ||
            Path.IsPathRooted(value) && !Path.IsPathFullyQualified(value))
            throw new TableError("OUTPUT", $"Invalid output directory '{value}'");
        try
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value, root));
            var parts = path[Path.GetPathRoot(path)!.Length..].Split(Path.DirectorySeparatorChar);
            if (parts.Any(p => p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    p.EndsWith('.') || p.EndsWith(' ')))
                throw new TableError("OUTPUT", $"Invalid output directory '{value}'");
            return path;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new TableError("OUTPUT", $"Invalid output directory '{value}'");
        }
    }
}

public sealed record LocalePolicy(bool Enabled);
public sealed record LocalizationSettings(IReadOnlyDictionary<string, LocalePolicy> Locales);

public sealed record WorkspaceSettings(string Package, IReadOnlyDictionary<string, string> Options,
    IReadOnlyDictionary<string, OutputDirectories> Targets)
{
    public const string DefaultPackage = "config";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LocalizationSettings? Localization { get; init; }

    public static void CheckPackage(string package)
    {
        if (!Regex.IsMatch(package, @"\A[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)*\z"))
            throw new TableError("PACKAGE", $"Invalid Protobuf package '{package}'");
    }

    public static void CheckOption(string name, string value)
    {
        if (!Regex.IsMatch(name, @"\A[A-Za-z][A-Za-z0-9_]*\z"))
            throw new TableError("PROTO_OPTION", $"Invalid Protobuf file option name '{name}'");
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new TableError("PROTO_OPTION", $"Protobuf file option '{name}' requires a nonblank single-line string");
    }

    public void CheckDirectories(string name, OutputDirectories paths)
    {
        foreach (var (other, output) in Targets)
        {
            if (other == name) continue;
            foreach (var path in new[] { paths.ProtoOut, paths.JsonOut })
                if (path.Equals(output.ProtoOut, StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(output.JsonOut, StringComparison.OrdinalIgnoreCase))
                    throw new TableError("OUTPUT", $"Targets '{name}' and '{other}' share output directory '{path}'");
        }
    }
}

public sealed record ExportBatch(string Package, IReadOnlyDictionary<string, string> Options,
    IReadOnlyList<TableData> Tables, IReadOnlyList<ExportTarget> Targets);

public sealed record ExportTarget(ExportProjection Projection, OutputDirectories Output)
{
    public string? Name => Projection.Target;
    public IReadOnlyList<LanguageBundle> Bundles { get; init; } = [];
}

public sealed record LocalizedText(string Key, string Text);
public sealed record LanguageBundle(string Locale, IReadOnlyList<LocalizedText> Rows);

public sealed record ExportSchema(string Name, string? Comment, IReadOnlyList<Reserved> Reserved,
    IReadOnlyList<Field> Fields, IReadOnlyList<NamedType> LocalTypes);

// Project the type graph once per target. Rows, column bindings and workbook layouts stay in the source schema.
public sealed class ExportProjection(string? target)
{
    public string? Target => target;
    private readonly Dictionary<NamedType, NamedType> types = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TableSchema, ExportSchema> schemas = [];

    public ExportSchema? Project(TableSchema table)
    {
        if (table.Kind != null) return null;
        if (target == null) return new(table.Name, table.Comment, table.Reserved, table.Fields, table.LocalTypes);
        if (table.Targets != null && !table.Targets.Contains(target)) return null;
        if (schemas.TryGetValue(table, out var schema)) return schema;
        var fields = Members(table.Fields);
        if (!fields.Any(f => f.Name == table.Index))
            throw new TableError("TARGET", $"Primary key '{table.Index}' must be visible to '{target}'", field: table.Index);
        var locals = table.LocalTypes.Where(types.ContainsKey).Select(t => types[t]).ToArray();
        return schemas[table] = new(table.Name, table.Comment, table.Reserved, fields, locals);
    }

    private Field[] Members(IReadOnlyList<Field> fields) =>
        fields.Where(f => f.Targets == null || f.Targets.Contains(target!)).Select(ProjectField).ToArray();

    private Field ProjectField(Field field)
    {
        if (field.ElementType is not NamedType type) return field;
        if (!types.TryGetValue(type, out var projected))
        {
            projected = type;
            if (type is StructSchema structure)
            {
                var fields = Members(structure.Fields);
                if (fields.Length == 0)
                    throw new TableError("TARGET", $"Struct '{type.Name}' has no fields for '{target}'", field: field.Name);
                projected = structure with { Fields = fields };
            }
            types.Add(type, projected);
        }
        return field with { Type = field.Type is ArrayFieldType ? new ArrayFieldType(projected) : projected };
    }
}
