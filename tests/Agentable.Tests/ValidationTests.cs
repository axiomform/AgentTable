using Agentable.Application;
using Agentable.Cli;
using ClosedXML.Excel;

namespace Agentable.Tests;

public sealed class ValidationTests : TestWorkspace
{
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
