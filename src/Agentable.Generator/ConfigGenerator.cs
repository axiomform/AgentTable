using Agentable.Core;

namespace Agentable.Generator;

public sealed record GeneratedTable(string Table, string Proto, string Json, int Rows,
    string[] SharedProtocols, string? Target);

public static class ConfigGenerator
{
    public static IReadOnlyList<GeneratedTable> Generate(ExportBatch batch)
    {
        WorkspaceSettings.CheckPackage(batch.Package);
        List<GeneratedTable> results = [];
        Dictionary<string, OutputDirectory> directories = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var export in batch.Targets)
            {
                List<(ExportSchema Schema, IReadOnlyList<DataRow> Rows)> visible = [];
                foreach (var table in batch.Tables)
                    if (export.Projection.Project(table.Schema) is { } schema) visible.Add((schema, table.Rows));
                ExportContract.CheckSymbols(visible.Select(t => t.Schema));

                var proto = Destination(export.Output.ProtoOut, export.Name);
                var json = Destination(export.Output.JsonOut, export.Name);
                HashSet<string> shared = new(StringComparer.OrdinalIgnoreCase);
                foreach (var (schema, rows) in visible)
                {
                    var name = schema.Name;
                    Names.CheckTable(name);
                    List<string> dependencies = [];
                    foreach (var type in ExportContract.Dependencies(schema))
                    {
                        Names.CheckTable(type.Name);
                        var file = type.Name + ".proto";
                        dependencies.Add(Path.Combine(proto.DirectoryPath, file));
                        if (shared.Add(type.Name)) proto.StageProtocol(file, ProtoSchema.Render(type, batch.Package));
                    }
                    var protocol = proto.StageProtocol(name + ".proto", ProtoSchema.Render(schema, batch.Package));
                    var data = json.Stage(name + ".json", stream => ProtoJson.Write(stream, schema, rows));
                    results.Add(new(name, protocol, data, rows.Count, dependencies.ToArray(), export.Name));
                }
            }

            // Preflight every directory, including empty projections, before publishing any target.
            foreach (var directory in directories.Values) directory.Prepare();
            foreach (var directory in directories.Values) directory.Publish();
            return results;
        }
        finally
        {
            foreach (var directory in directories.Values) directory.Dispose();
        }

        OutputDirectory Destination(string path, string? target)
        {
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!directories.TryGetValue(path, out var directory))
                directories.Add(path, directory = new OutputDirectory(path, target));
            if (directory.Target != target)
                throw new TableError("OUTPUT", "Different targets cannot share an output directory", path);
            return directory;
        }
    }
}
