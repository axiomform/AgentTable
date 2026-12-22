using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTable.Core;

namespace AgentTable.Generator;

internal sealed class OutputDirectory : IDisposable
{
    private const string ManifestName = ".agenttable-manifest.json";
    private sealed record Manifest(string? Target, Dictionary<string, string> Files);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public string DirectoryPath { get; }
    public string? Target { get; }
    private readonly string manifest;
    private readonly Dictionary<string, string> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> hashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> existing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> stale = [];
    private string? previous;

    public OutputDirectory(string path, string? target)
    {
        for (var parent = new DirectoryInfo(path); parent != null; parent = parent.Parent)
        {
            if (File.Exists(parent.FullName) || parent.Exists && parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new TableError("OUTPUT", "Output directories cannot traverse files or directory links", parent.FullName);
        }
        DirectoryPath = Directory.CreateDirectory(path).FullName;
        Target = target;
        manifest = Path.Combine(path, ManifestName);
    }

    public string StageProtocol(string file, string text) => Stage(file, s => s.Write(Encoding.UTF8.GetBytes(text)));

    public string Stage(string file, Action<Stream> write)
    {
        var destination = Path.Combine(DirectoryPath, file);
        CheckFile(destination);
        if (pending.ContainsKey(destination))
            throw new TableError("OUTPUT", "Duplicate generated file", destination);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        pending.Add(destination, temp);
        write(stream);
        if (file != ManifestName)
        {
            stream.Position = 0;
            hashes.Add(file, Convert.ToHexStringLower(SHA256.HashData(stream)));
        }
        return destination;
    }

    public void Prepare()
    {
        CheckFile(manifest);
        if (File.Exists(manifest))
        {
            var bytes = File.ReadAllBytes(manifest);
            previous = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Manifest? saved;
            try { saved = JsonSerializer.Deserialize<Manifest>(bytes, Json); }
            catch (JsonException) { throw Invalid(); }
            if (saved == null || saved.Target != Target) throw Invalid();
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (file, hash) in saved.Files)
            {
                // A manifest can claim only simple generated file names in its own directory.
                var extension = Path.GetExtension(file);
                if (extension is not (".proto" or ".json") || !names.Add(file) || hash == null ||
                    hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)) throw Invalid();
                try { Names.CheckTable(file[..^extension.Length]); }
                catch (TableError) { throw Invalid(); }
                var path = Path.Combine(DirectoryPath, file);
                CheckFile(path);
                if (!File.Exists(path)) continue;
                var current = Hash(path);
                var retained = hashes.TryGetValue(file, out var next);
                if (current != hash && current != next) throw Changed(path);
                if (retained) existing.Add(path, current);
                else stale.Add(path, hash);
            }
        }
        foreach (var (file, hash) in hashes)
        {
            var path = Path.Combine(DirectoryPath, file);
            if (existing.ContainsKey(path) || !File.Exists(path)) continue;
            if (Hash(path) != hash)
                throw new TableError("CONFLICT", "An unmanaged file occupies a generated output path", path);
            existing.Add(path, hash);
        }
        Stage(ManifestName, stream =>
        {
            JsonSerializer.Serialize(stream, new Manifest(Target, hashes), Json);
            stream.WriteByte((byte)'\n');
        });
    }

    public void Publish()
    {
        CheckFile(manifest);
        if ((File.Exists(manifest) ? Hash(manifest) : null) != previous) throw Changed(manifest);
        foreach (var (path, temp) in pending)
        {
            if (path == manifest) continue;
            var replace = existing.TryGetValue(path, out var expected);
            if (replace)
            {
                CheckFile(path);
                if (!File.Exists(path) || Hash(path) != expected) throw Changed(path);
                if (expected == hashes[Path.GetFileName(path)]) continue;
            }
            File.Move(temp, path, overwrite: replace);
        }
        foreach (var (path, hash) in stale)
        {
            CheckFile(path);
            if (Hash(path) != hash) throw Changed(path);
            File.Delete(path);
        }
        File.Move(pending[manifest], manifest, overwrite: previous != null);
    }

    private static string Hash(string path)
    {
        using var source = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(source));
    }

    private static void CheckFile(string path)
    {
        if (Path.Exists(path) && (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new TableError("OUTPUT", "Expected a regular output file", path);
    }

    private TableError Invalid() => new("MANIFEST", "Invalid output manifest or different target owner", manifest);
    private static TableError Changed(string path) => new("CONFLICT", "Generated output changed outside AgentTable", path);

    public void Dispose()
    {
        foreach (var temp in pending.Values) File.Delete(temp);
    }
}
