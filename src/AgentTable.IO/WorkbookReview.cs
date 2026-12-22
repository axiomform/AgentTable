using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.IO;

public sealed record ReferenceCell(ReferenceValue Reference, object Owner, string Sheet, int Row, int Column, bool Defaulted)
{
    public string Location => $"{Sheet}!{XLHelper.GetColumnLetterFromNumber(Column)}{Row}";
}

public sealed partial class Workbook
{
    // Map logical detail positions back through the actual link columns. Neither
    // schema order nor array position alone identifies a physical reference cell.
    public IEnumerable<ReferenceCell> ReferenceCells(IEnumerable<DataRow> rows)
    {
        var columns = ColumnMap();
        var details = schema.Details.Keys.ToDictionary(name => name, name => IndexDetails(book.Worksheet(name)));
        foreach (var row in rows)
        {
            var key = row.Values[schema.Index];
            foreach (var leaf in ReferenceValues.Walk(schema.Fields, row.Values))
            {
                var field = leaf.Path;
                var name = Assignments.Root(field);
                var number = row.SourceRow;
                if (details.TryGetValue(name, out var links))
                {
                    var end = field.IndexOf(']');
                    int index = int.Parse(field.AsSpan(name.Length + 1, end - name.Length - 1), System.Globalization.CultureInfo.InvariantCulture);
                    number = links.Owners[key][index];
                    field = name + "[]" + field[(end + 1)..];
                }
                yield return new(leaf, key, DetailSchema.Sheet(field), number, columns[field],
                    row.Defaulted?.Contains(leaf.Path) == true);
            }
        }
    }

    public int SheetPosition(string name) => book.Worksheet(name).Position;

    public IReadOnlyDictionary<string, int> WriteReview(string destination, string locale, DataRow[] rows,
        Func<Field, DisplayKind> display, Func<ReferenceValue, ResolvedValue?> resolve)
    {
        using var output = new XLWorkbook();
        Dictionary<string, int> counts = [];
        var cells = ReferenceCells(rows).ToDictionary(c => (c.Sheet, c.Row, c.Column), c => c.Reference);
        foreach (var originalSheet in book.Worksheets.OrderBy(s => s.Position))
        {
            var name = originalSheet.Name;
            var fields = Layout.Headers.Where(h => DetailSchema.Sheet(h) == name)
                .Select(h => display(schema.ByName[h].Field)).ToList();
            if (name != "Data") fields.InsertRange(0, [DisplayKind.None, DisplayKind.None]);
            if (fields.Sum(f => f switch { DisplayKind.Localized => 4, DisplayKind.Literal => 2, _ => 1 }) > LayoutCompiler.MaxColumns)
                throw new TableError("SCHEMA_SIZE", $"Review columns exceed the limit for {name}", path);

            var sheetCopy = output.AddWorksheet(name);
            sheetCopy.SheetView.FreezeRows(1);
            var numbers = DataRows(originalSheet);
            counts.Add(name, numbers.Length);
            int next = 1;
            for (int i = 0; i < fields.Count; i++)
            {
                int column = next++;
                string header = originalSheet.Cell(1, i + 1).GetString();
                SetLiteral(sheetCopy.Cell(1, column), header);
                string[] extra = fields[i] switch
                {
                    DisplayKind.Localized => ["source", locale, "status"],
                    DisplayKind.Literal => ["display"],
                    _ => []
                };
                foreach (var suffix in extra)
                {
                    SetLiteral(sheetCopy.Cell(1, next), header + "." + suffix);
                    sheetCopy.Column(next++).Width = 32;
                }
                sheetCopy.Column(column).Width = originalSheet.Column(i + 1).Width;
                foreach (var row in numbers)
                {
                    var originalCell = originalSheet.Cell(row, i + 1);
                    if (originalCell.HasFormula) throw new TableError("FORMULA", "Formulas are not allowed", path);
                    SetLiteral(sheetCopy.Cell(row, column), originalCell.Value);
                    if (extra.Length == 0 || !cells.TryGetValue((name, row, i + 1), out var reference)) continue;
                    ResolvedValue value;
                    try { value = resolve(reference)!; }
                    catch (TableError error) when (error.File == null)
                    {
                        throw new TableError(error.Code, error.Message, path, name + "!" + originalCell.Address, reference.Path);
                    }
                    if (value.Display != null) SetLiteral(sheetCopy.Cell(row, column + 1), value.Display);
                    else
                    {
                        var translated = locale == value.SourceLocale
                            ? new TextValue(value.Source, "Current") : value.Translations![locale];
                        SetLiteral(sheetCopy.Cell(row, column + 1), value.Source!);
                        if (translated.Text != null) SetLiteral(sheetCopy.Cell(row, column + 2), translated.Text);
                        SetLiteral(sheetCopy.Cell(row, column + 3), translated.Status);
                        if (translated.Status != "Current")
                            sheetCopy.Cell(row, column + 3).Style.Fill.BackgroundColor = XLColor.LightYellow;
                    }
                }
            }
            sheetCopy.Row(1).Style.Font.Bold = true;
        }

        using var buffer = new MemoryStream();
        output.SaveAs(buffer);
        SafeFiles.Create(destination, buffer.ToArray());
        return counts;
    }
}
