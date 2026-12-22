using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.IO;

public sealed partial class Workbook
{
    private PreparedMigration MoveArrays(ArrayRelayout change, Relations? relations)
    {
        var (sourceSchema, plan) = change;
        using var sourceBook = new Workbook(path, sourceSchema, original);
        var rows = sourceBook.Read(writeChecks ?? relations).Rows;
        if (writeChecks?.Check().FirstOrDefault() is { } error) throw error;
        var previous = Layout.Headers;
        var from = sourceBook.ColumnMap();
        var to = ColumnMap(plan.Order);
        var oldWidth = sourceSchema.Layout.Columns.Count;
        var targets = schema.Layout.Columns;
        var detailCounts = sourceSchema.Details.Keys.ToDictionary(n => n, n => DataRows(sourceBook.book.Worksheet(n)).Length);
        Dictionary<string, long> moved = [];
        var parentRows = rows.ToDictionary(r => r.Values[schema.Index], r => r.SourceRow);

        // Keep a separate source workbook so overlapping ranges and reordered columns are safe.
        sheet.Range(1, 1, 1, Math.Max(oldWidth, targets.Count)).Clear(XLClearOptions.All);
        foreach (var parent in rows)
        {
            var row = parent.SourceRow;
            sheet.Range(row, 1, row, Math.Max(oldWidth, targets.Count)).Clear(XLClearOptions.Contents);
            foreach (var column in targets)
                if (plan.SourceByTarget.ContainsKey(column.Name))
                    Copy(sourceBook.sheet, row, column.Name, sheet, row, column.Name);
        }
        foreach (var name in plan.Operations.Relayout)
        {
            moved.Add(name, rows.Sum(row => (long)((object[])row.Values[name]).Length));
            if (schema.Details.TryGetValue(name, out var detail))
                MoveToSheet(detail);
            else MoveToColumns(sourceSchema.Details[name]);
        }
        if (plan.Operations.Reorder)
        {
            foreach (var (name, detail) in schema.Details)
            {
                if (moved.ContainsKey(name)) continue;
                var old = sourceBook.book.Worksheet(name);
                var target = book.Worksheet(name);
                foreach (var row in DataRows(old))
                    foreach (var column in detail.Columns)
                        Copy(old, row, column.Name, target, row, column.Name);
            }
        }
        WorkbookFormat.Apply(book, schema, plan.Order);
        Layout = WorkbookFormat.Inspect(book, schema);
        var assembler = new ValueAssembler(schema.Layout, trackDefaults: relations != null);
        var candidate = ReadRows(assembler: assembler).ToArray();
        if (candidate.Length != rows.Count || candidate.Where((row, i) => row.SourceRow != rows[i].SourceRow ||
            !ValueAssembler.Equal(row.Values, rows[i].Values)).Any())
            throw new TableError("ROUNDTRIP", "Changing the array layout would change logical values", path);

        var bytes = SerializeVerified(candidate);
        var impact = new MigrationImpact(rows.Count, previous, plan.Order, [], [], 0, 0, 0,
            assembler.DefaultedCells, detailCounts, moved);
        return new(plan, impact, bytes, candidate);

        void Copy(IXLWorksheet old, int oldRow, string oldPath, IXLWorksheet target, int row, string newPath)
        {
            var value = MigrationValue(old.Cell(oldRow, from[oldPath]), oldPath, null);
            SetLiteral(target.Cell(row, to[newPath]), value);
        }

        void MoveToSheet(DetailSchema detail)
        {
            var name = detail.Field.Name;
            if (moved[name] > DetailSchema.MaxRows)
                throw new TableError("ARRAY_LENGTH", $"Array {name} exceeds the total worksheet row limit", path, field: name);
            var target = book.AddWorksheet(name);
            int row = 1;
            foreach (var parent in rows)
            {
                var length = ((object[])parent.Values[name]).Length;
                if (length > detail.Field.MaxItems)
                    throw new TableError("ARRAY_LENGTH", $"Array {name} has {length} items, exceeding maxItems", path,
                        $"Data!{parent.SourceRow}:{parent.SourceRow}", name);
                for (int i = 0; i < length; i++)
                {
                    row++;
                    SetLiteral(target.Cell(row, 1), AsCell(schema.Key, Scalars.Text(parent.Values[schema.Index])));
                    target.Cell(row, 2).Value = i;
                    foreach (var column in detail.Columns)
                        Copy(sourceBook.sheet, parent.SourceRow, column.Name.Replace("[]", $"[{i}]"), target, row, column.Name);
                }
            }
        }

        void MoveToColumns(DetailSchema detail)
        {
            var name = detail.Field.Name;
            var old = sourceBook.book.Worksheet(name);
            foreach (var row in DataRows(old))
            {
                var owner = Scalars.Read(schema.Key, CellText(old.Cell(row, 1), schema.Key.Scalar));
                var position = (int)Scalars.Read(DetailSchema.Position, CellText(old.Cell(row, 2), ScalarType.Int));
                var targetRow = parentRows[owner];
                var populated = false;
                foreach (var column in detail.Columns)
                {
                    var targetName = column.Name.Replace("[]", $"[{position}]");
                    Copy(old, row, column.Name, sheet, targetRow, targetName);
                    if (!IsEmpty(sheet.Cell(targetRow, to[targetName]).Value)) populated = true;
                }
                if (!populated)
                    throw new TableError("EMPTY_ELEMENT", "An all-blank detail element cannot be represented in columns",
                        path, $"{name}!{row}:{row}", name);
            }
            book.Worksheet(name).Delete();
        }
    }
}
