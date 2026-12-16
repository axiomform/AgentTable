using Agentable.Core;
using ClosedXML.Excel;

namespace Agentable.IO;

public sealed partial class Workbook
{
    private IEnumerable<(string Sheet, int Row, string? Key, string? Position)> DetailLinks()
    {
        foreach (var name in schema.Details.Keys)
        {
            var detail = book.Worksheet(name);
            foreach (var row in DataRows(detail))
                yield return (name, row, CellText(detail.Cell(row, 1), schema.Key.Scalar),
                    CellText(detail.Cell(row, 2), ScalarType.Int));
        }
    }

    private Dictionary<int, int> OwnedRows(IXLWorksheet target, object key)
    {
        Dictionary<int, int> owned = [];
        foreach (var row in DataRows(target))
        {
            var owner = Scalars.Read(schema.Key, CellText(target.Cell(row, 1), schema.Key.Scalar));
            if (!Equals(key, owner)) continue;
            var position = (int)Scalars.Read(DetailSchema.Position, CellText(target.Cell(row, 2), ScalarType.Int));
            owned.Add(position, row);
        }
        return owned;
    }

    private void WriteDetails(DetailSchema detail, object key, Assignments.DetailEdits edits, Dictionary<string, int> columns)
    {
        var name = detail.Field.Name;
        var target = book.Worksheet(name);
        var owned = OwnedRows(target, key);
        var appended = target.LastRowUsed(XLCellsUsedOptions.Contents)!.RowNumber();
        var next = owned.Count;
        foreach (var (position, cells) in edits.Elements)
        {
            if (!owned.TryGetValue(position, out var row))
            {
                if (position != next++)
                    throw new TableError("ARRAY_GAP", $"Cannot skip a position when appending {name}[{position}]", path, field: name);
                if (++appended > XLHelper.MaxRowNumber)
                    throw new TableError("ARRAY_LENGTH", $"No free rows at the end of {name}", path, field: name);
                row = appended;
                SetLiteral(target.Cell(row, 1), AsCell(schema.Key, Scalars.Text(key)));
                target.Cell(row, 2).Value = position;
            }
            foreach (var (member, text) in cells)
            {
                var column = member.Insert(name.Length, "[]");
                SetLiteral(target.Cell(row, columns[column]), AsCell(schema.ByName[column].Field, text));
            }
        }
        int width = detail.Columns.Count + 2;
        if (edits.Replace)
            foreach (var (position, row) in owned)
                if (position >= edits.Elements.Count) target.Range(row, 1, row, width).Clear(XLClearOptions.Contents);
        WorkbookFormat.UpdateFilter(target, width);
    }

    private sealed record DetailRow(int SourceRow, object? Value);

    private IEnumerable<DataRow> JoinDetails(IEnumerable<DataRow> data, ValueAssembler main,
        IReadOnlyDictionary<string, SourceColumn>? origins, ValidationErrors? errors)
    {
        var rows = data.ToArray();
        var columns = ColumnMap();
        var arrays = new Dictionary<string, Dictionary<object, object[]>>();
        foreach (var (name, detail) in schema.Details)
        {
            if (errors?.Full == true) yield break;
            var values = ReadDetailRows(detail, rows, main, columns, origins, errors);
            arrays.Add(name, values);
        }
        if (errors?.Full == true) yield break;
        foreach (var row in rows)
        {
            var owner = row.Values[schema.Index];
            var values = new Dictionary<string, object>(schema.Fields.Count);
            foreach (var field in schema.Fields)
                values[field.Name] = arrays.TryGetValue(field.Name, out var byKey)
                    ? byKey.GetValueOrDefault(owner, []) : row.Values[field.Name];
            yield return new(row.SourceRow, values);
        }
    }

    private Dictionary<object, object[]> ReadDetailRows(DetailSchema detail, DataRow[] rows, ValueAssembler main,
        Dictionary<string, int> columns, IReadOnlyDictionary<string, SourceColumn>? origins, ValidationErrors? errors)
    {
        var name = detail.Field.Name;
        var sourceSheet = book.Worksheet(name);
        var originalName = SourceSheet(name, origins);
        var assembler = new ValueAssembler(detail.Layout);
        var inputs = new CellInput[detail.Columns.Count];
        var physical = detail.Columns.Select(c => columns[c.Name]).ToArray();
        Dictionary<object, SortedDictionary<int, DetailRow>> grouped = [];
        foreach (var row in DataRows(sourceSheet))
        {
            var owner = ReadLink(sourceSheet.Cell(row, 1), schema.Key, "owner_key");
            if (owner != null && !main.HasKey(schema.Index, owner))
                Error("ORPHAN", $"No {schema.Name} row with key '{owner}'", row, 1);
            if (errors?.Full == true) return [];
            var position = (int?)ReadLink(sourceSheet.Cell(row, 2), DetailSchema.Position, "position");
            if (position >= detail.Field.MaxItems)
                Error("ARRAY_LENGTH", $"Position {position} exceeds the maximum length of {name}", row, 2);
            if (errors?.Full == true) return [];
            var result = ReadValues(sourceSheet, row, assembler, detail.Columns, inputs, physical, origins, errors);
            if (errors?.Full == true) return [];
            if (owner == null || position == null) continue;
            if (!grouped.TryGetValue(owner, out var items)) grouped[owner] = items = [];
            if (!items.TryAdd(position.Value, new(row, result?.Values[name])))
                Error("DUPLICATE_POSITION", $"Position {position} for '{owner}' already appears on row {items[position.Value].SourceRow}", row, 2);
            if (errors?.Full == true) return [];
        }
        main.IncludeDefaults(assembler);
        Dictionary<object, object[]> arrays = [];
        foreach (var parent in rows)
        {
            var key = parent.Values[schema.Index];
            grouped.TryGetValue(key, out var items);
            if ((items?.Count ?? 0) < detail.Field.MinItems)
            {
                var error = new TableError("ARRAY_LENGTH", $"Array {name} requires at least {detail.Field.MinItems} items for '{key}'");
                var location = Locate(error, sheet.Cell(parent.SourceRow, columns[schema.Index]), schema.Index, origins);
                if (Report(new(error.Code, error.Message, path, location.Location, name), errors)) return [];
            }
            if (items == null) continue;
            int next = 0;
            foreach (var (position, item) in items)
            {
                if (position != next)
                {
                    Error("ARRAY_GAP", $"Missing position {next} in {name} for '{key}'", item.SourceRow, 2);
                    if (errors?.Full == true) return [];
                }
                next = position + 1;
            }
            arrays[key] = items.Values.Where(i => i.Value != null).Select(i => i.Value!).ToArray();
        }
        return arrays;

        object? ReadLink(IXLCell cell, Field field, string label)
        {
            try { return Scalars.Read(field, CellText(cell, field.Scalar)); }
            catch (TableError ex)
            {
                Report(new(ex.Code, ex.Message, path, originalName + "!" + cell.Address, originalName + "[]." + label), errors);
                return null;
            }
        }

        void Error(string code, string message, int row, int col)
        {
            var label = col == 1 ? "owner_key" : "position";
            Report(new(code, message, path, originalName + "!" + sourceSheet.Cell(row, col).Address, originalName + "[]." + label), errors);
        }
    }
}
