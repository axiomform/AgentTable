using System.Globalization;
using Agentable.Core;
using ClosedXML.Excel;

namespace Agentable.IO;

internal static class WorkbookFormat
{
    private const string Prefix = "Agentable.v1.";
    private const string EnumPrefix = "Agentable.enum.";

    internal static SheetLayout Inspect(XLWorkbook book, IXLWorksheet sheet, WorkbookLayout layout)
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
            try { PathPart.ValidatePath(name); }
            catch (TableError ex)
            {
                throw new TableError(ex.Code, ex.Message, location: "Data!" + cell.Address, field: name);
            }
            headers.Add(name);
        }

        Dictionary<string, ColumnBinding> signatures = [];
        HashSet<string> numbers = [];
        foreach (var property in book.CustomProperties.Where(p => p.Name.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            var name = property.Name[Prefix.Length..];
            var binding = ColumnBinding.Parse(name, property.Value.ToString()!);
            if (!numbers.Add(binding.NumberPath) || !signatures.TryAdd(name, binding))
                throw new TableError("BINDING", $"Invalid field signature for {name}");
        }
        if (signatures.Count != 0 && !names.SetEquals(signatures.Keys))
            throw new TableError("BINDING", "The headers have changed since the last sync. Restore the original headers before migrating explicitly");
        if (signatures.Count != 0 && signatures.Values.Count(b => b.IsKey) != 1)
            throw new TableError("BINDING", "Workbook signatures must identify exactly one primary key");
        CheckEnums(book, layout, signatures.Values);
        return new(headers.ToArray(), signatures);
    }

    private static IEnumerable<ColumnSchema> Enums(WorkbookLayout layout) => layout.Columns
        .Where(c => c.Field.Type is EnumSchema).DistinctBy(c => c.Binding.LeafType);

    private static void CheckEnums(XLWorkbook book, WorkbookLayout layout, IEnumerable<ColumnBinding> bindings)
    {
        var tokens = bindings.Where(b => b.Scalar == null).Select(b => b.LeafType).ToHashSet();
        var current = Enums(layout).ToDictionary(c => c.Binding.LeafType, c => (EnumSchema)c.Field.Type);
        foreach (var property in book.CustomProperties.Where(p => p.Name.StartsWith(EnumPrefix, StringComparison.Ordinal)))
        {
            var token = property.Name[EnumPrefix.Length..];
            if (!tokens.Remove(token)) throw new TableError("BINDING", $"Unexpected enum signature for {token}");
            var entries = new List<EnumValue>();
            foreach (var entry in property.Value.ToString()!.Split(','))
            {
                var pair = entry.Split('=');
                if (pair.Length != 2 || !int.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out var no))
                    throw new TableError("BINDING", $"Invalid enum signature for {token}");
                entries.Add(new(no, pair[1], null));
            }
            new EnumSchema(token, entries, [], null, false).Validate();
            if (!current.TryGetValue(token, out var type)) continue;
            var allowed = type.Values.Select(v => new Reserved(v.No, v.Name)).Concat(type.Reserved).ToHashSet();
            foreach (var previous in entries)
                if (!allowed.Contains(new Reserved(previous.No, previous.Name)))
                    throw new TableError("ENUM_HISTORY", $"Keep or reserve {type.Name}.{previous.Name} and number {previous.No} together");
        }
        if (tokens.Count > 0) throw new TableError("BINDING", $"Missing enum signature for {tokens.First()}");
    }

    internal static void Apply(XLWorkbook book, IXLWorksheet sheet, TableSchema schema, string[] order)
    {
        foreach (var name in book.CustomProperties.Select(p => p.Name)
                     .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) ||
                         n.StartsWith(EnumPrefix, StringComparison.Ordinal)).ToArray())
            book.CustomProperties.Delete(name);

        foreach (var spec in Enums(schema.Layout))
        {
            var values = ((EnumSchema)spec.Field.Type).Values;
            book.CustomProperties.Add(EnumPrefix + spec.Binding.LeafType, string.Join(",", values.Select(v => $"{v.No}={v.Name}")));
        }
        sheet.SheetView.FreezeRows(1);
        sheet.DataValidations.Delete(_ => true);
        sheet.AutoFilter.Clear();
        for (int i = 0; i < order.Length; i++)
        {
            var spec = schema.Layout.ByName[order[i]];
            var field = spec.Field;
            bool key = spec.Binding.IsKey;
            book.CustomProperties.Add(Prefix + field.Name, spec.Binding.Signature);
            var header = sheet.Cell(1, i + 1);
            header.Value = field.Name;
            header.Style.Font.Bold = true;
            header.Style.Font.FontColor = XLColor.White;
            header.Style.Fill.BackgroundColor = XLColor.FromHtml(key ? "#925A25" : "#175B62");
            if (header.HasComment) header.GetComment().Delete();
            var note = header.CreateComment();
            note.Author = "Agentable";
            var lines = new List<string> { $"{field.Name}  #{spec.Binding.NumberPath}  {field.TypeName}", field.Comment ?? "",
                key ? "Primary key" : field.Default != null ? "Default " + field.Default :
                    field.Name.Contains('[') ? "Required in populated elements" : "Required" };
            if (field.Min != null || field.Max != null) lines.Add($"Range [{field.Min}, {field.Max}]");
            if (field.MinLength != null || field.MaxLength != null) lines.Add($"Length [{field.MinLength}, {field.MaxLength}]");
            if (field.Unique) lines.Add("Unique");
            if (field.Type is EnumSchema enumeration)
                lines.Add("Values " + string.Join(", ", enumeration.Values.Select(v => v.Name)));
            note.AddText(string.Join("\n", lines));
            var column = sheet.Column(i + 1);
            column.Width = Math.Clamp(field.Name.Length + 6, field.Scalar is ScalarType.Long or ScalarType.ULong ? 24 : 16, 42);
            column.Style.NumberFormat.Format = field.Scalar is null or ScalarType.String or ScalarType.Long or ScalarType.ULong ? "@" : "General";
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
        if (field.Scalar is ScalarType.Long or ScalarType.ULong) return;
        var choices = field.Type is EnumSchema enumeration ?
            string.Join(",", enumeration.Values.Select(v => v.Name)) : null;
        if (choices?.Length > 253) return;
        string? lower = field.Min ?? field.MinLength?.ToString(CultureInfo.InvariantCulture);
        string? upper = field.Max ?? field.MaxLength?.ToString(CultureInfo.InvariantCulture);
        if (lower == null && upper == null && field.Scalar != ScalarType.Bool && choices == null) return;

        var rule = sheet.Range(2, col, XLHelper.MaxRowNumber, col).CreateDataValidation();
        rule.ShowErrorMessage = true;
        rule.IgnoreBlanks = field.Default != null || field.Name.Contains('[');
        if (field.Scalar == ScalarType.Bool || choices != null)
        {
            rule.List($"\"{choices ?? "TRUE,FALSE"}\"", true);
            return;
        }
        rule.AllowedValues = field.Scalar switch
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
