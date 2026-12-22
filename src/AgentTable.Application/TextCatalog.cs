using AgentTable.Core;

namespace AgentTable.Application;

public sealed record TextEntry(string Key, string Source, string? Context, string SourceRevision, string? Text,
    string? RecordedSourceRevision, string Status, IReadOnlyList<string> Reasons, string SourceFile,
    string SourceLocation, string? TranslationFile, string? TranslationLocation);
public sealed record TextSummary(string Locale, bool Enabled, int Total, int Missing, int Invalid, int Changed,
    int Unconfirmed, int Current);
public sealed record TextStatus(string SourceLocale, int SourceRows, TextSummary[] Locales, string ViewRevision);
public sealed record TextPage(int Total, int Offset, int Limit, TextEntry[] Rows, string Revision, string ViewRevision)
{
    public bool HasMore => Total - Offset > Rows.Length;
}

public sealed partial class Workspace
{
    private TableSource RequireSource() => catalog ??
        throw new TableError("LOCALIZATION_SCHEMA", "A source catalog is required");

    private TableSource TranslationTable(string locale) => translations.GetValueOrDefault(locale) ??
        throw new TableError("LOCALE", $"Unknown translation locale '{locale}'");

    private bool Enabled(string locale) => Settings.Localization?.Locales.GetValueOrDefault(locale)?.Enabled == true;

    private sealed class CatalogIndex
    {
        private readonly TableData source;
        private readonly Dictionary<string, TableData> languages;
        private readonly Dictionary<string, Dictionary<string, DataRow>> translations = [];
        private readonly Dictionary<(string Locale, string Key), Translation> reviews = [];
        private readonly Workspace workspace;
        public IReadOnlyList<SourceText> Ordered { get; }
        public IReadOnlyDictionary<string, SourceText> Sources { get; }

        public CatalogIndex(Workspace workspace, TableData source, IEnumerable<TableData> languages)
        {
            this.workspace = workspace;
            this.source = source;
            Ordered = source.Rows.Select(r => SourceText.Read(source.Schema.Locale!, r)).ToArray();
            Sources = Ordered.ToDictionary(r => r.Key);
            this.languages = languages.ToDictionary(t => t.Schema.Locale!);
            foreach (var (locale, table) in this.languages)
            {
                var rows = translations[locale] = [];
                foreach (var row in table.Rows)
                {
                    var key = (string)row.Values["key"];
                    if (!Sources.ContainsKey(key))
                        throw new TableError("REF_MISSING", $"Missing source key '{key}' for {locale}",
                            workspace.TranslationTable(locale).Xlsx, table.Location(row.SourceRow, "key"), "key", key);
                    rows.Add(key, row);
                }
            }
        }

        public Translation Review(string locale, SourceText entry)
        {
            if (!reviews.TryGetValue((locale, entry.Key), out var result))
                reviews[(locale, entry.Key)] = result = entry.Review(locale, translations[locale].GetValueOrDefault(entry.Key));
            return result;
        }

        public SourceText CheckLength(string key, Field field)
        {
            if (!Sources.TryGetValue(key, out var entry))
                throw new TableError("REF_MISSING", $"Value '{key}' does not exist in {source.Schema.Name}", field: field.Name);
            if (entry.Source.Length > field.SourceMaxLength)
                throw new TableError("SOURCE_LENGTH", $"Source '{key}' at {workspace.RequireSource().Xlsx} " +
                    $"{source.Location(entry.Row, "source")} has length {entry.Source.Length}, limit {field.SourceMaxLength}", field: field.Name);
            return entry;
        }

        public TextEntry Describe(string locale, SourceText entry)
        {
            var review = Review(locale, entry);
            var row = translations[locale].GetValueOrDefault(entry.Key);
            return new(entry.Key, entry.Source, entry.Context, entry.SourceRevision, review.Text,
                review.RecordedSourceRevision, review.Status, review.Reasons, workspace.RequireSource().Xlsx,
                source.Location(entry.Row, "source"), workspace.TranslationTable(locale).Xlsx,
                row == null ? null : languages[locale].Location(row.SourceRow, "text"));
        }

        public TextSummary Summary(string locale)
        {
            var counts = Ordered.CountBy(entry => Review(locale, entry).Status).ToDictionary();
            return new(locale, workspace.Enabled(locale), Ordered.Count, counts.GetValueOrDefault("Missing"),
                counts.GetValueOrDefault("Invalid"), counts.GetValueOrDefault("Changed"),
                counts.GetValueOrDefault("Unconfirmed"), counts.GetValueOrDefault("Current"));
        }

        public TableError Failure(string locale, SourceText entry, string? target)
        {
            var review = Review(locale, entry);
            var table = workspace.TranslationTable(locale);
            var message = $"'{entry.Key}' ({locale}, {table.Schema.Name})" +
                (target == null ? "" : $" for '{target}'") + $": {string.Join(", ", review.Reasons)}";
            if (!translations[locale].TryGetValue(entry.Key, out var row))
                return new(review.Code, message, workspace.RequireSource().Xlsx, source.Location(entry.Row, "key"), "key", entry.Key);
            return new(review.Code, message, table.Xlsx, languages[locale].Location(row.SourceRow, "text"), "text", review.Text);
        }
    }

    private CatalogIndex ReadCatalog(ReadView view, IEnumerable<TableSource> languages) =>
        new(this, view.Open(RequireSource()).Read(), languages.Select(t => view.Open(t).Read()));

    public TextStatus TextStatus(string? locale = null, string? ifViewMatch = null)
    {
        var source = RequireSource();
        var locales = locale == null ? translations.Keys.Order(StringComparer.Ordinal).ToArray() : [locale];
        var languages = locales.Select(TranslationTable).ToArray();
        using var view = new ReadView(this, languages.Prepend(source), new { command = "text status", locale, locales }, ifViewMatch);
        var index = ReadCatalog(view, languages);
        var result = new TextStatus(source.Schema.Locale!, index.Ordered.Count, locales.Select(index.Summary).ToArray(), view.Token);
        view.Verify();
        return result;
    }

    public TextPage TextList(string locale, string? status = null, int offset = 0, int limit = 100, string? ifViewMatch = null)
    {
        var source = RequireSource();
        var table = TranslationTable(locale);
        CheckPage(offset, limit);
        var filters = status?.Split(',', StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToArray() ?? [];
        if (filters.Distinct().Count() != filters.Length || filters.Except(Translation.States).Any())
            throw new TableError("SELECTION", "Specify distinct translation state names");
        using var view = new ReadView(this, [source, table], new { command = "text list", locale, filters }, ifViewMatch, table);
        var index = ReadCatalog(view, [table]);
        var rows = index.Ordered.Where(r => filters.Length == 0 || filters.Contains(index.Review(locale, r).Status)).ToArray();
        var page = rows.Skip(offset).Take(limit).Select(r => index.Describe(locale, r)).ToArray();
        view.Verify();
        return new(rows.Length, offset, limit, page, view.Revision!, view.Token);
    }

    public TextWrite ApplyText(string locale, IReadOnlyList<TextEdit> edits, bool dryRun, string? ifMatch = null)
    {
        RequireSource();
        var table = TranslationTable(locale);
        if (!dryRun && string.IsNullOrEmpty(ifMatch))
            throw new TableError("ARGUMENT", "Preview with --dry-run and use --if-match with data.revision to apply");
        Dictionary<string, SourceText>? entries = null;
        using var book = OpenVersioned(table, ifMatch, writing: true, readSource: data =>
            entries = data.Rows.Select(r => SourceText.Read(data.Schema.Locale!, r)).ToDictionary(r => r.Key));
        return book.ApplyTranslations(entries!, edits, Backups, dryRun);
    }
}
