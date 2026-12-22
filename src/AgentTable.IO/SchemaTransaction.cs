using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTable.Core;

namespace AgentTable.IO;

public sealed record SourceChange(string Path, byte[]? Before, byte[]? After)
{
    public SourceChange Reverse() => new(Path, After, Before);
}

public sealed record SchemaBackup(string Id, string Directory);
public sealed record RestorePlan(string Id, string Revision, SourceChange[] Changes)
{
    internal Dictionary<string, string> Staged { get; init; } = [];
}

// The journal is the durable boundary between preparing a batch and replacing
// its first file. Recovery compares both versions before undoing any replacement.
public static class SchemaTransaction
{
    private sealed record Entry(string Path, string? Before, string? After);
    private sealed record Manifest(string Id, Entry[] Files);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        WriteIndented = true
    };

    private static string Pending(string root) => Path.Combine(root, ".agenttable", "transactions", "pending.json");
    private static string Backup(string root, string id) => Path.Combine(root, ".agenttable", "backups", id);
    private static string? Hash(byte[]? bytes) => bytes == null ? null : Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static void RequireReady(string root)
    {
        var journal = Pending(root);
        if (Path.Exists(journal)) throw Interrupted(journal);
    }

    private static TableError Interrupted(string journal) =>
        new("RECOVERY_REQUIRED", "An unfinished schema change needs 'schema recover --dry-run' before opening this workspace", journal);

    private static FileStream Lock(string root)
    {
        var path = Path.Combine(root, ".agenttable", "transactions", "write.lock");
        CheckPath(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            // A previous owner may have left the lock file behind. Only remove a
            // file that this handle created while acquiring the exclusive lock.
            return File.Exists(path)
                ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                : new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException) { throw new TableError("BUSY", "Another schema publication is in progress", path); }
    }

    // Manifests are workspace data. Never allow them to name arbitrary files,
    // traverse a directory link or escape through alternate path spellings.
    private static string SourcePath(string root, string relative, bool hasBefore, bool hasAfter)
    {
        var parts = relative.Split('/');
        var name = parts[^1];
        string[] extensions = [".table.xml", ".struct.xml", ".enum.xml", ".rules.xml", ".xlsx"];
        string[] ignored = [".git", ".agenttable", "Generated"];
        var extension = extensions.FirstOrDefault(e => name.EndsWith(e, StringComparison.Ordinal));
        if (extension == null || !hasBefore && !hasAfter ||
            (extension is ".xlsx" or ".table.xml") && (!hasBefore || !hasAfter) ||
            parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
            p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.Contains('\\') || p.Contains(':') ||
            ignored.Contains(p, StringComparer.OrdinalIgnoreCase)))
            throw Invalid(relative);
        try { Names.CheckTable(name[..^extension.Length]); }
        catch (TableError) { throw Invalid(relative); }
        var path = Path.Combine(root, Path.Combine(parts));
        CheckPath(root, path);
        return path;
    }

    public static void CheckDestination(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
        if (SourcePath(root, relative, true, true) != path) throw Invalid(path);
    }

    private static void CheckPath(string root, string path)
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(path)!); dir != null; dir = dir.Parent)
        {
            if (File.Exists(dir.FullName) || dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw Invalid(dir.FullName);
            if (dir.FullName == root) break;
        }
        if (Path.Exists(path) && (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw Invalid(path);
    }

    private static TableError Invalid(string path) => new("BACKUP", "Invalid schema backup or unsafe path", path);
    private static TableError Conflict(string path) =>
        new("CONFLICT", "A source changed outside the schema transaction. Check its contents before retrying", path);

    private static void CheckSource(string root, SourceChange change)
    {
        var path = change.Path;
        CheckPath(root, path);
        if (path.EndsWith(".xlsx", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "~$" + Path.GetFileName(path))))
            throw new TableError("BUSY", "Close the workbook in Excel before saving changes", path);
        if (File.Exists(path) != (change.Before != null) ||
            change.Before != null && !File.ReadAllBytes(path).AsSpan().SequenceEqual(change.Before))
            throw Conflict(path);
    }

    private static void WriteNew(string path, byte[] data)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(data);
        file.Flush(flushToDisk: true);
    }

    private static void Swap(string root, SourceChange change, string temp)
    {
        if (change.After != null)
        {
            CheckPath(root, temp);
            if (!File.ReadAllBytes(temp).AsSpan().SequenceEqual(change.After)) throw Conflict(temp);
        }
        CheckSource(root, change);
        if (change.After == null) File.Delete(change.Path);
        else if (change.Before == null) File.Move(temp, change.Path);
        else File.Replace(temp, change.Path, null);
    }

    private static void Undo(string root, SourceChange change)
    {
        var temp = change.Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        CheckSource(root, change);
        try
        {
            if (change.After != null) WriteNew(temp, change.After);
            Swap(root, change, temp);
        }
        finally { File.Delete(temp); }
    }

    public static SchemaBackup Publish(string directory, IReadOnlyList<SourceChange> changes, Action verifyInputs,
        Action? verifyPublished = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var id = Guid.NewGuid().ToString("N");
        var journal = Pending(root);
        var backup = Backup(root, id);
        RequireReady(root);
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        var entries = changes.Select(c =>
        {
            var relative = Path.GetRelativePath(root, c.Path).Replace(Path.DirectorySeparatorChar, '/');
            if (SourcePath(root, relative, c.Before != null, c.After != null) != c.Path || !paths.Add(relative))
                throw Invalid(c.Path);
            CheckSource(root, c);
            return new Entry(relative, Hash(c.Before), Hash(c.After));
        }).ToArray();
        if (entries.Length == 0) throw new TableError("SCHEMA_EDIT", "No source changes to publish");
        using var gate = Lock(root);
        RequireReady(root);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new Manifest(id, entries), Json);
        var savedManifest = Path.Combine(backup, "manifest.json");
        var pendingTemp = journal + "." + id + ".tmp";
        HashSet<string> temps = [pendingTemp];
        List<string> saved = [];
        Stack<string> folders = [];
        var keepBackup = false;
        var published = 0;
        string Temp(SourceChange c) => c.Path + "." + id + ".tmp";
        try
        {
            // Stage every replacement beside its destination and copy every original
            // byte before publishing the journal. No source is replaced in this loop.
            for (var i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                if (change.After != null)
                {
                    EnsureParent(change.Path);
                    var temp = Temp(change);
                    temps.Add(temp);
                    WriteNew(temp, change.After);
                }
                if (change.Before != null) Save(Path.Combine(backup, entries[i].Path), change.Before);
            }
            Save(savedManifest, manifest);
            WriteNew(pendingTemp, manifest);
            verifyInputs();
            VerifyBackup();
            CheckManifest(pendingTemp);
            File.Move(pendingTemp, journal);
            temps.Remove(pendingTemp);
            try
            {
                foreach (var change in changes)
                {
                    var temp = Temp(change);
                    Swap(root, change, temp);
                    published++;
                    temps.Remove(temp);
                }
                verifyPublished?.Invoke();
                VerifyBackup();
                CheckManifest(journal);
                File.Delete(journal);
                keepBackup = true;
                return new(id, backup);
            }
            catch
            {
                try
                {
                    while (published > 0) Undo(root, changes[--published].Reverse());
                    if (File.Exists(journal))
                    {
                        CheckManifest(journal);
                        File.Delete(journal);
                    }
                }
                catch
                {
                    keepBackup = true;
                    throw Interrupted(journal);
                }
                throw;
            }
        }
        finally
        {
            foreach (var temp in temps) File.Delete(temp);
            if (!keepBackup)
            {
                foreach (var path in saved) File.Delete(path);
                foreach (var dir in folders)
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
            }
        }

        void CheckManifest(string path)
        {
            CheckPath(root, path);
            if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(manifest))
                throw Invalid(path);
        }

        void VerifyBackup()
        {
            CheckManifest(savedManifest);
            foreach (var entry in entries)
            {
                if (entry.Before == null) continue;
                var path = Path.Combine(backup, entry.Path);
                CheckPath(root, path);
                if (Convert.ToHexStringLower(SchemaSnapshot.FileHash(path)) != entry.Before)
                    throw Invalid(path);
            }
        }

        void EnsureParent(string path)
        {
            CheckPath(root, path);
            var parent = Path.GetDirectoryName(path)!;
            if (Directory.Exists(parent)) return;
            EnsureParent(parent);
            Directory.CreateDirectory(parent);
            folders.Push(parent);
        }

        void Save(string path, byte[] bytes)
        {
            EnsureParent(path);
            saved.Add(path);
            WriteNew(path, bytes);
        }
    }

    public static RestorePlan ReadRestore(string directory, string? backupId)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (backupId != null && !Guid.TryParseExact(backupId, "N", out _)) throw Invalid(backupId);
        var file = backupId == null ? Pending(root) : Path.Combine(Backup(root, backupId), "manifest.json");
        CheckPath(root, file);
        if (!File.Exists(file)) throw new TableError("BACKUP", "No matching schema backup or pending transaction", file);
        var bytes = File.ReadAllBytes(file);
        Manifest? manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(bytes, Json); }
        catch (JsonException) { throw Invalid(file); }
        if (manifest == null || !Guid.TryParseExact(manifest.Id, "N", out _) ||
            backupId != null && manifest.Id != backupId || manifest.Files.Length == 0) throw Invalid(file);
        var backup = Backup(root, manifest.Id);
        var saved = Path.Combine(backup, "manifest.json");
        CheckPath(root, saved);
        if (!File.Exists(saved) || !File.ReadAllBytes(saved).AsSpan().SequenceEqual(bytes)) throw Invalid(saved);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes("agenttable.recovery.v5\n" + root)));
        hash.AppendData(bytes);
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        List<SourceChange> changes = [];
        Dictionary<string, string> staged = [];
        foreach (var entry in manifest.Files)
        {
            if (entry == null || !paths.Add(entry.Path) || !ValidHash(entry.Before) || !ValidHash(entry.After))
                throw Invalid(file);
            var path = SourcePath(root, entry.Path, entry.Before != null, entry.After != null);
            var current = File.Exists(path) ? File.ReadAllBytes(path) : null;
            var actual = Hash(current);
            var original = Path.Combine(backup, entry.Path);
            CheckPath(root, original);
            var before = entry.Before == null || !File.Exists(original) ? null : File.ReadAllBytes(original);
            if (Hash(before) != entry.Before) throw Invalid(original);
            // Only crash recovery accepts a mixture of old and new versions.
            if (actual != entry.After && (backupId != null || actual != entry.Before)) throw Conflict(path);
            var restore = actual != entry.Before;
            hash.AppendData([restore ? (byte)1 : (byte)0]);
            if (restore) changes.Add(new(path, current, before));
            if (backupId == null && entry.After != null)
            {
                var temp = path + "." + manifest.Id + ".tmp";
                CheckPath(root, temp);
                var exists = File.Exists(temp);
                hash.AppendData([exists ? (byte)1 : (byte)0]);
                if (!exists) continue;
                if (Hash(File.ReadAllBytes(temp)) != entry.After) throw Conflict(temp);
                staged.Add(temp, entry.After);
            }
        }
        return new(manifest.Id, Convert.ToHexStringLower(hash.GetHashAndReset()), changes.ToArray()) { Staged = staged };

        static bool ValidHash(string? hash) => hash == null || hash.Length == 64 && hash.All(char.IsAsciiHexDigit);
    }

    public static void Recover(string directory, string revision)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        using var gate = Lock(root);
        var plan = ReadRestore(root, null);
        if (plan.Revision != revision) throw Conflict(Pending(root));
        foreach (var change in plan.Changes) CheckSource(root, change);
        foreach (var change in plan.Changes.Reverse()) Undo(root, change);
        foreach (var (path, expected) in plan.Staged)
        {
            CheckPath(root, path);
            if (Hash(File.ReadAllBytes(path)) != expected) throw Conflict(path);
            File.Delete(path);
        }
        if (ReadRestore(root, null).Changes.Length != 0) throw Conflict(Pending(root));
        File.Delete(Pending(root));
    }
}
