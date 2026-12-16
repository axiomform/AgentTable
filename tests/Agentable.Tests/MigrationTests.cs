using Agentable.Application;
using Agentable.Core;
using ClosedXML.Excel;

namespace Agentable.Tests;

public sealed class MigrationTests : TestWorkspace
{
    private TableError RejectMigration(Workspace workspace, Migration request, string code)
    {
        var files = Directory.GetFiles(Root, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);
        var preview = Check(true);
        var applied = Check(false);
        Assert.Equal((preview.Message, preview.Location, preview.Field), (applied.Message, applied.Location, applied.Field));
        return applied;

        TableError Check(bool dryRun)
        {
            var error = Error(code, () => workspace.Sync("Item", request, dryRun));
            Assert.Equal(files.Keys.Order(), Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order());
            Assert.All(files, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
            return error;
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("<reserved no='3' name='other'/>")]
    [InlineData("<reserved no='5' name='price'/>")]
    [InlineData("<reserved no='3' name='other'/><reserved no='5' name='price'/>")]
    public void DropRequiresTheExactNumberAndNameTogether(string reservation)
    {
        Seed();
        var ws = Replace("<field no=\"3\" name=\"price\" type=\"int\" min=\"0\" default=\"0\" />", reservation);
        var error = RejectMigration(ws, new() { Drop = ["price"] }, "MIGRATION");
        Assert.Contains("price", error.Message);
        Assert.Contains("3", error.Message);
    }

    private Workspace ChangeNumericType(string from, string to, XLCellValue value)
    {
        var workspace = new Workspace(Root);
        workspace.CreateSchema("Item", ".", "id", ["id:int", $"price:{from}"]);
        workspace.CreateWorkbook("Item");
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet(1).Cell("A2").Value = 1;
            book.Worksheet(1).Cell("B2").Value = value;
            book.Save();
        }
        return Replace($"name=\"price\" type=\"{from}\"", $"name=\"amount\" type=\"{to}\"");
    }

    private static Migration ConvertPrice() => new() { Rename = new() { ["price"] = "amount" }, Convert = ["amount"] };

    [Theory]
    [InlineData("double", "long", 1_000_000_000_000_000d)]
    [InlineData("double", "long", -1_000_000_000_000_000d)]
    [InlineData("string", "ulong", 1_234_567_890_123_456d)]
    [InlineData("long", "double", 1_000_000_000_000_000d)]
    [InlineData("ulong", "string", 1_000_000_000_000_000d)]
    public void CheckNumericPrecisionOnBothSidesOfConversion(string from, string to, double number)
    {
        var ws = ChangeNumericType(from, to, number);
        var error = RejectMigration(ws, ConvertPrice(), "PRECISION");
        Assert.Equal("price", error.Field);
        Assert.Equal("Data!B2", error.Location);
    }

    [Fact]
    public void AcceptSafeNumericCellsAndExactTextDuringConversion()
    {
        var ws = ChangeNumericType("double", "ulong", 999_999_999_999_999d);
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet(1).Cell("A3").Value = 2;
            book.Worksheet(1).Cell("B3").Value = "18446744073709551615";
            book.Save();
        }
        var original = File.ReadAllBytes(Xlsx);
        Assert.Null(ws.Sync("Item", ConvertPrice(), true).Backup);
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
        var result = ws.Sync("Item", ConvertPrice(), false);
        Assert.Equal(original, File.ReadAllBytes(result.Backup!));
        Assert.Equal(999_999_999_999_999UL, ws.Get("Item", "1").Values["amount"]);
        Assert.Equal(ulong.MaxValue, ws.Get("Item", "2").Values["amount"]);
        using var saved = new XLWorkbook(Xlsx);
        Assert.Equal(XLDataType.Text, saved.Worksheet(1).Cell("B2").DataType);
    }

    [Fact]
    public void RequireExplicitRenameAndTypeChange()
    {
        Seed();
        var original = File.ReadAllBytes(Xlsx);
        var ws = Replace("name=\"price\" type=\"int\"", "name=\"sell_price\" type=\"long\"");
        Error("SYNC_REQUIRED", () => ws.LoadAll());
        Assert.Equal(["price"], ws.Diff("Item").Extra);
        Error("MIGRATION", () => ws.Sync("Item", new(), false));
        Error("MIGRATION", () => ws.Sync("Item", new() { Add = ["sell_price"], Drop = ["price"] }, false));
        var rename = new Migration { Rename = new() { ["price"] = "sell_price" } };
        Error("MIGRATION", () => ws.Sync("Item", rename, false));
        var request = rename with { Convert = ["sell_price"] };
        Assert.Null(ws.Sync("Item", request, true).Backup);
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
        var result = ws.Sync("Item", request, false);
        Assert.Equal(original, File.ReadAllBytes(result.Backup!));
        Assert.Equal(100L, ws.Get("Item", "1").Values["sell_price"]);
        Assert.False(ws.Diff("Item").NeedsSync);
        Error("MIGRATION", () => ws.Sync("Item", request, false));
    }

    [Fact]
    public void AddFillDropAndReorder()
    {
        Seed();
        var ws = Replace("<field no=\"4\" name=\"can_sell\" type=\"bool\" default=\"false\" />",
            "<reserved no=\"4\" name=\"can_sell\"/><field no=\"5\" name=\"kind\" type=\"string\"/>");
        var original = File.ReadAllBytes(Xlsx);
        Error("MIGRATION", () => ws.Sync("Item", new() { Add = ["kind"] }, false));
        var request = new Migration { Add = ["kind"], Drop = ["can_sell"] };
        Error("REQUIRED", () => ws.Sync("Item", request, false));
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
        ws.Sync("Item", request with { Fill = new() { ["kind"] = "potion" } }, false);
        Assert.Equal("potion", ws.Get("Item", "1").Values["kind"]);
        var xml = File.ReadAllText(Xml);
        var kind = "<field no=\"5\" name=\"kind\" type=\"string\"/>";
        File.WriteAllText(Xml, xml.Replace(kind, "").Replace("<field no=\"1\"", kind + "<field no=\"1\""));
        ws = new Workspace(Root);
        Assert.True(ws.Diff("Item").OrderDiffers);
        ws.Sync("Item", new() { Reorder = true }, false);
        Assert.False(ws.Diff("Item").OrderDiffers);
        Assert.Equal(100, ws.Get("Item", "1").Values["price"]);
    }

    [Fact]
    public void RejectBadConversionsAndImplicitRekey()
    {
        Seed();
        var original = File.ReadAllBytes(Xlsx);
        var ws = Replace("name=\"name\" type=\"string\" unique=\"true\" maxLength=\"32\"", "name=\"name\" type=\"uint\"");
        Error("TYPE_MISMATCH", () => ws.Sync("Item", new() { Convert = ["name"] }, false));
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
        ws = Replace("type=\"uint\"", "type=\"string\"");
        ws = Replace("index=\"id\"", "index=\"name\"");
        Error("MIGRATION", () => ws.Sync("Item", new() { Refresh = true }, false));
        ws.Sync("Item", new() { Rekey = true }, false);
        Assert.Equal(1, ws.Get("Item", "Café voucher").Values["id"]);
    }

    [Fact]
    public void SameNameTypeChangeRequiresConversionAndNumbersAreStable()
    {
        Seed();
        var ws = Replace("name=\"price\" type=\"int\"", "name=\"price\" type=\"long\"");
        Assert.Equal(["price"], ws.Diff("Item").Changed);
        Error("SYNC_REQUIRED", () => ws.LoadAll());
        Error("MIGRATION", () => ws.Sync("Item", new() { Refresh = true }, false));
        ws.Sync("Item", new() { Convert = ["price"] }, false);
        Assert.Equal(100L, ws.Get("Item", "1").Values["price"]);
        ws = Replace("no=\"3\"", "no=\"8\"");
        Error("MIGRATION", () => ws.Sync("Item", new() { Refresh = true }, false));
    }

    [Fact]
    public void HandwrittenWorkbookHasNoRequiredMetadata()
    {
        File.WriteAllText(Xml, "<table name='Item' index='id'><field no='1' name='id' type='long'/></table>");
        using (var book = new XLWorkbook())
        {
            var sheet = book.AddWorksheet("Data");
            sheet.Cell("A1").Value = "id";
            sheet.Cell("A2").Value = 1234567890123456d;
            book.SaveAs(Xlsx);
        }
        var ws = new Workspace(Root);
        Error("PRECISION", () => ws.LoadAll());
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet(1).Cell("A2").Value = "9223372036854775807";
            book.Save();
        }
        Assert.Equal(long.MaxValue, ws.Get("Item", long.MaxValue.ToString()).Values["id"]);
        Error("MIGRATION", () => ws.Sync("Item", new() { Refresh = true }, false));
        ws.Sync("Item", new() { Adopt = true }, false);
        Assert.True(ws.Diff("Item").Tracked);
    }
}
