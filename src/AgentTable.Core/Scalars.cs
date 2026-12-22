using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace AgentTable.Core;

public static class Scalars
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static Regex CompilePattern(string pattern, string name)
    {
        try
        {
            const RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
            var timeout = TimeSpan.FromMilliseconds(250);
            // Parse the unwrapped expression too so unmatched parentheses cannot escape the anchors.
            _ = new Regex(pattern, options, timeout);
            return new Regex(@"\A(?:" + pattern + @")\z", options, timeout);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new TableError("CONSTRAINT", $"Invalid pattern for {name}: {ex.Message}", field: name);
        }
    }

    public static ScalarType? TypeOf(string name) => name switch
    {
        "bool" => ScalarType.Bool,
        "int" => ScalarType.Int,
        "uint" => ScalarType.UInt,
        "long" => ScalarType.Long,
        "ulong" => ScalarType.ULong,
        "float" => ScalarType.Float,
        "double" => ScalarType.Double,
        "string" => ScalarType.String,
        _ => null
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
        if (field.Type is EnumSchema enumeration)
        {
            if (enumeration.Contains(text)) return text;
            throw new TableError("ENUM_VALUE", $"'{text}' is not a declared {enumeration.Name} value", field: field.Name);
        }
        return field.Scalar switch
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
            _ => throw new TableError("TYPE_MISMATCH", $"Value '{text}' for field {field.Name} cannot be parsed as {field.TypeName}", field: field.Name)
        };
    }

    // Check before writing the new value. Reopening the workbook only detects losses
    // during serialization, after the original integer or text may already be gone.
    public static void CheckConversion(ScalarType? source, Field target, string text, bool useExactIntegerText = false)
    {
        var value = Parse(target, text);
        var loss = source switch
        {
            ScalarType.String => Text(value) != text,
            ScalarType.Int or ScalarType.UInt or ScalarType.Long or ScalarType.ULong when value is double or float =>
                !ExactInteger(Convert.ToDouble(value, Invariant)),
            ScalarType.Float or ScalarType.Double when !useExactIntegerText && value is int or uint or long or ulong =>
                !ExactInteger(source == ScalarType.Float ? float.Parse(text, Invariant) : double.Parse(text, Invariant)),
            ScalarType.Double when value is float single =>
                !double.TryParse(text, NumberStyles.Float, Invariant, out var number) || number != single,
            _ => false
        };
        if (loss)
            throw new TableError("PRECISION", $"Converting '{text}' to {target.TypeName} would change its value or spelling",
                field: target.Name);

        bool ExactInteger(double real) =>
            BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, Invariant, out var integer) && integer == new BigInteger(real);
    }

    public static void ValidateConstraints(Field field)
    {
        if (field.Scalar is null or ScalarType.String or ScalarType.Bool && (field.Min != null || field.Max != null))
            throw Invalid("min and max apply only to numeric fields");
        if (field.Scalar != ScalarType.String && (field.MinLength != null || field.MaxLength != null))
            throw Invalid("minLength and maxLength apply only to strings");
        if (field.MinLength < 0 || field.MaxLength < 0 || field.MinLength > field.MaxLength)
            throw Invalid("invalid string length range");

        var min = field.Min == null ? null : (IComparable)Parse(field, field.Min);
        var max = field.Max == null ? null : Parse(field, field.Max);
        if (max != null && min?.CompareTo(max) > 0)
            throw Invalid("min exceeds max");
        if (field.Default != null)
            Read(field, null);

        TableError Invalid(string message) => new("CONSTRAINT", $"Invalid constraint on {field.Name} ({message})", field: field.Name);
    }

    public static object Read(Field field, string? cell)
    {
        var value = Parse(field, string.IsNullOrEmpty(cell)
            ? field.Default ?? throw new TableError("REQUIRED", $"Missing value for required field {field.Name}", field: field.Name)
            : cell);
        if (value is string s && (s.Length < field.MinLength || s.Length > field.MaxLength))
            throw new TableError("LENGTH", $"String length {s.Length} for field {field.Name} is outside the allowed range", field: field.Name);
        if (value is string text && field.Matcher != null)
        {
            try
            {
                if (!field.Matcher.IsMatch(text))
                    throw new TableError("PATTERN", $"Field {field.Name} must match '{field.Pattern}'", field: field.Name);
            }
            catch (RegexMatchTimeoutException)
            {
                throw new TableError("PATTERN_TIMEOUT", $"Matching the pattern for {field.Name} timed out", field: field.Name);
            }
        }
        if ((field.Min != null && ((IComparable)value).CompareTo(Parse(field, field.Min)) < 0)
            || (field.Max != null && ((IComparable)value).CompareTo(Parse(field, field.Max)) > 0))
            throw new TableError("RANGE", $"Value {cell ?? field.Default} for field {field.Name} is outside the range [{field.Min}, {field.Max}]", field: field.Name);
        return value;
    }
}
