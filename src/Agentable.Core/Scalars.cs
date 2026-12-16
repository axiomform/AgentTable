using System.Globalization;

namespace Agentable.Core;

public static class Scalars
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static ScalarType TypeOf(string name) => name switch
    {
        "bool" => ScalarType.Bool,
        "int" => ScalarType.Int,
        "uint" => ScalarType.UInt,
        "long" => ScalarType.Long,
        "ulong" => ScalarType.ULong,
        "float" => ScalarType.Float,
        "double" => ScalarType.Double,
        "string" => ScalarType.String,
        _ => throw new TableError("UNKNOWN_TYPE", $"不支持的标量类型 {name}")
    };

    public static string Text(object value) => value switch
    {
        float f => f.ToString("R", Invariant),
        double d => d.ToString("R", Invariant),
        bool b => b ? "true" : "false",
        _ => Convert.ToString(value, Invariant)!
    };

    public static object Parse(Field field, string text)
    {
        const NumberStyles integer = NumberStyles.AllowLeadingSign;
        const NumberStyles real = integer | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        return field.Type switch
        {
            ScalarType.String when text.Length <= 32767 => text,
            ScalarType.Bool when text.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
            ScalarType.Bool when text.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
            ScalarType.Int when int.TryParse(text, integer, Invariant, out var i) => i,
            ScalarType.UInt when uint.TryParse(text, integer, Invariant, out var u) => u,
            ScalarType.Long when long.TryParse(text, integer, Invariant, out var l) => l,
            ScalarType.ULong when ulong.TryParse(text, integer, Invariant, out var ul) => ul,
            ScalarType.Float when float.TryParse(text, real, Invariant, out var f) && float.IsFinite(f) => f,
            ScalarType.Double when double.TryParse(text, real, Invariant, out var d) && double.IsFinite(d) => d,
            _ => throw new TableError("TYPE_MISMATCH", $"{field.Name} 的值「{text}」无法表示为 {field.TypeName}", field: field.Name)
        };
    }

    public static void ValidateConstraints(Field field)
    {
        if (field.Type is ScalarType.String or ScalarType.Bool && (field.Min != null || field.Max != null))
            throw Invalid("min/max 仅适用于数值");
        if (field.Type != ScalarType.String && (field.MinLength != null || field.MaxLength != null))
            throw Invalid("minLength/maxLength 仅适用于字符串");
        if (field.MinLength < 0 || field.MaxLength < 0 || field.MinLength > field.MaxLength)
            throw Invalid("字符串长度范围无效");

        var min = field.Min == null ? null : (IComparable)Parse(field, field.Min);
        var max = field.Max == null ? null : Parse(field, field.Max);
        if (max != null && min?.CompareTo(max) > 0)
            throw Invalid("min 大于 max");
        if (field.Default != null)
            Read(field, null);

        TableError Invalid(string message) => new("CONSTRAINT", $"{field.Name} 的{message}", field: field.Name);
    }

    public static object Read(Field field, string? cell)
    {
        var value = Parse(field, string.IsNullOrEmpty(cell)
            ? field.Default ?? throw new TableError("REQUIRED", $"缺少必填字段 {field.Name}", field: field.Name)
            : cell);
        if (value is string s && (s.Length < field.MinLength || s.Length > field.MaxLength))
            throw new TableError("LENGTH", $"{field.Name} 字符串长度 {s.Length} 超出限制", field: field.Name);
        if ((field.Min != null && ((IComparable)value).CompareTo(Parse(field, field.Min)) < 0)
            || (field.Max != null && ((IComparable)value).CompareTo(Parse(field, field.Max)) > 0))
            throw new TableError("RANGE", $"{field.Name} 的值 {cell ?? field.Default} 超出范围 [{field.Min}, {field.Max}]", field: field.Name);
        return value;
    }
}
