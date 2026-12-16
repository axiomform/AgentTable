using System.Globalization;
using Agentable.Core;
using ClosedXML.Excel;

namespace Agentable.IO;

internal static class WorkbookFormat
{
    private const string Prefix = "Agentable.v1.";

    internal static SheetLayout Inspect(XLWorkbook book, IXLWorksheet sheet)
    {
        if (sheet.MergedRanges.Any()) throw new TableError("MERGED", "The Data worksheet cannot contain merged cells");
        var last = sheet.LastColumnUsed(XLCellsUsedOptions.Contents)?.ColumnNumber() ?? 0;
        if (last == 0) throw new TableError("HEADER", "The first row of the Data worksheet must contain field names");
        List<string> headers = [];
        HashSet<string> names = [];
        for (int i = 1; i <= last; i++)
        {
            var cell = sheet.Cell(1, i);
            var name = cell.HasFormula || cell.DataType != XLDataType.Text ? null : cell.GetString();
            if (string.IsNullOrEmpty(name) || !names.Add(name))
                throw new TableError("HEADER", "Field names must be nonempty, unique text values",
                    location: "Data!" + cell.Address, field: name);
            try { Names.CheckField(name); }
            catch (TableError ex)
            {
                throw new TableError(ex.Code, ex.Message, location: "Data!" + cell.Address, field: name);
            }
            headers.Add(name);
        }

        Dictionary<string, ColumnBinding> signatures = [];
        HashSet<int> numbers = [];
        foreach (var property in book.CustomProperties.Where(p => p.Name.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            var name = property.Name[Prefix.Length..];
            var parts = property.Value.ToString()!.Split(':');
            if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var no)
                || !Field.IsValidNumber(no) || !numbers.Add(no) || !bool.TryParse(parts[2], out var key))
                throw new TableError("BINDING", $"Invalid field signature for {name}");
            var type = Scalars.TypeOf(parts[1]);
            if ((key && !Field.IsKeyType(type)) || !signatures.TryAdd(name, new(name, no, type, key)))
                throw new TableError("BINDING", $"Invalid field signature for {name}");
        }
        if (signatures.Count != 0 && !names.SetEquals(signatures.Keys))
            throw new TableError("BINDING", "The headers have changed since the last sync. Restore the original headers before migrating explicitly");
        if (signatures.Count != 0 && signatures.Values.Count(b => b.IsKey) != 1)
            throw new TableError("BINDING", "Workbook signatures must identify exactly one primary key");
        return new(headers.ToArray(), signatures);
    }

    internal static void Apply(XLWorkbook book, IXLWorksheet sheet, TableSchema schema, string[] order)
    {
        foreach (var name in book.CustomProperties.Select(p => p.Name)
                     .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).ToArray())
            book.CustomProperties.Delete(name);

        sheet.SheetView.FreezeRows(1);
        sheet.DataValidations.Delete(_ => true);
        sheet.AutoFilter.Clear();
        var fields = schema.Fields.ToDictionary(f => f.Name);
        for (int i = 0; i < order.Length; i++)
        {
            var field = fields[order[i]];
            bool key = field.Name == schema.Index;
            book.CustomProperties.Add(Prefix + field.Name, $"{field.No}:{field.TypeName}:{key}");
            var header = sheet.Cell(1, i + 1);
            header.Value = field.Name;
            header.Style.Font.Bold = true;
            header.Style.Font.FontColor = XLColor.White;
            header.Style.Fill.BackgroundColor = XLColor.FromHtml(key ? "#925A25" : "#175B62");
            if (header.HasComment) header.GetComment().Delete();
            var note = header.CreateComment();
            note.Author = "Agentable";
            var lines = new List<string> { $"{field.Name}  #{field.No}  {field.TypeName}", field.Comment ?? "",
                key ? "Primary key" : field.Default == null ? "Required" : "Default " + field.Default };
            if (field.Min != null || field.Max != null) lines.Add($"Range [{field.Min}, {field.Max}]");
            if (field.MinLength != null || field.MaxLength != null) lines.Add($"Length [{field.MinLength}, {field.MaxLength}]");
            if (field.Unique) lines.Add("Unique");
            note.AddText(string.Join("\n", lines));
            var column = sheet.Column(i + 1);
            column.Width = Math.Clamp(field.Name.Length + 6, field.Type is ScalarType.Long or ScalarType.ULong ? 24 : 16, 42);
            column.Style.NumberFormat.Format = field.Type is ScalarType.String or ScalarType.Long or ScalarType.ULong ? "@" : "General";
            ValidateColumn(sheet, i + 1, field);
        }
        sheet.Row(1).Height = 23;
        UpdateFilter(sheet, order.Length);
    }

    internal static void UpdateFilter(IXLWorksheet sheet, int width)
    {
        var last = sheet.LastRowUsed(XLCellsUsedOptions.Contents)?.RowNumber() ?? 1;
        sheet.Range(1, 1, Math.Max(2, last), width).SetAutoFilter();
    }

    private static void ValidateColumn(IXLWorksheet sheet, int col, Field field)
    {
        if (field.Type is ScalarType.Long or ScalarType.ULong) return;
        string? lower = field.Min ?? field.MinLength?.ToString(CultureInfo.InvariantCulture);
        string? upper = field.Max ?? field.MaxLength?.ToString(CultureInfo.InvariantCulture);
        if (lower == null && upper == null && field.Type != ScalarType.Bool) return;

        var rule = sheet.Range(2, col, XLHelper.MaxRowNumber, col).CreateDataValidation();
        rule.ShowErrorMessage = true;
        rule.IgnoreBlanks = field.Default != null;
        if (field.Type == ScalarType.Bool)
        {
            rule.List("\"TRUE,FALSE\"", true);
            return;
        }
        rule.AllowedValues = field.Type switch
        {
            ScalarType.String => XLAllowedValues.TextLength,
            ScalarType.Int or ScalarType.UInt => XLAllowedValues.WholeNumber,
            _ => XLAllowedValues.Decimal
        };
        rule.Operator = lower == null ? XLOperator.EqualOrLessThan :
            upper == null ? XLOperator.EqualOrGreaterThan : XLOperator.Between;
        rule.MinValue = lower ?? upper!;
        if (upper != null && lower != null) rule.MaxValue = upper;
    }
}
