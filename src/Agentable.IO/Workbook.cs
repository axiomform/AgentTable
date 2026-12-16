using Agentable.Core;
using ClosedXML.Excel;

namespace Agentable.IO;

public sealed class Workbook : IDisposable
{
    private readonly XLWorkbook book;
    private readonly MemoryStream source;
    private readonly IXLWorksheet sheet;
    private readonly string path;
    private readonly byte[] original;
    private readonly TableSchema schema;
    public SheetLayout Layout { get; private set; }

    public Workbook(string path, TableSchema schema) : this(path, schema, File.ReadAllBytes(path)) { }

    private Workbook(string path, TableSchema schema, byte[] bytes)
    {
        this.schema = schema;
        this.path = path;
        original = bytes;
        // ClosedXML reads the original package again when saving to another stream.
        source = new MemoryStream(bytes, writable: false);
        try
        {
            book = new XLWorkbook(source);
            if (book.Worksheets.Count != 1 || book.Worksheet(1).Name != "Data")
                throw new TableError("SHEET", "The workbook must contain exactly one worksheet named Data");
            sheet = book.Worksheet(1);
            Layout = WorkbookFormat.Inspect(book, sheet);
        }
        catch (Exception ex)
        {
            book?.Dispose();
            source.Dispose();
            if (ex is TableError error)
                throw new TableError(error.Code, error.Message, path, error.Location, error.Field);
            if (ex is FileFormatException or InvalidDataException or System.Xml.XmlException
                or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException)
                throw new TableError("XLSX", ex.Message, path);
            throw;
        }
    }

    public static void Create(string path, TableSchema schema)
    {
        using var book = new XLWorkbook();
        var sheet = book.AddWorksheet("Data");
        WorkbookFormat.Apply(book, sheet, schema, schema.Fields.Select(f => f.Name).ToArray());
        using var buffer = new MemoryStream();
        book.SaveAs(buffer);
        var bytes = buffer.ToArray();
        using var check = new Workbook(path, schema, bytes);
        check.Read();
        SafeFiles.Create(path, bytes);
    }

    private sealed record SourceColumn(string Name, int Column);

    public TableData Read() => new(schema, ReadRows().ToArray());

    public int Validate(ValidationErrors errors) => ReadRows(errors: errors).Count();

    private IEnumerable<DataRow> ReadRows(IReadOnlyDictionary<string, SourceColumn>? origins = null,
        ValidationErrors? errors = null)
    {
        var diff = Layout.Compare(schema);
        if (diff.NeedsSync)
            throw new TableError("SYNC_REQUIRED", $"Run 'xlsx diff {schema.Name}' and specify the migration explicitly. " +
                $"Missing columns [{string.Join(",", diff.Missing.Select(f => f.Name))}], " +
                $"extra columns [{string.Join(",", diff.Extra.Select(f => f.Name))}], " +
                $"changed signatures [{string.Join(",", diff.Changed.Select(f => f.Before.Name))}]", path);

        var columns = ColumnMap();
        var unique = schema.Fields.Where(f => f.Unique || f.Name == schema.Index)
            .ToDictionary(f => f.Name, _ => new Dictionary<object, int>());
        foreach (var row in DataRows())
        {
            var values = new Dictionary<string, object>(schema.Fields.Count);
            foreach (var field in schema.Fields)
            {
                var cell = sheet.Cell(row, columns[field.Name]);
                try
                {
                    var value = Scalars.Read(field, CellText(cell, field.Type));
                    if (field.Name == schema.Index && value is string key && string.IsNullOrWhiteSpace(key))
                        throw new TableError("REQUIRED", "The primary key cannot be blank");
                    if (unique.TryGetValue(field.Name, out var seen) && !seen.TryAdd(value, row))
                        throw new TableError("DUPLICATE", $"Value '{value}' for field {field.Name} duplicates the value in row {seen[value]}");
                    values.Add(field.Name, value);
                }
                catch (TableError ex)
                {
                    var error = Locate(ex, cell, field.Name, origins);
                    if (errors == null) throw error;
                    errors.Add(error);
                    if (errors.Full) yield break;
                }
            }
            if (values.Count == schema.Fields.Count) yield return new(row, values);
        }
    }

    private TableError Locate(TableError error, IXLCell cell, string field, IReadOnlyDictionary<string, SourceColumn>? origins)
    {
        if (origins == null) return new(error.Code, error.Message, path, "Data!" + cell.Address, field);
        var row = cell.Address.RowNumber;
        if (!origins.TryGetValue(field, out var origin))
            return new(error.Code, error.Message, path, $"Data!{row}:{row}", field);
        var column = XLHelper.GetColumnLetterFromNumber(origin.Column);
        return new(error.Code, error.Message, path, $"Data!{column}{row}", origin.Name);
    }

    private Dictionary<string, int> ColumnMap() =>
        Layout.Headers.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i + 1);

    private int[] DataRows() => sheet.RowsUsed(XLCellsUsedOptions.Contents)
        .Select(r => r.RowNumber()).Where(n => n > 1).ToArray();

    private static string? CellText(IXLCell cell, ScalarType type, ScalarType? target = null)
    {
        if (cell.HasFormula) throw new TableError("FORMULA", "Formulas are not allowed");
        if (cell.Value.IsBlank) return null;
        if (cell.Value.IsNumber && (type is ScalarType.Long or ScalarType.ULong ||
            target is ScalarType.Long or ScalarType.ULong) &&
            Math.Abs(cell.GetDouble()) >= 1_000_000_000_000_000d)
            throw new TableError("PRECISION", "Enter integers with more than 15 digits as text using the original value");
        return cell.DataType switch
        {
            XLDataType.Boolean => Scalars.Text(cell.GetBoolean()),
            XLDataType.Number => Scalars.Text(cell.GetDouble()),
            XLDataType.Text => cell.GetString(),
            _ => throw new TableError("CELL_TYPE", $"Unsupported cell type {cell.DataType}")
        };
    }

    private static XLCellValue AsCell(Field field, string? text)
    {
        if (string.IsNullOrEmpty(text)) return default;
        var value = Scalars.Read(field, text);
        return value switch
        {
            bool b => b,
            int i => i,
            uint u => u,
            float f => f,
            // Preserve the round-trip representation across Excel's precision limit.
            _ => Scalars.Text(value)
        };
    }

    private static void SetLiteral(IXLCell cell, XLCellValue value)
    {
        // ClosedXML consumes one leading apostrophe as Excel's quote prefix.
        if (value.IsText && value.GetText().StartsWith('\''))
            cell.Value = "'" + value.GetText();
        else
            cell.Value = value;
    }

    private static bool IsEmpty(XLCellValue value) => value.IsBlank || value.IsText && value.GetText().Length == 0;

    private XLCellValue MigrationValue(IXLCell cell, string name, Field? convertTo)
    {
        try
        {
            if (convertTo == null)
            {
                if (cell.HasFormula) throw new TableError("FORMULA", "Formulas are not allowed");
                if (cell.DataType is XLDataType.DateTime or XLDataType.TimeSpan or XLDataType.Error)
                    throw new TableError("CELL_TYPE", $"Unsupported cell type {cell.DataType}");
                return cell.Value;
            }
            var text = CellText(cell, Layout.Bindings[name].Type, convertTo.Type);
            return AsCell(convertTo, text);
        }
        catch (TableError ex)
        {
            throw new TableError(ex.Code, ex.Message, path, "Data!" + cell.Address, name);
        }
    }

    public MigrationResult Migrate(Migration request, string backupDirectory, bool dryRun)
    {
        var plan = Layout.Plan(schema, request);
        var beforeOrder = Layout.Headers;
        var columns = ColumnMap();
        var origins = plan.SourceByTarget.ToDictionary(p => p.Key, p => new SourceColumn(p.Value, columns[p.Value]));
        var target = schema.Fields.ToDictionary(f => f.Name);
        var fields = plan.Order.Select(name => target[name]).ToArray();
        var conversions = request.Convert.ToHashSet();
        var added = plan.Order.Except(origins.Keys).ToArray();
        var dropped = beforeOrder.Intersect(request.Drop).ToArray();
        var fills = added.ToDictionary(name => name, name => AsCell(target[name], request.Fill.GetValueOrDefault(name)));
        int width = Math.Max(columns.Count, fields.Length);
        var rows = DataRows();
        long removed = 0, converted = 0, filled = 0, defaulted = 0;
        var values = new XLCellValue[fields.Length];
        foreach (var row in rows)
        {
            foreach (var name in dropped)
                if (!IsEmpty(MigrationValue(sheet.Cell(row, columns[name]), name, null))) removed++;

            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                if (origins.TryGetValue(field.Name, out var from))
                {
                    var convert = conversions.Contains(field.Name);
                    values[i] = MigrationValue(sheet.Cell(row, from.Column), from.Name, convert ? field : null);
                    if (convert && !IsEmpty(values[i])) converted++;
                }
                else
                {
                    values[i] = fills[field.Name];
                    if (!IsEmpty(values[i])) filled++;
                }
                if (IsEmpty(values[i]) && field.Default != null) defaulted++;
            }
            if (values.All(IsEmpty))
                throw new TableError("EMPTY_ROW", $"The migration would leave row {row} empty", path);
            for (int i = 0; i < width; i++)
                SetLiteral(sheet.Cell(row, i + 1), i < fields.Length ? values[i] : default);
        }

        sheet.Range(1, 1, 1, width).Clear(XLClearOptions.All);
        WorkbookFormat.Apply(book, sheet, schema, plan.Order);
        Layout = WorkbookFormat.Inspect(book, sheet);
        var bytes = SerializeVerified(origins);
        var impact = new MigrationImpact(rows.Length, beforeOrder, plan.Order, added, dropped,
            removed, converted, filled, defaulted);
        return new(plan, impact, dryRun ? null : SafeFiles.ReplaceWorkbook(path, original, bytes, backupDirectory));
    }

    public void WriteRow(int? row, IReadOnlyDictionary<string, string> values)
    {
        var columns = ColumnMap();
        int number = row ?? (sheet.LastRowUsed(XLCellsUsedOptions.Contents)!.RowNumber() + 1);
        if (row == null && !values.ContainsKey(schema.Index))
            throw new TableError("REQUIRED", $"Missing primary key {schema.Index}", path);
        if (row != null && values.ContainsKey(schema.Index))
            throw new TableError("IMMUTABLE_KEY", "The update command cannot change the primary key", path);
        foreach (var (name, text) in values)
        {
            var field = schema.GetField(name);
            SetLiteral(sheet.Cell(number, columns[name]), AsCell(field, text));
        }
        if (row == null && sheet.Row(number).IsEmpty(XLCellsUsedOptions.Contents))
            throw new TableError("REQUIRED", "Cannot add an empty row", path);
        WorkbookFormat.UpdateFilter(sheet, columns.Count);
    }

    public void DeleteRow(int row)
    {
        sheet.Row(row).Delete();
        WorkbookFormat.UpdateFilter(sheet, Layout.Headers.Length);
    }

    public string Save(string backupDirectory) =>
        SafeFiles.ReplaceWorkbook(path, original, SerializeVerified(), backupDirectory);

    private byte[] SerializeVerified(IReadOnlyDictionary<string, SourceColumn>? origins = null)
    {
        var before = ReadRows(origins).ToArray();
        using var buffer = new MemoryStream();
        book.SaveAs(buffer);
        var bytes = buffer.ToArray();
        using var check = new Workbook(path, schema, bytes);
        if (!Layout.Headers.SequenceEqual(check.Layout.Headers) || Layout.Bindings.Count != check.Layout.Bindings.Count ||
            Layout.Bindings.Any(p => check.Layout.Bindings.GetValueOrDefault(p.Key) != p.Value))
            throw new TableError("ROUNDTRIP", "Saving changed the workbook layout or signatures", path);
        var index = 0;
        foreach (var row in check.ReadRows(origins))
        {
            if (index == before.Length || before[index].SourceRow != row.SourceRow ||
                !before[index].Values.SequenceEqual(row.Values))
                throw Changed();
            index++;
        }
        if (index != before.Length) throw Changed();
        return bytes;

        TableError Changed() => new("ROUNDTRIP", "Saving changed the workbook data", path);
    }

    public void Dispose()
    {
        book.Dispose();
        source.Dispose();
    }
}
