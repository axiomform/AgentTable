using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentable.Core;
using Agentable.IO;

namespace Agentable.Application;

public sealed partial class Workspace
{
    // A schema operation can introduce a new dependency anywhere in the workspace.
    // Capture the discovery set as well as bytes, including optional YAML and XLSX.
    private sealed class SchemaInputs
    {
        public string Root { get; }
        public Dictionary<string, byte[]> Xml { get; } = [];
        public Dictionary<string, byte[]> Books { get; } = [];
        private readonly string yaml;
        private readonly byte[]? settings;
        private readonly string snapshot;
        public IEnumerable<string> Paths => Xml.Keys.Concat(Books.Keys).Concat(settings == null ? [] : [yaml]);

        public SchemaInputs(string directory)
        {
            Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (!Directory.Exists(Root)) throw new TableError("WORKSPACE", "Workspace directory does not exist", Root);
            SchemaTransaction.RequireReady(Root);
            yaml = Path.Combine(Root, "agentable.yaml");
            snapshot = Fingerprint(path =>
            {
                var bytes = File.ReadAllBytes(path);
                (IsBook(path) ? Books : Xml).Add(path, bytes);
                return SHA256.HashData(bytes);
            }, out var yamlBytes);
            settings = yamlBytes;
        }

        private static bool IsBook(string path) => path.EndsWith(".xlsx", StringComparison.Ordinal);

        private string Fingerprint(Func<string, byte[]> hashFile, out byte[]? yamlBytes)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(Root)));
            yamlBytes = null;
            if (Path.Exists(yaml))
            {
                if ((File.GetAttributes(yaml) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new TableError("YAML", "Expected a regular workspace configuration file", yaml);
                yamlBytes = File.ReadAllBytes(yaml);
                Add(yaml, SHA256.HashData(yamlBytes));
            }
            foreach (var xml in Discover(Root).Order(StringComparer.Ordinal))
            {
                Add(xml, hashFile(xml));
                if (!IsTable(xml)) continue;
                var book = xml[..^".table.xml".Length] + ".xlsx";
                if (!Path.Exists(book)) continue;
                SchemaTransaction.CheckDestination(Root, book);
                Add(book, hashFile(book));
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());

            void Add(string path, byte[] digest)
            {
                hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetRelativePath(Root, path))));
                hash.AppendData(digest);
            }
        }

        public Workspace Open(IReadOnlyDictionary<string, byte[]> xml) =>
            new(Root, null, declarations: xml, settings: WorkspaceYaml.FromBytes(Root, settings));

        public void Verify()
        {
            var current = Fingerprint(path =>
            {
                using var stream = File.OpenRead(path);
                return SHA256.HashData(stream);
            }, out _);
            if (snapshot != current) throw Stale();
        }

        public string Revision(string operation) => Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes("agentable.schema.v5\n" + snapshot + "\n" + operation)));

        public string Revision(IReadOnlyList<SchemaEdit> edits)
        {
            // Serialize concrete operations, not the abstract action alone. Preserve
            // operation order and literal whitespace but normalize unordered keys.
            return Revision(JsonSerializer.Serialize(edits.Select(e => new
            {
                kind = e.GetType().Name,
                edit = Normalize(e with { SourceIndex = null })
            })));

            static object Normalize(SchemaEdit edit) => edit switch
            {
                FieldEdit field => field with
                {
                    Set = Sort(field.Set),
                    Unset = field.Unset is { Length: > 0 } ? field.Unset.Order(StringComparer.Ordinal).ToArray() : null
                },
                RuleEdit rule => rule with { Attributes = Sort(rule.Attributes) },
                _ => edit
            };

            static IReadOnlyDictionary<string, string>? Sort(IReadOnlyDictionary<string, string>? values) =>
                values is { Count: > 0 } ? values.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary() : null;
        }

        public SourceChange[] Differences(IReadOnlyDictionary<string, byte[]> declarations)
        {
            List<SourceChange> result = [];
            foreach (var path in Xml.Keys.Union(declarations.Keys).Order(StringComparer.Ordinal))
            {
                var before = Xml.GetValueOrDefault(path);
                var after = declarations.GetValueOrDefault(path);
                if (before != null && after != null && before.AsSpan().SequenceEqual(after)) continue;
                result.Add(new(path, before, after));
            }
            if (result.Count == 0) throw new TableError("SCHEMA_EDIT", "The batch makes no schema changes");
            return result.ToArray();
        }

        public void Overlay(IEnumerable<SourceChange> changes)
        {
            foreach (var change in changes)
            {
                var files = IsBook(change.Path) ? Books : Xml;
                if (change.After == null) files.Remove(change.Path);
                else files[change.Path] = change.After;
            }
        }
    }

    private static TableError Stale() =>
        new("CONFLICT", "The workspace or requested operations have changed. Preview the schema plan again");

    private static void MatchPlan(string revision, bool dryRun, string? ifMatch)
    {
        if (!dryRun && string.IsNullOrWhiteSpace(ifMatch))
            throw new TableError("ARGUMENT", "Preview with --dry-run, then supply --if-match with data.planRevision");
        if (ifMatch != null && ifMatch != revision) throw Stale();
    }
}
