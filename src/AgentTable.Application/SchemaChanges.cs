using AgentTable.Core;
using AgentTable.IO;
using System.Text.Json.Serialization;

namespace AgentTable.Application;

public sealed record SchemaUsage(string Owner, string? Member, SchemaReference[] References, ColumnUse[] Uses);
public sealed record FileImpact(string Path, string Action);
public sealed record TableImpact(string Table, string Workbook, int? Rows, MigrationPlan? Plan,
    MigrationImpact? Impact, SchemaValueImpact? Values, string? OriginalError);
public sealed record LocalizationPath(string Table, string Path, int? SourceMaxLength);
public sealed record LocalizationProjection(string? Target, string Mode, string? Protocol, string[] Symbols,
    string[] Bundles, bool Standalone, LocalizationPath[] References);
public sealed record LocalizationImpact(LocalizationProjection[] Before, LocalizationProjection[] After);
public sealed record SchemaChangeResult(string PlanRevision, SchemaDelta[] Changes, FileImpact[] Files,
    TableImpact[] Tables, ExportImpact[] Exports, SchemaBackup? Backup)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LocalizationImpact? Localization { get; init; }
}
public sealed record SchemaRestoreResult(string PlanRevision, string Id, FileImpact[] Files, SchemaBackup? Backup);

public sealed partial class Workspace
{
    public static SchemaUsage SchemaReferences(string directory, string name, string? local = null, string? member = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(root)) throw new TableError("WORKSPACE", "Workspace directory does not exist", root);
        var xml = Discover(root).ToDictionary(f => f, File.ReadAllBytes);
        var source = new Workspace(root, null, declarations: xml);
        var owner = local != null ? new SchemaOwner(name, local) :
            source.schemas.HasShared(name) ? new SchemaOwner(null, name) : new SchemaOwner(name);
        var references = new SchemaDocuments(root, xml).References(owner, member);
        var uses = source.Tables.SelectMany(t => SchemaMigration.Uses(t.Schema, owner, member)).ToArray();
        return new(owner.ToString(), member, references, uses);
    }

    public static SchemaChangeResult EditSchema(string directory, IReadOnlyList<SchemaEdit> edits, bool dryRun,
        string? ifMatch = null)
    {
        var inputs = new SchemaInputs(directory);
        var revision = inputs.Revision(edits);
        MatchPlan(revision, dryRun, ifMatch);
        var original = inputs.Open(inputs.Xml);
        var patch = new SchemaDocuments(inputs.Root, inputs.Xml).Apply(edits);
        var candidate = inputs.Open(patch.Files);
        candidate.CheckFills(patch.Fills);
        var policies = new SchemaMigration(edits, patch.Fills);
        var writes = inputs.Differences(patch.Files).ToList();
        var changed = writes.Select(c => c.Path).ToHashSet();
        var exports = ExportImpact.Compare(original.Tables.Select(t => t.Schema),
            candidate.Tables.Select(t => t.Schema), candidate.Settings.Targets.Keys).ToArray();
        var localization = candidate.catalog == null ? null :
            new LocalizationImpact(original.DescribeLocalization(), candidate.DescribeLocalization());
        List<TableImpact> tables = [];

        // No workbooks are published inside this loop. Build every index from
        // its final candidate, even when both ends of a relationship migrate.
        var relations = candidate.ValidationScope(null);
        foreach (var source in original.Tables)
        {
            var target = candidate.Find(source.Schema.Name).Schema;
            if (!inputs.Books.TryGetValue(source.Xlsx, out var bytes))
            {
                tables.Add(new(target.Name, source.Xlsx, null, null, null, null, null));
                continue;
            }

            var request = policies.Request(source.Schema, target);
            DataRow[]? before = null;
            string? baselineError = null;
            using (var current = Workbook.FromBytes(source.Xlsx, source.Schema, bytes))
            {
                var layout = current.Layout.Compare(source.Schema);
                if (layout.NeedsSync)
                    throw new TableError("SYNC_REQUIRED", "Resolve the original workbook layout before editing its schema", source.Xlsx);
                if (!layout.Tracked && (request != null || original.schemas.Snapshot(source.Xml, source.Schema).DependsOn(changed)))
                    throw new TableError("MIGRATION", "Adopt the original workbook with 'xlsx sync --adopt' first", source.Xlsx);
                try { before = current.Rows(true).ToArray(); }
                catch (TableError ex) when (request == null)
                {
                    // A constraint-only edit can repair an existing violation. Never
                    // report a value comparison from incomplete source rows.
                    baselineError = $"{ex.Code} {ex.Location} {ex.Message}";
                }
            }
            using var next = Workbook.FromBytes(source.Xlsx, target, bytes);
            var prepared = request == null ? null : next.PrepareMigration(request, relations);
            var after = prepared?.Rows ?? next.Rows(true, relations).ToArray();
            if (prepared != null) writes.Add(new(source.Xlsx, bytes, prepared.Bytes));
            var impact = before == null ? null : SchemaValueImpact.Compare(source.Schema, target, before, after);
            tables.Add(new(target.Name, source.Xlsx, after.Length, prepared?.Plan, prepared?.Impact, impact, baselineError));
        }
        candidate.CheckRelations(inputs, relations);
        var files = DescribeFiles(inputs.Paths, writes);
        SchemaBackup? backup = null;
        if (dryRun) inputs.Verify();
        else backup = SchemaTransaction.Publish(inputs.Root, writes, inputs.Verify, () => inputs.VerifyPublished(writes));
        return new(revision, patch.Changes, files, tables.ToArray(), exports, backup) { Localization = localization };
    }

    private LocalizationProjection[] DescribeLocalization()
    {
        var source = RequireSource().Schema;
        return exports.Values.Select(t => t.Projection).DefaultIfEmpty(new ExportProjection(null)).Select(projection =>
        {
            var target = projection.Target;
            var locales = CatalogSchema.Locales(source, Settings, target);
            var paths = Tables.Select(t => projection.Project(t.Schema)).OfType<ExportSchema>()
                .SelectMany(schema => CatalogSchema.References(schema.Fields)
                    .Where(p => p.Field.Ref!.Table == source.Name)
                    .Select(p => new LocalizationPath(schema.Name, p.Path, p.Field.SourceMaxLength))).ToArray();
            return new LocalizationProjection(target, target == null ? "all" : Settings.Targets[target].Localization!,
                locales.Length == 0 ? null : "Localization.proto",
                locales.Length == 0 ? [] : ExportContract.LocalizationSymbols.ToArray(),
                locales.Select(l => CatalogSchema.BundleName(l) + ".json").ToArray(),
                CatalogSchema.StandaloneVisible(source, target), paths);
        }).ToArray();
    }

    private void CheckFills(IReadOnlyList<FieldFill> fills)
    {
        foreach (var fill in fills)
        {
            var table = fill.Owner.Table == null ? null : Find(fill.Owner.Table).Schema;
            var fields = fill.Owner.Type == null ? table!.Fields :
                ((StructSchema)(table == null ? schemas.ResolveShared(fill.Owner.Type) :
                    table.LocalTypes.Single(t => t.Name == fill.Owner.Type))).Fields;
            Scalars.Read(fields.Single(f => f.Name == fill.Name), fill.Literal);
        }
    }

    private void CheckRelations(SchemaInputs inputs, Relations relations)
    {
        // XML-only definitions are supported before workbook creation. Once a
        // stored table participates in a check, all its peer indexes must exist.
        var stored = Tables.Where(t => inputs.Books.ContainsKey(t.Xlsx)).Select(t => t.Schema.Name).ToHashSet();
        var required = Tables.Where(t => stored.Contains(t.Schema.Name)).SelectMany(t => t.Schema.ReferencedTables)
            .Concat(Rules.SelectMany(r => r.Rules).Where(r => r.Fields.Any(f => stored.Contains(f.Table)))
                .SelectMany(r => r.Fields.Select(f => f.Table)));
        foreach (var name in required.Except(stored))
            throw new TableError("XLSX_MISSING", $"Cannot verify relationships without {name}.xlsx", Find(name).Xlsx);
        if (relations.Check().FirstOrDefault() is { } error) throw error;
    }

    private static FileImpact[] DescribeFiles(IEnumerable<string> paths, IEnumerable<SourceChange> writes)
    {
        var actions = writes.ToDictionary(c => c.Path, c => c.Before == null ? "create" :
            c.After == null ? "delete" : "replace");
        return paths.Union(actions.Keys).Order(StringComparer.Ordinal)
            .Select(path => new FileImpact(path, actions.GetValueOrDefault(path, "read"))).ToArray();
    }

    public static SchemaRestoreResult RestoreSchema(string directory, string? backupId, bool dryRun, string? ifMatch = null)
    {
        var restore = SchemaTransaction.ReadRestore(directory, backupId);
        if (backupId == null)
        {
            MatchPlan(restore.Revision, dryRun, ifMatch);
            if (!dryRun) SchemaTransaction.Recover(directory, restore.Revision);
            return new(restore.Revision, restore.Id, DescribeFiles([], restore.Changes), null);
        }

        var inputs = new SchemaInputs(directory);
        var revision = inputs.Revision("restore:" + restore.Revision);
        MatchPlan(revision, dryRun, ifMatch);
        var files = DescribeFiles(inputs.Paths, restore.Changes);
        inputs.Overlay(restore.Changes);
        var workspace = inputs.Open(inputs.Xml);
        // A later declaration can reuse a generated name that the original
        // change released. Check the restored package in every current target.
        foreach (var projection in workspace.exports.Values.Select(t => t.Projection).DefaultIfEmpty(new ExportProjection(null)))
            ExportContract.CheckSymbols(workspace.Tables.Select(t => projection.Project(t.Schema)).OfType<ExportSchema>());
        var relations = workspace.ValidationScope(null);
        foreach (var source in workspace.Tables)
        {
            if (!inputs.Books.TryGetValue(source.Xlsx, out var bytes)) continue;
            using var book = Workbook.FromBytes(source.Xlsx, source.Schema, bytes);
            book.Read(relations);
        }
        workspace.CheckRelations(inputs, relations);
        void Verify()
        {
            inputs.Verify();
            if (SchemaTransaction.ReadRestore(directory, backupId).Revision != restore.Revision) throw Stale();
        }
        SchemaBackup? backup = null;
        if (dryRun) Verify();
        else backup = SchemaTransaction.Publish(inputs.Root, restore.Changes, Verify, () => inputs.VerifyPublished(restore.Changes));
        return new(revision, restore.Id, files, backup);
    }
}
