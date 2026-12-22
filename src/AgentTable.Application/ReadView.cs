using AgentTable.Core;
using AgentTable.IO;

namespace AgentTable.Application;

public sealed partial class Workspace
{
    // Build the dependency set from declarations before pagination. The conditional
    // view includes the ordinary revision inputs but cannot be used as a write token.
    private sealed class ReadView : IDisposable
    {
        private readonly Workspace workspace;
        private readonly SchemaSnapshot inputs;
        private readonly Dictionary<TableSource, Workbook> opened = [];
        public string Token { get; }
        public string? Revision { get; }

        public ReadView(Workspace workspace, IEnumerable<TableSource> dependencies, object query, string? ifViewMatch,
            TableSource? primary = null, string? ifMatch = null, IEnumerable<string>? declarations = null)
        {
            this.workspace = workspace;
            var tables = dependencies.Distinct().ToArray();
            var names = tables.Select(t => t.Schema.Name).ToHashSet();
            var rules = workspace.Rules.Where(f => f.Rules.Any(r => r.Fields.Any(field => names.Contains(field.Table))))
                .Select(f => f.Path);
            var snapshots = tables.Select(t => workspace.schemas.Snapshot(t.Xml, t.Schema)).ToList();
            snapshots.Add(workspace.schemas.Declarations(rules.Concat(declarations ?? [])));
            SchemaSnapshot? ordinary = null;
            if (primary != null)
            {
                var (peers, files) = workspace.Related(primary);
                ordinary = workspace.RevisionInputs(primary, peers, files);
                snapshots.Add(ordinary);
            }
            inputs = SchemaSnapshot.View(workspace.root, workspace.policyHash, snapshots, tables.Select(t => t.Xlsx));
            Token = inputs.ViewRevision(workspace.root, query);
            if (ifViewMatch != null && ifViewMatch != Token)
                throw new TableError("CONFLICT", "View inputs or selection changed. Restart the query");
            if (primary == null) return;
            try
            {
                Revision = Open(primary).RevisionFor(ordinary!);
                if (ifMatch != null && ifMatch != Revision)
                    throw new TableError("CONFLICT", "Workbook revision changed", primary.Xlsx);
            }
            catch { Dispose(); throw; }
        }

        public Workbook Open(TableSource table)
        {
            if (!opened.TryGetValue(table, out var book))
                opened[table] = book = workspace.Open(table, snapshot: inputs);
            return book;
        }

        public void Verify() => inputs.CheckCurrent();

        public void Dispose()
        {
            foreach (var book in opened.Values) book.Dispose();
        }
    }

    private static void CheckPage(int offset, int limit)
    {
        if (limit < 1) throw new TableError("LIMIT", "--limit must be positive");
        if (offset < 0) throw new TableError("OFFSET", "--offset cannot be negative");
    }
}
