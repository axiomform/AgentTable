using AgentTable.Core;
using AgentTable.IO;
using System.Globalization;

namespace AgentTable.Application;

public sealed record TableSource(TableSchema Schema, string Xml, string Xlsx);
public sealed record RowCount(int Count, string Revision);
public sealed record RowPage(int Total, int Offset, int Limit, string Revision, IReadOnlyList<DataRow> Rows)
{
    public bool HasMore => Total - Offset > Rows.Count;
}
public sealed record TableSummary(string Table, int Rows);
public sealed record ValidationReport(IReadOnlyList<TableSummary> Tables, IReadOnlyList<TableError> Errors);

public sealed partial class Workspace
{
    private readonly Dictionary<string, TableSource> sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RuleFile> ruleFiles = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<RuleFile> Rules => ruleFiles.Values.ToArray();
    public IReadOnlyList<string> RuleKeys(string xml) => schemas.RuleKeys(xml);
    private readonly SchemaXml schemas;
    private readonly Dictionary<string, ExportTarget> exports;
    private TableSource? catalog;
    private readonly Dictionary<string, TableSource> translations = [];
    public WorkspaceSettings Settings { get; }
    public IReadOnlyList<NamedType> SharedTypes => schemas.SharedNames.Select(schemas.ResolveShared).ToArray();
    private readonly string root;
    private readonly byte[] policyHash = [];
    private string Backups => Path.Combine(root, ".agenttable", "backups");

    public Workspace(string directory) : this(directory, null) { }

    private Workspace(string directory, ValidationErrors? errors, string? selected = null,
        IReadOnlyDictionary<string, byte[]>? declarations = null, WorkspaceSettings? settings = null)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(root)) throw new TableError("WORKSPACE", "Workspace directory does not exist", root);
        Settings = settings ?? WorkspaceYaml.Load(root, out policyHash);
        SchemaTransaction.RequireReady(root);
        exports = Settings.Targets.ToDictionary(p => p.Key, p => new ExportTarget(new(p.Key), p.Value));
        var files = (declarations?.Keys ?? Discover(root)).Order(StringComparer.Ordinal).ToArray();
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var types = files.Where(f => !IsTable(f) && !IsRules(f));
        schemas = new SchemaXml(selected == null ? null : types, exports.Keys, declarations);
        if (selected == null)
        {
            foreach (var file in types)
                Attempt(file, () => schemas.Register(file));
            foreach (var name in schemas.SharedNames)
                Attempt(name, () => schemas.ResolveShared(name));
        }
        var tables = files.Where(IsTable).ToArray();
        foreach (var file in tables)
        {
            if (selected == null || Matches(file, selected)) LoadTable(file);
        }

        // Bind after registration so file order, self references and cycles are harmless.
        var references = schemas.References.ToArray();
        if (selected != null)
        {
            var targets = references.Select(f => f.Ref!.Table).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in tables)
                if (!Matches(file, selected) && targets.Contains(Path.GetFileName(file)[..^".table.xml".Length]))
                    LoadTable(file);
        }
        HashSet<FieldReference> invalid = [];
        foreach (var field in references)
        {
            var reference = field.Ref!;
            // A malformed target definition has its own diagnostic. Do not turn one failed
            // binding into a second schema failure or a missing-reference error for every row.
            if ((!sources.ContainsKey(reference.Table) && tables.Any(f => Matches(f, reference.Table))) ||
                !Attempt(reference.File, () => reference.Validate(Lookup, field)))
                invalid.Add(reference);
        }
        foreach (var source in Tables)
        {
            var schema = source.Schema;
            if (selected != null && !Matches(source.Xml, selected)) continue;
            Attempt(source.Xml, () =>
            {
                CatalogSchema.Bind(schema, Lookup, exports.Count > 0);
                if (schema.IsSource)
                {
                    if (catalog != null) throw new TableError("LOCALIZATION_SCHEMA", "Only one source catalog is allowed", source.Xml);
                    catalog = source;
                }
                if (schema.IsTranslation && (!translations.TryAdd(schema.Locale!, source) ||
                    schema.Locale == Lookup(schema.Key.Ref!.Table)?.Locale))
                    throw new TableError("LOCALE", $"Duplicate locale '{schema.Locale}'", source.Xml);
            });
        }
        if (selected == null)
        {
            var yaml = Path.Combine(root, "agenttable.yaml");
            Attempt(yaml, () =>
            {
                if (catalog == null)
                {
                    if (Settings.Localization != null || Settings.Targets.Values.Any(t => t.Localization != null))
                        throw new TableError("LOCALIZATION_TARGET", "Localization settings require a source catalog", yaml);
                    return;
                }
                if (Settings.Localization != null)
                    foreach (var locale in Settings.Localization.Locales.Keys)
                        if (!translations.ContainsKey(locale))
                            throw new TableError("LOCALE", $"No translation catalog for locale '{locale}'", yaml);
                foreach (var projection in exports.Values.Select(e => e.Projection).DefaultIfEmpty(new ExportProjection(null)))
                    CatalogSchema.CheckTarget(catalog.Schema, Settings, projection, Tables.Select(t => t.Schema));
            });
            foreach (var file in files.Where(IsRules))
                Attempt(file, () =>
                {
                    var definition = schemas.LoadRules(file);
                    foreach (var rule in definition.Rules) rule.Validate(Lookup);
                    if (!ruleFiles.TryAdd(definition.Name, definition))
                        throw new TableError("DUPLICATE_RULES", $"Duplicate rules file '{definition.Name}'", file);
                });
        }

        if (invalid.Count > 0)
            foreach (var source in Tables)
                if (source.Schema.Columns.Any(c => c.Field.Ref != null && invalid.Contains(c.Field.Ref)))
                    sources.Remove(source.Schema.Name);

        TableSchema? Lookup(string name) => sources.GetValueOrDefault(name)?.Schema;
        static bool Matches(string path, string name) =>
            Path.GetFileName(path).Equals(name + ".table.xml", StringComparison.OrdinalIgnoreCase);

        void LoadTable(string file)
        {
            Attempt(file, () =>
            {
                var schema = schemas.Load(file);
                CheckTypeConflicts(schema.Name, file);
                CheckExports(schema, file);
                var xlsx = Path.Combine(Path.GetDirectoryName(file)!, schema.Name + ".xlsx");
                if (!sources.TryAdd(schema.Name, new(schema, file, xlsx)))
                    throw new TableError("DUPLICATE_TABLE", $"Table {schema.Name} is already defined in {sources[schema.Name].Xml}", file);
            });
        }

        bool Attempt(string file, Action action)
        {
            if (errors?.Full == true) return false;
            try
            {
                action();
                return true;
            }
            catch (TableError ex) when (ex.File == null && Path.IsPathFullyQualified(file))
            {
                var located = new TableError(ex.Code, ex.Message, file, ex.Location, ex.Field, ex.Actual);
                if (errors == null) throw located;
                if (reported.Add(file)) errors.Add(located);
                return false;
            }
            catch (Exception ex) when (errors != null && CanReport(ex))
            {
                var error = ex as TableError ?? new("IO", ex.Message, file);
                if (reported.Add(error.File ?? file)) errors.Add(error);
                return false;
            }
        }
    }

    public static WorkspaceSettings ReadSettings(string directory)
    {
        var path = Path.GetFullPath(directory);
        if (!Directory.Exists(path)) throw new TableError("WORKSPACE", "Workspace directory does not exist", path);
        return WorkspaceYaml.Load(path);
    }

    private void CheckExports(TableSchema schema, string? file)
    {
        try
        {
            foreach (var export in exports.Values) export.Projection.Project(schema);
        }
        catch (TableError ex)
        {
            throw new TableError(ex.Code, ex.Message, file, ex.Location, ex.Field);
        }
    }

    public ExportBatch LoadExports(string? protoOut = null, string? jsonOut = null, string? target = null, bool all = false)
    {
        var selection = SelectExports(target, all, protoOut, jsonOut);
        var data = LoadAll();
        if (catalog == null) return new(Settings.Package, Settings.Options, data, selection);
        var index = Catalogs(data);
        var errors = new ValidationErrors(1);
        List<ExportTarget> planned = [];
        foreach (var export in selection)
        {
            var bundles = ProjectBundles(data, index, export.Projection, errors);
            if (errors.Full) throw errors.Items[0];
            planned.Add(export with { Bundles = bundles });
        }
        return new(Settings.Package, Settings.Options, data.Where(t => t.Schema.Kind == null).ToArray(), planned);
    }

    private IReadOnlyList<ExportTarget> SelectExports(string? name, bool all, string? protoOut, string? jsonOut)
    {
        if (all)
        {
            if (name != null || protoOut != null || jsonOut != null || exports.Count == 0)
                throw new TableError("SELECTION", "--all-targets requires configured targets and no other generation options");
            return exports.Values.ToArray();
        }
        ExportTarget? selected = null;
        if (name != null && !exports.TryGetValue(name, out selected))
            throw new TableError("TARGET", $"Unknown export target '{name}'");
        if (name == null && exports.Count > 0)
            throw new TableError("SELECTION", "Choose --target <name> or --all-targets");
        if (protoOut == null && jsonOut == null && selected != null) return [selected];
        if (protoOut == null || jsonOut == null)
            throw new TableError("ARGUMENT", "Supply --proto-out and --json-out together");
        var cwd = Directory.GetCurrentDirectory();
        var paths = new OutputDirectories(OutputDirectories.Resolve(protoOut, cwd), OutputDirectories.Resolve(jsonOut, cwd));
        if (selected == null) return [new(new(null), paths)];
        Settings.CheckDirectories(name!, paths);
        return [selected with { Output = paths }];
    }

    private void CheckTypeConflicts(string name, string? file)
    {
        foreach (var suffix in new[] { "", "Row", "Table", "Reflection" })
            if (schemas.HasShared(name + suffix))
                throw new TableError("DUPLICATE_TYPE", $"Table {name} conflicts with shared type {name + suffix}", file);
    }

    private static bool IsTable(string path) => path.EndsWith(".table.xml", StringComparison.Ordinal);
    private static bool IsRules(string path) => path.EndsWith(".rules.xml", StringComparison.Ordinal);

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".agenttable", ".git", "Generated" };

    private static IEnumerable<string> Discover(string dir)
    {
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (entry is DirectoryInfo subdir && !IgnoredDirectories.Contains(entry.Name))
            {
                foreach (var file in Discover(subdir.FullName)) yield return file;
            }
            else if (entry is FileInfo && !entry.Name.StartsWith("~$", StringComparison.Ordinal)
                     && (IsTable(entry.Name) || IsRules(entry.Name) || entry.Name.EndsWith(".struct.xml", StringComparison.Ordinal)
                         || entry.Name.EndsWith(".enum.xml", StringComparison.Ordinal)))
                yield return entry.FullName;
        }
    }

    public IReadOnlyList<TableSource> Tables => sources.Values.ToArray();

    public TableSource Find(string name) => sources.TryGetValue(name, out var table)
        ? table : throw new TableError("TABLE_NOT_FOUND", $"Table {name} was not found", root);

    public TableSource CreateSchema(string name, string dir, string index, string[] declarations)
    {
        Names.CheckTable(name);
        CheckTypeConflicts(name, null);
        if (sources.ContainsKey(name)) throw new TableError("DUPLICATE_TABLE", $"Table {name} already exists");
        if (declarations.Length == 0) declarations = [$"{index}:int"];
        var fields = declarations.Select((spec, i) =>
        {
            var parts = spec.Split(':');
            if (parts.Length == 2) return new Field(i + 1, parts[0], schemas.ResolveType(parts[1]));
            if (parts.Length == 3 && parts[2] == "sheet")
                return new Field(i + 1, parts[0], schemas.ResolveType(parts[1]), Layout: ArrayLayout.Sheet);
            if (parts.Length == 3 && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var max))
                return new Field(i + 1, parts[0], schemas.ResolveType(parts[1]), MaxItems: max);
            throw new TableError("FIELD", $"Expected name:type, name:type[]:maxItems or name:type[]:sheet, got '{spec}'");
        }).ToArray();
        var schema = new TableSchema(name, index, fields, [], []);
        CheckExports(schema, null);
        if (catalog != null)
            foreach (var projection in exports.Values.Select(e => e.Projection).DefaultIfEmpty(new ExportProjection(null)))
                CatalogSchema.CheckTarget(catalog.Schema, Settings, projection, Tables.Select(t => t.Schema).Append(schema));
        var folder = root;
        if (Path.IsPathRooted(dir)) throw new TableError("DIRECTORY", "--dir must be a relative path within the workspace");
        foreach (var part in dir.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == ".." || IgnoredDirectories.Contains(part) || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                part.EndsWith('.') || part.EndsWith(' '))
                throw new TableError("DIRECTORY", $"Invalid or reserved directory name '{part}'");
            folder = Path.Combine(folder, part);
            if (Directory.Exists(folder) && File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                throw new TableError("DIRECTORY", "Cannot create a table through a directory link", folder);
        }
        Directory.CreateDirectory(folder);
        var table = new TableSource(schema, Path.Combine(folder, name + ".table.xml"), Path.Combine(folder, name + ".xlsx"));
        schemas.Create(table.Xml, schema);
        sources.Add(name, table);
        return table;
    }

    public string CreateWorkbook(string name)
    {
        var table = Find(name);
        if (File.Exists(table.Xlsx)) throw new TableError("EXISTS", "Workbook already exists", table.Xlsx);
        Workbook.Create(table.Xlsx, table.Schema);
        return table.Xlsx;
    }

    private Workbook Open(TableSource source, string? ifMatch = null, SchemaSnapshot? snapshot = null,
        Relations? writeChecks = null)
    {
        if (!File.Exists(source.Xlsx))
            throw new TableError("XLSX_MISSING", $"Run 'xlsx create {source.Schema.Name}' first", source.Xlsx);
        if (File.GetAttributes(source.Xlsx).HasFlag(FileAttributes.ReparsePoint))
            throw new TableError("XLSX_LINK", "Workbook paths cannot be links", source.Xlsx);
        return new Workbook(source.Xlsx, source.Schema, snapshot ?? schemas.Snapshot(source.Xml, source.Schema),
            ifMatch, writeChecks);
    }

    public LayoutDiff Diff(string name)
    {
        var table = Find(name);
        using var workbook = Open(table);
        return workbook.Layout.Compare(table.Schema);
    }

    public MigrationResult Sync(string name, Migration actions, bool dryRun, string? ifMatch = null)
    {
        using var workbook = OpenVersioned(Find(name), ifMatch, writing: true, checkIncoming: true);
        return workbook.Migrate(actions, Backups, dryRun);
    }

    public TableData Read(string name)
    {
        using var workbook = Open(Find(name));
        return workbook.Read();
    }

    public IReadOnlyList<TableData> LoadAll()
    {
        if (sources.Count == 0) throw Empty();
        var relations = ValidationScope(null);
        List<TableData> result = [];
        foreach (var source in sources.Values)
        {
            using var workbook = Open(source);
            result.Add(workbook.Read(relations));
        }
        if (relations.Check().FirstOrDefault() is { } failure) throw failure;
        return result;
    }

    private Relations ValidationScope(string? selected) => selected == null
        ? new(sources.Values.Select(s => s.Schema), Rules.SelectMany(f => f.Rules).ToArray())
        : new(sources.Values.Where(s => s.Schema.Name.Equals(selected, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Schema), []);

    private TableError Empty() => new("EMPTY", "No *.table.xml files found", root);

    private static bool CanReport(Exception error) =>
        error is TableError or IOException or UnauthorizedAccessException or InvalidDataException;

    public static ValidationReport Validate(string directory, int maxErrors = 1, string? table = null)
    {
        var errors = new ValidationErrors(maxErrors);
        Workspace workspace;
        try { workspace = new Workspace(directory, errors, table); }
        catch (TableError ex) { return new([], [ex]); }
        return workspace.Collect(errors, table);
    }

    private ValidationReport Collect(ValidationErrors errors, string? table, Action<TableData>? accept = null)
    {
        if (sources.Count == 0 && errors.Items.Count == 0)
            errors.Add(table == null ? Empty() :
                new TableError("TABLE_NOT_FOUND", $"Table {table} was not found", root));
        List<TableSummary> tables = [];
        var relations = ValidationScope(table);
        foreach (var source in sources.Values)
        {
            if (errors.Full) break;
            try
            {
                using var workbook = Open(source);
                if (table != null && !source.Schema.Name.Equals(table, StringComparison.OrdinalIgnoreCase))
                {
                    workbook.ReadRelated(relations, errors);
                    continue;
                }
                var previous = errors.Items.Count;
                var rows = workbook.Validate(errors, relations, accept);
                if (errors.Items.Count == previous) tables.Add(new(source.Schema.Name, rows));
            }
            catch (Exception ex) when (CanReport(ex))
            {
                relations.Discard(source.Schema.Name);
                errors.Add(ex as TableError ?? new("IO", ex.Message, source.Xlsx));
            }
        }
        if (!errors.Full)
            foreach (var failure in relations.Check())
            {
                errors.Add(failure);
                tables.RemoveAll(t => sources[t.Table].Xlsx == failure.File);
                if (errors.Full) break;
            }
        return new(tables, errors.Items);
    }

    public DataRow Get(string name, string key, bool trackDefaults = false) =>
        GetWithRevision(name, key, trackDefaults).Row;

    public (DataRow Row, string Revision) GetWithRevision(string name, string key, bool trackDefaults = false,
        string? ifMatch = null)
    {
        var source = Find(name);
        var schema = source.Schema;
        var value = Scalars.Read(schema.Key, key);
        using var workbook = OpenVersioned(source, ifMatch);
        var result = workbook.Rows(trackDefaults).SingleOrDefault(row => Equals(row.Values[schema.Index], value))
            ?? throw new TableError("ROW_NOT_FOUND", $"Table {schema.Name} has no row with primary key '{key}'");
        return (result, workbook.Revision);
    }

    public RowPage Query(string name, IReadOnlyDictionary<string, string> where, int limit, int offset = 0,
        bool trackDefaults = false, string? ifMatch = null)
    {
        if (limit < 1) throw new TableError("LIMIT", "--limit must be a positive integer");
        if (offset < 0) throw new TableError("OFFSET", "--offset must be a nonnegative integer");
        return Search(name, where, limit, offset, trackDefaults, ifMatch);
    }

    public RowCount Count(string name, IReadOnlyDictionary<string, string> where, string? ifMatch = null)
    {
        var result = Search(name, where, 0, 0, false, ifMatch);
        return new(result.Total, result.Revision);
    }

    private RowPage Search(string name, IReadOnlyDictionary<string, string> where, int limit, int offset,
        bool trackDefaults, string? ifMatch)
    {
        var source = Find(name);
        var predicates = where.Select(p => Assignments.Predicate(source.Schema, p.Key, p.Value)).ToArray();
        using var workbook = OpenVersioned(source, ifMatch);
        List<DataRow> rows = [];
        int total = 0;
        foreach (var row in workbook.Rows(trackDefaults))
        {
            if (!predicates.All(matches => matches(row))) continue;
            if (total >= offset && rows.Count < limit) rows.Add(row);
            total++;
        }
        return new(total, offset, limit, workbook.Revision, rows);
    }

    public RowWrite Apply(string name, IReadOnlyList<RowEdit> edits, bool dryRun = false, string? ifMatch = null)
    {
        using var workbook = OpenVersioned(Find(name), ifMatch, writing: true, checkIncoming: edits.Any(e => e is RowEdit.Delete));
        return workbook.EditRows(edits, Backups, dryRun);
    }

    public RepairResult Repair(string name, IReadOnlyList<CellRepair> repairs, bool dryRun = false, string? ifMatch = null)
    {
        using var workbook = OpenVersioned(Find(name), ifMatch, writing: true, checkIncoming: true);
        return workbook.Repair(repairs, Backups, dryRun);
    }

    public RowWrite Add(string name, IReadOnlyDictionary<string, string> values, bool dryRun = false, string? ifMatch = null)
        => Apply(name, [new RowEdit.Add(values)], dryRun, ifMatch);

    public RowWrite Update(string name, string key, IReadOnlyDictionary<string, string> values,
        bool dryRun = false, string? ifMatch = null, IReadOnlyList<string>? clear = null) =>
        Apply(name, [new RowEdit.Update(key, values, clear)], dryRun, ifMatch);

    public RowWrite Delete(string name, string key, bool dryRun = false, string? ifMatch = null)
        => Apply(name, [new RowEdit.Delete(key)], dryRun, ifMatch);
}
