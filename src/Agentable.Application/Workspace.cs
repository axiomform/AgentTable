using System.Text;
using Agentable.Core;
using Agentable.IO;

namespace Agentable.Application;

public sealed record TableSource(TableSchema Schema, string Xml, string Xlsx);
public sealed record MigrationResult(MigrationPlan Plan, string? Backup);
public sealed record RowChange(object Key, string Backup);

public sealed class Workspace
{
    private readonly Dictionary<string, TableSource> sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly string root;
    private string Backups => Path.Combine(root, ".agentable", "backups");

    public Workspace(string directory)
    {
        root = Path.GetFullPath(directory);
        if (!Directory.Exists(root)) throw new TableError("WORKSPACE", "Workspace directory does not exist", root);
        foreach (var file in Discover(root).Order(StringComparer.Ordinal))
        {
            var schema = SchemaXml.Load(file);
            var xlsx = Path.Combine(Path.GetDirectoryName(file)!, schema.Name + ".xlsx");
            if (!sources.TryAdd(schema.Name, new(schema, file, xlsx)))
                throw new TableError("DUPLICATE_TABLE", $"Table {schema.Name} is already defined in {sources[schema.Name].Xml}", file);
        }
    }

    public static string Initialize(string directory)
    {
        var path = Path.Combine(Directory.CreateDirectory(directory).FullName, "AGENTS.md");
        if (!File.Exists(path))
        {
            const string guide = """
                # Configuration workspace

                - Keep `Name.table.xml` and `Name.xlsx` together. Define fields only in XML. On the `Data` worksheet, put field names in row 1 and start data in row 2.
                - Inspect the workspace with `agentable -w . schema list` and `agentable -w . xlsx diff <table>`. Specify each change explicitly with `--add`, `--drop`, `--rename`, `--convert`, or `--rekey`. Preview `xlsx sync` with `--dry-run` first.
                - Use `row add`, `row get`, `row list`, `row update`, and `row delete` to work with rows. Enter 64-bit integers as text. Do not use formulas.
                - Run `agentable -w . validate`, then `agentable -w . generate --proto-out ./out/proto --json-out ./out/json`.
                - Keep local backups in `.agentable/backups`. Never use generated files as inputs.
                """;
            SafeFiles.Create(path, Encoding.UTF8.GetBytes(guide + "\n"));
        }
        return path;
    }

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".agentable", ".git", "Generated" };

    private static IEnumerable<string> Discover(string dir)
    {
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (entry is DirectoryInfo subdir && !IgnoredDirectories.Contains(entry.Name))
            {
                foreach (var file in Discover(subdir.FullName)) yield return file;
            }
            else if (entry is FileInfo && entry.Name.EndsWith(".table.xml", StringComparison.Ordinal)
                     && !entry.Name.StartsWith("~$", StringComparison.Ordinal))
                yield return entry.FullName;
        }
    }

    public IReadOnlyList<TableSource> Tables => sources.Values.ToArray();

    public TableSource Find(string name) => sources.TryGetValue(name, out var table)
        ? table : throw new TableError("TABLE_NOT_FOUND", $"Table {name} was not found", root);

    public TableSource CreateSchema(string name, string dir, string index, string[] declarations)
    {
        Names.CheckTable(name);
        if (sources.ContainsKey(name)) throw new TableError("DUPLICATE_TABLE", $"Table {name} already exists");
        if (declarations.Length == 0) declarations = [$"{index}:int"];
        var fields = declarations.Select((spec, i) =>
        {
            var parts = spec.Split(':');
            if (parts.Length != 2) throw new TableError("FIELD", $"Expected a field declaration in the form name:type, got '{spec}'");
            return new Field(i + 1, parts[0], Scalars.TypeOf(parts[1]));
        }).ToArray();
        var schema = new TableSchema(name, index, fields, []);
        schema.Validate();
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
        SchemaXml.Create(table.Xml, schema);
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

    private static Workbook Open(TableSource source)
    {
        if (!File.Exists(source.Xlsx))
            throw new TableError("XLSX_MISSING", $"Run 'xlsx create {source.Schema.Name}' first", source.Xlsx);
        if (File.GetAttributes(source.Xlsx).HasFlag(FileAttributes.ReparsePoint))
            throw new TableError("XLSX_LINK", "Workbook paths cannot be links", source.Xlsx);
        return new Workbook(source.Xlsx, source.Schema);
    }

    public LayoutDiff Diff(string name)
    {
        var table = Find(name);
        using var workbook = Open(table);
        return workbook.Layout.Compare(table.Schema);
    }

    public MigrationResult Sync(string name, Migration actions, bool dryRun)
    {
        using var workbook = Open(Find(name));
        var plan = workbook.Migrate(actions);
        return new(plan, dryRun ? null : workbook.Save(Backups));
    }

    public TableData Read(string name)
    {
        using var workbook = Open(Find(name));
        return workbook.Read();
    }

    public IReadOnlyList<TableData> LoadAll()
    {
        if (sources.Count == 0) throw new TableError("EMPTY", "No *.table.xml files found", root);
        return sources.Keys.Select(Read).ToArray();
    }

    public DataRow Get(string name, string key) => Lookup(Read(name), key);

    public IReadOnlyList<DataRow> Query(string name, IReadOnlyDictionary<string, string> where, int limit)
    {
        if (limit < 1) throw new TableError("LIMIT", "--limit must be a positive integer");
        var table = Read(name);
        var filter = where.ToDictionary(x => x.Key, x => Scalars.Parse(table.Schema.GetField(x.Key), x.Value));
        return table.Rows.Where(row => filter.All(f => Equals(f.Value, row.Values[f.Key]))).Take(limit).ToArray();
    }

    private static DataRow Lookup(TableData data, string key)
    {
        var index = data.Schema.Index;
        var value = Scalars.Read(data.Schema.Key, key);
        return data.Rows.FirstOrDefault(row => Equals(row.Values[index], value))
            ?? throw new TableError("ROW_NOT_FOUND", $"Table {data.Schema.Name} has no row with primary key '{key}'");
    }

    public RowChange Add(string name, IReadOnlyDictionary<string, string> values)
    {
        var table = Find(name);
        using var workbook = Open(table);
        workbook.Read();
        workbook.WriteRow(null, values);
        return new(Scalars.Read(table.Schema.Key, values[table.Schema.Index]), workbook.Save(Backups));
    }

    public RowChange Update(string name, string key, IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0) throw new TableError("SET", "Specify at least one field with --set");
        var table = Find(name);
        using var workbook = Open(table);
        var row = Lookup(workbook.Read(), key);
        workbook.WriteRow(row.SourceRow, values);
        return new(row.Values[table.Schema.Index], workbook.Save(Backups));
    }

    public RowChange Delete(string name, string key)
    {
        var table = Find(name);
        using var workbook = Open(table);
        var row = Lookup(workbook.Read(), key);
        workbook.DeleteRow(row.SourceRow);
        return new(row.Values[table.Schema.Index], workbook.Save(Backups));
    }
}
