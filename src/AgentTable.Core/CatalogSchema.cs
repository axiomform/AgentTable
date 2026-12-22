using System.Text.RegularExpressions;

namespace AgentTable.Core;

public static class CatalogSchema
{
    public static bool ValidLocale(string value) =>
        Regex.IsMatch(value, @"\A[a-z]{2,3}(-[A-Z][a-z]{3})?(-([A-Z]{2}|[0-9]{3}))?\z");

    public static string BundleName(string locale) =>
        "Localization" + char.ToUpperInvariant(locale[0]) + locale[1..].Replace("-", "");

    public static void CheckShape(TableSchema table)
    {
        if (table.Kind == null)
        {
            if (table.Locale != null) throw Invalid("Only catalogs have a locale");
            if (table.Display is { } display && !table.Fields.Any(f => f.Name == display &&
                f.Scalar == ScalarType.String && f.Presence == FieldPresence.Required))
                throw new TableError("DISPLAY", $"Display '{display}' must name a required string on {table.Name}", field: display);
            return;
        }
        if (!table.IsSource && !table.IsTranslation) throw Invalid($"Unknown table kind '{table.Kind}'");
        if (table.Locale == null || !ValidLocale(table.Locale))
            throw new TableError("LOCALE", $"Invalid or missing locale '{table.Locale}' for {table.Name}");
        if (table.Index != "key" || table.Targets != null || table.LocalTypes.Count != 0 ||
            table.Display != (table.IsSource ? "source" : null))
            throw Invalid("Invalid catalog index, target, display or local type");
        var required = table.IsSource ? new[] { "key", "source" } : ["key", "text", "source_revision", "confirmation"];
        foreach (var name in required)
            if (!table.Fields.Any(f => f.Name == name)) throw Invalid($"Missing catalog field '{name}'", name);
        foreach (var field in table.Fields)
        {
            var name = field.Name;
            bool standalone = table.IsSource && name == "standalone";
            bool role = required.Contains(name) || table.IsSource && name is "context" or "standalone";
            bool optional = !required.Contains(name) || table.IsEvidence(name);
            if (field.Scalar == null || role && field.Scalar != (standalone ? ScalarType.Bool : ScalarType.String) ||
                (field.Presence == FieldPresence.Optional) != optional || field.Default != null ||
                (field.Ref != null) != (table.IsTranslation && name == "key") ||
                field.Targets != null && !standalone || field.SourceMaxLength != null)
                throw Invalid($"Invalid declaration for catalog field '{name}'", name);
            if (table.IsEvidence(name) && (field.MinLength != null || field.MaxLength != null ||
                field.Min != null || field.Max != null || field.Pattern != null || field.Unique))
                throw Invalid($"Evidence field '{name}' cannot have constraints", name);
        }

        TableError Invalid(string message, string? field = null) =>
            new("LOCALIZATION_SCHEMA", $"{table.Name}: {message}", field: field);
    }

    public static void Bind(TableSchema table, Func<string, TableSchema?> find, bool targets)
    {
        if (table.IsTranslation && find(table.Key.Ref!.Table)?.IsSource != true)
            throw table.Key.Ref!.Error("LOCALIZATION_SCHEMA", "Translation keys must reference the source catalog");
        if (table.IsSource && targets && table.Fields.Any(f => f.Name == "standalone" && f.Targets == null))
            throw new TableError("LOCALIZATION_TARGET", "Specify the targets of standalone explicitly", field: "standalone");
        if (table.Display != null && table.GetField(table.Display).Ref is { } reference && find(reference.Table)?.IsSource != true)
            throw reference.Error("DISPLAY", $"{table.Name}.{table.Display} may reference only the source key", table.Display);
    }

    public static bool StandaloneVisible(TableSchema source, string? target) =>
        source.Fields.Any(f => f.Name == "standalone" && (f.Targets == null || f.Targets.Contains(target!)));

    public static string[] Locales(TableSchema source, WorkspaceSettings settings, string? target)
    {
        var mode = target == null ? "all" : settings.Targets[target].Localization;
        return mode switch
        {
            "none" => [],
            "source" => [source.Locale!],
            "all" => [source.Locale!, .. (settings.Localization?.Locales ?? new Dictionary<string, LocalePolicy>())
                .Where(p => p.Value.Enabled).Select(p => p.Key).Order(StringComparer.Ordinal)],
            _ => throw new TableError("LOCALIZATION_TARGET", $"Specify localization for target '{target}'")
        };
    }

    // Walk declarations separately from rows. An empty table can still violate a target policy.
    public static IEnumerable<(string Path, Field Field)> References(IEnumerable<Field> fields, string prefix = "")
    {
        foreach (var field in fields)
        {
            var path = prefix + field.Name + (field.Type is ArrayFieldType ? "[]" : "");
            if (field.Ref != null) yield return (path, field);
            if (field.ElementType is StructSchema type)
                foreach (var reference in References(type.Fields, path + ".")) yield return reference;
        }
    }

    public static void CheckTarget(TableSchema source, WorkspaceSettings settings, ExportProjection projection,
        IEnumerable<TableSchema> tables)
    {
        var target = projection.Target;
        var locales = Locales(source, settings, target);
        var schemas = tables.Select(projection.Project).OfType<ExportSchema>().ToArray();
        if (locales.Length == 0)
        {
            if (StandaloneVisible(source, target))
                throw new TableError("LOCALIZATION_TARGET", $"Target '{target}' exposes standalone", field: "standalone");
            foreach (var schema in schemas)
            foreach (var (path, field) in References(schema.Fields))
                if (field.Ref!.Table == source.Name)
                    throw field.Ref.Error("LOCALIZATION_TARGET", $"Target '{target}' exposes {schema.Name}.{path}", path);
            return;
        }
        ExportContract.CheckSymbols(schemas, localization: true);
        HashSet<string> names = new(schemas.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var locale in locales)
            if (!names.Add(BundleName(locale)))
                throw new TableError("PROTO_NAME", $"Duplicate generated file '{BundleName(locale)}.json' for target '{target}'");
    }
}
