using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AgentTable.Application;
using AgentTable.Cli;
using ClosedXML.Excel;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["--measure-opens", .. var commandLine])
{
    long opens = 0;
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, receiver) =>
    {
        if (instrument.Meter.Name == "AgentTable.IO" && instrument.Name == "agenttable.workbook.opens")
            receiver.EnableMeasurementEvents(instrument);
    };
    listener.SetMeasurementEventCallback<long>((_, count, _, _) => opens += count);
    listener.Start();
    Environment.ExitCode = CliApp.Run(commandLine, Console.Out, Console.Error);
    Console.Error.WriteLine(opens);
    return;
}
var scenarios = new (string Name, int Tables, int Rows, int Columns)[]
{
    ("small", 1, 1_000, 20),
    ("medium", 1, 10_000, 30),
    ("large", 1, 100_000, 30),
    ("many", 100, 100, 20),
    ("localization", 5, 1_000, 4)
};
var selected = args.ElementAtOrDefault(0) ?? "all";
var repeats = args.Length > 1 ? int.Parse(args[1]) : 3;
if (args.Length > 2 || repeats < 1 || selected != "all" && !scenarios.Any(s => s.Name == selected))
    throw new ArgumentException("Expected [all|small|medium|large|many|localization] [positive repetition count].");

Console.WriteLine("scenario,tables,rowsPerTable,columns,operation,run,milliseconds,peakMiB,sourceOpens");
foreach (var scenario in scenarios.Where(s => selected == "all" || selected == s.Name))
{
    var root = Directory.CreateTempSubdirectory("agenttable-benchmark-");
    try
    {
        var workspace = root.CreateSubdirectory("config").FullName;
        if (scenario.Name == "localization")
        {
            LocalizationBenchmark.Run(workspace, scenario.Rows, repeats, Measure);
            continue;
        }
        Seed(workspace, scenario.Tables, scenario.Rows, scenario.Columns);
        var path = Path.Combine(workspace, "Table1.xlsx");
        var originalHash = Hash(path);
        var key = scenario.Rows / 2;
        var operations = Enumerable.Range(1, 100).Select(id => new { op = "update", key = id, set = new { v1 = -id } });
        File.WriteAllText(Path.Combine(root.FullName, "changes.json"), JsonSerializer.Serialize(new { operations }));
        for (var run = 1; run <= repeats; run++)
        {
            VerifyRows(Measure("validate", run, ["validate"]));
            VerifyRows(Measure("generate", run, ["generate", "--proto-out", "protocol", "--json-out", "data"]));
            var update = Measure("update", run, ["row", "update", "Table1", "--key", key.ToString(), "--set", "v1=-1"]);
            if (update.GetProperty("key").GetInt32() != key || update.GetProperty("after").GetProperty("v1").GetInt32() != -1)
                throw new InvalidDataException("Unexpected single-row change.");
            Restore(update);
            var batch = Measure("apply100", run, ["row", "apply", "Table1", "--file", "changes.json"]);
            var changes = batch.GetProperty("changes");
            if (changes.GetArrayLength() != 100 || changes.EnumerateArray().Where((change, i) =>
                    change.GetProperty("key").GetInt32() != i + 1 ||
                    change.GetProperty("after").GetProperty("v1").GetInt32() != -(i + 1)).Any())
                throw new InvalidDataException("Unexpected batch changes.");
            Restore(batch);
        }

        void Restore(JsonElement result)
        {
            var backup = result.GetProperty("backup").GetString()!;
            if (Hash(backup) != originalHash || Hash(path) == originalHash)
                throw new InvalidDataException("The workbook or backup did not match the expected hashes.");
            File.Copy(backup, path, overwrite: true);
        }

        void VerifyRows(JsonElement tables)
        {
            if (tables.GetArrayLength() != scenario.Tables ||
                tables.EnumerateArray().Any(t => t.GetProperty("rows").GetInt32() != scenario.Rows))
                throw new InvalidDataException("Unexpected table or row count.");
        }

        JsonElement Measure(string operation, int run, string[] command, int? expectedOpens = null)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root.FullName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = expectedOpens != null
            };
            if (expectedOpens != null)
            {
                start.ArgumentList.Add(typeof(LocalizationBenchmark).Assembly.Location);
                start.ArgumentList.Add("--measure-opens");
            }
            else start.ArgumentList.Add(typeof(CliApp).Assembly.Location);
            foreach (var token in new[] { "-w", "config", "--json" }) start.ArgumentList.Add(token);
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
            var opens = expectedOpens == null ? "" : process.StandardError.ReadToEnd().Trim();
            if (expectedOpens != null && opens != expectedOpens.ToString())
                throw new InvalidDataException($"Expected {expectedOpens} workbook opens for {operation}, received {opens}.");
            Console.WriteLine($"{scenario.Name},{scenario.Tables},{scenario.Rows},{scenario.Columns},{operation}," +
                $"{run},{timer.Elapsed.TotalMilliseconds:F1},{peak / 1048576d:F1},{opens}");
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
