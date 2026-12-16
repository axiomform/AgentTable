using Agentable.Core;

namespace Agentable.Generator;

public sealed record GeneratedTable(string Table, string Proto, string Json, int Rows, string[] SharedProtocols);

public static class ConfigGenerator
{
    public static IReadOnlyList<GeneratedTable> Generate(IReadOnlyList<TableData> tables,
        string protoOut, string jsonOut)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protoOut);
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonOut);
        ProtoSchema.CheckSymbols(tables);
        var protoDir = Directory.CreateDirectory(protoOut).FullName;
        var jsonDir = Directory.CreateDirectory(jsonOut).FullName;
        List<GeneratedTable> results = [];
        List<(string Temp, string Target)> pending = [];
        HashSet<string> shared = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var table in tables)
            {
                var name = table.Schema.Name;
                Names.CheckTable(name);
                var proto = Path.Combine(protoDir, name + ".proto");
                var json = Path.Combine(jsonDir, name + ".json");
                List<string> dependencies = [];
                foreach (var type in ProtoSchema.Dependencies(table.Schema))
                {
                    Names.CheckTable(type.Name);
                    var target = Path.Combine(protoDir, type.Name + ".proto");
                    dependencies.Add(target);
                    if (shared.Add(type.Name)) File.WriteAllText(Stage(target), ProtoSchema.Render(type));
                }
                File.WriteAllText(Stage(proto), ProtoSchema.Render(table.Schema));
                using (var stream = File.Create(Stage(json))) ProtoJson.Write(stream, table);
                results.Add(new(name, proto, json, table.Rows.Count, dependencies.ToArray()));
            }
            // Stage both outputs for the entire catalog before replacing individual files.
            foreach (var (temp, target) in pending)
                File.Move(temp, target, overwrite: true);
            return results;
        }
        finally
        {
            foreach (var (temp, _) in pending) File.Delete(temp);
        }

        string Stage(string target)
        {
            if (Directory.Exists(target)) throw new TableError("OUTPUT", "The output file path points to a directory", target);
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            pending.Add((temp, target));
            return temp;
        }
    }
}
