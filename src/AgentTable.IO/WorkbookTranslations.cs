using AgentTable.Core;

namespace AgentTable.IO;

public sealed partial class Workbook
{
    public TextWrite ApplyTranslations(IReadOnlyDictionary<string, SourceText> sources, IReadOnlyList<TextEdit> edits,
        string backupDirectory, bool dryRun)
    {
        if (!schema.IsTranslation) throw new TableError("LOCALIZATION_SCHEMA", "Expected a translation workbook", path);
        var locale = schema.Locale!;
        var originalRows = ReadRows(checkRules: false).ToArray();
        var byKey = originalRows.ToDictionary(r => (string)r.Values["key"]);
        HashSet<string> seen = [];
        List<RowEdit> operations = [];
        List<TextChange> changes = [];
        foreach (var edit in edits)
        {
            var (op, key, revision, expect, text) = edit;
            var location = $"operations[{operations.Count}]";
            if (!seen.Add(key)) throw new TableError("DUPLICATE", $"Duplicate translation key '{key}'", path, location);
            if (op switch
            {
                "add" => expect != null || text == null,
                "update" => expect == null || text == null,
                "confirm" => expect == null || text != null,
                _ => true
            }) throw new TableError("BATCH", $"Invalid {op} operation for '{key}'", path, location);
            var row = byKey.GetValueOrDefault(key);
            if (!sources.TryGetValue(key, out var source) || source.SourceRevision != revision ||
                (row == null) != (op == "add") || (string?)row?.Values["text"] != expect)
                throw new TableError("CONFLICT", $"Source or translation changed for '{key}' ({locale})", path, location);

            var before = source.Review(locale, row);
            Dictionary<string, string> set = new()
            {
                ["source_revision"] = revision,
                ["confirmation"] = source.Confirm(locale, text ?? expect!)
            };
            if (text != null) set.Add("text", text);
            if (op == "add")
            {
                set.Add("key", key);
                operations.Add(new RowEdit.Add(set));
            }
            else operations.Add(new RowEdit.Update(key, set));
            changes.Add(new(op, key, new(before.Text, before.Status), new(text ?? expect, "Current")));
        }

        var result = WriteRows(operations, backupDirectory, dryRun, originalRows, rows =>
        {
            foreach (var key in seen)
            {
                var row = rows[key];
                var review = sources[key].Review(locale, row);
                if (review.Status != "Current")
                    throw new TableError(review.Code, $"{key} ({locale}): {string.Join(", ", review.Reasons)}",
                        path, Location(row.SourceRow, "text"), "text", review.Text);
            }
        });
        int Count(string op) => edits.Count(e => e.Op == op);
        return new(result.Revision, result.Backup, new(Count("add"), Count("update"), Count("confirm")), changes);
    }

    public string Location(int row, string field) => sheet.Name + "!" + sheet.Cell(row, ColumnMap()[field]).Address;
}
