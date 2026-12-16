using System.Text.RegularExpressions;

namespace Agentable.Core;

public sealed class TableError(string code, string message, string? file = null,
    string? location = null, string? field = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? File { get; } = file;
    public string? Location { get; } = location;
    public string? Field { get; } = field;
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

public sealed record Field(int No, string Name, ScalarType Type, string? Comment = null,
    string? Default = null, string? Min = null, string? Max = null,
    int? MinLength = null, int? MaxLength = null, bool Unique = false)
{
    public string TypeName => Type.ToString().ToLowerInvariant();
    public string JsonName => Regex.Replace(Name, "_([a-z])", m => m.Groups[1].Value.ToUpperInvariant());

    public static bool IsValidNumber(int number) => number is >= 1 and <= 536870911 and not (>= 19000 and <= 19999);
    public static bool IsKeyType(ScalarType type) =>
        type is ScalarType.Int or ScalarType.UInt or ScalarType.Long or ScalarType.ULong or ScalarType.String;
}

public sealed record Reserved(int No, string Name);

public sealed record TableSchema(string Name, string Index, IReadOnlyList<Field> Fields,
    IReadOnlyList<Reserved> Reserved, string? Comment = null)
{
    public Field Key => GetField(Index);

    public Field GetField(string name) => Fields.FirstOrDefault(f => f.Name == name)
        ?? throw new TableError("UNKNOWN_FIELD", $"Table {Name} has no field named {name}", field: name);

    public void Validate()
    {
        Names.CheckTable(Name);
        if (Fields.Count is 0 or > 16384)
            throw new TableError("SCHEMA_SIZE", "A table must contain between 1 and 16384 fields");

        HashSet<int> numbers = [];
        HashSet<string> names = [];
        foreach (var (no, name) in Fields.Select(f => (f.No, f.Name))
                     .Concat(Reserved.Select(r => (r.No, r.Name))))
        {
            if (!Field.IsValidNumber(no) || !numbers.Add(no))
                throw new TableError("FIELD_NUMBER", $"Field number {no} is invalid, duplicated, or reserved", field: name);
            Names.CheckField(name);
            if (!names.Add(name))
                throw new TableError("FIELD_NAME", $"Duplicate or reserved field name '{name}'", field: name);
        }
        if (!Field.IsKeyType(Key.Type) || Key.Default != null)
            throw new TableError("INVALID_INDEX", "The primary key must be an integer or string field without a default value", field: Index);

        foreach (var field in Fields)
            Scalars.ValidateConstraints(field);
    }
}

public sealed record DataRow(int SourceRow, IReadOnlyDictionary<string, object> Values);
public sealed record TableData(TableSchema Schema, IReadOnlyList<DataRow> Rows);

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
