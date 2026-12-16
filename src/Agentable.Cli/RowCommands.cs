using System.CommandLine;
using Agentable.Core;

namespace Agentable.Cli;

public sealed partial class CliApp
{
    private void RegisterRows()
    {
        var group = new Command("row", "Query and edit table rows");
        root.Add(group);
        var name = new Argument<string>("table");
        var key = Required("--key", "Primary key value");
        var set = Many("--set", "Set path=value. Use JSON for a whole struct or array", true);
        var update = Many("--set", "Set path=value. Use JSON for a whole struct or array");
        var clear = Many("--clear", "Clear a scalar or enum cell to omit it or restore its XML default");
        var where = Many("--where", "Match a scalar or enum path=value exactly. All conditions must match");
        var select = Many("--select", "Return only these comma-separated field paths");
        var source = new Option<bool>("--with-source")
        {
            Description = "Include source revision, Data row numbers and paths using XML defaults"
        };
        var offset = new Option<int>("--offset") { Description = "Skip this many matching rows in workbook order" };
        var limit = new Option<int>("--limit") { Description = "Maximum number of rows to return", DefaultValueFactory = _ => 100 };
        var preview = new Option<bool>("--dry-run") { Description = "Verify all changes and preview the result without writing" };
        var ifMatch = IfMatch();
        var file = new Option<string>("--file") { Description = "Read UTF-8 JSON from a file relative to the current directory" };
        var stdin = new Option<bool>("--stdin") { Description = "Read the JSON batch from standard input" };
        Bind(group, new("add", "Add a row") { name, set, preview, ifMatch },
            (ws, p) => Single(ws.Add(p.GetValue(name)!, Pairs(p, set), p.GetValue(preview), p.GetValue(ifMatch))));
        Bind(group, new("get", "Get a row by primary key") { name, key, select, source, ifMatch }, (ws, p) =>
        {
            var table = ws.Find(p.GetValue(name)!).Schema;
            var project = Projection(table, p.GetValue(select), p.GetValue(source));
            var (row, revision) = ws.GetWithRevision(table.Name, p.GetValue(key)!, p.GetValue(source), p.GetValue(ifMatch));
            return project(row, revision);
        });
        Bind(group, new("list", "Page through matching rows") { name, where, limit, offset, select, source, ifMatch }, (ws, p) =>
        {
            var table = ws.Find(p.GetValue(name)!).Schema;
            var project = Projection(table, p.GetValue(select), p.GetValue(source));
            var page = ws.Query(table.Name, Pairs(p, where), p.GetValue(limit), p.GetValue(offset),
                p.GetValue(source), p.GetValue(ifMatch));
            return new
            {
                page.Total, page.Offset, page.Limit, page.HasMore, page.Revision, rows = page.Rows.Select(r => project(r, null))
            };
        });
        Bind(group, new("count", "Count all matching rows") { name, where, ifMatch },
            (ws, p) => ws.Count(p.GetValue(name)!, Pairs(p, where), p.GetValue(ifMatch)));
        Bind(group, new("update", "Set or clear the specified fields") { name, key, update, clear, preview, ifMatch },
            (ws, p) => Single(ws.Update(p.GetValue(name)!, p.GetValue(key)!, Pairs(p, update),
                p.GetValue(preview), p.GetValue(ifMatch), p.GetValue(clear))));
        Bind(group, new("delete", "Delete a row by primary key") { name, key, preview, ifMatch },
            (ws, p) => Single(ws.Delete(p.GetValue(name)!, p.GetValue(key)!, p.GetValue(preview), p.GetValue(ifMatch))));
        var apply = new Command("apply", "Apply a batch of row edits to one workbook with a single backup")
            { name, file, stdin, preview, ifMatch };
        examples[apply] = """
            Use either --file or --stdin. Example for an int key and a string name
            {"operations":[
              {"op":"update","key":1,"set":{"name":"Potion"}},
              {"op":"add","set":{"id":2,"name":"Tonic"}},
              {"op":"delete","key":3}
            ]}

            Updates accept set, a clear array of cell paths, or both. Use each key once.
            Quote long and ulong values as decimal strings, including keys.
            Preview with --dry-run --json. To apply, send the same edits with --if-match set to data.revision.
            """;
        Bind(group, apply, (ws, p) =>
        {
            var table = ws.Find(p.GetValue(name)!).Schema;
            var edits = BatchJson.Edits(table, p.GetValue(file), p.GetValue(stdin), input);
            return ws.Apply(table.Name, edits, p.GetValue(preview), p.GetValue(ifMatch));
        });

        var location = new Option<string>("--location") { Description = "Cell reported by validate, for example Data!C2" };
        var expect = new Option<string>("--expect") { Description = "Exact current cell text from the diagnostic's actual property" };
        var value = new Option<string>("--value") { Description = "Replacement scalar or enum literal" };
        var repair = new Command("repair", "Repair invalid cells reported by validation")
            { name, location, expect, value, file, stdin, preview, ifMatch };
        examples[repair] = """
            Use --location, --expect and --value together for one cell. Example input for --file or --stdin
            {"repairs":[{"location":"Data!C2","expect":"100","value":"40"}]}

            Copy location and actual from validate --all-errors --json. A blank cell uses an empty string.
            Repair all errors in one batch. Preview with --dry-run and apply the same edits with --if-match.
            """;
        Bind(group, repair, (ws, p) =>
        {
            var address = p.GetValue(location);
            var oldText = p.GetValue(expect);
            var newText = p.GetValue(value);
            var fromFile = p.GetValue(file);
            var fromInput = p.GetValue(stdin);
            CellRepair[] repairs;
            if (address == null && oldText == null && newText == null)
                repairs = BatchJson.Repairs(fromFile, fromInput, input);
            else if (address != null && oldText != null && newText != null && fromFile == null && !fromInput)
                repairs = [new(address, oldText, newText)];
            else throw new TableError("SELECTION", "Use --location, --expect and --value together, or supply --file or --stdin");
            return ws.Repair(p.GetValue(name)!, repairs, p.GetValue(preview), p.GetValue(ifMatch));
        });

        static object Single(RowWrite result)
        {
            var change = result.Changes.Single();
            return new
            {
                change.Key, change.SourceRow, change.TargetRow, change.Before, change.After, result.Revision, result.Backup
            };
        }
    }

    private static Func<DataRow, string?, object> Projection(TableSchema table, string[]? select, bool withSource)
    {
        Dictionary<string, Func<DataRow, object?>> fields = [];
        foreach (var path in (select ?? []).SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries)))
        {
            if (path.Length == 0 || !fields.TryAdd(path, Assignments.Selector(table, path)))
                throw new TableError("SELECTION", "Specify distinct nonempty paths with --select", field: path);
        }
        return (row, revision) =>
        {
            var values = fields.Count == 0 ? (object)row.Values : fields.ToDictionary(p => p.Key, p => p.Value(row));
            if (!withSource) return values;
            var defaulted = (row.Defaulted ?? []).Where(path => fields.Count == 0 || fields.Keys.Any(prefix =>
                path == prefix || path.StartsWith(prefix + ".", StringComparison.Ordinal) ||
                path.StartsWith(prefix + "[", StringComparison.Ordinal)));
            return revision == null
                ? new { row.SourceRow, values, defaulted }
                : new { row.SourceRow, values, defaulted, revision };
        };
    }
}
