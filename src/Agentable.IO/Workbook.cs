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
        book = new XLWorkbook(source);
        try
        {
            if (book.Worksheets.Count != 1 || book.Worksheet(1).Name != "Data")
                throw new TableError("SHEET", "工作簿只能含一个名为 Data 的工作表");
            sheet = book.Worksheet(1);
            Layout = WorkbookFormat.Inspect(book, sheet);
        }
        catch (TableError ex)
        {
            Dispose();
            throw new TableError(ex.Code, ex.Message, path, ex.Location, ex.Field);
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

    public TableData Read()
    {
        var diff = Layout.Compare(schema);
        if (diff.NeedsSync)
            throw new TableError("SYNC_REQUIRED", $"请先执行 xlsx diff {schema.Name} 并显式迁移，缺少 [{string.Join(",", diff.Missing)}]，多余 [{string.Join(",", diff.Extra)}]，签名变化 [{string.Join(",", diff.Changed)}]", path);

        var columns = ColumnMap();
        var unique = schema.Fields.Where(f => f.Unique || f.Name == schema.Index)
            .ToDictionary(f => f.Name, _ => new Dictionary<object, int>());
        List<DataRow> rows = [];
        foreach (var row in DataRows())
        {
            Dictionary<string, object> values = [];
            foreach (var field in schema.Fields)
            {
                var cell = sheet.Cell(row, columns[field.Name]);
                try
                {
                    var value = Scalars.Read(field, CellText(cell, field.Type));
                    if (field.Name == schema.Index && value is string key && string.IsNullOrWhiteSpace(key))
                        throw new TableError("REQUIRED", "主键不能为空白");
                    if (unique.TryGetValue(field.Name, out var seen) && !seen.TryAdd(value, row))
                        throw new TableError("DUPLICATE", $"{field.Name} 的值 {value} 与第 {seen[value]} 行重复");
                    values.Add(field.Name, value);
                }
                catch (TableError ex)
                {
                    throw new TableError(ex.Code, ex.Message, path, "Data!" + cell.Address, field.Name);
                }
            }
            rows.Add(new(row, values));
        }
        return new(schema, rows);
    }

    private Dictionary<string, int> ColumnMap() =>
        Layout.Headers.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i + 1);

    private int[] DataRows() => sheet.RowsUsed(XLCellsUsedOptions.Contents)
        .Select(r => r.RowNumber()).Where(n => n > 1).ToArray();

    private static string? CellText(IXLCell cell, ScalarType type)
    {
        if (cell.HasFormula) throw new TableError("FORMULA", "不允许公式");
        if (cell.Value.IsBlank) return null;
        if (cell.Value.IsNumber && type is ScalarType.Long or ScalarType.ULong &&
            Math.Abs(cell.GetDouble()) >= 1_000_000_000_000_000d)
            throw new TableError("PRECISION", "超过 15 位的整数必须从原始值以文本格式录入");
        return cell.DataType switch
        {
            XLDataType.Boolean => Scalars.Text(cell.GetBoolean()),
            XLDataType.Number => Scalars.Text(cell.GetDouble()),
            XLDataType.Text => cell.GetString(),
            _ => throw new TableError("CELL_TYPE", $"不支持的单元格类型 {cell.DataType}")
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

    public MigrationPlan Migrate(Migration request)
    {
        var plan = Layout.Plan(schema, request);
        var columns = ColumnMap();
        var fields = plan.Order.Select(schema.GetField).ToArray();
        int width = Math.Max(columns.Count, fields.Length);

        foreach (var row in DataRows())
        {
            var values = new XLCellValue[fields.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                if (!plan.SourceByTarget.TryGetValue(field.Name, out var from))
                {
                    values[i] = AsCell(field, request.Fill.GetValueOrDefault(field.Name));
                    continue;
                }
                var cell = sheet.Cell(row, columns[from]);
                if (cell.HasFormula)
                    throw new TableError("FORMULA", "不允许公式", path, "Data!" + cell.Address, from);
                if (request.Convert.Contains(field.Name))
                {
                    try
                    {
                        var text = CellText(cell, Layout.Bindings[from].Type);
                        values[i] = AsCell(field, text);
                    }
                    catch (TableError ex)
                    {
                        throw new TableError(ex.Code, ex.Message, path, "Data!" + cell.Address, from);
                    }
                }
                else values[i] = cell.Value;
            }
            if (values.All(v => v.IsBlank || v.IsText && v.GetText().Length == 0))
                throw new TableError("EMPTY_ROW", $"迁移会清空第 {row} 行", path);
            for (int i = 0; i < width; i++)
                SetLiteral(sheet.Cell(row, i + 1), i < fields.Length ? values[i] : default);
        }

        sheet.Range(1, 1, 1, width).Clear(XLClearOptions.All);
        WorkbookFormat.Apply(book, sheet, schema, plan.Order);
        Layout = WorkbookFormat.Inspect(book, sheet);
        Read();
        return plan;
    }

    public void WriteRow(int? row, IReadOnlyDictionary<string, string> values)
    {
        var columns = ColumnMap();
        int number = row ?? (sheet.LastRowUsed(XLCellsUsedOptions.Contents)!.RowNumber() + 1);
        if (row == null && !values.ContainsKey(schema.Index))
            throw new TableError("REQUIRED", $"缺少主键 {schema.Index}", path);
        if (row != null && values.ContainsKey(schema.Index))
            throw new TableError("IMMUTABLE_KEY", "不允许使用 update 修改主键", path);
        foreach (var (name, text) in values)
        {
            var field = schema.GetField(name);
            SetLiteral(sheet.Cell(number, columns[name]), AsCell(field, text));
        }
        if (row == null && sheet.Row(number).IsEmpty(XLCellsUsedOptions.Contents))
            throw new TableError("REQUIRED", "禁止添加空记录", path);
        WorkbookFormat.UpdateFilter(sheet, columns.Count);
    }

    public void DeleteRow(int row)
    {
        sheet.Row(row).Delete();
        WorkbookFormat.UpdateFilter(sheet, Layout.Headers.Length);
    }

    public string Save(string backupDirectory)
    {
        var before = Read();
        using var buffer = new MemoryStream();
        book.SaveAs(buffer);
        var bytes = buffer.ToArray();
        using var check = new Workbook(path, schema, bytes);
        var after = check.Read();
        if (before.Rows.Count != after.Rows.Count ||
            before.Rows.Zip(after.Rows).Any(pair => !pair.First.Values.SequenceEqual(pair.Second.Values)))
            throw new TableError("ROUNDTRIP", "保存后数据发生变化，已取消写入", path);
        return SafeFiles.ReplaceWorkbook(path, original, bytes, backupDirectory);
    }

    public void Dispose()
    {
        book.Dispose();
        source.Dispose();
    }
}
