using Agentable.Core;
using ClosedXML.Excel;

namespace Agentable.IO;

public sealed partial class Workbook : IDisposable
{
    private readonly XLWorkbook book;
    private readonly MemoryStream source;
    private readonly IXLWorksheet sheet;
    private readonly string path;
    private readonly byte[] original;
    private readonly TableSchema schema;
    private readonly SchemaSnapshot snapshot;
    private string? revision;
    public string Revision => revision ??= snapshot.Revision(original);
    public SheetLayout Layout { get; private set; }

    public Workbook(string path, TableSchema schema, SchemaSnapshot? snapshot = null, string? ifMatch = null)
        : this(path, schema, File.ReadAllBytes(path), snapshot, ifMatch) { }

    private Workbook(string path, TableSchema schema, byte[] bytes, SchemaSnapshot? snapshot = null, string? ifMatch = null)
    {
        this.schema = schema;
        this.path = path;
        original = bytes;
        this.snapshot = snapshot ?? SchemaSnapshot.Empty;
        if (ifMatch != null && ifMatch != Revision)
            throw new TableError("CONFLICT", "Workbook or schema revision changed. Preview again", path);
        // ClosedXML reads the original package again when saving to another stream.
        source = new MemoryStream(bytes, writable: false);
        try
        {
            book = new XLWorkbook(source);
            Layout = WorkbookFormat.Inspect(book, schema);
            sheet = book.Worksheet("Data");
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
        WorkbookFormat.Apply(book, schema, schema.Columns.Select(f => f.Name).ToArray());
        using var buffer = new MemoryStream();
        book.SaveAs(buffer);
        var bytes = buffer.ToArray();
        using var check = new Workbook(path, schema, bytes);
        // A new empty template may require a first batch to meet a minimum row count.
        _ = check.ReadRows(checkRules: false).Count();
        SafeFiles.Create(path, bytes);
    }

    private sealed record SourceColumn(string Name, int Column)
    {
        public string Sheet => DetailSchema.Sheet(Name);
    }

    public TableData Read() => new(schema, ReadRows().ToArray());

    public IEnumerable<DataRow> Rows(bool trackDefaults) =>
        ReadRows(assembler: new ValueAssembler(schema.Layout, trackDefaults));

    public int Validate(ValidationErrors errors) => ReadRows(errors: errors).Count();

    private IEnumerable<DataRow> ReadRows(IReadOnlyDictionary<string, SourceColumn>? origins = null,
        ValidationErrors? errors = null, ValueAssembler? assembler = null, bool checkRules = true)
    {
        var diff = Layout.Compare(schema);
        if (diff.NeedsSync)
            throw new TableError("SYNC_REQUIRED", $"Run 'xlsx diff {schema.Name}' and specify the migration explicitly. " +
                $"Missing columns [{string.Join(",", diff.Missing.Select(f => f.Name))}], " +
                $"extra columns [{string.Join(",", diff.Extra.Select(f => f.Name))}], " +
                $"changed signatures [{string.Join(",", diff.Changed.Select(f => f.Before.Name))}]", path);

        assembler ??= new ValueAssembler(schema.Layout);
        var data = ReadData(assembler, origins, errors);
        var result = schema.Details.Count == 0 ? data : JoinDetails(data, assembler, origins, errors);
        if (!checkRules || schema.Rules.Count == 0) return result;
        var rows = result.ToArray();
        if (errors?.Full != true) CheckTableRules(rows, assembler.RowCount, origins, errors);
        return rows;
    }

    private void CheckTableRules(DataRow[] rows, int count, IReadOnlyDictionary<string, SourceColumn>? origins,
        ValidationErrors? errors)
    {
        var columns = ColumnMap();
        foreach (var rule in schema.Rules)
        foreach (var failure in rule.Check(rows, count))
        {
            var error = new TableError(failure.Code, failure.Message, path,
                failure.Row is int row ? $"Data!{row}:{row}" : "Data");
            if (failure is { Row: int number, Field: { } field })
            {
                var cell = sheet.Cell(number, columns[field]);
                error = Locate(error, cell, field, origins, CellText(cell, schema.ByName[field].Field.Scalar) ?? "");
            }
            if (Report(error, errors)) return;
        }
    }

    private IEnumerable<DataRow> ReadData(ValueAssembler assembler, IReadOnlyDictionary<string, SourceColumn>? origins,
        ValidationErrors? errors)
    {
        var columns = ColumnMap();
        var spec = schema.Layout.Columns;
        var inputs = new CellInput[spec.Count];
        var physical = spec.Select(c => columns[c.Name]).ToArray();
        foreach (var row in DataRows(sheet))
        {
            var result = ReadValues(sheet, row, assembler, spec, inputs, physical, origins, errors);
            if (errors?.Full == true) yield break;
            if (result != null) yield return result;
        }
    }

    private DataRow? ReadValues(IXLWorksheet sourceSheet, int row, ValueAssembler assembler,
        IReadOnlyList<ColumnSchema> spec, CellInput[] inputs, int[] physical,
        IReadOnlyDictionary<string, SourceColumn>? origins, ValidationErrors? errors)
    {
        for (int i = 0; i < spec.Count; i++)
        {
            var cell = sourceSheet.Cell(row, physical[i]);
            try { inputs[i] = new(CellText(cell, spec[i].Field.Scalar)); }
            catch (TableError ex) { inputs[i] = new(null, ex); }
        }
        return assembler.Read(row, inputs, (i, ex) =>
            Report(Locate(ex, sourceSheet.Cell(row, physical[i]), spec[i].Name, origins,
                inputs[i].Error == null ? inputs[i].Text ?? "" : null), errors));
    }

    private static bool Report(TableError error, ValidationErrors? errors)
    {
        if (errors == null) throw error;
        errors.Add(error);
        return errors.Full;
    }

    private TableError Locate(TableError error, IXLCell cell, string field, IReadOnlyDictionary<string, SourceColumn>? origins,
        string? actual = null)
    {
        if (error is { Code: "DUPLICATE_ITEMS", Field: null }) actual = null;
        if (origins == null) return new(error.Code, error.Message, path, cell.Worksheet.Name + "!" + cell.Address, field, actual);
        var row = cell.Address.RowNumber;
        if (!origins.TryGetValue(field, out var origin))
            return new(error.Code, error.Message, path, $"{SourceSheet(cell.Worksheet.Name, origins)}!{row}:{row}", field);
        var column = XLHelper.GetColumnLetterFromNumber(origin.Column);
        return new(error.Code, error.Message, path, $"{origin.Sheet}!{column}{row}", origin.Name);
    }

    private static string SourceSheet(string name, IReadOnlyDictionary<string, SourceColumn>? origins) =>
        origins?.FirstOrDefault(p => DetailSchema.Sheet(p.Key) == name).Value?.Sheet ?? name;

    private Dictionary<string, int> ColumnMap() => ColumnMap(Layout.Headers);

    private static Dictionary<string, int> ColumnMap(string[] order) => order.GroupBy(DetailSchema.Sheet)
        .SelectMany(g => g.Select((name, i) => (name, column: i + (g.Key == "Data" ? 1 : 3))))
        .ToDictionary(x => x.name, x => x.column);

    private static int[] DataRows(IXLWorksheet sheet) => sheet.RowsUsed(XLCellsUsedOptions.Contents)
        .Select(r => r.RowNumber()).Where(n => n > 1).ToArray();

    private static string? CellText(IXLCell cell, ScalarType? type, ScalarType? target = null)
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
            var text = CellText(cell, Layout.Bindings[name].Scalar, convertTo.Scalar);
            return AsCell(convertTo, text);
        }
        catch (TableError ex)
        {
            throw new TableError(ex.Code, ex.Message, path, cell.Worksheet.Name + "!" + cell.Address, name);
        }
    }

    public string Save(string backupDirectory) => Publish(SerializeVerified(ReadRows().ToArray()), backupDirectory, false)!;

    private string? Publish(byte[] bytes, string backupDirectory, bool dryRun)
    {
        if (dryRun) return null;
        return SafeFiles.ReplaceWorkbook(path, original, bytes, backupDirectory, snapshot);
    }

    private byte[] SerializeVerified(DataRow[] before, IReadOnlyDictionary<string, SourceColumn>? origins = null)
    {
        var links = DetailLinks().ToArray();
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
                !ValueAssembler.Equal(before[index].Values, row.Values))
                throw Changed();
            index++;
        }
        if (index != before.Length || !links.SequenceEqual(check.DetailLinks())) throw Changed();
        return bytes;

        TableError Changed() => new("ROUNDTRIP", "Saving changed the workbook data", path);
    }

    public void Dispose()
    {
        book.Dispose();
        source.Dispose();
    }
}
