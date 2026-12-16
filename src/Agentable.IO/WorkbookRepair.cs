using Agentable.Core;
using ClosedXML.Excel;

namespace Agentable.IO;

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
            if (error.Location != null && error.Field != null) targets.TryAdd(error.Location, error);
        }

        List<CellChange> changes = [];
        foreach (var fix in repairs)
        {
            if (!targets.Remove(fix.Location, out var error))
                throw new TableError("REPAIR", "Specify each invalid cell once using its reported location", path, fix.Location);
            if (error.Actual == null) throw error;
            var name = error.Field!;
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
            if (cell.Worksheet.Row(cell.Address.RowNumber).IsEmpty(XLCellsUsedOptions.Contents))
                throw new TableError("EMPTY_ROW", "A repair cannot remove a row", path, fix.Location, name);
            changes.Add(new(fix.Location, name, fix.Expect, CellText(cell, field.Scalar) ?? ""));
        }

        var bytes = SerializeVerified(ReadRows().ToArray());
        return new(Revision, Publish(bytes, backupDirectory, dryRun), changes);
    }
}
