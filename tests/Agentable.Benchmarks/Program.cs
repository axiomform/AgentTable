using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Agentable.Application;
using Agentable.Cli;
using ClosedXML.Excel;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var scenarios = new (string Name, int Tables, int Rows, int Columns)[]
{
    ("small", 1, 1_000, 20),
    ("medium", 1, 10_000, 30),
    ("large", 1, 100_000, 30),
    ("many", 100, 100, 20)
};
var selected = args.ElementAtOrDefault(0) ?? "all";
var repeats = args.Length > 1 ? int.Parse(args[1]) : 3;
if (args.Length > 2 || repeats < 1 || selected != "all" && !scenarios.Any(s => s.Name == selected))
    throw new ArgumentException("Expected [all|small|medium|large|many] [positive repetition count].");

Console.WriteLine("scenario,tables,rowsPerTable,columns,operation,run,milliseconds,peakMiB");
foreach (var scenario in scenarios.Where(s => selected == "all" || selected == s.Name))
{
    var root = Directory.CreateTempSubdirectory("agentable-benchmark-");
    try
    {
        var workspace = root.CreateSubdirectory("config").FullName;
        Seed(workspace, scenario.Tables, scenario.Rows, scenario.Columns);
        var path = Path.Combine(workspace, "Table1.xlsx");
        var originalHash = Hash(path);
        var key = scenario.Rows / 2;
        for (var run = 1; run <= repeats; run++)
        {
            VerifyRows(Measure("validate", run, ["validate"]));
            VerifyRows(Measure("generate", run, ["generate", "--proto-out", "protocol", "--json-out", "data"]));
            var update = Measure("update", run, ["row", "update", "Table1", "--key", key.ToString(), "--set", "v1=-1"]);
            var backup = update.GetProperty("backup").GetString()!;
            if (update.GetProperty("key").GetInt32() != key || Hash(backup) != originalHash || Hash(path) == originalHash)
                throw new InvalidDataException("The row update or backup did not match the input.");
            File.Copy(backup, path, overwrite: true);
        }

        void VerifyRows(JsonElement tables)
        {
            if (tables.GetArrayLength() != scenario.Tables ||
                tables.EnumerateArray().Any(t => t.GetProperty("rows").GetInt32() != scenario.Rows))
                throw new InvalidDataException("Unexpected table or row count.");
        }

        JsonElement Measure(string operation, int run, string[] command)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root.FullName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                ArgumentList = { typeof(CliApp).Assembly.Location, "-w", "config", "--json" }
            };
            foreach (var token in command) start.ArgumentList.Add(token);
            var timer = Stopwatch.StartNew();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the CLI.");
            var result = process.StandardOutput.ReadToEndAsync();
            long peak = 0;
            while (!process.WaitForExit(20))
            {
                process.Refresh();
                try { peak = Math.Max(peak, process.PeakWorkingSet64); }
                catch (InvalidOperationException) when (process.HasExited) { break; }
            }
            timer.Stop();
            var output = result.GetAwaiter().GetResult();
            if (process.ExitCode != 0 || peak == 0)
                throw new InvalidOperationException($"Measurement failed for {operation} (exit {process.ExitCode}). {output}");
            var data = JsonSerializer.Deserialize<JsonElement>(output).GetProperty("data");
            Console.WriteLine($"{scenario.Name},{scenario.Tables},{scenario.Rows},{scenario.Columns},{operation}," +
                $"{run},{timer.Elapsed.TotalMilliseconds:F1},{peak / 1048576d:F1}");
            return data;
        }
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static string Hash(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}

static void Seed(string path, int tables, int rows, int columns)
{
    string[] types = ["int", "uint", "long", "ulong", "float", "double", "bool", "string"];
    string[] fields = ["id:int", .. Enumerable.Range(1, columns - 1).Select(i => $"v{i}:{types[(i - 1) % types.Length]}")];
    var workspace = new Workspace(path);
    workspace.CreateSchema("Table1", ".", "id", fields);
    var first = workspace.CreateWorkbook("Table1");
    using (var book = new XLWorkbook(first))
    {
        var sheet = book.Worksheet("Data");
        for (var row = 1; row <= rows; row++)
        {
            sheet.Cell(row + 1, 1).Value = row;
            XLCellValue[] values = [row, row * 2, (-9_000_000_000_000_000L - row).ToString(),
                (ulong.MaxValue - (ulong)row).ToString(), row / 8f, row / 16d, row % 2 == 0, $"Item-{row}"];
            for (var col = 2; col <= columns; col++)
                sheet.Cell(row + 1, col).Value = values[(col - 2) % values.Length];
        }
        sheet.Range(1, 1, rows + 1, columns).SetAutoFilter();
        book.Save();
    }
    for (var i = 2; i <= tables; i++)
        File.Copy(first, workspace.CreateSchema($"Table{i}", ".", "id", fields).Xlsx);
}
