using System.CommandLine;
using System.CommandLine.Help;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentable.Application;
using Agentable.Core;
using Agentable.Generator;

namespace Agentable.Cli;

public sealed class CliApp
{
    // Row fields and keys are boxed. Keep counters such as migration impacts numeric.
    private sealed class RowValueConverter : JsonConverter<object>
    {
        public override object Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        {
            if (value is long or ulong) writer.WriteStringValue(Scalars.Text(value));
            else JsonSerializer.Serialize(writer, value, value.GetType(), options);
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new RowValueConverter() }
    };
    private static readonly JsonSerializerOptions Pretty = new(Json) { WriteIndented = true };
    private readonly RootCommand root = new("Manage XML and XLSX configuration tables with Agentable");
    private readonly Option<string> workspace = new("--workspace", "-w")
    {
        Description = "Configuration workspace directory",
        Required = true,
        Recursive = true
    };
    private readonly Option<bool> json = new("--json") { Description = "Return machine-readable JSON", Recursive = true };
    private readonly TextWriter output;
    private readonly TextWriter error;
    private readonly TextReader input;

    private CliApp(TextWriter output, TextWriter error, TextReader input)
    {
        this.output = output;
        this.error = error;
        this.input = input;
        root.Options.OfType<HelpOption>().Single().Description = "Show help and usage information";
        root.Options.OfType<VersionOption>().Single().Description = "Show version information";
        root.Add(workspace);
        root.Add(json);
        RegisterSchemas();
        RegisterWorkbooks();
        RegisterRows();
        RegisterValidation();
        var proto = Required("--proto-out", "Output directory for .proto files");
        var data = Required("--json-out", "Output directory for ProtoJSON files");
        Bind(root, new("generate", "Validate all tables and generate .proto and ProtoJSON files") { proto, data }, (ws, p) =>
            ConfigGenerator.Generate(ws.LoadAll(), p.GetValue(proto)!, p.GetValue(data)!));
    }

    public static int Run(string[] args, TextWriter output, TextWriter error, TextReader? input = null)
    {
        var app = new CliApp(output, error, input ?? Console.In);
        var machine = false;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            // Keys and repair literals beginning with @ must never be interpreted as response files.
            var result = app.root.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
            machine = result.GetValue(app.json);
            if (result.Errors.Count > 0)
                return Fail(2, new("ARGUMENT", string.Join(Environment.NewLine, result.Errors.Select(e => e.Message))));
            if (result.Action is not HelpAction)
                CultureInfo.CurrentUICulture = uiCulture;
            return result.Invoke(new InvocationConfiguration
            {
                Output = output,
                Error = error,
                EnableDefaultExceptionHandler = false
            });
        }
        catch (TableError ex) { return Fail(3, ex); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Fail(4, new("IO", ex.Message));
        }
        catch (Exception ex)
        {
            return Fail(1, new("INTERNAL", ex.Message));
        }
        finally
        {
            CultureInfo.CurrentUICulture = uiCulture;
        }

        int Fail(int exitCode, TableError ex) => app.PrintErrors(machine, exitCode, [ex]);
    }

    private int PrintErrors(bool machine, int exitCode, IReadOnlyList<TableError> errors)
    {
        if (machine)
        {
            var diagnostics = errors.Select(ex => new { ex.Code, ex.Message, ex.File, ex.Location, ex.Field, ex.Actual });
            output.WriteLine(JsonSerializer.Serialize(new { success = false, diagnostics }, Json));
        }
        else
        {
            foreach (var ex in errors)
            {
                var where = string.Join(" ", new[] { ex.File, ex.Location, ex.Field }.Where(s => s != null));
                error.WriteLine($"[{ex.Code}] {where} {ex.Message}");
            }
        }
        return exitCode;
    }

    private void RegisterValidation()
    {
        var table = new Option<string>("--table") { Description = "Check one table and its shared type dependencies" };
        var all = new Option<bool>("--all-errors") { Description = "Collect independent schema, workbook and cell errors" };
        var max = new Option<int>("--max-errors")
        {
            Description = "Stop after this many errors across the workspace (requires --all-errors)",
            Arity = ArgumentArity.ExactlyOne
        };
        var validate = new Command("validate", "Validate the workspace or a selected table") { table, all, max };
        validate.SetAction(p =>
        {
            var limit = p.GetValue(all) ? int.MaxValue : 1;
            if (p.GetResult(max) != null)
            {
                if (!p.GetValue(all))
                    return PrintErrors(p.GetValue(json), 2, [new("ARGUMENT", "--max-errors requires --all-errors")]);
                limit = p.GetValue(max);
                if (limit < 1)
                    return PrintErrors(p.GetValue(json), 2, [new("ARGUMENT", "--max-errors must be a positive integer")]);
            }
            var report = Workspace.Validate(p.GetValue(workspace)!, limit, p.GetValue(table));
            if (report.Errors.Count > 0)
                return PrintErrors(p.GetValue(json), report.Errors.Any(e => e.Code == "IO") ? 4 : 3, report.Errors);
            Print(p, report.Tables);
            return 0;
        });
        root.Add(validate);
    }

    private void Print(ParseResult parse, object data)
    {
        output.WriteLine(parse.GetValue(json)
            ? JsonSerializer.Serialize(new { success = true, data, diagnostics = Array.Empty<object>() }, Json)
            : JsonSerializer.Serialize(data, Pretty));
    }

    private void Bind(Command parent, Command command, Func<Workspace, ParseResult, object> execute)
    {
        command.SetAction(p => Print(p, execute(new Workspace(p.GetValue(workspace)!), p)));
        parent.Add(command);
    }

    private static Option<string> Required(string flag, string help) =>
        new(flag) { Required = true, Description = help };

    private static Option<string> IfMatch() => new("--if-match")
    {
        Description = "Require the input workbook and schema revision from a query or preview"
    };

    private static Option<string[]> Many(string flag, string help, bool required = false) =>
        new(flag) { Required = required, Description = help + " (repeatable)", Arity = ArgumentArity.OneOrMore };

    private static Dictionary<string, string> Pairs(ParseResult parse, Option<string[]> option)
    {
        Dictionary<string, string> values = [];
        foreach (var pair in parse.GetValue(option) ?? [])
        {
            var i = pair.IndexOf('=');
            if (i <= 0 || !values.TryAdd(pair[..i], pair[(i + 1)..]))
                throw new TableError("ASSIGNMENT", $"{option.Name} requires name=value pairs with distinct names. Invalid or duplicate entry '{pair}'");
        }
        return values;
    }

    private void RegisterSchemas()
    {
        var group = new Command("schema", "Create and inspect XML schemas");
        root.Add(group);
        var name = new Argument<string>("table");
        var dir = new Option<string>("--dir") { Description = "Subdirectory relative to the workspace" };
        var index = new Option<string>("--index") { Description = "Primary key field (default is id)" };
        var field = Many("--field", "Declare name:type, name:type[]:maxItems or name:type[]:sheet. Numbered in declaration order");
        Bind(group, new("create", "Create an XML schema") { name, dir, index, field }, (ws, p) =>
            ws.CreateSchema(p.GetValue(name)!, p.GetValue(dir) ?? ".", p.GetValue(index) ?? "id",
                p.GetValue(field) ?? []).Xml);
        Bind(group, new("list", "List discovered tables"), (ws, _) =>
            ws.Tables.Select(t => new { t.Schema.Name, t.Schema.Index, t.Xml, t.Xlsx, exists = File.Exists(t.Xlsx) }));
        Bind(group, new("show", "Show fields and constraints") { name }, (ws, p) =>
        {
            var schema = ws.Find(p.GetValue(name)!).Schema;
            return new
            {
                schema.Name,
                schema.Index,
                schema.Comment,
                schema.Reserved,
                fields = schema.Fields.Select(DescribeField),
                localTypes = schema.LocalTypes.Select(DescribeType),
                columns = schema.Columns.Select(c => new
                {
                    c.Name, c.Binding.NumberPath, type = c.Field.TypeName,
                    sheet = DetailSchema.Sheet(c.Name), header = DetailSchema.Header(c.Name)
                })
            };
        });
        Bind(group, new("types", "List shared struct and enum definitions"), (ws, _) => ws.SharedTypes.Select(DescribeType));
        Bind(group, new("validate", "Validate XML schemas only"), (ws, _) =>
            new { tables = ws.Tables.Count, sharedTypes = ws.SharedTypes.Count });
    }

    private static object DescribeField(Field f) => new
    {
        f.No, f.Name, type = f.TypeName, f.JsonName, f.Comment, f.Default, f.Min, f.Max,
        f.MinLength, f.MaxLength, f.Unique, f.MinItems, f.MaxItems,
        layout = f.Type is ArrayFieldType ? (f.Layout ?? ArrayLayout.Columns).ToString().ToLowerInvariant() : null
    };

    private static object DescribeType(NamedType type) => new
    {
        type.Name, kind = type is StructSchema ? "struct" : "enum", type.Comment, type.Reserved,
        fields = (type as StructSchema)?.Fields.Select(DescribeField),
        values = (type as EnumSchema)?.Values
    };

    private static object DescribeDiff(LayoutDiff diff)
    {
        static object Signature(ColumnBinding binding) =>
            new { binding.No, binding.NumberPath, type = binding.TypeName, binding.TypePath, binding.IsKey };

        return new
        {
            diff.Tracked, diff.NeedsSync, diff.OrderDiffers,
            diff.BeforeOrder, diff.AfterOrder, diff.BeforeKey, diff.AfterKey,
            missing = diff.Missing.Select(f => new
            {
                f.Name, f.Binding.No, f.Binding.NumberPath, type = f.Field.TypeName,
                isKey = f.Name == diff.AfterKey, hasDefault = f.Field.Default != null
            }),
            extra = diff.Extra.Select(f => new
            {
                f.Name, before = f.Before == null ? null : Signature(f.Before), f.Reserved, f.RemovedSlot
            }),
            changed = diff.Changed.Select(f => new
            {
                f.Before.Name, before = Signature(f.Before), after = Signature(f.After)
            })
        };
    }

    private void RegisterWorkbooks()
    {
        var group = new Command("xlsx", "Manage data and array worksheets");
        root.Add(group);
        var name = new Argument<string>("table") { Arity = ArgumentArity.ZeroOrOne };
        var all = new Option<bool>("--all") { Description = "Process all tables" };
        IEnumerable<TableSource> Selection(Workspace ws, ParseResult p)
        {
            var table = p.GetValue(name);
            if (p.GetValue(all) == (table != null))
                throw new TableError("SELECTION", "Specify either a table name or --all, but not both");
            return table == null ? ws.Tables : [ws.Find(table)];
        }
        Bind(group, new("create", "Create a workbook or use --all to create all missing workbooks") { name, all }, (ws, p) =>
            Selection(ws, p).Where(t => !p.GetValue(all) || !File.Exists(t.Xlsx))
                .Select(t => ws.CreateWorkbook(t.Schema.Name)).ToArray());
        Bind(group, new("diff", "Show column differences and changes to field signatures") { name, all }, (ws, p) =>
            Selection(ws, p).Select(t => new { t.Schema.Name, diff = DescribeDiff(ws.Diff(t.Schema.Name)) }).ToArray());

        var target = new Argument<string>("table");
        var add = Many("--add", "Name of the column to add");
        var drop = Many("--drop", "Name of the column to remove along with its data");
        var rename = Many("--rename", "Rename a field with old=new and keep its field number");
        var convert = Many("--convert", "Target field name for a type conversion");
        var relayout = Many("--relayout", "Move a top-level array between columns and a sheet, keeping its type and number");
        var fill = Many("--fill", "Fill a new column with a literal using name=value");
        var reorder = new Option<bool>("--reorder") { Description = "Reorder columns to match the XML schema" };
        var rekey = new Option<bool>("--rekey") { Description = "Confirm a change of primary key" };
        var refresh = new Option<bool>("--refresh") { Description = "Refresh styles, comments, and Excel validation rules" };
        var adopt = new Option<bool>("--adopt") { Description = "Record field signatures for an untracked workbook with matching headers" };
        var preview = new Option<bool>("--dry-run") { Description = "Verify the candidate file and report migration impact without writing changes" };
        var ifMatch = IfMatch();
        Bind(group, new("sync", "Apply explicit migration operations to one table")
            { target, add, drop, rename, convert, relayout, fill, reorder, rekey, refresh, adopt, preview, ifMatch },
            (ws, p) => ws.Sync(p.GetValue(target)!, new Migration
            {
                Add = p.GetValue(add) ?? [],
                Drop = p.GetValue(drop) ?? [],
                Rename = Pairs(p, rename),
                Convert = p.GetValue(convert) ?? [],
                Relayout = p.GetValue(relayout) ?? [],
                Fill = Pairs(p, fill),
                Reorder = p.GetValue(reorder),
                Rekey = p.GetValue(rekey),
                Refresh = p.GetValue(refresh),
                Adopt = p.GetValue(adopt)
            }, p.GetValue(preview), p.GetValue(ifMatch)));
    }

    private void RegisterRows()
    {
        var group = new Command("row", "Query and edit table rows");
        root.Add(group);
        var name = new Argument<string>("table");
        var key = Required("--key", "Primary key value");
        var set = Many("--set", "Set path=value. Use JSON for a whole struct or array", true);
        var where = Many("--where", "Match a scalar or enum path=value exactly. All conditions must match");
        var select = Many("--select", "Return only these comma-separated field paths");
        var source = new Option<bool>("--with-source") { Description = "Include source revision, Data row numbers and paths using XML defaults" };
        var offset = new Option<int>("--offset") { Description = "Skip this many matching rows in workbook order" };
        var limit = new Option<int>("--limit") { Description = "Maximum number of rows to return", DefaultValueFactory = _ => 100 };
        var preview = new Option<bool>("--dry-run") { Description = "Verify all changes and preview the result without writing" };
        var ifMatch = IfMatch();
        var file = new Option<string>("--file") { Description = "Read the JSON batch from a UTF-8 file" };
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
            return new { page.Total, page.Offset, page.Limit, page.HasMore, page.Revision, rows = page.Rows.Select(r => project(r, null)) };
        });
        Bind(group, new("count", "Count all matching rows") { name, where, ifMatch },
            (ws, p) => ws.Count(p.GetValue(name)!, Pairs(p, where), p.GetValue(ifMatch)));
        Bind(group, new("update", "Update the specified fields") { name, key, set, preview, ifMatch },
            (ws, p) => Single(ws.Update(p.GetValue(name)!, p.GetValue(key)!, Pairs(p, set),
                p.GetValue(preview), p.GetValue(ifMatch))));
        Bind(group, new("delete", "Delete a row by primary key") { name, key, preview, ifMatch },
            (ws, p) => Single(ws.Delete(p.GetValue(name)!, p.GetValue(key)!, p.GetValue(preview), p.GetValue(ifMatch))));
        Bind(group, new("apply", "Read a JSON object with an operations array of add, update and delete edits")
            { name, file, stdin, preview, ifMatch }, (ws, p) =>
        {
            var table = ws.Find(p.GetValue(name)!).Schema;
            var edits = BatchJson.Edits(table, p.GetValue(file), p.GetValue(stdin), input);
            return ws.Apply(table.Name, edits, p.GetValue(preview), p.GetValue(ifMatch));
        });

        var location = new Option<string>("--location") { Description = "Cell reported by validate, for example Data!C2" };
        var expect = new Option<string>("--expect") { Description = "Exact current cell text from the diagnostic's actual property" };
        var value = new Option<string>("--value") { Description = "Replacement scalar or enum literal" };
        Bind(group, new("repair", "Repair a reported cell or supply a JSON object with a repairs array")
            { name, location, expect, value, file, stdin, preview, ifMatch }, (ws, p) =>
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
            return revision == null ? new { row.SourceRow, values, defaulted } : new { row.SourceRow, values, defaulted, revision };
        };
    }
}
