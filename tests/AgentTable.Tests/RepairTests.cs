using System.Text.Json;
using AgentTable.Application;
using ClosedXML.Excel;

namespace AgentTable.Tests;

public sealed class RepairTests : CliWorkspace
{
    [Fact]
    public void RepairChecksTheLiteralAndRevisionBeforeReplacingTheWorkbook()
    {
        Seed();
        var ws = Replace("min=\"0\" default=\"0\"", "max=\"50\" default=\"0\"");
        var before = Snapshot();
        var error = Invoke(3, "validate");
        Assert.Equal("Data!C2", error.GetProperty("location").GetString());
        Assert.Equal("100", error.GetProperty("actual").GetString());
        Invoke(3, "row", "update", "Item", "--key", "1", "--set", "price=40");
        string[] repair = ["row", "repair", "Item", "--location", "Data!C2", "--value", "40"];
        Assert.Equal("CONFLICT", Invoke(3, [.. repair, "--expect", "0100"]).GetProperty("code").GetString());
        Invoke(3, [.. repair, "--expect", "100", "--if-match", "old"]);
        Invoke(3, [.. repair, "--expect", "100", "--stdin"]);
        Invoke(3, repair);
        var preview = Invoke(0, [.. repair, "--expect", "100", "--dry-run"]);
        Unchanged(before);
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("backup").ValueKind);
        var change = Assert.Single(preview.GetProperty("changes").EnumerateArray());
        Assert.Equal("price", change.GetProperty("field").GetString());
        Assert.Equal("100", change.GetProperty("before").GetString());
        Assert.Equal("40", change.GetProperty("after").GetString());
        var result = Invoke(0, [.. repair, "--expect", "100", "--if-match", preview.GetProperty("revision").GetString()!]);
        Assert.Equal(preview.GetProperty("changes").GetRawText(), result.GetProperty("changes").GetRawText());
        Assert.Equal(before[Xlsx], File.ReadAllBytes(result.GetProperty("backup").GetString()!));
        Assert.Equal(40, ws.Get("Item", "1").Values["price"]);
        Assert.Equal("REPAIR", Invoke(3, [.. repair, "--expect", "40"]).GetProperty("code").GetString());
    }

    [Fact]
    public void AtPrefixedKeysAndRepairLiteralsNeverReadResponseFiles()
    {
        var file = Path.Combine(Root, "value.txt");
        File.WriteAllText(file, "wrong");
        var literal = "@" + file;
        var ws = new Workspace(Root);
        ws.CreateSchema("Item", ".", "id", ["id:string", "name:string"]);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = literal, ["name"] = "A" });
        Assert.Equal(literal, Invoke(0, "row", "get", "Item", "--key", literal).GetProperty("id").GetString());
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet("Data").Cell("B2").Clear(XLClearOptions.Contents);
            book.Save();
        }
        var before = Snapshot();
        string[] repair = ["row", "repair", "Item", "--location", "Data!B2", "--value", literal];
        Assert.Equal("CONFLICT", Invoke(3, [..repair, "--expect", "@missing.txt"]).GetProperty("code").GetString());
        var preview = Invoke(0, [..repair, "--expect", "", "--dry-run"]);
        Assert.Equal(literal, preview.GetProperty("changes")[0].GetProperty("after").GetString());
        Unchanged(before);
        Invoke(0, [..repair, "--expect", "", "--if-match", preview.GetProperty("revision").GetString()!]);
        Assert.Equal(literal, ws.Get("Item", literal).Values["name"]);
    }

    [Fact]
    public void MultipleErrorsRequireAValidFinalCandidateAndOneBackup()
    {
        var ws = Seed();
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet("Data").Cell("B2").Clear(XLClearOptions.Contents);
            book.Worksheet("Data").Cell("C2").Value = " 05 ";
            book.Save();
        }
        var errors = RunJson(3, "validate", "--all-errors").GetProperty("diagnostics");
        Assert.Equal("", errors[0].GetProperty("actual").GetString());
        Assert.Equal(" 05 ", errors[1].GetProperty("actual").GetString());
        const string changes = """
            {"repairs":[
              {"location":"Data!B2","expect":"","value":"'001"},
              {"location":"Data!C2","expect":" 05 ","value":"5"}
            ]}
            """;
        var file = Path.Combine(Root, "fix.json");
        File.WriteAllText(file, changes);
        var before = Snapshot();
        foreach (var args in new string[][] { [], ["--dry-run"] })
        {
            Invoke(3, ["row", "repair", "Item", "--location", "Data!B2", "--expect", "", "--value", "A", ..args]);
            foreach (var invalid in new[]
            {
                changes.Replace("Data!C2", "Data!B2"), changes.Replace("Data!B2", "Data!A1"),
                changes.Replace(" 05 ", "05"), changes.Replace("\"5\"", "5"), changes.Replace("\"5\"", "\"-1\"")
            })
                Pipe(invalid, 3, ["row", "repair", "Item", "--stdin", ..args]);
            Unchanged(before);
        }
        Invoke(0, "row", "repair", "Item", "--file", file, "--dry-run");
        Unchanged(before);
        var result = Pipe(changes, 0, "row", "repair", "Item", "--stdin").GetProperty("data");
        Assert.Equal(2, result.GetProperty("changes").GetArrayLength());
        Assert.Single(Snapshot().Keys.Except(before.Keys));
        Assert.Equal("'001", ws.Get("Item", "1").Values["name"]);
        Assert.Equal(5, ws.Get("Item", "1").Values["price"]);
    }

    [Fact]
    public void ClearingTheOnlyPopulatedCellCanPrecedeFillingRequiredCellsInTheSameRow()
    {
        var ws = Seed();
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet("Data").Cell("C4").Value = -1;
            book.Save();
        }
        var before = Snapshot();
        const string repairs = """
            {"repairs":[
              {"location":"Data!C4","expect":"-1","value":""},
              {"location":"Data!A4","expect":"","value":"2"},
              {"location":"Data!B4","expect":"","value":"Second"}
            ]}
            """;
        var preview = Pipe(repairs, 0, "row", "repair", "Item", "--stdin", "--dry-run").GetProperty("data");
        Unchanged(before);
        var result = Pipe(repairs, 0, "row", "repair", "Item", "--stdin", "--if-match",
            preview.GetProperty("revision").GetString()!).GetProperty("data");
        Assert.Equal(before[Xlsx], File.ReadAllBytes(result.GetProperty("backup").GetString()!));
        var row = ws.Get("Item", "2", trackDefaults: true);
        Assert.Equal(4, row.SourceRow);
        Assert.Equal("Second", row.Values["name"]);
        Assert.Equal(0, row.Values["price"]);
        Assert.Contains("price", row.Defaulted!);
    }

    [Fact]
    public void DetailCellsAndBrokenOwnerLinksUseTheirPhysicalAddresses()
    {
        var ws = new Workspace(Root);
        ws.CreateSchema("Item", ".", "id", ["id:int", "codes:ulong[]:sheet"]);
        ws.CreateWorkbook("Item");
        ws.Add("Item", new Dictionary<string, string> { ["id"] = "1", ["codes[0]"] = "1" });
        using (var book = new XLWorkbook(Xlsx))
        {
            var detail = book.Worksheet("codes");
            detail.Cell("A2").Value = 3;
            detail.Cell("C2").Value = "invalid";
            book.Save();
        }
        var errors = RunJson(3, "validate", "--all-errors").GetProperty("diagnostics");
        Assert.Equal("ORPHAN", errors[0].GetProperty("code").GetString());
        Assert.Equal("3", errors[0].GetProperty("actual").GetString());
        Assert.Equal("invalid", errors[1].GetProperty("actual").GetString());
        const string edits = """
            {"repairs":[
              {"location":"codes!A2","expect":"3","value":"1"},
              {"location":"codes!C2","expect":"invalid","value":"18446744073709551615"}
            ]}
            """;
        Pipe(edits, 0, "row", "repair", "Item", "--stdin");
        Assert.Equal(ulong.MaxValue, Assert.Single((object[])ws.Get("Item", "1").Values["codes"]));
    }

    [Fact]
    public void RejectFormulaHeaderLayoutChangesAndRowRemoval()
    {
        var ws = Seed();
        using (var book = new XLWorkbook(Xlsx))
        {
            book.Worksheet("Data").Cell("C2").FormulaA1 = "1+2";
            book.Worksheet("Data").Cell("C4").Value = -1;
            book.Save();
        }
        var files = Snapshot();
        Assert.Equal(JsonValueKind.Null, Invoke(3, "validate").GetProperty("actual").ValueKind);
        foreach (var address in new[] { "Data!C2", "Data!C1", "Data!A2", "Data!B2", "Data!XFD200", "Data!C2:D2", "other!C2" })
            Invoke(3, "row", "repair", "Item", "--location", address, "--expect", "3", "--value", "4");
        Error("EMPTY_ROW", () => ws.Repair("Item", [new("Data!C4", "-1", "")]));
        Unchanged(files);
        ws = Replace("name=\"price\"", "name=\"cost\"");
        Error("SYNC_REQUIRED", () => ws.Repair("Item", [new("Data!C4", "-1", "1")]));
        Assert.Equal(files[Xlsx], File.ReadAllBytes(Xlsx));
    }
}
