using AgentTable.Application;
using AgentTable.Cli;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class ValidationTests : CliWorkspace
{
    [Fact]
    public void SelectedTableChecksTransitiveDependenciesWithoutOpeningUnrelatedSources()
    {
        var type = Path.Combine(Root, "Names.struct.xml");
        var grade = Path.Combine(Root, "Grade.enum.xml");
        File.WriteAllText(type, "<struct name='Names'><field no='1' name='rank' type='Grade'/></struct>");
        File.WriteAllText(grade, "<enum name='Grade'><value no='0' name='LOW'/></enum>");
        var ws = new Workspace(Root);
        ws.CreateSchema("Item", "Data Set", "id", ["id:int", "names:Names"]);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["names.rank"] = "LOW" });
        ws.CreateSchema("Missing", ".", "id", []);
        File.WriteAllText(Path.Combine(Root, "Bad.table.xml"), "<bad/>");
        File.WriteAllText(Path.Combine(Root, "Unused.struct.xml"), "<bad/>");
        var snapshot = Snapshot();
        var data = Invoke(0, "validate", "--table", "item", "--all-errors");
        Assert.Equal("Item", Assert.Single(data.EnumerateArray()).GetProperty("table").GetString());
        Assert.Equal(1, data[0].GetProperty("rows").GetInt32());
        Assert.Equal("TABLE_NOT_FOUND", Invoke(3, "validate", "--table", "Unknown").GetProperty("code").GetString());
        Assert.Equal("XLSX_MISSING", Invoke(3, "validate", "--table", "Missing").GetProperty("code").GetString());
        Assert.Equal("XML", Invoke(3, "validate", "--table", "Bad").GetProperty("code").GetString());
        Assert.Equal(3, RunJson(3, "validate", "--all-errors").GetProperty("diagnostics").GetArrayLength());
        Unchanged(snapshot);
        File.WriteAllText(grade, "<enum name='Grade'><value no='3' name='LOW'/></enum>");
        var failure = Invoke(3, "validate", "--table", "Item");
        Assert.Equal("ENUM_ZERO", failure.GetProperty("code").GetString());
        Assert.Equal(grade, failure.GetProperty("file").GetString());
    }

    [Fact]
    public void SingleTableRetainsCellOrderErrorLimitAndDuplicateDetection()
    {
        MakeInvalidWorkspace();
        var diagnostics = RunJson(3, "validate", "--table", "Item", "--all-errors", "--max-errors", "2")
            .GetProperty("diagnostics");
        Assert.Equal(["Data!A3", "Data!B3"], diagnostics.EnumerateArray().Select(d => d.GetProperty("location").GetString()));
        var folder = Directory.CreateDirectory(Path.Combine(Root, "Copy"));
        File.Copy(Xml, Path.Combine(folder.FullName, "Item.table.xml"));
        Assert.Equal("DUPLICATE_TABLE", Invoke(3, "validate", "--table", "Item").GetProperty("code").GetString());
        Invoke(2, "validate", "--table");
        Invoke(2, "validate", "--table", "Item", "--max-errors", "1");
    }

    private void MakeInvalidWorkspace()
    {
        var workspace = Seed();
        workspace.CreateSchema("Broken", ".", "id", []);
        File.WriteAllText(Path.Combine(Root, "Broken.xlsx"), "invalid package");
        workspace.CreateSchema("Missing", ".", "id", []);
        workspace.CreateSchema("Other", ".", "id", []);
        workspace.CreateWorkbook("Other");
        using (var book = new XLWorkbook(Path.Combine(Root, "Other.xlsx")))
        {
            book.Worksheet(1).Cell("A1").Value = "wrong_header";
            book.Worksheet(1).Cell("A2").Value = "invalid";
            book.Save();
        }
        using (var book = new XLWorkbook(Xlsx))
        {
            var sheet = book.Worksheet(1);
            sheet.Cell("A3").Value = 1;
            sheet.Cell("C3").Value = -1;
            sheet.Cell("D3").FormulaA1 = "A3=1";
            sheet.Cell("A6").Value = "two";
            sheet.Cell("B6").Value = "Café voucher";
            book.Save();
        }
        File.WriteAllText(Path.Combine(Root, "Bad.table.xml"), "<wrong/>");
        File.WriteAllText(Path.Combine(Root, "Zero.table.xml"), "<table");
    }

    [Fact]
    public void CollectIndependentErrorsInSchemaThenTableRowAndFieldOrder()
    {
        MakeInvalidWorkspace();
        var files = Directory.GetFiles(Root, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);
        var result = Workspace.Validate(Root, int.MaxValue);
        Assert.Empty(result.Tables);
        Assert.Equal(["XML", "XML", "XLSX", "DUPLICATE", "REQUIRED", "RANGE", "FORMULA", "TYPE_MISMATCH",
            "DUPLICATE", "XLSX_MISSING", "BINDING"], result.Errors.Select(e => e.Code));
        Assert.Equal("Bad.table.xml", Path.GetFileName(result.Errors[0].File));
        Assert.Equal("Zero.table.xml", Path.GetFileName(result.Errors[1].File));
        Assert.Equal("Broken.xlsx", Path.GetFileName(result.Errors[2].File));
        var cells = result.Errors.Where(e => e.File == Xlsx).ToArray();
        Assert.Equal(["Data!A3", "Data!B3", "Data!C3", "Data!D3", "Data!A6", "Data!B6"], cells.Select(e => e.Location));
        Assert.Equal(["id", "name", "price", "can_sell", "id", "name"], cells.Select(e => e.Field));
        Assert.All(files, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
        Assert.Equal(files.Keys.Order(), Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order());
    }

    [Fact]
    public void ApplyOneLimitAcrossSchemaFileAndCellErrors()
    {
        MakeInvalidWorkspace();
        var first = Assert.Single(Workspace.Validate(Root).Errors);
        Assert.Equal("XML", first.Code);
        Assert.Equal(2, Workspace.Validate(Root, 2).Errors.Count);
        var limited = Workspace.Validate(Root, 5);
        Assert.Equal(5, limited.Errors.Count);
        Assert.Equal("Data!B3", limited.Errors[^1].Location);
        Assert.Throws<ArgumentOutOfRangeException>(() => Workspace.Validate(Root, 0));
    }

    [Fact]
    public void HumanDiagnosticsGoToStandardError()
    {
        MakeInvalidWorkspace();
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(3, CliApp.Run(["-w", Root, "validate", "--all-errors", "--max-errors", "4"], output, error));
        Assert.Empty(output.ToString());
        Assert.Contains("[XML]", error.ToString());
        Assert.Contains("[XLSX]", error.ToString());
        Assert.Contains("Data!A3 id", error.ToString());
        Assert.DoesNotContain("Data!B3", error.ToString());
    }
}
