using AgentTable.Core;
using System.Text.RegularExpressions;

namespace AgentTable.Application;

public sealed record ResolvedRow(DataRow Row, IReadOnlyDictionary<string, ResolvedValue> Resolved);
public sealed record ResolvedPage(int Total, int Offset, int Limit, ResolvedRow[] Rows, string Revision, string ViewRevision)
{
    public bool HasMore => Total - Offset > Rows.Length;
}

public sealed record RowUse(string Table, object Key, string Path, string File, string Location, bool Defaulted, string Kind);
public sealed record DefaultUse(string File, string Location, string Field, string Value);
public sealed record ReferencePage(int Total, int Offset, int Limit, RowUse[] Rows, DefaultUse[] Defaults, string ViewRevision)
{
    public bool HasMore => Total - Offset > Rows.Length;
}

public sealed record ReviewResult(string Path, IReadOnlyDictionary<string, int> Rows, string ViewRevision);

public sealed partial class Workspace
{
    private sealed class Resolver
    {
        private readonly Workspace workspace;
        private readonly ReadView view;
        private readonly Dictionary<string, Dictionary<object, DataRow>> indexes = [];
        private readonly TableSource[] languages;
        private readonly CatalogIndex? texts;
        private readonly Dictionary<(string Table, object Key), ResolvedValue> cache = [];

        public Resolver(Workspace workspace, ReadView view, TableSource primary, DataRow[] rows,
            TableSource[] targets, TableSource[] languages)
        {
            this.workspace = workspace;
            this.view = view;
            this.languages = languages;
            foreach (var target in targets.Where(t => t.Schema.Kind == null))
            {
                var data = target == primary ? rows : view.Open(target).Rows(false).ToArray();
                indexes.Add(target.Schema.Name, data.ToDictionary(row => row.Values[target.Schema.Index]));
            }
            if (workspace.catalog != null && targets.Contains(workspace.catalog))
                texts = workspace.ReadCatalog(view, languages);
        }

        public DisplayKind Kind(Field field)
        {
            if (field.Ref == null) return DisplayKind.None;
            var target = workspace.Find(field.Ref.Table).Schema;
            if (target.IsSource) return DisplayKind.Localized;
            if (target.Display == null) return DisplayKind.None;
            return target.GetField(target.Display).Ref == null ? DisplayKind.Literal : DisplayKind.Localized;
        }

        public ResolvedValue? Resolve(ReferenceValue leaf)
        {
            var target = workspace.Find(leaf.Field.Ref!.Table);
            var table = target.Schema;
            var id = (table.Name, leaf.Key);
            if (cache.TryGetValue(id, out var cached))
            {
                if (table.IsSource) texts!.CheckLength((string)leaf.Key, leaf.Field);
                return cached;
            }
            var result = new ResolvedValue(table.Name, leaf.Key);
            if (table.IsSource) return cache[id] = Localized((string)leaf.Key, leaf.Field);
            if (!indexes[table.Name].TryGetValue(leaf.Key, out var row))
                throw new TableError("REF_MISSING", $"Value '{leaf.Key}' does not exist in {table.Name}", field: leaf.Path);
            if (table.Display == null) return null;
            var display = (string)row.Values[table.Display];
            var field = table.GetField(table.Display);
            if (field.Ref == null) return cache[id] = result with { Display = display };
            try { return cache[id] = Localized(display, field); }
            catch (TableError error)
            {
                throw new TableError(error.Code, error.Message, target.Xlsx, view.Open(target).Location(row.SourceRow, field.Name), field.Name);
            }

            ResolvedValue Localized(string key, Field referring)
            {
                var entry = texts!.CheckLength(key, referring);
                var translations = languages.ToDictionary(language => language.Schema.Locale!, language =>
                {
                    var review = texts.Review(language.Schema.Locale!, entry);
                    return new TextValue(review.Text, review.Status);
                });
                return result with
                {
                    TextKey = key, SourceLocale = workspace.catalog!.Schema.Locale, Source = entry.Source, Translations = translations
                };
            }
        }
    }

    private (TableSource[] Targets, TableSource[] Languages) DisplayInputs(TableSource table, string[] select,
        string[] locales)
    {
        if (locales.Distinct().Count() != locales.Length) throw new TableError("LOCALE", "Specify each locale once");
        var languages = locales.Where(l => l != catalog?.Schema.Locale).Select(TranslationTable).ToArray();
        var patterns = select.Select(p => Regex.Replace(p, @"\[[0-9]+\]", "[]")).ToArray();
        var targets = CatalogSchema.References(table.Schema.Fields)
            .Where(p => ReferenceValues.Selected(p.Path, patterns)).Select(p => Find(p.Field.Ref!.Table)).ToHashSet();
        if (targets.Any(t => t.Schema.Display != null && t.Schema.GetField(t.Schema.Display).Ref != null))
            targets.Add(RequireSource());
        return (targets.ToArray(), catalog != null && targets.Contains(catalog) ? languages : []);
    }

    public ResolvedPage ResolveRows(string name, string? key, IReadOnlyDictionary<string, string> where,
        string[] select, bool withSource, string[] locales, int offset, int limit, string? ifMatch, string? ifViewMatch)
    {
        CheckPage(offset, limit);
        var table = Find(name);
        var schema = table.Schema;
        var value = key == null ? null : Scalars.Read(schema.Key, key);
        var predicates = where.Select(p => Assignments.Predicate(schema, p.Key, p.Value)).ToArray();
        var (targets, languages) = DisplayInputs(table, select, locales);
        var query = new
        {
            command = key == null ? "row list" : "row get", schema.Name, key = value, withSource,
            select = select.Order(StringComparer.Ordinal), locales = locales.Order(StringComparer.Ordinal),
            where = where.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new { p.Key, value = Scalars.Parse(Assignments.Resolve(schema, p.Key), p.Value) })
        };
        using var view = new ReadView(this, targets.Concat(languages).Prepend(table), query, ifViewMatch, table, ifMatch);
        var book = view.Open(table);
        var rows = book.Rows(withSource).ToArray();
        var resolver = new Resolver(this, view, table, rows, targets, languages);
        List<ResolvedRow> result = [];
        int total = 0;
        foreach (var row in rows)
        {
            if (key != null && !Equals(value, row.Values[schema.Index]) || !predicates.All(test => test(row))) continue;
            if (total++ < offset || result.Count == limit) continue;
            Dictionary<string, ResolvedValue> resolved = [];
            foreach (var leaf in ReferenceValues.Walk(schema.Fields, row.Values))
            {
                if (!ReferenceValues.Selected(leaf.Path, select)) continue;
                try
                {
                    if (resolver.Resolve(leaf) is { } display) resolved.Add(leaf.Path, display);
                }
                catch (TableError error) when (error.File == null)
                {
                    var cell = book.ReferenceCells([row]).First(c => c.Reference.Path == leaf.Path);
                    throw new TableError(error.Code, error.Message, table.Xlsx, cell.Location, leaf.Path);
                }
            }
            result.Add(new(row, resolved));
        }
        view.Verify();
        if (key != null && total == 0) throw new TableError("ROW_NOT_FOUND", $"No row for '{key}' in {schema.Name}");
        return new(total, offset, limit, result.ToArray(), view.Revision!, view.Token);
    }

    public ReferencePage References(string name, string key, int offset = 0, int limit = 100, string? ifViewMatch = null)
    {
        CheckPage(offset, limit);
        var target = Find(name);
        var value = Scalars.Read(target.Schema.Key, key);
        var incoming = Tables.Where(t => t.Schema.ReferencedTables.Contains(target.Schema.Name)).ToArray();
        var fields = schemas.References.Where(f => f.Ref!.Table == target.Schema.Name).ToArray();
        var defaults = fields.Where(f => f.Default != null && Equals(Scalars.Read(f, f.Default), value))
            .Select(f => new DefaultUse(f.Ref!.File, f.Ref.Location, f.Name, f.Default!)).ToArray();
        var query = new { command = "row refs", target.Schema.Name, value, defaults };
        using var view = new ReadView(this, incoming.Prepend(target), query, ifViewMatch,
            declarations: fields.Select(f => f.Ref!.File));
        var rows = view.Open(target).Rows(true).ToArray();
        if (!rows.Any(r => Equals(r.Values[target.Schema.Index], value)))
            throw new TableError("ROW_NOT_FOUND", $"No row for '{key}' in {target.Schema.Name}");
        List<RowUse> uses = [];
        foreach (var table in incoming)
        {
            var book = view.Open(table);
            var data = table == target ? rows : book.Rows(true);
            var matches = book.ReferenceCells(data).Where(c => c.Reference.Field.Ref!.Table == target.Schema.Name &&
                Equals(c.Reference.Key, value)).OrderBy(c => book.SheetPosition(c.Sheet)).ThenBy(c => c.Row).ThenBy(c => c.Column);
            foreach (var cell in matches)
                uses.Add(new(table.Schema.Name, cell.Owner, cell.Reference.Path, table.Xlsx, cell.Location, cell.Defaulted,
                    table.Schema.IsTranslation ? "translation" : "business"));
        }
        view.Verify();
        return new(uses.Count, offset, limit, uses.Skip(offset).Take(limit).ToArray(), defaults, view.Token);
    }

    public ReviewResult Preview(string name, string locale, string directory)
    {
        var table = Find(name);
        if (!CatalogSchema.ValidLocale(locale)) throw new TableError("LOCALE", $"Invalid locale '{locale}'");
        var folder = OutputDirectories.Resolve(directory, Directory.GetCurrentDirectory());
        var path = Path.Combine(folder, $"{table.Schema.Name}.{locale}.preview.xlsx");
        var excluded = Settings.Targets.Values.SelectMany(p => new[] { p.ProtoOut, p.JsonOut }).Prepend(root)
            .Select(Path.TrimEndingDirectorySeparator).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var parent = new DirectoryInfo(folder); parent != null; parent = parent.Parent)
            if (excluded.Contains(parent.FullName) || File.Exists(parent.FullName) ||
                parent.Attributes != (FileAttributes)(-1) && parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new TableError("OUTPUT", "Choose a review directory outside the workspace and outputs without links", parent.FullName);
        if (Path.Exists(path) || new FileInfo(path).LinkTarget != null)
            throw new TableError("EXISTS", "Review destination is occupied", path);
        var (targets, languages) = DisplayInputs(table, [], catalog == null ? [] : [locale]);
        var query = new { command = "xlsx preview", table.Schema.Name, locale };
        using var view = new ReadView(this, targets.Concat(languages).Prepend(table), query, null, table);
        var book = view.Open(table);
        var rows = book.Rows(true).ToArray();
        var resolver = new Resolver(this, view, table, rows, targets, languages);
        view.Verify();
        Directory.CreateDirectory(folder);
        var counts = book.WriteReview(path, locale, rows, resolver.Kind, resolver.Resolve);
        return new(path, counts, view.Token);
    }
}
