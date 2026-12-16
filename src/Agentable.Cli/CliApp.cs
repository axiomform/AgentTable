using System.CommandLine;
using System.Text.Encodings.Web;
using System.Text.Json;
using Agentable.Application;
using Agentable.Core;
using Agentable.Generator;

namespace Agentable.Cli;

public sealed class CliApp
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions Pretty = new(Json) { WriteIndented = true };
    private readonly RootCommand root = new("Agentable · XML + XLSX 配表工具");
    private readonly Option<string> workspace = new("--workspace", "-w")
    {
        Description = "配表工作目录",
        Required = true,
        Recursive = true
    };
    private readonly Option<bool> json = new("--json") { Description = "机器可读的 JSON 结果", Recursive = true };
    private readonly TextWriter output;

    private CliApp(TextWriter output)
    {
        this.output = output;
        root.Add(workspace);
        root.Add(json);
        var init = new Command("init", "创建工作目录及 AGENTS.md，保留已有文件");
        root.Add(init);
        init.SetAction(p => Print(p, new { guide = Workspace.Initialize(p.GetValue(workspace)!) }));
        RegisterSchemas();
        RegisterWorkbooks();
        RegisterRows();
        Bind(root, new("validate", "检查所有 XML、工作簿与行数据"), (ws, _) =>
            ws.LoadAll().Select(t => new { table = t.Schema.Name, rows = t.Rows.Count }));
        var proto = Required("--proto-out", "输出 .proto 的目录");
        var data = Required("--json-out", "输出 ProtoJSON 的目录");
        Bind(root, new("generate", "全量校验并输出 .proto 和 ProtoJSON") { proto, data }, (ws, p) =>
            ConfigGenerator.Generate(ws.LoadAll(), p.GetValue(proto)!, p.GetValue(data)!));
    }

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        var app = new CliApp(output);
        var result = app.root.Parse(args);
        var machine = result.GetValue(app.json);
        try
        {
            if (result.Errors.Count > 0)
                return Fail(2, new("ARGUMENT", string.Join(Environment.NewLine, result.Errors.Select(e => e.Message))));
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

        int Fail(int exitCode, TableError ex)
        {
            if (machine)
            {
                var diagnostic = new { ex.Code, ex.Message, ex.File, ex.Location, ex.Field };
                output.WriteLine(JsonSerializer.Serialize(new { success = false, diagnostics = new[] { diagnostic } }, Json));
            }
            else
            {
                var where = string.Join(" ", new[] { ex.File, ex.Location, ex.Field }.Where(s => s != null));
                error.WriteLine($"[{ex.Code}] {where} {ex.Message}");
            }
            return exitCode;
        }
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

    private static Option<string[]> Many(string flag, string help, bool required = false) =>
        new(flag) { Required = required, Description = help + "，可重复", Arity = ArgumentArity.OneOrMore };

    private static Dictionary<string, string> Pairs(ParseResult parse, Option<string[]> option)
    {
        Dictionary<string, string> values = [];
        foreach (var pair in parse.GetValue(option) ?? [])
        {
            var i = pair.IndexOf('=');
            if (i <= 0 || !values.TryAdd(pair[..i], pair[(i + 1)..]))
                throw new TableError("ASSIGNMENT", $"{option.Name} 需要不重复的 name=value，收到 {pair}");
        }
        return values;
    }

    private void RegisterSchemas()
    {
        var group = new Command("schema", "创建与检查 XML 定义");
        root.Add(group);
        var name = new Argument<string>("table");
        var dir = new Option<string>("--dir") { Description = "相对工作目录的子目录" };
        var index = new Option<string>("--index") { Description = "单字段主键，默认为 id" };
        var field = Many("--field", "name:type 字段声明，按声明顺序编号");
        Bind(group, new("create", "创建 XML 定义") { name, dir, index, field }, (ws, p) =>
            ws.CreateSchema(p.GetValue(name)!, p.GetValue(dir) ?? ".", p.GetValue(index) ?? "id",
                p.GetValue(field) ?? []).Xml);
        Bind(group, new("list", "列出自动发现的表"), (ws, _) =>
            ws.Tables.Select(t => new { t.Schema.Name, t.Schema.Index, t.Xml, t.Xlsx, exists = File.Exists(t.Xlsx) }));
        Bind(group, new("show", "查看字段和约束") { name }, (ws, p) =>
        {
            var schema = ws.Find(p.GetValue(name)!).Schema;
            return new
            {
                schema.Name,
                schema.Index,
                schema.Comment,
                schema.Reserved,
                fields = schema.Fields.Select(f => new
                {
                    f.No,
                    f.Name,
                    type = f.TypeName,
                    f.JsonName,
                    f.Comment,
                    f.Default,
                    f.Min,
                    f.Max,
                    f.MinLength,
                    f.MaxLength,
                    f.Unique
                })
            };
        });
        Bind(group, new("validate", "仅校验 XML 定义"), (ws, _) => new { tables = ws.Tables.Count });
    }

    private void RegisterWorkbooks()
    {
        var group = new Command("xlsx", "管理 Data 工作表");
        root.Add(group);
        var name = new Argument<string>("table") { Arity = ArgumentArity.ZeroOrOne };
        var all = new Option<bool>("--all") { Description = "处理全部表" };
        IEnumerable<TableSource> Selection(Workspace ws, ParseResult p)
        {
            var table = p.GetValue(name);
            if (p.GetValue(all) == (table != null))
                throw new TableError("SELECTION", "请指定表名或 --all，两者只能选一个");
            return table == null ? ws.Tables : [ws.Find(table)];
        }
        Bind(group, new("create", "创建工作簿，--all 只补齐缺失的文件") { name, all }, (ws, p) =>
            Selection(ws, p).Where(t => !p.GetValue(all) || !File.Exists(t.Xlsx))
                .Select(t => ws.CreateWorkbook(t.Schema.Name)).ToArray());
        Bind(group, new("diff", "显示列差异与签名变化") { name, all }, (ws, p) =>
            Selection(ws, p).Select(t => new { t.Schema.Name, diff = ws.Diff(t.Schema.Name) }).ToArray());

        var target = new Argument<string>("table");
        var add = Many("--add", "新增列名");
        var drop = Many("--drop", "删除旧列名及其数据");
        var rename = Many("--rename", "old=new，字段编号不变");
        var convert = Many("--convert", "转型后的目标字段名");
        var fill = Many("--fill", "新增列名=字面量");
        var reorder = new Option<bool>("--reorder") { Description = "按 XML 重排列" };
        var rekey = new Option<bool>("--rekey") { Description = "确认变更主键字段" };
        var refresh = new Option<bool>("--refresh") { Description = "刷新样式、批注和 Excel 验证规则" };
        var adopt = new Option<bool>("--adopt") { Description = "为表头匹配的手工表建立字段签名" };
        var preview = new Option<bool>("--dry-run") { Description = "只模拟迁移与校验，保留源文件" };
        Bind(group, new("sync", "逐项显式迁移一张表")
            { target, add, drop, rename, convert, fill, reorder, rekey, refresh, adopt, preview },
            (ws, p) => ws.Sync(p.GetValue(target)!, new Migration
            {
                Add = p.GetValue(add) ?? [],
                Drop = p.GetValue(drop) ?? [],
                Rename = Pairs(p, rename),
                Convert = p.GetValue(convert) ?? [],
                Fill = Pairs(p, fill),
                Reorder = p.GetValue(reorder),
                Rekey = p.GetValue(rekey),
                Refresh = p.GetValue(refresh),
                Adopt = p.GetValue(adopt)
            }, p.GetValue(preview)));
    }

    private void RegisterRows()
    {
        var group = new Command("row", "按主键操作表数据");
        root.Add(group);
        var name = new Argument<string>("table");
        var key = Required("--key", "主键值");
        var set = Many("--set", "字段名=字面量", true);
        var where = Many("--where", "字段名=精确值，多个条件须同时满足");
        var limit = new Option<int>("--limit") { Description = "最大行数，默认 100", DefaultValueFactory = _ => 100 };
        Bind(group, new("add", "新增记录") { name, set },
            (ws, p) => ws.Add(p.GetValue(name)!, Pairs(p, set)));
        Bind(group, new("get", "查询一条记录") { name, key },
            (ws, p) => ws.Get(p.GetValue(name)!, p.GetValue(key)!).Values);
        Bind(group, new("list", "查询匹配记录") { name, where, limit },
            (ws, p) => ws.Query(p.GetValue(name)!, Pairs(p, where), p.GetValue(limit)).Select(r => r.Values));
        Bind(group, new("update", "修改指定字段") { name, key, set },
            (ws, p) => ws.Update(p.GetValue(name)!, p.GetValue(key)!, Pairs(p, set)));
        Bind(group, new("delete", "删除指定主键的记录") { name, key },
            (ws, p) => ws.Delete(p.GetValue(name)!, p.GetValue(key)!));
    }
}
