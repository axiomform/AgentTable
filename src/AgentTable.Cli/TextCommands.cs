using System.CommandLine;
using System.Text.Json;
using AgentTable.Application;
using AgentTable.Core;

namespace AgentTable.Cli;

public sealed partial class CliApp
{
    private static Option<string> IfViewMatch() => new("--if-view-match")
    {
        Description = "Require the same query, policy and inputs as a previous viewRevision"
    };

    private void RegisterText()
    {
        var group = new Command("text", "Inspect, review and confirm translations");
        root.Add(group);
        var locale = SchemaOption("--locale", "Translation locale");
        var language = Required("--locale", "Translation locale");
        var view = IfViewMatch();
        var status = SchemaOption("--status", "Comma-separated states: Missing, Invalid, Changed, Unconfirmed, Current");
        var offset = new Option<int>("--offset") { Description = "Skip matching source entries" };
        var limit = new Option<int>("--limit") { Description = "Maximum rows", DefaultValueFactory = _ => 100 };
        Bind(group, new("status", "Summarize translations for all source keys") { locale, view },
            (ws, p) => ws.TextStatus(p.GetValue(locale), p.GetValue(view)));
        Bind(group, new("list", "List translation states in source order") { language, status, offset, limit, view },
            (ws, p) => ws.TextList(p.GetValue(language)!, p.GetValue(status), p.GetValue(offset), p.GetValue(limit), p.GetValue(view)));

        var file = SchemaOption("--file", "UTF-8 JSON operations relative to the process directory");
        var stdin = new Option<bool>("--stdin") { Description = "Read JSON operations from standard input" };
        var preview = new Option<bool>("--dry-run") { Description = "Verify the candidate without publishing" };
        var match = IfMatch();
        Bind(group, new("apply", "Add, update or confirm translations") { language, file, stdin, preview, match }, (ws, p) =>
        {
            var edits = BatchJson.Read(p.GetValue(file), p.GetValue(stdin), input, "operations", ParseText);
            return ws.ApplyText(p.GetValue(language)!, edits, p.GetValue(preview), p.GetValue(match));
        });

        var enabled = new Option<bool>("--enabled") { Description = "Check all enabled translations for every source key" };
        var target = SchemaOption("--target", "Check the selected target's published key set");
        var all = new Option<bool>("--all-errors") { Description = "Collect independent failures" };
        var max = new Option<int>("--max-errors") { Description = "Maximum diagnostics with --all-errors" };
        var validate = new Command("validate", "Check sources and required translations") { locale, enabled, target, all, max };
        validate.SetAction(p =>
        {
            var directory = p.GetValue(workspace)!;
            var maximum = p.GetValue(all) ? int.MaxValue : 1;
            if (p.GetResult(max) != null)
            {
                if (!p.GetValue(all) || p.GetValue(max) < 1)
                    throw new TableError("ARGUMENT", "--max-errors requires --all-errors and a positive integer");
                maximum = p.GetValue(max);
            }
            var result = Workspace.ValidateText(directory, p.GetValue(locale), p.GetValue(enabled), p.GetValue(target), maximum);
            if (result.Errors.Count > 0)
                return PrintErrors(p.GetValue(json), result.Errors.Any(e => e.Code == "IO") ? 4 : 3, result.Errors);
            Print(p, new { result.Locales });
            return 0;
        });
        group.Add(validate);
    }

    private static TextEdit ParseText(JsonElement item, int index)
    {
        string Read(string field) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()! : throw new TableError("BATCH", $"Expected a string for {field}");
        var op = Read("op");
        if (op is not ("add" or "update" or "confirm") || item.GetPropertyCount() != (op == "update" ? 5 : 4))
            throw new TableError("BATCH", $"Invalid translation operation at index {index}");
        return new(op, Read("key"), Read("sourceRevision"), op == "add" ? null : Read("expect"), op == "confirm" ? null : Read("text"));
    }
}
