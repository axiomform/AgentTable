using AgentTable.Core;
using System.Text.Json.Serialization;

namespace AgentTable.Generator;

public sealed record GeneratedTable(string Table, string Proto, string Json, int Rows,
    string[] SharedProtocols, string? Target,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Locale = null);

public static class ConfigGenerator
{
    public static IReadOnlyList<GeneratedTable> Generate(ExportBatch batch)
    {
        var renderer = new ProtoSchema(batch.Package, batch.Options);
        List<GeneratedTable> results = [];
        Dictionary<string, OutputDirectory> directories = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var export in batch.Targets)
            {
                List<(ExportSchema Schema, IReadOnlyList<DataRow> Rows)> visible = [];
                foreach (var table in batch.Tables)
                    if (export.Projection.Project(table.Schema) is { } schema) visible.Add((schema, table.Rows));
                ExportContract.CheckSymbols(visible.Select(t => t.Schema), export.Bundles.Count > 0);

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
                        if (shared.Add(type.Name)) proto.StageProtocol(file, renderer.Render(type));
                    }
                    var protocol = proto.StageProtocol(name + ".proto", renderer.Render(schema));
                    var data = json.Stage(name + ".json", stream => ProtoJson.Write(stream, schema, rows));
                    results.Add(new(name, protocol, data, rows.Count, dependencies.ToArray(), export.Name));
                }
                if (export.Bundles.Count > 0)
                {
                    var protocol = proto.StageProtocol("Localization.proto", renderer.RenderLocalization());
                    foreach (var bundle in export.Bundles)
                    {
                        var file = CatalogSchema.BundleName(bundle.Locale) + ".json";
                        var data = json.Stage(file, stream => ProtoJson.Write(stream, bundle));
                        results.Add(new("Localization", protocol, data, bundle.Rows.Count, [], export.Name, bundle.Locale));
                    }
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
