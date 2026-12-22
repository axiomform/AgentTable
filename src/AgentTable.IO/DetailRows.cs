using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.IO;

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

    private sealed class DetailIndex
    {
        public Dictionary<object, Dictionary<int, int>> Owners { get; } = [];
        public int LastRow { get; set; } = 1;
    }

    private DetailIndex IndexDetails(IXLWorksheet target)
    {
        var index = new DetailIndex();
        foreach (var row in DataRows(target))
        {
            var owner = Scalars.Read(schema.Key, CellText(target.Cell(row, 1), schema.Key.Scalar));
            var position = (int)Scalars.Read(DetailSchema.Position, CellText(target.Cell(row, 2), ScalarType.Int));
            if (!index.Owners.TryGetValue(owner, out var owned)) index.Owners.Add(owner, owned = []);
            owned.Add(position, row);
            index.LastRow = row;
        }
        return index;
    }

    private void WriteDetails(DetailSchema detail, DetailIndex index, object key, Assignments.DetailEdits edits,
        Dictionary<string, int> columns)
    {
        var name = detail.Field.Name;
        var target = book.Worksheet(name);
        var owned = index.Owners.GetValueOrDefault(key) ?? [];
        var next = owned.Count;
        foreach (var (position, cells) in edits.Elements)
        {
            if (!owned.TryGetValue(position, out var row))
            {
                if (position != next++)
                    throw new TableError("ARRAY_GAP", $"Cannot skip a position when appending {name}[{position}]", path, field: name);
                if (++index.LastRow > XLHelper.MaxRowNumber)
                    throw new TableError("ARRAY_LENGTH", $"No free rows at the end of {name}", path, field: name);
                row = index.LastRow;
                SetLiteral(target.Cell(row, 1), AsCell(schema.Key, Scalars.Text(key)));
                target.Cell(row, 2).Value = position;
            }
            foreach (var (member, text) in cells)
            {
                var column = member.Insert(name.Length, "[]");
                SetValue(target.Cell(row, columns[column]), schema.ByName[column].Field, text);
            }
        }
        int width = detail.Columns.Count + 2;
        if (edits.Replace)
            foreach (var (position, row) in owned)
                if (position >= edits.Elements.Count) target.Range(row, 1, row, width).Clear(XLClearOptions.Contents);
    }

    private sealed record DetailRow(int SourceRow, object? Value, IReadOnlyList<string>? Defaulted);

    private IEnumerable<DataRow> JoinDetails(IEnumerable<DataRow> data, ValueAssembler main,
        IReadOnlyDictionary<string, SourceColumn>? origins, ValidationErrors? errors, RelationIndex? index)
    {
        var rows = data.ToArray();
        var columns = ColumnMap();
        var arrays = new Dictionary<string, Dictionary<object, object[]>>();
        Dictionary<object, List<string>>? defaults = main.TrackDefaults ? [] : null;
        foreach (var (name, detail) in schema.Details)
        {
            if (errors?.Full == true) yield break;
            var values = ReadDetailRows(detail, main, columns, origins, errors, defaults, index);
            arrays.Add(name, values);
        }
        if (errors?.Full == true) yield break;
        foreach (var row in rows)
        {
            if (!row.Values.TryGetValue(schema.Index, out var owner))
            {
                // An invalid owner cannot join detail values. Preserve its independent rule inputs.
                yield return row;
                continue;
            }
            var values = new Dictionary<string, object>(schema.Fields.Count);
            foreach (var field in schema.Fields)
            {
                if (arrays.TryGetValue(field.Name, out var byKey))
                    values[field.Name] = byKey.GetValueOrDefault(owner, []);
                else if (row.Values.TryGetValue(field.Name, out var value))
                    values[field.Name] = value;
            }
            var paths = row.Defaulted;
            if (defaults != null && defaults.TryGetValue(owner, out var extra))
                paths = paths == null ? extra : [.. paths, .. extra];
            yield return new(row.SourceRow, values, paths);
        }
    }

    private Dictionary<object, object[]> ReadDetailRows(DetailSchema detail, ValueAssembler main,
        Dictionary<string, int> columns, IReadOnlyDictionary<string, SourceColumn>? origins, ValidationErrors? errors,
        Dictionary<object, List<string>>? defaults, RelationIndex? index)
    {
        var name = detail.Field.Name;
        var sourceSheet = book.Worksheet(name);
        var originalName = SourceSheet(name, origins);
        var assembler = new ValueAssembler(detail.Layout, main.TrackDefaults);
        var inputs = new CellInput[detail.Columns.Count];
        var physical = detail.Columns.Select(c => columns[c.Name]).ToArray();
        Dictionary<object, SortedDictionary<int, DetailRow>> grouped = [];
        foreach (var row in DataRows(sourceSheet))
        {
            var owner = ReadLink(sourceSheet.Cell(row, 1), schema.Key, "owner_key");
            if (owner != null && !main.Keys(schema.Index).ContainsKey(owner))
                Error("ORPHAN", $"No {schema.Name} row with key '{owner}'", row, 1);
            if (errors?.Full == true) return [];
            var position = (int?)ReadLink(sourceSheet.Cell(row, 2), DetailSchema.Position, "position");
            if (position >= detail.Field.MaxItems)
                Error("ARRAY_LENGTH", $"Position {position} exceeds the maximum length of {name}", row, 2);
            if (errors?.Full == true) return [];
            var result = ReadValues(sourceSheet, row, assembler, detail.Columns, inputs, physical, origins, errors, index);
            if (errors?.Full == true) return [];
            if (owner == null || position == null) continue;
            if (!grouped.TryGetValue(owner, out var items)) grouped[owner] = items = [];
            if (!items.TryAdd(position.Value, new(row, result?.Values.GetValueOrDefault(name), result?.Defaulted)))
                Error("DUPLICATE_POSITION", $"Position {position} for '{owner}' already appears on row {items[position.Value].SourceRow}", row, 2);
            if (errors?.Full == true) return [];
        }
        main.IncludeDefaults(assembler);
        Dictionary<object, object[]> arrays = [];
        // A valid key still owns its details when another cell in the Data row fails.
        foreach (var (key, parentRow) in main.Keys(schema.Index))
        {
            grouped.TryGetValue(key, out var items);
            if ((items?.Count ?? 0) < detail.Field.MinItems)
            {
                var error = new TableError("ARRAY_LENGTH", $"Array {name} requires at least {detail.Field.MinItems} items for '{key}'");
                var location = Locate(error, sheet.Cell(parentRow, columns[schema.Index]), schema.Index, origins);
                if (Report(new(error.Code, error.Message, path, location.Location, name), errors)) return [];
            }
            if (items == null) continue;
            int next = 0;
            var distinct = detail.Field.CheckItems ? new ArrayUniqueness(detail.Field) : null;
            foreach (var (position, item) in items)
            {
                if (position != next)
                {
                    Error("ARRAY_GAP", $"Missing position {next} in {name} for '{key}'", item.SourceRow, 2);
                    if (errors?.Full == true) return [];
                }
                next = position + 1;
                if (item.Value != null && distinct?.Check(item.Value, position) is { } duplicate)
                {
                    var field = name + "[]" + distinct.Suffix;
                    var cell = sourceSheet.Cell(item.SourceRow, columns[field]);
                    var literal = CellText(cell, schema.ByName[field].Field.Scalar) ?? "";
                    if (Report(Locate(duplicate, cell, field, origins, literal), errors)) return [];
                }
                if (defaults != null && item.Defaulted != null)
                {
                    if (!defaults.TryGetValue(key, out var paths)) defaults.Add(key, paths = []);
                    foreach (var member in item.Defaulted) paths.Add(member.Insert(name.Length, $"[{position}]"));
                }
            }
            arrays[key] = items.Values.Where(i => i.Value != null).Select(i => i.Value!).ToArray();
        }
        return arrays;

        object? ReadLink(IXLCell cell, Field field, string label)
        {
            string? actual = null;
            try
            {
                actual = CellText(cell, field.Scalar) ?? "";
                return Scalars.Read(field, actual);
            }
            catch (TableError ex)
            {
                Report(new(ex.Code, ex.Message, path, originalName + "!" + cell.Address, originalName + "[]." + label,
                    origins == null ? actual : null), errors);
                return null;
            }
        }

        void Error(string code, string message, int row, int col)
        {
            var label = col == 1 ? "owner_key" : "position";
            var cell = sourceSheet.Cell(row, col);
            Report(new(code, message, path, originalName + "!" + cell.Address, originalName + "[]." + label,
                origins == null ? CellText(cell, col == 1 ? schema.Key.Scalar : ScalarType.Int) : null), errors);
        }
    }
}
