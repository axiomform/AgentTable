using System.Security.Cryptography;
using AgentTable.Core;

namespace AgentTable.IO;

// The input revision also covers the directly related workbooks and their XML definitions.
public sealed class SchemaSnapshot
{
    internal static SchemaSnapshot Empty { get; } = new(new Dictionary<string, byte[]>());
    private readonly IReadOnlyDictionary<string, byte[]> files;

    internal SchemaSnapshot(IReadOnlyDictionary<string, byte[]> files) => this.files = files;

    public bool DependsOn(IReadOnlySet<string> paths) => files.Keys.Any(paths.Contains);

    public static SchemaSnapshot View(string root, byte[] policyHash, IEnumerable<SchemaSnapshot> schemas,
        IEnumerable<string> books)
    {
        Dictionary<string, byte[]> inputs = new() { [Path.Combine(root, "agenttable.yaml")] = policyHash };
        foreach (var schema in schemas)
        foreach (var (path, hash) in schema.files)
            if (!inputs.TryAdd(path, hash) && !inputs[path].AsSpan().SequenceEqual(hash)) throw Changed(path);
        foreach (var path in books)
            if (!inputs.ContainsKey(path)) inputs.Add(path, FileHash(path));
        return new(inputs);
    }

    public string ViewRevision(string root, object query)
    {
        var inputs = files.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new { path = p.Key, hash = p.Value });
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { version = "agenttable.view.v1", root, query, inputs });
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    internal static byte[] FileHash(string path)
    {
        if (!File.Exists(path)) return [];
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new TableError("CONFLICT", "A dependency is now a link. Reopen the workspace", path);
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    internal void CheckInput(string path, byte[] bytes)
    {
        if (files.TryGetValue(path, out var expected) && !SHA256.HashData(bytes).AsSpan().SequenceEqual(expected))
            throw Changed(path);
    }

    internal string Revision(byte[] workbook)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SHA256.HashData(workbook));
        foreach (var file in files.OrderBy(p => Path.GetFileName(p.Key), StringComparer.Ordinal))
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(file.Key)));
            hash.AppendData(file.Value);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public void CheckCurrent()
    {
        foreach (var (path, expected) in files)
        {
            if (!FileHash(path).AsSpan().SequenceEqual(expected)) throw Changed(path);
        }
    }

    private static TableError Changed(string path) =>
        new("CONFLICT", "Schema or related workbook changed. Reopen the workspace and preview again", path);
}
