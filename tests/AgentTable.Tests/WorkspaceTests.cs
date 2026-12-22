using AgentTable.Application;
using AgentTable.Core;
using AgentTable.IO;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class WorkspaceTests : TestWorkspace
{
    [Fact]
    public void CreateDiscoverAndValidate()
    {
        var ws = new Workspace(Root);
        Error("EMPTY", () => ws.LoadAll());
        Error("DIRECTORY", () => ws.CreateSchema("Item", "../escape", "id", []));
        var created = ws.CreateSchema("Item", "Game/Items", "id", ["id:int", "value:string"]);
        File.WriteAllText(Path.Combine(Root, "other.xml"), "not a schema");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "Generated")).FullName, "Ignored.table.xml"), "ignored");
        Assert.Single(new Workspace(Root).Tables);
        Error("XLSX_MISSING", () => ws.LoadAll());
        ws.CreateWorkbook("Item");
        Error("EXISTS", () => ws.CreateWorkbook("Item"));
        Assert.Empty(Assert.Single(ws.LoadAll()).Rows);
        File.Copy(created.Xml, Xml);
        Error("DUPLICATE_TABLE", () => new Workspace(Root));
    }

    [Theory]
    [InlineData("minn='1'", "XML")]
    [InlineData("default='0'", "INVALID_INDEX")]
    [InlineData("min='4' max='2'", "CONSTRAINT")]
    [InlineData("minLength='2'", "CONSTRAINT")]
    [InlineData("min='3.5'", "TYPE_MISMATCH")]
    public void RejectInvalidAttributes(string attrs, string code)
    {
        File.WriteAllText(Xml, $"<table name='Item' index='id'><field name='id' type='int' no='1' {attrs}/></table>");
        Assert.Equal(Xml, Error(code, () => new Workspace(Root)).File);
    }

    [Theory]
    [InlineData("<field name='foo' no='1' type='bool'/>", "FIELD_NUMBER")]
    [InlineData("<field name='foo' no='19000' type='int'/>", "FIELD_NUMBER")]
    [InlineData("<reserved name='id' no='9'/>", "FIELD_NAME")]
    [InlineData("<field name='items' no='2' type='list'/>", "UNKNOWN_TYPE")]
    [InlineData("<field name='cost' no='2' type='int'><field/></field>", "XML")]
    [InlineData("<field name='cost' no='2' type='float' default='NaN'/>", "TYPE_MISMATCH")]
    [InlineData("<field name='a_1' no='2' type='int'/>", "FIELD_NAME")]
    public void RejectIllegalFields(string field, string code)
    {
        File.WriteAllText(Xml, $"<table name='Item' index='id'><field name='id' type='int' no='1'/>{field}</table>");
        Error(code, () => new Workspace(Root));
    }

    [Fact]
    public void CrudAndBackupsRoundTrip()
    {
        var ws = Seed();
        var original = File.ReadAllBytes(Xlsx);
        var added = ws.Add("Item", new Dictionary<string, string> { ["id"] = "2", ["name"] = "=1+1" });
        Assert.Equal(original, File.ReadAllBytes(added.Backup!));
        var row = ws.Get("Item", "2");
        Assert.Equal("=1+1", row.Values["name"]);
        Assert.Equal(0, row.Values["price"]);
        Assert.Equal(false, row.Values["can_sell"]);
        ws.Update("Item", "2", new Dictionary<string, string> { ["can_sell"] = "TRUE", ["price"] = "50" });
        Assert.Equal(2, Assert.Single(ws.Query("Item", new Dictionary<string, string> { ["can_sell"] = "true" }, 10).Rows).Values["id"]);
        ws.Delete("Item", "1");
        Error("ROW_NOT_FOUND", () => ws.Get("Item", "1"));
        Assert.Equal(50, Assert.Single(ws.Read("Item").Rows).Values["price"]);
    }

    [Fact]
    public void RejectInvalidWritesAndStaleSaves()
    {
        var ws = Seed();
        var original = File.ReadAllBytes(Xlsx);
        Error("DUPLICATE", () => ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["name"] = "B" }));
        Error("DUPLICATE", () => ws.Add("Item", new Dictionary<string, string> { ["id"] = "2", ["name"] = "Café voucher" }));
        Error("RANGE", () => ws.Update("Item", "1", new Dictionary<string, string> { ["price"] = "-1" }));
        Error("IMMUTABLE_KEY", () => ws.Update("Item", "1", new Dictionary<string, string> { ["id"] = "2" }));
        Error("REQUIRED", () => ws.Update("Item", "1", new Dictionary<string, string> { ["name"] = "" }));
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
        using var stale = new Workbook(Xlsx, ws.Find("Item").Schema);
        ws.Update("Item", "1", new Dictionary<string, string> { ["price"] = "101" });
        Error("CONFLICT", () => stale.Save(Root));
        Assert.Equal(101, ws.Get("Item", "1").Values["price"]);
    }

    [Fact]
    public void AChangeOfEqualLengthBlocksPublicationWithoutCreatingBackupStorage()
    {
        var ws = new Workspace(Root);
        ws.CreateSchema("Item", ".", "id", []);
        ws.CreateWorkbook("Item");
        var original = File.ReadAllBytes(Xlsx);
        var edited = original.ToArray();
        edited[^1] ^= 1;
        File.WriteAllBytes(Xlsx, edited);
        var backups = Path.Combine(Root, ".agenttable", "backups");
        Error("CONFLICT", () => SafeFiles.ReplaceWorkbook(Xlsx, original, original, backups));
        Assert.Equal(edited, File.ReadAllBytes(Xlsx));
        Assert.False(Directory.Exists(backups));
        Assert.Empty(Directory.GetFiles(Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void InvalidHeaderDiagnosticsIdentifyThePhysicalColumn()
    {
        var ws = Seed();
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet(1).Cell("C1").Value = "Sell Price";
            book.Save();
        }
        var error = Assert.Single(Workspace.Validate(Root, 10).Errors);
        Assert.Equal("FIELD_NAME", error.Code);
        Assert.Equal(Xlsx, error.File);
        Assert.Equal("Data!C1", error.Location);
        Assert.Equal("Sell Price", error.Field);
        Error("FIELD_NAME", () => ws.LoadAll());
    }

    [Fact]
    public void PreserveLiteralTextAcrossUpdatesAndMigration()
    {
        var ws = Seed();
        foreach (var literal in new[] { "'test", "''quoted", "  0001  ", "=A1+B1", "00123" })
        {
            ws.Update("Item", "1", new Dictionary<string, string> { ["name"] = literal });
            Assert.Equal(literal, ws.Get("Item", "1").Values["name"]);
            ws.Sync("Item", new() { Refresh = true }, false);
            Assert.Equal(literal, ws.Get("Item", "1").Values["name"]);
        }
    }

    [Fact]
    public void ErrorsLocateSourceCell()
    {
        var ws = Seed();
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet(1).Cell("C2").FormulaA1 = "2+2";
            book.Save();
        }
        var error = Error("FORMULA", () => ws.LoadAll());
        Assert.Equal("Data!C2", error.Location);
        Assert.Equal("price", error.Field);
        Assert.Equal(Xlsx, error.File);
    }
}
