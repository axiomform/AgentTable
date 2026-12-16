using Agentable.Core;
using Agentable.IO;

namespace Agentable.Application;

public sealed partial class Workspace
{
    // A revision from a query must be usable for any subsequent edit, including a delete.
    // Hash the same one-hop dependencies in both cases. Only writes evaluate foreign data.
    private Workbook OpenVersioned(TableSource source, string? ifMatch, bool writing = false, bool checkIncoming = false)
    {
        var name = source.Schema.Name;
        bool Applies(UniqueAcross rule) => rule.Fields.Any(f => f.Table == name);
        var files = ruleFiles.Values.Where(file => file.Rules.Any(Applies)).ToArray();
        var rules = files.SelectMany(file => file.Rules).Where(Applies).ToArray();
        var global = rules.SelectMany(r => r.Fields).Select(f => f.Table).ToHashSet();
        var peers = sources.Values.Where(other => other != source &&
            (source.Schema.ReferencedTables.Contains(other.Schema.Name) ||
             other.Schema.ReferencedTables.Contains(name) || global.Contains(other.Schema.Name))).ToArray();
        var snapshot = schemas.Snapshot(source.Xml, source.Schema, peers.Select(t => (t.Xml, t.Schema, t.Xlsx)),
            files.Select(file => file.Path));
        if (!writing) return Open(source, ifMatch, snapshot);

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
                other.ReadRelated(checks);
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
