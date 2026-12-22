using AgentTable.Core;

namespace AgentTable.IO;

public static class SafeFiles
{
    public static void Create(string path, byte[] bytes)
    {
        WithTemp(path, bytes, temp => File.Move(temp, path, false));
    }

    public static string ReplaceWorkbook(string path, byte[] original, byte[] updated, string backupDir,
        SchemaSnapshot? snapshot = null)
    {
        var backup = Path.Combine(backupDir, $"{Path.GetFileNameWithoutExtension(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.{Guid.NewGuid():N}.xlsx");
        WithTemp(path, updated, temp =>
        {
            if (File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "~$" + Path.GetFileName(path))))
                throw new TableError("BUSY", "Close the workbook in Excel before saving changes", path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length != original.Length)
                throw Changed();
            var current = new byte[original.Length];
            file.ReadExactly(current);
            if (!original.AsSpan().SequenceEqual(current))
                throw Changed();
            snapshot?.CheckCurrent();
            Directory.CreateDirectory(backupDir);
            File.Replace(temp, path, backup);
        });
        return backup;
        TableError Changed() => new("CONFLICT", "The file has changed since it was read. Reload it and try again", path);
    }

    private static void WithTemp(string path, byte[] bytes, Action<string> publish)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            publish(temp);
        }
        finally { File.Delete(temp); }
    }
}
