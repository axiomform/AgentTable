using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.IO;

public sealed partial class Workbook
{
    public RepairResult Repair(IReadOnlyList<CellRepair> repairs, string backupDirectory, bool dryRun)
    {
        if (repairs.Count == 0) throw new TableError("EMPTY_BATCH", "Specify at least one cell to repair");
        var errors = new ValidationErrors(int.MaxValue);
        Validate(errors);
        // Only addresses emitted by the workbook reader can reach the cell API.
        Dictionary<string, TableError> targets = [];
        foreach (var error in errors.Items)
        {
            if (error.File == path && error.Location != null && error.Field != null) targets.TryAdd(error.Location, error);
        }

        List<CellChange> changes = [];
        Dictionary<(string Sheet, int Row), CellChange> cleared = [];
        foreach (var fix in repairs)
        {
            if (!targets.Remove(fix.Location, out var error))
                throw new TableError("REPAIR", "Specify each invalid cell once using its reported location", path, fix.Location);
            if (error.Actual == null) throw error;
            var name = error.Field!;
            if (schema.IsEvidence(name) && (error.Code != "TRANSLATION_EVIDENCE" || fix.Value != ""))
                throw new TableError("TRANSLATION_EVIDENCE", "Only clear malformed evidence, then confirm the text", path, fix.Location, name);
            if (error.Actual != fix.Expect)
                throw new TableError("CONFLICT", "The cell does not match the expected literal", path, fix.Location, name, error.Actual);
            var address = fix.Location.Split('!');
            var cell = book.Worksheet(address[0]).Cell(address[1]);
            var field = name switch
            {
                _ when name == address[0] + "[].owner_key" => schema.Key with { Name = name },
                _ when name == address[0] + "[].position" => DetailSchema.Position with { Name = name },
                _ => schema.ByName[name].Field
            };
            SetValue(cell, field, fix.Value);
            var change = new CellChange(fix.Location, name, fix.Expect, CellText(cell, field.Scalar) ?? "");
            changes.Add(change);
            if (change.After.Length == 0) cleared.TryAdd((address[0], cell.Address.RowNumber), change);
        }

        // A later repair may supply a missing key or another required value in a temporarily empty row.
        foreach (var ((sheetName, row), change) in cleared)
            if (book.Worksheet(sheetName).Row(row).IsEmpty(XLCellsUsedOptions.Contents))
                throw new TableError("EMPTY_ROW", "A repair cannot remove a row", path, change.Location, change.Field);

        var bytes = SerializeVerified(ReadRows().ToArray());
        return new(Revision, Publish(bytes, backupDirectory, dryRun), changes);
    }
}
