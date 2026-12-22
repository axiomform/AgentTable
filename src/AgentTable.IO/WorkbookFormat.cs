using System.Globalization;
using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.IO;

internal static class WorkbookFormat
{
    private const string Prefix = "AgentTable.v1.";
    private const string EnumPrefix = "AgentTable.enum.";

    internal static SheetLayout Inspect(XLWorkbook book, TableSchema schema)
    {
        if (!book.Worksheets.Any(s => s.Name == "Data"))
            throw new TableError("SHEET", "The workbook must contain the Data worksheet");
        var tracked = book.CustomProperties.Where(p => p.Name.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(p => p.Name[Prefix.Length..]).ToHashSet();
        var known = tracked.Select(DetailSchema.Sheet).ToHashSet();
        List<string> headers = [];
        HashSet<string> names = [];
        foreach (var sheet in book.Worksheets.OrderBy(s => s.Name == "Data" ? 0 : s.Position))
        {
            var detail = sheet.Name != "Data";
            if (detail && !known.Contains(sheet.Name) && !schema.Details.ContainsKey(sheet.Name))
                throw new TableError("SHEET", $"Unexpected worksheet '{sheet.Name}'");
            if (detail) Names.CheckField(sheet.Name);
            if (sheet.MergedRanges.Any()) throw new TableError("MERGED", $"Worksheet {sheet.Name} cannot contain merged cells");
            var last = sheet.LastColumnUsed(XLCellsUsedOptions.Contents)?.ColumnNumber() ?? 0;
            if (last < (detail ? 3 : 1))
                throw new TableError("HEADER", $"The first row of {sheet.Name} must contain all field names");
            var root = sheet.Name + "[]";
            var scalar = detail && (tracked.Count > 0 ? tracked.Contains(root) : schema.ByName.ContainsKey(root));
            for (int i = 1; i <= last; i++)
            {
                var cell = sheet.Cell(1, i);
                var name = cell.HasFormula || cell.DataType != XLDataType.Text ? null : cell.GetString();
                var location = sheet.Name + "!" + cell.Address;
                if (detail && i <= 2)
                {
                    var expected = i == 1 ? "owner_key" : "position";
                    if (name != expected) throw new TableError("HEADER", $"Expected {expected}", location: location, field: name);
                    continue;
                }
                if (string.IsNullOrEmpty(name) || (detail && name is "owner_key" or "position"))
                    throw new TableError("HEADER", "Expected a nonempty field name", location: location, field: name);
                try { PathPart.ValidatePath(name); }
                catch (TableError ex)
                {
                    throw new TableError(ex.Code, ex.Message, location: location, field: name);
                }
                var path = !detail ? name : scalar && name == "value" ? root : root + "." + name;
                if (!names.Add(path)) throw new TableError("HEADER", "Duplicate header", location: location, field: path);
                headers.Add(path);
            }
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
        ColumnBinding.ValidateSet(signatures.Values);
        CheckEnums(book, schema, signatures.Values);
        return new(headers.ToArray(), signatures);
    }

    private static IEnumerable<ColumnSchema> Enums(TableSchema layout) => layout.Columns
        .Where(c => c.Field.Type is EnumSchema).DistinctBy(c => c.Binding.LeafType);

    private static void CheckEnums(XLWorkbook book, TableSchema layout, IEnumerable<ColumnBinding> bindings)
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

    internal static void Apply(XLWorkbook book, TableSchema schema, string[] order)
    {
        foreach (var name in book.CustomProperties.Select(p => p.Name)
                     .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) ||
                         n.StartsWith(EnumPrefix, StringComparison.Ordinal)).ToArray())
            book.CustomProperties.Delete(name);

        foreach (var spec in Enums(schema))
        {
            var values = ((EnumSchema)spec.Field.Type).Values;
            book.CustomProperties.Add(EnumPrefix + spec.Binding.LeafType, string.Join(",", values.Select(v => $"{v.No}={v.Name}")));
        }
        var position = 0;
        foreach (var group in order.GroupBy(DetailSchema.Sheet))
        {
            var sheet = book.TryGetWorksheet(group.Key, out var existing) ? existing : book.AddWorksheet(group.Key);
            sheet.Position = ++position;
            sheet.SheetView.FreezeRows(1);
            sheet.DataValidations.Delete(_ => true);
            sheet.AutoFilter.Clear();
            int width = 0;
            if (group.Key != "Data")
            {
                FormatColumn(sheet, ++width, schema.Key with { Name = "owner_key", Unique = false }, "Data key", true);
                FormatColumn(sheet, ++width, DetailSchema.Position, "Zero-based array index", false);
            }
            foreach (var path in group)
            {
                var spec = schema.ByName[path];
                book.CustomProperties.Add(Prefix + path, spec.Binding.Signature);
                FormatColumn(sheet, ++width, spec.Field, "#" + spec.Binding.NumberPath, spec.Binding.IsKey);
            }
            sheet.Row(1).Height = 23;
            UpdateFilter(sheet, width);
        }
    }

    private static void FormatColumn(IXLWorksheet sheet, int number, Field field, string identity, bool key)
    {
        var header = sheet.Cell(1, number);
        var title = DetailSchema.Header(field.Name);
        header.Value = title;
        header.Style.Font.Bold = true;
        header.Style.Font.FontColor = XLColor.White;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml(key ? "#925A25" : "#175B62");
        if (header.HasComment) header.GetComment().Delete();
        var note = header.CreateComment();
        note.Author = "AgentTable";
        var lines = new List<string> { $"{field.Name}  {identity}  {field.TypeName}", field.Comment ?? "",
            key && sheet.Name == "Data" ? "Primary key" : field.Default != null ? "Default " + field.Default :
                field.Presence == FieldPresence.Optional ? "Optional" :
                title.Contains('[') ? "Required in populated elements" : "Required" };
        if (field.Min != null || field.Max != null) lines.Add($"Range [{field.Min}, {field.Max}]");
        if (field.MinLength != null || field.MaxLength != null) lines.Add($"Length [{field.MinLength}, {field.MaxLength}]");
        if (field.Unique) lines.Add("Unique");
        if (field.Pattern != null) lines.Add($"Pattern {field.Pattern}");
        if (field.Ref != null) lines.Add($"References {field.Ref}");
        if (field.Type is EnumSchema enumeration)
            lines.Add("Values " + string.Join(", ", enumeration.Values.Select(v => v.Name)));
        note.AddText(string.Join("\n", lines));
        var column = sheet.Column(number);
        column.Width = Math.Clamp(title.Length + 6, field.Scalar is ScalarType.Long or ScalarType.ULong ? 24 : 16, 42);
        column.Style.NumberFormat.Format = field.Scalar is null or ScalarType.String or ScalarType.Long or ScalarType.ULong ? "@" : "General";
        ValidateColumn(sheet, number, field);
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
        rule.IgnoreBlanks = field.Presence == FieldPresence.Optional || field.Default != null || field.Name.Contains('[');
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
