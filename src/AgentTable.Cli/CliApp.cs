using System.CommandLine;
using System.CommandLine.Help;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTable.Application;
using AgentTable.Core;
using AgentTable.Generator;

namespace AgentTable.Cli;

public sealed partial class CliApp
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
    private readonly RootCommand root = new("Manage XML and XLSX configuration tables with AgentTable");
    private readonly Dictionary<Command, string> examples = [];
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
        RegisterText();
        RegisterValidation();
        var info = new Command("show", "Show the Protobuf package, file options and absolute target directories");
        info.SetAction(p => Print(p, Workspace.ReadSettings(p.GetValue(workspace)!)));
        root.Add(new Command("workspace", "Inspect workspace configuration") { info });
        var proto = new Option<string>("--proto-out") { Description = "Protocol directory (use with --json-out)" };
        var data = new Option<string>("--json-out") { Description = "ProtoJSON directory (use with --proto-out)" };
        var target = new Option<string>("--target") { Description = "Export one target declared in agenttable.yaml" };
        var all = new Option<bool>("--all-targets") { Description = "Export every configured target to its own directories" };
        Bind(root, new("generate", "Validate all tables and generate .proto and ProtoJSON files")
            { target, all, proto, data }, (ws, p) => ConfigGenerator.Generate(
                ws.LoadExports(p.GetValue(proto), p.GetValue(data), p.GetValue(target), p.GetValue(all))));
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
            int exitCode = result.Invoke(new InvocationConfiguration
            {
                Output = output,
                Error = error,
                EnableDefaultExceptionHandler = false
            });
            if (result.Action is HelpAction && app.examples.TryGetValue(result.CommandResult.Command, out var example))
                output.WriteLine(example);
            return exitCode;
        }
        catch (TableError ex) { return Fail(ex.Code == "ARGUMENT" ? 2 : 3, ex); }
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
        var table = new Option<string>("--table") { Description = "Check one table, its shared types and referenced key indexes" };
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
        var group = new Command("schema", "Inspect, preview and safely edit XML schemas and their workbooks");
        root.Add(group);
        var name = new Argument<string>("table");
        var dir = new Option<string>("--dir") { Description = "Subdirectory relative to the workspace" };
        var index = new Option<string>("--index") { Description = "Primary key field (default is id)" };
        var field = Many("--field", "Declare name:type, name:type[]:maxItems or name:type[]:sheet. Numbered in declaration order");
        Bind(group, new("create", "Create an XML schema") { name, dir, index, field }, (ws, p) =>
            ws.CreateSchema(p.GetValue(name)!, p.GetValue(dir) ?? ".", p.GetValue(index) ?? "id",
                p.GetValue(field) ?? []).Xml);
        Bind(group, new("list", "List discovered tables"), (ws, _) =>
            ws.Tables.Select(t => DescribeTable(t.Schema, new { t.Schema.Name, t.Schema.Index, t.Schema.Targets, t.Xml, t.Xlsx, exists = File.Exists(t.Xlsx) })));
        Bind(group, new("show", "Show fields and constraints") { name }, (ws, p) =>
        {
            var source = ws.Find(p.GetValue(name)!);
            var schema = source.Schema;
            return DescribeTable(schema, new
            {
                schema.Name,
                schema.Index,
                schema.Targets,
                schema.Comment,
                schema.Reserved,
                fields = schema.Fields.Select(DescribeField),
                rules = schema.Rules.Select((r, i) => DescribeRule(r, i, ws.RuleKeys(source.Xml)[i])),
                localTypes = schema.LocalTypes.Select(DescribeType),
                columns = schema.Columns.Select(c => new
                {
                    c.Name, c.Binding.NumberPath, type = c.Field.TypeName,
                    sheet = DetailSchema.Sheet(c.Name), header = DetailSchema.Header(c.Name)
                })
            });
        });
        Bind(group, new("types", "List shared struct and enum definitions"), (ws, _) => ws.SharedTypes.Select(DescribeType));
        Bind(group, new("rules", "List workspace-wide rules"), (ws, _) => ws.Rules.Select(file => new
        {
            file.Name, xml = file.Path,
            rules = file.Rules.Select((r, index) => new
            {
                index, digest = ws.RuleKeys(file.Path)[index], type = "uniqueAcross", fields = r.Fields.Select(f => f.ToString())
            })
        }));
        Bind(group, new("validate", "Validate XML schemas only"), (ws, _) =>
            new { tables = ws.Tables.Count, sharedTypes = ws.SharedTypes.Count, ruleFiles = ws.Rules.Count });
        RegisterSchemaChanges(group);
    }

    private static object DescribeTable(TableSchema schema, object data)
    {
        if (schema.Kind == null && schema.Display == null) return data;
        var result = JsonSerializer.SerializeToNode(data, Json)!;
        result["kind"] = schema.Kind;
        result["locale"] = schema.Locale;
        result["display"] = schema.Display;
        return result;
    }

    private static object DescribeField(Field f)
    {
        var data = new
        {
            f.No, f.Name, type = f.TypeName, f.JsonName, f.Comment, f.Default, f.Min, f.Max,
            presence = f.Type is StructSchema or ArrayFieldType ? null : f.Presence.ToString().ToLowerInvariant(),
            f.MinLength, f.MaxLength, f.Pattern, f.Unique, f.MinItems, f.MaxItems, f.UniqueItems,
            uniqueBy = f.UniqueBy?.Names, @ref = f.Ref?.ToString(), f.Targets,
            layout = f.Type is ArrayFieldType ? (f.Layout ?? ArrayLayout.Columns).ToString().ToLowerInvariant() : null
        };
        if (f.SourceMaxLength == null) return data;
        var result = JsonSerializer.SerializeToNode(data, Json)!;
        result["sourceMaxLength"] = f.SourceMaxLength;
        return result;
    }

    private static object DescribeRule(TableRule rule, int index, string digest) => rule switch
    {
        TableRule.Unique u => new { index, digest, type = "unique", fields = u.Fields.Names },
        TableRule.Sequence s => new { index, digest, type = "sequence", s.Field, s.Start, s.Step, groupBy = s.GroupBy?.Names },
        TableRule.RowCount r => new { index, digest, type = "rowCount", r.Min, r.Max },
        _ => throw new InvalidOperationException("Unknown table rule")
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
        var locale = Required("--locale", "Requested review language");
        var directory = Required("--out", "Separate review directory outside the workspace and generated outputs");
        Bind(group, new("preview", "Write a separate workbook with resolved references") { target, locale, directory },
            (ws, p) => ws.Preview(p.GetValue(target)!, p.GetValue(locale)!, p.GetValue(directory)!));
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
}
