using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.IO;

public sealed partial class Workbook : IDisposable
{
    private static readonly System.Diagnostics.Metrics.Meter Metrics = new("AgentTable.IO");
    private static readonly System.Diagnostics.Metrics.Counter<long> SourceOpens =
        Metrics.CreateCounter<long>("agenttable.workbook.opens");
    private readonly XLWorkbook book;
    private readonly MemoryStream source;
    private readonly IXLWorksheet sheet;
    private readonly string path;
    private readonly byte[] original;
    private readonly TableSchema schema;
    private readonly SchemaSnapshot snapshot;
    private readonly Relations? writeChecks;
    private string? revision;
    public string Revision => revision ??= snapshot.Revision(original);
    public string RevisionFor(SchemaSnapshot inputs) => inputs.Revision(original);
    public SheetLayout Layout { get; private set; }

    public Workbook(string path, TableSchema schema, SchemaSnapshot? snapshot = null, string? ifMatch = null,
        Relations? writeChecks = null)
        : this(path, schema, File.ReadAllBytes(path), snapshot, ifMatch)
    {
        this.writeChecks = writeChecks;
        SourceOpens.Add(1);
    }

    public static Workbook FromBytes(string path, TableSchema schema, byte[] bytes) => new(path, schema, bytes);

    private Workbook(string path, TableSchema schema, byte[] bytes, SchemaSnapshot? snapshot = null, string? ifMatch = null)
    {
        this.schema = schema;
        this.path = path;
        original = bytes;
        this.snapshot = snapshot ?? SchemaSnapshot.Empty;
        this.snapshot.CheckInput(path, bytes);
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

    public TableData Read(Relations? relations = null) => Data(ReadRows(relations: relations).ToArray());

    private TableData Data(DataRow[] rows) => new(schema, rows)
    {
        CatalogColumns = schema.Kind == null ? null :
            ColumnMap().ToDictionary(p => p.Key, p => "Data!" + XLHelper.GetColumnLetterFromNumber(p.Value))
    };

    public IEnumerable<DataRow> Rows(bool trackDefaults, Relations? relations = null) =>
        ReadRows(assembler: new ValueAssembler(schema.Layout, trackDefaults), relations: relations);

    public int Validate(ValidationErrors errors, Relations? relations = null, Action<TableData>? accept = null)
    {
        var rows = ReadRows(errors: errors, relations: relations);
        if (accept == null || errors.Items.Count != 0) return rows.Count();
        var values = rows.ToArray();
        if (errors.Items.Count == 0) accept(Data(values));
        return values.Length;
    }

    private void CheckLayout()
    {
        var diff = Layout.Compare(schema);
        if (diff.NeedsSync)
            throw new TableError("SYNC_REQUIRED", $"Run 'xlsx diff {schema.Name}' and specify the migration explicitly. " +
                $"Missing columns [{string.Join(",", diff.Missing.Select(f => f.Name))}], " +
                $"extra columns [{string.Join(",", diff.Extra.Select(f => f.Name))}], " +
                $"changed signatures [{string.Join(",", diff.Changed.Select(f => f.Before.Name))}]", path);
    }

    // Read just the primary key and roots used by the current relationships. Keep entire array
    // roots because an element's presence depends on all its physical cells, before defaults.
    public void ReadRelated(Relations relations, ValidationErrors? errors = null)
    {
        CheckLayout();
        var index = relations.Begin(schema.Name, path);
        if (index == null) return;
        var roots = schema.Columns.Where(c => index.Tracks(c.Field)).Select(c => Assignments.Root(c.Name)).ToHashSet();
        roots.Add(schema.Index);
        var layout = LayoutCompiler.Compile(schema.Fields.Where(f => f.Layout != ArrayLayout.Sheet && roots.Contains(f.Name))
            .ToArray(), schema.Index);
        var assembler = new ValueAssembler(layout);
        _ = ReadData(layout, assembler, null, errors, index).Count();
        foreach (var detail in schema.Details.Values)
        {
            if (errors?.Full == true) return;
            if (roots.Contains(detail.Field.Name))
                ReadDetailRows(detail, assembler, ColumnMap(), null, errors, null, index);
        }
    }

    private IEnumerable<DataRow> ReadRows(IReadOnlyDictionary<string, SourceColumn>? origins = null,
        ValidationErrors? errors = null, ValueAssembler? assembler = null, bool checkRules = true,
        Relations? relations = null)
    {
        CheckLayout();
        var checkCandidate = checkRules && writeChecks != null;
        if (checkCandidate) relations = writeChecks;
        var index = relations?.Begin(schema.Name, path);
        assembler ??= new ValueAssembler(schema.Layout);
        var data = ReadData(schema.Layout, assembler, origins, errors, index);
        var result = schema.Details.Count == 0 ? data : JoinDetails(data, assembler, origins, errors, index);
        if (!checkCandidate && (!checkRules || schema.Rules.Count == 0)) return result;
        var rows = result.ToArray();
        if (errors?.Full != true && schema.Rules.Count != 0) CheckTableRules(rows, assembler, origins, errors);
        if (checkCandidate && errors?.Full != true)
            foreach (var error in writeChecks!.Check())
                if (Report(error, errors)) break;
        return rows;
    }

    private void CheckTableRules(DataRow[] rows, ValueAssembler assembler, IReadOnlyDictionary<string, SourceColumn>? origins,
        ValidationErrors? errors)
    {
        var columns = ColumnMap();
        foreach (var rule in schema.Rules.Where(r => r.CanCheck(assembler.InvalidColumns)))
        foreach (var failure in rule.Check(rows, assembler.RowCount))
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

    private IEnumerable<DataRow> ReadData(WorkbookLayout layout, ValueAssembler assembler,
        IReadOnlyDictionary<string, SourceColumn>? origins, ValidationErrors? errors, RelationIndex? index)
    {
        var columns = ColumnMap();
        var spec = layout.Columns;
        var inputs = new CellInput[spec.Count];
        var physical = spec.Select(c => columns[c.Name]).ToArray();
        foreach (var row in DataRows(sheet))
        {
            var result = ReadValues(sheet, row, assembler, spec, inputs, physical, origins, errors, index);
            if (errors?.Full == true) yield break;
            if (result != null) yield return result;
        }
        var keys = assembler.Keys(schema.Index);
        if (index != null && keys.Count == assembler.RowCount) index.Keys = keys;
    }

    private DataRow? ReadValues(IXLWorksheet sourceSheet, int row, ValueAssembler assembler,
        IReadOnlyList<ColumnSchema> spec, CellInput[] inputs, int[] physical,
        IReadOnlyDictionary<string, SourceColumn>? origins, ValidationErrors? errors, RelationIndex? index = null)
    {
        for (int i = 0; i < spec.Count; i++)
        {
            var cell = sourceSheet.Cell(row, physical[i]);
            try { inputs[i] = new(CellText(cell, spec[i].Field.Scalar)); }
            catch (TableError ex) { inputs[i] = new(null, ex); }
        }
        return assembler.Read(row, inputs, (i, ex) =>
            Report(Locate(ex, sourceSheet.Cell(row, physical[i]), spec[i].Name, origins,
                inputs[i].Error == null ? inputs[i].Text ?? "" : null), errors), index == null && schema.Kind == null ? null : Observe,
            collectPartial: errors != null);

        void Observe(int i, object value)
        {
            var field = spec[i].Field;
            if (schema.Kind != null && value is string text) SourceText.CheckLiteral(schema, field.Name, text);
            if (index == null || !index.Tracks(field)) return;
            var (location, name) = Address(sourceSheet.Cell(row, physical[i]), field.Name, origins);
            index.Add(field, new(value, location, name, origins == null ? inputs[i].Text ?? "" : null), row);
        }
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
        var (location, name) = Address(cell, field, origins);
        return new(error.Code, error.Message, path, location, name, origins == null ? actual : null);
    }

    private static (string Location, string Name) Address(IXLCell cell, string field,
        IReadOnlyDictionary<string, SourceColumn>? origins)
    {
        if (origins == null) return (cell.Worksheet.Name + "!" + cell.Address, field);
        var row = cell.Address.RowNumber;
        if (!origins.TryGetValue(field, out var origin))
            return ($"{SourceSheet(cell.Worksheet.Name, origins)}!{row}:{row}", field);
        var column = XLHelper.GetColumnLetterFromNumber(origin.Column);
        return ($"{origin.Sheet}!{column}{row}", origin.Name);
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

    private XLCellValue MigrationValue(IXLCell cell, string name, Field? convertTo, bool recoverIntegerText = false)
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
            var sourceType = Layout.Bindings[name].Scalar;
            var text = CellText(cell, sourceType, convertTo.Scalar);
            // A renamed enclosing type changes the signature but not the stored leaf.
            if (sourceType != null && sourceType == convertTo.Scalar) return cell.Value;
            if (!string.IsNullOrEmpty(text))
                Scalars.CheckConversion(sourceType, convertTo, text, recoverIntegerText && cell.DataType == XLDataType.Text);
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
