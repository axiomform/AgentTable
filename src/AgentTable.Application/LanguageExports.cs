using AgentTable.Core;

namespace AgentTable.Application;

public sealed record LocaleCount(string Locale, int Rows);
public sealed record CoverageResult(IReadOnlyList<LocaleCount> Locales, IReadOnlyList<TableError> Errors);

public sealed partial class Workspace
{
    private CatalogIndex Catalogs(IReadOnlyList<TableData> data) =>
        new(this, data.Single(t => t.Schema.IsSource), data.Where(t => t.Schema.IsTranslation));

    private IReadOnlyList<LanguageBundle> ProjectBundles(IReadOnlyList<TableData> data, CatalogIndex index,
        ExportProjection projection, ValidationErrors errors)
    {
        var source = RequireSource().Schema;
        var locales = CatalogSchema.Locales(source, Settings, projection.Target);
        if (locales.Length == 0) return [];
        HashSet<string> keys = [];
        foreach (var table in data)
        {
            if (projection.Project(table.Schema) is not { } schema ||
                !table.Schema.ReferencedTables.Contains(source.Name)) continue;
            foreach (var row in table.Rows)
            foreach (var reference in ReferenceValues.Walk(schema.Fields, row.Values))
                if (reference.Field.Ref!.Table == source.Name) keys.Add((string)reference.Key);
        }
        var standalone = CatalogSchema.StandaloneVisible(source, projection.Target);
        var required = index.Ordered.Where(t => keys.Contains(t.Key) || standalone && t.Standalone).ToArray();
        return Bundles(index, required, locales, errors, projection.Target);
    }

    private IReadOnlyList<LanguageBundle> Bundles(CatalogIndex index, IReadOnlyList<SourceText> required,
        string[] locales, ValidationErrors errors, string? target)
    {
        List<LanguageBundle> bundles = [];
        var sourceLocale = RequireSource().Schema.Locale;
        foreach (var locale in locales)
        {
            List<LocalizedText> rows = [];
            foreach (var entry in required)
            {
                if (locale == sourceLocale) rows.Add(new(entry.Key, entry.Source));
                else
                {
                    var review = index.Review(locale, entry);
                    if (review.Status == "Current") rows.Add(new(entry.Key, review.Text!));
                    else
                    {
                        errors.Add(index.Failure(locale, entry, target));
                        if (errors.Full) return [];
                    }
                }
            }
            bundles.Add(new(locale, rows));
        }
        return bundles;
    }

    public static CoverageResult ValidateText(string directory, string? locale, bool enabled, string? target, int maxErrors = 1)
    {
        var errors = new ValidationErrors(maxErrors);
        var workspace = new Workspace(directory, errors);
        if (errors.Items.Count == 0) workspace.CheckSelection(locale, enabled, target);
        List<TableData> data = [];
        workspace.Collect(errors, null, data.Add);
        if (errors.Items.Count != 0) return new([], errors.Items);
        return workspace.CheckCoverage(data, locale, enabled, target, errors);
    }

    private void CheckSelection(string? locale, bool enabled, string? target)
    {
        RequireSource();
        if ((locale == null ? 0 : 1) + (enabled ? 1 : 0) + (target == null ? 0 : 1) > 1 ||
            locale == null && !enabled && target == null && exports.Count != 0)
            throw new TableError("SELECTION", "Choose one of --locale, --enabled or --target, or use the unnamed default export");
        if (locale != null) TranslationTable(locale);
        if (target != null && !exports.ContainsKey(target)) throw new TableError("TARGET", $"Unknown target '{target}'");
    }

    private CoverageResult CheckCoverage(IReadOnlyList<TableData> data, string? locale, bool enabled,
        string? target, ValidationErrors errors)
    {
        var index = Catalogs(data);
        var bundles = enabled || locale != null
            ? Bundles(index, index.Ordered, enabled ? translations.Keys.Where(Enabled).Order(StringComparer.Ordinal).ToArray()
                : [locale!], errors, null)
            : ProjectBundles(data, index, target == null ? new(null) : exports[target].Projection, errors);
        return new(bundles.Select(b => new LocaleCount(b.Locale, b.Rows.Count)).ToArray(), errors.Items);
    }
}
