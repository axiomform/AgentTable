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

public enum ScalarType { Bool, Int, UInt, Long, ULong, Float, Double, String }

public sealed record Field(int No, string Name, ScalarType Type, string? Comment = null,
    string? Default = null, string? Min = null, string? Max = null,
    int? MinLength = null, int? MaxLength = null, bool Unique = false)
{
    public string TypeName => Type.ToString().ToLowerInvariant();
    public string JsonName => Regex.Replace(Name, "_([a-z])", m => m.Groups[1].Value.ToUpperInvariant());
}

public sealed record Reserved(int No, string Name);

public sealed record TableSchema(string Name, string Index, IReadOnlyList<Field> Fields,
    IReadOnlyList<Reserved> Reserved, string? Comment = null)
{
    public Field Key => GetField(Index);

    public Field GetField(string name) => Fields.FirstOrDefault(f => f.Name == name)
        ?? throw new TableError("UNKNOWN_FIELD", $"表 {Name} 没有字段 {name}", field: name);

    public void Validate()
    {
        Names.CheckTable(Name);
        if (Fields.Count is 0 or > 16384)
            throw new TableError("SCHEMA_SIZE", "字段数必须在 1 到 16384 之间");

        HashSet<int> numbers = [];
        HashSet<string> names = [];
        foreach (var (no, name) in Fields.Select(f => (f.No, f.Name))
                     .Concat(Reserved.Select(r => (r.No, r.Name))))
        {
            if (no is < 1 or > 536870911 or (>= 19000 and <= 19999) || !numbers.Add(no))
                throw new TableError("FIELD_NUMBER", $"字段编号 {no} 非法、重复或已保留", field: name);
            Names.CheckField(name);
            if (!names.Add(name))
                throw new TableError("FIELD_NAME", $"重复或保留的字段名 {name}", field: name);
        }
        if (Key.Type is not (ScalarType.Int or ScalarType.UInt or ScalarType.Long or ScalarType.ULong or ScalarType.String)
            || Key.Default != null)
            throw new TableError("INVALID_INDEX", "主键必须是无默认值的整数或字符串字段", field: Index);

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
            throw new TableError("TABLE_NAME", $"表名应为 PascalCase 且能用作文件名，收到 {name}");
    }

    public static void CheckField(string name)
    {
        if (name.Length > 100 || !Regex.IsMatch(name, @"\A[a-z][a-z0-9]*(_[a-z][a-z0-9]*)*\z"))
            throw new TableError("FIELD_NAME", $"字段名应为小写 snake_case，收到 {name}", field: name);
    }
}
