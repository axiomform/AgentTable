using Agentable.Application;
using Agentable.Core;
using ClosedXML.Excel;

namespace Agentable.Tests;

public sealed class MigrationTests : TestWorkspace
{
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
