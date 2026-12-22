using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.IO;

public sealed partial class Workbook
{
    public RowWrite EditRows(IReadOnlyList<RowEdit> edits, string backupDirectory, bool dryRun)
    {
        if (schema.IsTranslation)
            foreach (var edit in edits)
            {
                IEnumerable<string> fields = edit switch
                {
                    RowEdit.Add add => add.Set.Keys,
                    RowEdit.Update update => update.Set.Keys.Concat(update.Clear ?? []),
                    _ => []
                };
                if (fields.FirstOrDefault(schema.IsEvidence) is { } field)
                    throw new TableError("TRANSLATION_EVIDENCE", "Use text apply to confirm a translation",
                        edit.Source?.File ?? path, edit.Source?.Location, field);
            }
        return WriteRows(edits, backupDirectory, dryRun);
    }

    private RowWrite WriteRows(IReadOnlyList<RowEdit> edits, string backupDirectory, bool dryRun,
        DataRow[]? originalRows = null, Action<IReadOnlyDictionary<object, DataRow>>? verify = null)
    {
        // Row-count and sequence rules can require inserting or deleting several rows together.
        var plan = PlannedRow.Prepare(new(schema, originalRows ?? ReadRows(checkRules: false).ToArray()), edits);
        var columns = ColumnMap();
        var lastRow = sheet.LastRowUsed(XLCellsUsedOptions.Contents)!.RowNumber();
        Dictionary<string, DetailIndex> indexes = [];
        DetailIndex Index(string name)
        {
            if (!indexes.TryGetValue(name, out var index))
                indexes.Add(name, index = IndexDetails(book.Worksheet(name)));
            return index;
        }

        int added = 0;
        foreach (var item in plan)
        {
            if (item.Edit is RowEdit.Delete) continue;
            var number = item.Original?.SourceRow ?? ++lastRow;
            if (number > XLHelper.MaxRowNumber)
                throw new TableError("SCHEMA_SIZE", "No free rows at the end of Data", path);
            if (item.Edit is RowEdit.Add) added++;
            try { WriteRow(item, number); }
            catch (TableError ex) when (ex.Location == null && item.Edit.Source is { } source)
            {
                throw new TableError(ex.Code, ex.Message, source.File, source.Location, ex.Field);
            }
        }

        void WriteRow(PlannedRow item, int number)
        {
            var values = item.Edit is RowEdit.Update update ? update.Set : ((RowEdit.Add)item.Edit).Set;
            var data = values.Where(p => !schema.Details.ContainsKey(Assignments.Root(p.Key))).ToDictionary();
            foreach (var (name, text) in Assignments.Expand(schema.Layout, data))
            {
                var field = schema.Layout.ByName[name].Field;
                SetValue(sheet.Cell(number, columns[name]), field, text);
            }
            foreach (var group in values.ExceptBy(data.Keys, p => p.Key).GroupBy(p => Assignments.Root(p.Key)))
            {
                var detail = schema.Details[group.Key];
                WriteDetails(detail, Index(group.Key), item.Key, Assignments.ExpandDetail(detail, group.ToDictionary()), columns);
            }
        }

        // Clear explicit deletes first so validation still reports the original coordinates.
        var deletes = plan.Where(p => p.Edit is RowEdit.Delete).ToArray();
        if (writeChecks != null) writeChecks.DeletedKeys = deletes.Select(d => d.Key).ToHashSet();
        var removedRows = deletes.Select(p => p.Original!.SourceRow).Order().ToArray();
        var removedDetails = new Dictionary<string, int[]>();
        foreach (int row in removedRows)
            sheet.Range(row, 1, row, schema.Layout.Columns.Count).Clear(XLClearOptions.Contents);
        foreach (var (name, detail) in schema.Details)
        {
            if (deletes.Length == 0 && !indexes.ContainsKey(name)) continue;
            var target = book.Worksheet(name);
            var owners = Index(name).Owners;
            var removed = deletes.Where(p => owners.ContainsKey(p.Key)).SelectMany(p => owners[p.Key].Values).Order().ToArray();
            removedDetails.Add(name, removed);
            foreach (int row in removed)
                target.Range(row, 1, row, detail.Columns.Count + 2).Clear(XLClearOptions.Contents);
        }

        var candidate = ReadRows().ToArray();
        Compact(sheet, removedRows, schema.Layout.Columns.Count);
        foreach (var (name, removed) in removedDetails)
            Compact(book.Worksheet(name), removed, schema.Details[name].Columns.Count + 2);
        int shift = 0;
        for (int i = 0; i < candidate.Length && removedRows.Length > 0; i++)
        {
            var row = candidate[i];
            while (shift < removedRows.Length && removedRows[shift] < row.SourceRow) shift++;
            if (shift > 0) candidate[i] = row with { SourceRow = row.SourceRow - shift };
        }
        var rows = candidate.ToDictionary(row => row.Values[schema.Index]);
        verify?.Invoke(rows);
        var changes = plan.Select(p => p.Describe(rows.GetValueOrDefault(p.Key))).ToArray();
        var impact = new RowImpact(added, plan.Length - added - deletes.Length, deletes.Length);
        var bytes = SerializeVerified(candidate);
        return new(Revision, Publish(bytes, backupDirectory, dryRun), impact, changes);
    }

    private static void Compact(IXLWorksheet target, int[] removed, int width)
    {
        for (int i = removed.Length - 1; i >= 0; i--)
        {
            int end = removed[i];
            while (i > 0 && removed[i - 1] == removed[i] - 1) i--;
            target.Rows(removed[i], end).Delete();
        }
        WorkbookFormat.UpdateFilter(target, width);
    }

    private void SetValue(IXLCell cell, Field field, string? text)
    {
        try { SetLiteral(cell, AsCell(field, text)); }
        catch (TableError ex) { throw Locate(ex, cell, field.Name, null); }
    }
}
