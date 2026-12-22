using AgentTable.Application;
using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.Tests;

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

    [Theory]
    [InlineData("long", "double", "9007199254740993")]
    [InlineData("ulong", "double", "18446744073709551615")]
    [InlineData("int", "float", "16777217")]
    [InlineData("double", "float", "0.1")]
    [InlineData("string", "int", "00042")]
    public void RefuseLossBeforeSerialization(string from, string to, string value)
    {
        var ws = ChangeNumericType(from, to, value);
        var error = RejectMigration(ws, ConvertPrice(), "PRECISION");
        Assert.Equal("price", error.Field);
        Assert.Equal("Data!B2", error.Location);
    }

    [Fact]
    public void FillOnlyExistingElementsAndProtectTheirPresenceWhenDroppingAMember()
    {
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <struct name="Reward"><field no="1" name="count" type="int" default="1"/></struct>
              <field no="1" name="id" type="int"/>
              <field no="2" name="drops" type="Reward[]" maxItems="2"/>
            </table>
            """);
        var ws = new Workspace(Root);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["drops[0].count"] = "3" });
        var member = """<field no="2" name="bonus" type="int" presence="optional"/>""";
        ws = Replace("</struct>", member + "</struct>");
        var request = new Migration
        {
            Add = ["drops"], Fill = new() { ["drops[0].bonus"] = "9", ["drops[1].bonus"] = "9" }
        };
        Assert.Equal(1, ws.Sync("Item", request, true).Impact.FilledCells);
        Assert.Equal(1, ws.Sync("Item", request, false).Impact.FilledCells);
        Assert.Single(Assert.IsType<object[]>(ws.Get("Item", "1").Values["drops"]));
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "2", ["drops[0].bonus"] = "9" });
        ws = Replace(member, """<reserved no="2" name="bonus"/>""");
        var error = RejectMigration(ws, new() { Drop = ["drops"] }, "EMPTY_ELEMENT");
        Assert.Equal("drops[0]", error.Field);
        Assert.Equal("Data!3:3", error.Location);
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
    public void ReorderAndRenameKeepOriginalCoordinatesForConstraintErrors()
    {
        Seed();
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <field no="3" name="sell_price" type="int" max="99"/>
              <field no="1" name="id" type="int"/>
              <field no="2" name="name" type="string"/>
              <reserved no="4" name="can_sell"/>
            </table>
            """);
        var ws = new Workspace(Root);
        var error = RejectMigration(ws, new()
        {
            Rename = new() { ["price"] = "sell_price" }, Reorder = true, Drop = ["can_sell"]
        }, "RANGE");
        Assert.Equal(Xlsx, error.File);
        Assert.Equal("Data!C2", error.Location);
        Assert.Equal("price", error.Field);
    }

    [Fact]
    public void ReportOriginalRowsForDuplicateValuesAfterDroppingColumns()
    {
        Seed();
        using (var book = new XLWorkbook(Xlsx))
        {
            var sheet = book.Worksheet(1);
            sheet.Cell("A5").Value = 2;
            sheet.Cell("B5").Value = "B";
            sheet.Cell("C5").Value = 100;
            book.Save();
        }
        File.WriteAllText(Xml, """
            <table name="Item" index="id">
              <field no="1" name="id" type="int"/>
              <reserved no="2" name="name"/>
              <field no="3" name="price" type="int" unique="true"/>
              <field no="4" name="can_sell" type="bool" default="false"/>
            </table>
            """);
        var error = RejectMigration(new Workspace(Root), new() { Drop = ["name"] }, "DUPLICATE");
        Assert.Equal("Data!C5", error.Location);
        Assert.Contains("row 2", error.Message);
    }

    [Fact]
    public void NewRequiredColumnReportsTheSourceRowWithoutInventingACell()
    {
        Seed();
        var ws = Replace("<field no=\"1\"", "<field no=\"5\" name=\"kind\" type=\"string\"/><field no=\"1\"");
        var error = RejectMigration(ws, new() { Add = ["kind"], Reorder = true }, "REQUIRED");
        Assert.Equal("Data!2:2", error.Location);
        Assert.Equal("kind", error.Field);
    }

    [Fact]
    public void PreviewSkipsPublicationAndLockedWritesLeaveNoBackupOrTemporaryFile()
    {
        var ws = Seed();
        var lockFile = Path.Combine(Root, "~$Item.xlsx");
        File.WriteAllText(lockFile, "open");
        var original = File.ReadAllBytes(Xlsx);
        var backups = Path.Combine(Root, ".agenttable", "backups");
        var initial = Directory.GetFiles(backups);
        var refresh = new Migration { Refresh = true };
        Assert.Null(ws.Sync("Item", refresh, true).Backup);
        Assert.Equal(initial, Directory.GetFiles(backups));
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
        Error("BUSY", () => ws.Sync("Item", refresh, false));
        Error("BUSY", () => ws.Delete("Item", "1"));
        Assert.Equal(original, File.ReadAllBytes(Xlsx));
        Assert.Equal(initial, Directory.GetFiles(backups));
        Assert.Empty(Directory.GetFiles(Root, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal("open", File.ReadAllText(lockFile));
    }

    [Fact]
    public void PreviewCountsOnlyPopulatedRowsAndKeepsDefaultsInXml()
    {
        var ws = new Workspace(Root);
        ws.CreateSchema("Item", ".", "id", []);
        ws.CreateWorkbook("Item");
        ws = Replace("</table>", "<field no='2' name='tag' type='string' default='new'/></table>");
        var request = new Migration { Add = ["tag"] };
        var empty = ws.Sync("Item", request, true).Impact;
        Assert.Equal(0, empty.RowCount);
        Assert.Equal(0, empty.DefaultedCells);
        Assert.Equal(["tag"], empty.AddedColumns);
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet(1).Cell("A8").Value = 1;
            book.Save();
        }
        var change = ws.Sync("Item", request, false);
        Assert.Equal(1, change.Impact.RowCount);
        Assert.Equal(1, change.Impact.DefaultedCells);
        Assert.Equal(0, change.Impact.FilledCells);
        Assert.Equal(8, ws.Get("Item", "1").SourceRow);
        using var saved = new XLWorkbook(Xlsx);
        Assert.True(saved.Worksheet(1).Cell("B8").Value.IsBlank);
    }

    [Theory]
    [InlineData(true, "FORMULA")]
    [InlineData(false, "CELL_TYPE")]
    public void RejectUnsupportedCellsEvenInDroppedColumns(bool formula, string code)
    {
        Seed();
        using (var book = new XLWorkbook(Xlsx))
        {
            var cell = book.Worksheet(1).Cell("D2");
            if (formula) cell.FormulaA1 = "A2=1";
            else
            {
                cell.Value = new DateTime(2026, 1, 1);
                cell.Style.DateFormat.Format = "yyyy-mm-dd";
            }
            book.Save();
        }
        using (var check = new XLWorkbook(Xlsx))
        {
            var cell = check.Worksheet(1).Cell("D2");
            if (formula) Assert.True(cell.HasFormula);
            else Assert.Equal(XLDataType.DateTime, cell.DataType);
        }
        var ws = Replace("<field no=\"4\" name=\"can_sell\" type=\"bool\" default=\"false\" />",
            "<reserved no=\"4\" name=\"can_sell\"/>");
        var error = RejectMigration(ws, new() { Drop = ["can_sell"] }, code);
        Assert.Equal("Data!D2", error.Location);
    }

    [Fact]
    public void RequireExplicitRenameAndTypeChange()
    {
        Seed();
        var original = File.ReadAllBytes(Xlsx);
        var ws = Replace("name=\"price\" type=\"int\"", "name=\"sell_price\" type=\"long\"");
        Error("SYNC_REQUIRED", () => ws.LoadAll());
        var extra = Assert.Single(ws.Diff("Item").Extra);
        Assert.Equal("price", extra.Name);
        Assert.False(extra.Reserved);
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
        var change = Assert.Single(ws.Diff("Item").Changed);
        Assert.Equal(new ColumnBinding("price", "3", "int", false), change.Before);
        Assert.Equal(new ColumnBinding("price", "3", "long", false), change.After);
        Error("SYNC_REQUIRED", () => ws.LoadAll());
        Error("MIGRATION", () => ws.Sync("Item", new() { Refresh = true }, false));
        ws.Sync("Item", new() { Convert = ["price"] }, false);
        Assert.Equal(100L, ws.Get("Item", "1").Values["price"]);
        ws = Replace("no=\"3\"", "no=\"8\"");
        Error("MIGRATION", () => ws.Sync("Item", new() { Refresh = true }, false));
    }

    [Fact]
    public void UntrackedColumnsHaveNoInventedSignatures()
    {
        var ws = new Workspace(Root);
        ws.CreateSchema("Item", ".", "id", []);
        using (var book = new XLWorkbook())
        {
            book.AddWorksheet("Data").Cell("A1").Value = "other";
            book.SaveAs(Xlsx);
        }
        var diff = ws.Diff("Item");
        Assert.False(diff.Tracked);
        Assert.Null(diff.BeforeKey);
        var extra = Assert.Single(diff.Extra);
        Assert.Null(extra.Before);
        Assert.Null(extra.Reserved);
        RejectMigration(ws, new() { Adopt = true }, "MIGRATION");
    }

    [Theory]
    [InlineData("1:string:False")]
    [InlineData("19000:string:False")]
    [InlineData("2:string:True")]
    [InlineData("2:bool:True")]
    public void RejectUnreliableSignatures(string signature)
    {
        var ws = Seed();
        using (var book = new XLWorkbook(Xlsx))
        {
            book.CustomProperties.Delete("AgentTable.v1.name");
            book.CustomProperties.Add("AgentTable.v1.name", signature);
            book.Save();
        }
        Error("BINDING", () => ws.Diff("Item"));
        RejectMigration(ws, new() { Refresh = true }, "BINDING");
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
