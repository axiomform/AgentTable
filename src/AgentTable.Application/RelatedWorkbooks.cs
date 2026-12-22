using AgentTable.Core;
using AgentTable.IO;

namespace AgentTable.Application;

public sealed partial class Workspace
{
    private (TableSource[] Peers, RuleFile[] Files) Related(TableSource source)
    {
        var name = source.Schema.Name;
        var files = ruleFiles.Values.Where(file => file.Rules.Any(r => r.Fields.Any(f => f.Table == name))).ToArray();
        var global = files.SelectMany(file => file.Rules).Where(r => r.Fields.Any(f => f.Table == name))
            .SelectMany(r => r.Fields).Select(f => f.Table).ToHashSet();
        return (sources.Values.Where(other => other != source &&
            (source.Schema.ReferencedTables.Contains(other.Schema.Name) ||
             other.Schema.ReferencedTables.Contains(name) || global.Contains(other.Schema.Name))).ToArray(), files);
    }

    private SchemaSnapshot RevisionInputs(TableSource source, TableSource[] peers, RuleFile[] files) =>
        schemas.Snapshot(source.Xml, source.Schema, peers.Select(t => (t.Xml, t.Schema, t.Xlsx)), files.Select(f => f.Path));

    // A revision from a query must be usable for any subsequent edit, including a delete.
    // Hash the same one-hop dependencies in both cases. Only writes evaluate foreign data.
    private Workbook OpenVersioned(TableSource source, string? ifMatch, bool writing = false, bool checkIncoming = false,
        Action<TableData>? readSource = null)
    {
        var name = source.Schema.Name;
        checkIncoming |= source.Schema.IsSource;
        var (peers, files) = Related(source);
        var snapshot = RevisionInputs(source, peers, files);
        if (!writing) return Open(source, ifMatch, snapshot);

        var rules = files.SelectMany(file => file.Rules).Where(r => r.Fields.Any(f => f.Table == name)).ToArray();
        var global = rules.SelectMany(r => r.Fields).Select(f => f.Table).ToHashSet();
        var dependencies = peers.Where(p => source.Schema.ReferencedTables.Contains(p.Schema.Name) ||
            global.Contains(p.Schema.Name) || (checkIncoming && p.Schema.ReferencedTables.Contains(name))).ToArray();
        if (dependencies.Length == 0 && !source.Schema.ReferencedTables.Contains(name))
            return Open(source, ifMatch, snapshot);
        var checkedSources = dependencies.Where(p => checkIncoming && p.Schema.ReferencedTables.Contains(name));
        var checks = new Relations(checkedSources.Select(p => p.Schema).Prepend(source.Schema), rules, name);
        var candidate = Open(source, ifMatch, snapshot, checks);
        try
        {
            foreach (var dependency in dependencies)
            {
                using var other = Open(dependency, snapshot: snapshot);
                if (dependency.Schema.IsSource && readSource != null) readSource(other.Read(checks));
                else other.ReadRelated(checks);
            }
            return candidate;
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }
}
