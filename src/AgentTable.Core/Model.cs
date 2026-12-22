using System.Text.RegularExpressions;

namespace AgentTable.Core;

public sealed class TableError(string code, string message, string? file = null,
    string? location = null, string? field = null, string? actual = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? File { get; } = file;
    public string? Location { get; } = location;
    public string? Field { get; } = field;
    public string? Actual { get; } = actual;
}

public sealed class ValidationErrors
{
    private readonly List<TableError> errors = [];
    private readonly int limit;

    public ValidationErrors(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        this.limit = limit;
    }

    public IReadOnlyList<TableError> Items => errors;
    public bool Full => errors.Count >= limit;

    public void Add(TableError error)
    {
        if (!Full) errors.Add(error);
    }
}

public enum ScalarType { Bool, Int, UInt, Long, ULong, Float, Double, String }
public enum ArrayLayout { Columns, Sheet }
public enum FieldPresence { Required, Optional }

public abstract record FieldType(string Name);
public sealed record ScalarFieldType(ScalarType Kind) : FieldType(Kind.ToString().ToLowerInvariant());
public sealed record ArrayFieldType(FieldType Element) : FieldType(Element.Name + "[]");
public abstract record NamedType(string Name, IReadOnlyList<Reserved> Reserved, string? Comment, bool Shared)
    : FieldType(Name);

public sealed record StructSchema(string Name, IReadOnlyList<Field> Fields, IReadOnlyList<Reserved> Reserved,
    string? Comment, bool Shared) : NamedType(Name, Reserved, Comment, Shared);

public sealed record EnumValue(int No, string Name, string? Comment);

public sealed record EnumSchema(string Name, IReadOnlyList<EnumValue> Values, IReadOnlyList<Reserved> Reserved,
    string? Comment, bool Shared) : NamedType(Name, Reserved, Comment, Shared)
{
    private readonly HashSet<string> symbols = Values.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);

    public bool Contains(string symbol) => symbols.Contains(symbol);

    public void Validate()
    {
        if (Values.Count == 0 || Values[0].No != 0)
            throw new TableError("ENUM_ZERO", $"The first value of {Name} must have number zero");
        HashSet<int> numbers = [];
        HashSet<string> names = [];
        foreach (var (no, name) in Values.Select(v => (v.No, v.Name)).Concat(Reserved.Select(r => (r.No, r.Name))))
        {
            if (!numbers.Add(no) || !names.Add(name))
                throw new TableError("ENUM_DUPLICATE", $"Duplicate or reserved number or name {no}, {name} in {Name}");
            if (name.Length > 100 || !Regex.IsMatch(name, @"\A[A-Z][A-Z0-9]*(_[A-Z][A-Z0-9]*)*\z"))
                throw new TableError("ENUM_NAME", $"Enum value '{name}' must use uppercase snake case");
        }
    }
}

public sealed record Field(int No, string Name, FieldType Type, string? Comment = null,
    string? Default = null, string? Min = null, string? Max = null,
    int? MinLength = null, int? MaxLength = null, bool Unique = false,
    int? MinItems = null, int? MaxItems = null, ArrayLayout? Layout = null,
    IReadOnlyList<string>? Targets = null, FieldPresence Presence = FieldPresence.Required,
    string? Pattern = null, bool UniqueItems = false, MemberPaths? UniqueBy = null, FieldReference? Ref = null,
    int? SourceMaxLength = null)
{
    internal Regex? Matcher { get; } = Pattern == null ? null : Scalars.CompilePattern(Pattern, Name);
    public string TypeName => Type.Name;
    public FieldType ElementType => Type is ArrayFieldType array ? array.Element : Type;
    public ScalarType? Scalar => (Type as ScalarFieldType)?.Kind;
    public string JsonName { get; } = Regex.Replace(Name, "_([a-z])", m => m.Groups[1].Value.ToUpperInvariant());

    public static bool IsValidNumber(int number) => number is >= 1 and <= 536870911 and not (>= 19000 and <= 19999);
    public static bool IsKeyType(ScalarType? type) =>
        type is ScalarType.Int or ScalarType.UInt or ScalarType.Long or ScalarType.ULong or ScalarType.String;

    public bool CheckItems => UniqueItems || UniqueBy != null;
    public Field AsElement() => this with
    {
        Type = ElementType, MinItems = null, MaxItems = null, Layout = null, UniqueItems = false, UniqueBy = null
    };
}

public sealed record Reserved(int No, string Name);

public sealed class TableSchema
{
    public string Name { get; }
    public string Index { get; }
    public string? Kind { get; }
    public string? Locale { get; }
    public string? Display { get; }
    public bool IsSource => Kind == "localizationSource";
    public bool IsTranslation => Kind == "localizationTranslation";
    public bool IsEvidence(string name) => IsTranslation && name is "source_revision" or "confirmation";
    public IReadOnlyList<Field> Fields { get; }
    public IReadOnlyList<Reserved> Reserved { get; }
    public IReadOnlyList<NamedType> LocalTypes { get; }
    public IReadOnlyList<TableRule> Rules { get; }
    public IReadOnlySet<string> ReferencedTables { get; }
    public string? Comment { get; }
    public IReadOnlyList<string>? Targets { get; }
    public Field Key => GetField(Index);
    public WorkbookLayout Layout { get; }
    public IReadOnlyDictionary<string, DetailSchema> Details { get; }
    public IReadOnlyList<ColumnSchema> Columns { get; }
    public IReadOnlyDictionary<string, ColumnSchema> ByName { get; }

    public Field GetField(string name) => Fields.FirstOrDefault(f => f.Name == name)
        ?? throw new TableError("UNKNOWN_FIELD", $"Table {Name} has no field named {name}", field: name);

    public TableSchema(string name, string index, IReadOnlyList<Field> fields, IReadOnlyList<Reserved> reserved,
        IReadOnlyList<NamedType> localTypes, string? comment = null, IReadOnlyList<string>? targets = null,
        IReadOnlyList<TableRule>? rules = null, string? kind = null, string? locale = null, string? display = null)
    {
        (Name, Index, Fields, Reserved, LocalTypes, Comment) = (name, index, fields, reserved, localTypes, comment);
        Targets = targets;
        (Kind, Locale, Display) = (kind, locale, display);
        Rules = rules ?? [];
        Names.CheckTable(Name);
        CatalogSchema.CheckShape(this);
        ValidateFields(Fields, Reserved, true);
        if (!Field.IsKeyType(Key.Scalar) || Key.Default != null || Key.Presence != FieldPresence.Required)
            throw new TableError("INVALID_INDEX", "The primary key must be a required integer or string without a default value", field: Index);
        Layout = LayoutCompiler.Compile(Fields.Where(f => f.Layout != ArrayLayout.Sheet).ToArray(), Index);
        Details = Fields.Where(f => f.Layout == ArrayLayout.Sheet).ToDictionary(f => f.Name, f => new DetailSchema(f));
        Columns = Layout.Columns.Concat(Details.Values.SelectMany(d => d.Columns)).ToArray();
        ByName = Columns.ToDictionary(c => c.Name);
        ReferencedTables = Columns.Where(c => c.Field.Ref != null).Select(c => c.Field.Ref!.Table).ToHashSet();
    }

    public static void ValidateFields(IReadOnlyList<Field> fields, IReadOnlyList<Reserved> reserved, bool table)
    {
        if (fields.Count == 0)
            throw new TableError("SCHEMA_SIZE", "A table or struct must contain at least one field");

        HashSet<int> numbers = [];
        HashSet<string> names = [];
        foreach (var (no, name) in fields.Select(f => (f.No, f.Name))
                     .Concat(reserved.Select(r => (r.No, r.Name))))
        {
            if (!Field.IsValidNumber(no) || !numbers.Add(no))
                throw new TableError("FIELD_NUMBER", $"Field number {no} is invalid, duplicated, or reserved", field: name);
            Names.CheckField(name);
            if (!names.Add(name))
                throw new TableError("FIELD_NAME", $"Duplicate or reserved field name '{name}'", field: name);
        }
        foreach (var field in fields)
        {
            void Reject(string reason) => throw new TableError("CONSTRAINT", $"Invalid constraint on {field.Name} ({reason})",
                field: field.Name);
            if (field.SourceMaxLength != null && (field.Ref == null || field.SourceMaxLength is < 1 or > 32767))
                throw new TableError("LOCALIZATION_SCHEMA", "sourceMaxLength requires a source reference and a bound from 1 to 32767", field: field.Name);
            if (field.Presence == FieldPresence.Optional && (field.Default != null || field.Type is StructSchema or ArrayFieldType))
                Reject("optional applies only to scalar or enum fields without a default");
            if (field.Unique && (!table || field.Type is ArrayFieldType or StructSchema))
                Reject("unique applies only to top-level scalar or enum fields");
            if (field.Pattern != null && field.ElementType is not ScalarFieldType { Kind: ScalarType.String })
                Reject("pattern applies only to strings");
            if (field.UniqueItems && field.Type is not ArrayFieldType { Element: ScalarFieldType or EnumSchema })
                Reject("uniqueItems applies only to scalar or enum arrays");
            if (field.UniqueBy != null && field.Type is not ArrayFieldType { Element: StructSchema })
                Reject("uniqueBy applies only to struct arrays");
            if (field.Type is ArrayFieldType)
            {
                if (field.Default != null) Reject("arrays do not have a default literal");
                if (field.MaxItems <= 0 || field.MinItems < 0 || field.MinItems > field.MaxItems)
                    Reject("expected a positive capacity and 0 <= minItems <= maxItems");
                if (field.Layout == ArrayLayout.Sheet)
                {
                    if (!table) Reject("only top-level arrays can use a separate worksheet");
                    if (field.Name.Length > 31 || field.Name is "data" or "history")
                        Reject("invalid array worksheet name");
                    if (field.MinItems > DetailSchema.MaxRows || field.MaxItems > DetailSchema.MaxRows)
                        Reject("array bounds exceed the worksheet row limit");
                    if (field.ElementType is StructSchema type && type.Fields.Any(f => f.Name is "owner_key" or "position"))
                        Reject("owner_key and position are reserved on array worksheets");
                }
                else if (field.MaxItems == null) Reject("column arrays require maxItems");
            }
            else if (field.MinItems != null || field.MaxItems != null || field.Layout != null)
                Reject("layout, minItems and maxItems apply only to arrays");
            if (field.ElementType is StructSchema)
            {
                if (field.Default != null || field.Min != null || field.Max != null ||
                    field.MinLength != null || field.MaxLength != null)
                    Reject("apply scalar constraints to struct members");
            }
            else Scalars.ValidateConstraints(field.AsElement());
        }
    }
}

public sealed record DataRow(int SourceRow, IReadOnlyDictionary<string, object> Values, IReadOnlyList<string>? Defaulted = null);
public sealed record TableData(TableSchema Schema, IReadOnlyList<DataRow> Rows)
{
    public IReadOnlyDictionary<string, string>? CatalogColumns { get; init; }
    public string Location(int row, string field) => CatalogColumns![field] + row;
}

public static class Names
{
    public static void CheckTable(string name)
    {
        if (!Regex.IsMatch(name, @"\A[A-Z][A-Za-z0-9]{0,99}\z")
            || Regex.IsMatch(name, @"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new TableError("TABLE_NAME", $"Table name '{name}' must use PascalCase and be a valid file name");
    }

    public static void CheckField(string name)
    {
        if (name.Length > 100 || !Regex.IsMatch(name, @"\A[a-z][a-z0-9]*(_[a-z][a-z0-9]*)*\z"))
            throw new TableError("FIELD_NAME", $"Field name '{name}' must use lowercase snake_case", field: name);
    }
}
