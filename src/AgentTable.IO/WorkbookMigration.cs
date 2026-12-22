using AgentTable.Core;
using ClosedXML.Excel;

namespace AgentTable.IO;

public sealed record PreparedMigration(MigrationPlan Plan, MigrationImpact Impact, byte[] Bytes, DataRow[] Rows);

public sealed partial class Workbook
{
    public MigrationResult Migrate(Migration request, string backupDirectory, bool dryRun)
    {
        // With the target XML already on disk, sync can recover a complete integer
        // literal stored as Excel text. V5 has the original schema and checks the
        // effective source value before converting even a text-backed number.
        var candidate = BuildMigration(request, null, recoverIntegerText: true);
        return new(candidate.Plan, candidate.Impact, Revision, Publish(candidate.Bytes, backupDirectory, dryRun));
    }

    public PreparedMigration PrepareMigration(Migration request, Relations relations) =>
        BuildMigration(request, relations, recoverIntegerText: false);

    private PreparedMigration BuildMigration(Migration request, Relations? relations, bool recoverIntegerText)
    {
        if (request.Convert.Concat(request.Fill.Keys).Concat(request.Rename.Keys).Concat(request.Rename.Values)
            .Concat(request.Drop).FirstOrDefault(schema.IsEvidence) is { } evidence)
            throw new TableError("TRANSLATION_EVIDENCE", "Cannot migrate translation evidence directly", path, field: evidence);
        if (schema.Kind != null && request.Rekey)
            throw new TableError("LOCALIZATION_SCHEMA", "Cannot rekey a catalog", path);
        if (request.Relayout.Length != 0)
            return MoveArrays(ArrayRelayout.Prepare(Layout, schema, request), relations);
        var plan = Layout.Plan(schema, request);
        request = plan.Operations;
        var beforeOrder = Layout.Headers;
        var columns = ColumnMap();
        var origins = plan.SourceByTarget.ToDictionary(p => p.Key, p => new SourceColumn(p.Value, columns[p.Value]));
        var conversions = request.Convert.ToHashSet();
        var added = plan.Order.Except(origins.Keys).ToArray();
        var dropped = beforeOrder.Intersect(request.Drop).ToArray();
        var fills = added.ToDictionary(name => name, name => AsCell(schema.ByName[name].Field, request.Fill.GetValueOrDefault(name)));
        var previousKey = Layout.Bindings.Values.SingleOrDefault(b => b.IsKey);
        // A rekey explicitly preserves the owner relationship by source row, even when keys swap.
        var remap = book.Worksheets.Count > 1 && (request.Rekey || conversions.Contains(schema.Index));
        Dictionary<object, object> keys = [];
        Dictionary<string, int> detailRows = [];
        int count = 0;
        long removed = 0, converted = 0, filled = 0;
        var sourceGroups = beforeOrder.GroupBy(DetailSchema.Sheet);
        var destinations = plan.Order.ToLookup(DetailSchema.Sheet);
        var claimed = new HashSet<string>();
        foreach (var group in sourceGroups)
        {
            var sourceName = group.Key;
            var sourceSheet = book.Worksheet(sourceName);
            var data = sourceName == "Data";
            var mapped = origins.Where(p => p.Value.Sheet == sourceName)
                .Select(p => DetailSchema.Sheet(p.Key)).Distinct().ToArray();
            if (mapped.Length > 1) throw Conflict($"Cannot split worksheet {sourceName} across multiple worksheets");
            var targetName = mapped.SingleOrDefault() ?? sourceName;
            var rows = DataRows(sourceSheet);
            if (data) count = rows.Length;
            else detailRows.Add(sourceName, rows.Length);
            var fields = destinations[targetName].Select(name => schema.ByName[name].Field).ToArray();
            if (!claimed.Add(targetName)) throw Conflict($"Multiple worksheets target {targetName}");
            if (fields.Length == 0)
            {
                var binding = Layout.Bindings[group.First()];
                var rootNo = int.Parse(binding.NumberPath.Split('[')[0], System.Globalization.CultureInfo.InvariantCulture);
                if (!schema.Reserved.Contains(new Reserved(rootNo, sourceName)))
                    throw Conflict($"Reserve array {sourceName} and number {rootNo} to remove its worksheet");
            }

            var offset = data ? 0 : 2;
            int width = Math.Max(group.Count(), fields.Length);
            var values = new XLCellValue[fields.Length];
            var drops = group.Intersect(dropped).ToArray();
            var slots = ArraySlots(group, fields, columns);
            var targetKeyColumn = Array.FindIndex(fields, f => f.Name == schema.Index) + 1;
            foreach (var row in rows)
            {
                foreach (var name in drops)
                    if (!IsEmpty(MigrationValue(sourceSheet.Cell(row, columns[name]), name, null))) removed++;
                if (!data)
                {
                    MigrationValue(sourceSheet.Cell(row, 1), sourceName + "[].owner_key", null);
                    MigrationValue(sourceSheet.Cell(row, 2), sourceName + "[].position", null);
                }
                if (fields.Length == 0) continue;
                var oldKey = remap ? ReadPreviousKey(sourceSheet, row, data ? columns[previousKey!.Name] : 1, previousKey!) : null;
                for (int i = 0; i < fields.Length; i++)
                {
                    var field = fields[i];
                    if (origins.TryGetValue(field.Name, out var from))
                    {
                        var convert = conversions.Contains(field.Name);
                        values[i] = MigrationValue(sourceSheet.Cell(row, from.Column), from.Name, convert ? field : null,
                            recoverIntegerText);
                        if (convert && !IsEmpty(values[i])) converted++;
                    }
                    else
                    {
                        values[i] = fills[field.Name];
                    }
                }
                foreach (var slot in slots)
                {
                    var present = slot.Source.Any(index => !IsEmpty(sourceSheet.Cell(row, index).Value));
                    if (!present)
                    {
                        // Filling a new member must not create an element in an unused slot.
                        foreach (var i in slot.Target)
                            if (!origins.ContainsKey(fields[i].Name)) values[i] = default;
                    }
                    else if (slot.Target.All(i => IsEmpty(values[i])))
                        throw new TableError("EMPTY_ELEMENT", "Removing the last populated member would erase an array element",
                            path, $"{sourceName}!{row}:{row}", slot.Name);
                }
                for (int i = 0; i < fields.Length; i++)
                    if (!origins.ContainsKey(fields[i].Name) && !IsEmpty(values[i])) filled++;
                if (data && values.All(IsEmpty))
                    throw new TableError("EMPTY_ROW", $"The migration would leave row {row} empty", path);
                for (int i = 0; i < width; i++)
                    SetLiteral(sourceSheet.Cell(row, i + 1 + offset), i < fields.Length ? values[i] : default);

                if (oldKey != null && data)
                {
                    var cell = sourceSheet.Cell(row, targetKeyColumn);
                    try
                    {
                        var key = Scalars.Read(schema.Key, CellText(cell, schema.Key.Scalar));
                        if (!keys.TryAdd(oldKey, key)) throw Conflict($"Duplicate source key '{oldKey}'");
                    }
                    catch (TableError ex) { throw Locate(ex, cell, schema.Index, origins); }
                }
                else if (oldKey != null)
                {
                    if (!keys.TryGetValue(oldKey, out var newKey))
                        throw new TableError("ORPHAN", $"No source row with key '{oldKey}'", path, $"{sourceName}!A{row}", "owner_key");
                    SetLiteral(sourceSheet.Cell(row, 1), AsCell(schema.Key, Scalars.Text(newKey)));
                    converted++;
                }
            }
            if (fields.Length == 0) sourceSheet.Delete();
            else
            {
                sourceSheet.Range(1, 1, 1, width + offset).Clear(XLClearOptions.All);
                if (sourceName != targetName) sourceSheet.Name = targetName;
            }
        }
        WorkbookFormat.Apply(book, schema, plan.Order);
        Layout = WorkbookFormat.Inspect(book, schema);
        var assembler = new ValueAssembler(schema.Layout, trackDefaults: relations != null);
        var candidate = ReadRows(origins, assembler: assembler, relations: relations).ToArray();
        var bytes = SerializeVerified(candidate, origins);
        var impact = new MigrationImpact(count, beforeOrder, plan.Order, added, dropped,
            removed, converted, filled, assembler.DefaultedCells, detailRows);
        return new(plan, impact, bytes, candidate);

        TableError Conflict(string reason) => new("MIGRATION", reason, path);
    }

    private sealed record ArraySlot(string Name, int[] Source, int[] Target);

    // Pair only retained indexed struct elements by confirmed number path. A detail
    // element has an explicit owner/position and does not depend on its member cells.
    private ArraySlot[] ArraySlots(IEnumerable<string> sourceNames, Field[] fields, Dictionary<string, int> columns)
    {
        if (Layout.Bindings.Count == 0) return [];
        var old = sourceNames.SelectMany(name => Slots(Layout.Bindings[name], columns[name])).ToLookup(s => s.Path);
        return fields.SelectMany((field, i) => Slots(schema.ByName[field.Name].Binding, i))
            .GroupBy(s => s.Path).Where(g => old.Contains(g.Key))
            // Mask absent inner members before checking if an outer element disappeared.
            .OrderByDescending(g => g.Key.Length)
            .Select(g => new ArraySlot(old[g.Key].First().Name, old[g.Key].Select(s => s.Column).ToArray(),
                g.Select(s => s.Column).ToArray())).ToArray();

        static IEnumerable<(string Path, string Name, int Column)> Slots(ColumnBinding column, int physical)
        {
            var numbers = column.NumberPath;
            var offset = 0;
            for (int i = 0; i < numbers.Length - 1; i++)
            {
                if (numbers[i] != ']') continue;
                offset = column.Name.IndexOf(']', offset) + 1;
                if (numbers[i - 1] != '[') yield return (numbers[..(i + 1)], column.Name[..offset], physical);
            }
        }
    }

    private object ReadPreviousKey(IXLWorksheet sourceSheet, int row, int column, ColumnBinding binding)
    {
        var cell = sourceSheet.Cell(row, column);
        var name = sourceSheet.Name == "Data" ? binding.Name : "owner_key";
        var previous = new Field(binding.No, name, new ScalarFieldType(binding.Scalar!.Value));
        try { return Scalars.Read(previous, CellText(cell, previous.Scalar, schema.Key.Scalar)); }
        catch (TableError ex) { throw Locate(ex, cell, name, null); }
    }
}
