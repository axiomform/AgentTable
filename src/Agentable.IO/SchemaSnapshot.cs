using System.Security.Cryptography;
using Agentable.Core;

namespace Agentable.IO;

// Hash the exact XML bytes that were parsed, including transitive shared definitions.
public sealed class SchemaSnapshot
{
    internal static SchemaSnapshot Empty { get; } = new(new Dictionary<string, byte[]>());
    private readonly IReadOnlyDictionary<string, byte[]> files;

    internal SchemaSnapshot(IReadOnlyDictionary<string, byte[]> files) => this.files = files;

    internal string Revision(byte[] workbook)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SHA256.HashData(workbook));
        foreach (var file in files.OrderBy(p => Path.GetFileName(p.Key), StringComparer.Ordinal))
            hash.AppendData(file.Value);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal void CheckCurrent()
    {
        foreach (var (path, expected) in files)
        {
            if (!File.Exists(path) || !SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(expected))
                throw new TableError("CONFLICT", "Schema files changed. Reopen the workspace and preview again", path);
        }
    }
}
