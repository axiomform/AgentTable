using System.Text;
using AgentTable.Application;
using AgentTable.IO;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class SchemaTransactionTests : CliWorkspace
{
    private string Pending => Path.Combine(Root, ".agenttable", "transactions", "pending.json");

    private SourceChange[] Prepare()
    {
        Seed();
        using var book = new XLWorkbook(Xlsx);
        book.Worksheet("Data").Cell("B2").Value = "Edited";
        using var candidate = new MemoryStream();
        book.SaveAs(candidate);
        return [
            new(Xml, File.ReadAllBytes(Xml), Encoding.UTF8.GetBytes(File.ReadAllText(Xml).Replace("32", "48"))),
            new(Xlsx, File.ReadAllBytes(Xlsx), candidate.ToArray())
        ];
    }

    [Fact]
    public void GroupBackupRestoresOriginalBytesAndHandlesNewAndRetiredDefinitions()
    {
        var pair = Prepare();
        var retired = Path.Combine(Root, "Old.enum.xml");
        var added = Path.Combine(Root, "Types", "New.enum.xml");
        File.WriteAllText(retired, """<enum name="Old"><value no="0" name="NONE"/></enum>""");
        SourceChange[] changes = [.. pair, new(retired, File.ReadAllBytes(retired), null),
            new(added, null, Encoding.UTF8.GetBytes(File.ReadAllText(retired).Replace("Old", "New")))];
        var before = Snapshot();
        var backup = SchemaTransaction.Publish(Root, changes, () => { });
        Assert.False(File.Exists(Pending));
        Assert.Equal("Edited", new Workspace(Root).Get("Item", "1").Values["name"]);
        Assert.False(File.Exists(retired));
        Assert.True(File.Exists(added));
        Assert.Equal(before[Xml], File.ReadAllBytes(Path.Combine(backup.Directory, "Item.table.xml")));
        Assert.Equal(before[Xlsx], File.ReadAllBytes(Path.Combine(backup.Directory, "Item.xlsx")));
        var restore = SchemaTransaction.ReadRestore(Root, backup.Id);
        Assert.Equal(4, restore.Changes.Length);
        SchemaTransaction.Publish(Root, restore.Changes, () => { });
        Assert.False(File.Exists(added));
        Assert.All(before, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
        Error("CONFLICT", () => SchemaTransaction.ReadRestore(Root, backup.Id));
        Assert.Empty(Directory.GetFiles(Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void ExistingLockFileIsNotOwnedByThePublisher()
    {
        var changes = Prepare();
        var gate = Path.Combine(Path.GetDirectoryName(Pending)!, "write.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(gate)!);
        File.WriteAllText(gate, "existing");
        var before = Snapshot();
        using (File.Open(gate, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Error("BUSY", () => SchemaTransaction.Publish(Root, changes, () => { }));
        Unchanged(before);
        SchemaTransaction.Publish(Root, changes, () => { });
        Assert.Equal("existing", File.ReadAllText(gate));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DamagedGroupBackupPreventsCommittingSourceReplacements(bool beforeSwap)
    {
        var changes = Prepare();
        var original = Snapshot();
        void Damage()
        {
            var group = Assert.Single(Directory.GetDirectories(Path.Combine(Root, ".agenttable", "backups")));
            var backup = Path.Combine(group, "Item.table.xml");
            File.WriteAllText(backup, File.ReadAllText(backup).Replace("32", "64"));
        }
        Error("BACKUP", () => SchemaTransaction.Publish(Root, changes,
            () => { if (beforeSwap) Damage(); },
            () =>
            {
                Assert.False(beforeSwap);
                Assert.Equal(changes[0].After, File.ReadAllBytes(Xml));
                Damage();
            }));
        Unchanged(original);
    }

    [Fact]
    public void ARecoveryPreviewBelongsToOneWorkspace()
    {
        var changes = Prepare();
        var backup = SchemaTransaction.Publish(Root, changes, () => { });
        File.Copy(Path.Combine(backup.Directory, "manifest.json"), Pending);
        var source = SchemaTransaction.ReadRestore(Root, null);
        var copy = Path.Combine(Root, "Generated", "Copy");
        foreach (var (path, bytes) in Snapshot())
        {
            var target = Path.Combine(copy, Path.GetRelativePath(Root, path));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
        }
        var before = Snapshot();
        Error("CONFLICT", () => SchemaTransaction.Recover(copy, source.Revision));
        Unchanged(before);
        SchemaTransaction.Recover(copy, SchemaTransaction.ReadRestore(copy, null).Revision);
        Assert.Equal(changes[0].Before, File.ReadAllBytes(Path.Combine(copy, "Item.table.xml")));
        Assert.Equal(changes[0].After, File.ReadAllBytes(Xml));
    }

    [Fact]
    public void LateLockRollsBackEarlierReplacementAndLeavesOlderBackupsIntact()
    {
        var changes = Prepare();
        var before = Snapshot();
        var marker = Path.Combine(Root, "~$Item.xlsx");
        Error("BUSY", () => SchemaTransaction.Publish(Root, changes, () => File.WriteAllText(marker, "busy")));
        Assert.Equal("busy", File.ReadAllText(marker));
        File.Delete(marker);
        Unchanged(before);
    }

    [Fact]
    public void LateSameLengthSourceEditAndDependencyConflictsPreserveLatestInputs()
    {
        var changes = Prepare();
        var before = Snapshot();
        Error("CONFLICT", () => SchemaTransaction.Publish(Root, changes, () =>
            throw new AgentTable.Core.TableError("CONFLICT", "Dependency changed")));
        Unchanged(before);
        var latest = File.ReadAllText(Xml).Replace("32", "64");
        Error("CONFLICT", () => SchemaTransaction.Publish(Root, changes, () => File.WriteAllText(Xml, latest)));
        before[Xml] = Encoding.UTF8.GetBytes(latest);
        Unchanged(before);
    }

    [Fact]
    public void RecoveryChecksBothVersionsAndRequiresThePreviewedMixture()
    {
        var changes = Prepare();
        var backup = SchemaTransaction.Publish(Root, changes, () => { });
        File.Copy(Path.Combine(backup.Directory, "manifest.json"), Pending);
        Error("RECOVERY_REQUIRED", () => new Workspace(Root));
        var full = SchemaTransaction.ReadRestore(Root, null);
        File.WriteAllBytes(Xlsx, changes[1].Before!);
        var partial = SchemaTransaction.ReadRestore(Root, null);
        Assert.Equal(Xml, Assert.Single(partial.Changes).Path);
        var before = Snapshot();
        Error("CONFLICT", () => SchemaTransaction.Recover(Root, full.Revision));
        Unchanged(before);
        File.AppendAllText(Xml, " ");
        var external = Snapshot();
        Error("CONFLICT", () => SchemaTransaction.Recover(Root, partial.Revision));
        Unchanged(external);
        File.WriteAllBytes(Xml, changes[0].After!);
        SchemaTransaction.Recover(Root, partial.Revision);
        Assert.False(File.Exists(Pending));
        Assert.All(changes, c => Assert.Equal(c.Before, File.ReadAllBytes(c.Path)));
        Assert.Empty(Workspace.Validate(Root).Errors);
    }

    [Fact]
    public void AFinalDependencyConflictRollsBackAllPublishedChanges()
    {
        var changes = Prepare();
        var original = Snapshot();
        Error("CONFLICT", () => SchemaTransaction.Publish(Root, changes, () => { }, () =>
        {
            Assert.All(changes, c => Assert.Equal(c.After, File.ReadAllBytes(c.Path)));
            throw new AgentTable.Core.TableError("CONFLICT", "A read-only dependency changed");
        }));
        Unchanged(original);
    }

    [Fact]
    public void InterruptedRollbackNeverOverwritesAnExternalEdit()
    {
        var changes = Prepare();
        Error("RECOVERY_REQUIRED", () => SchemaTransaction.Publish(Root, changes, () => { }, () =>
        {
            File.AppendAllText(Xml, "<!-- outside edit -->");
            throw new AgentTable.Core.TableError("CONFLICT", "XML changed during publication");
        }));
        Assert.EndsWith("<!-- outside edit -->", File.ReadAllText(Xml));
        Assert.True(File.Exists(Pending));
        var before = Snapshot();
        Error("CONFLICT", () => SchemaTransaction.ReadRestore(Root, null));
        Unchanged(before);
    }

    [Fact]
    public void CrashRecoveryRemovesOnlyIdentifiedStagingFiles()
    {
        var changes = Prepare();
        var backup = SchemaTransaction.Publish(Root, changes, () => { });
        File.Copy(Path.Combine(backup.Directory, "manifest.json"), Pending);
        var stage = Xlsx + "." + backup.Id + ".tmp";
        var unrelated = Xlsx + ".other.tmp";
        File.WriteAllBytes(Xlsx, changes[1].Before!);
        File.WriteAllText(unrelated, "keep");
        File.WriteAllBytes(stage, changes[1].After!);
        var plan = SchemaTransaction.ReadRestore(Root, null);
        File.AppendAllText(stage, "external");
        var before = Snapshot();
        Error("CONFLICT", () => SchemaTransaction.Recover(Root, plan.Revision));
        Unchanged(before);
        File.WriteAllBytes(stage, changes[1].After!);
        SchemaTransaction.Recover(Root, plan.Revision);
        Assert.False(File.Exists(stage));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        Assert.False(File.Exists(Pending));
        Assert.All(changes, c => Assert.Equal(c.Before, File.ReadAllBytes(c.Path)));
    }

    [Fact]
    public void RefuseDamagedBackupsAndPathsOutsideSchemaSources()
    {
        var changes = Prepare();
        var backup = SchemaTransaction.Publish(Root, changes, () => { });
        var manifest = Path.Combine(backup.Directory, "manifest.json");
        var bytes = File.ReadAllText(manifest);
        foreach (var invalid in new[] { "../Escaped.table.xml", "AGENTS.md", ".agenttable/Foo.table.xml", "Sub/../Item.table.xml" })
        {
            File.WriteAllText(manifest, bytes.Replace("Item.table.xml", invalid));
            Error("BACKUP", () => SchemaTransaction.ReadRestore(Root, backup.Id));
        }
        File.WriteAllText(manifest, bytes);
        File.AppendAllText(Path.Combine(backup.Directory, "Item.table.xml"), " ");
        var before = Snapshot();
        Error("BACKUP", () => SchemaTransaction.ReadRestore(Root, backup.Id));
        Error("BACKUP", () => SchemaTransaction.ReadRestore(Root, "../other"));
        Error("BACKUP", () => SchemaTransaction.Publish(Root, [new(Path.Combine(Root, "AGENTS.md"), null, [1])], () => { }));
        Unchanged(before);
    }
}
