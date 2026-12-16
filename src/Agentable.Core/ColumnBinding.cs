using System.Globalization;
using System.Text.RegularExpressions;

namespace Agentable.Core;

public readonly record struct PathPart(string Name, int? Index)
{
    public static PathPart Parse(string text)
    {
        var mark = text.IndexOf('[');
        if (mark < 0) return new(text, null);
        if (text[mark..] == "[]") return new(text[..mark], -1);
        if (text.EndsWith(']') && int.TryParse(text.AsSpan(mark + 1, text.Length - mark - 2),
                NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < DetailSchema.MaxRows &&
            text[mark..] == $"[{index}]")
            return new(text[..mark], index);
        throw new TableError("FIELD_NAME", $"Invalid array index in '{text}'");
    }

    public static void ValidatePath(string path)
    {
        var parts = path.Split('.');
        if (parts.Length > LayoutCompiler.MaxDepth + 1)
            throw new TableError("FIELD_NAME", $"Field path '{path}' is too deep");
        foreach (var part in parts)
        {
            var token = Parse(part);
            if (token.Index is < 0 or >= LayoutCompiler.MaxColumns)
                throw new TableError("FIELD_NAME", $"Invalid column index in '{path}'");
            Names.CheckField(token.Name);
        }
    }
}

// Signatures describe the last confirmed physical column. XML alone determines the current data type.
public sealed record ColumnBinding(string Name, string NumberPath, string TypePath, bool IsKey)
{
    public int No => int.Parse(PathPart.Parse(NumberPath.Split('.')[^1]).Name, CultureInfo.InvariantCulture);
    public string LeafType => TypePath[(TypePath.LastIndexOf('.') + 1)..];
    public string TypeName => LeafType.TrimStart('@', '+');
    public ScalarType? Scalar => Scalars.TypeOf(TypeName);

    public static ColumnBinding Parse(string name, string signature)
    {
        var parts = signature.Split(':');
        if (parts.Length != 3 || !bool.TryParse(parts[2], out var key)) throw Invalid();
        var numbers = parts[0].Split('.');
        var types = parts[1].Split('.');
        var names = name.Split('.');
        if (names.Length != numbers.Length || types.Length != names.Length) throw Invalid();
        for (int i = 0; i < names.Length; i++)
        {
            var number = PathPart.Parse(numbers[i]);
            if (number.Index != PathPart.Parse(names[i]).Index ||
                !int.TryParse(number.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var no)
                || !Field.IsValidNumber(no) || no.ToString(CultureInfo.InvariantCulture) != number.Name)
                throw Invalid();
            if (i == names.Length - 1 && Scalars.TypeOf(types[i]) != null) continue;
            if (!Regex.IsMatch(types[i], @"\A[+@][A-Z][A-Za-z0-9]{0,99}\z")) throw Invalid();
        }
        var binding = new ColumnBinding(name, parts[0], parts[1], key);
        if (key && (name.Contains('.') || name.Contains('[') || !Field.IsKeyType(binding.Scalar))) throw Invalid();
        return binding;

        TableError Invalid() => new("BINDING", $"Invalid field signature for {name}");
    }

    public string Signature => $"{NumberPath}:{TypePath}:{IsKey}";

    // A removed slot is not a deleted protocol field. A removed member must be reserved in its owner.
    public bool CanDrop(TableSchema table)
    {
        var fields = table.Fields;
        var reserved = table.Reserved;
        var numbers = NumberPath.Split('.');
        var names = Name.Split('.');
        for (int i = 0; i < names.Length; i++)
        {
            var number = PathPart.Parse(numbers[i]);
            var no = int.Parse(number.Name, CultureInfo.InvariantCulture);
            var name = PathPart.Parse(names[i]).Name;
            var field = fields.FirstOrDefault(f => f.No == no);
            if (field == null) return reserved.Contains(new Reserved(no, name));
            if (number.Index != null && field.Type is ArrayFieldType && number.Index >= field.MaxItems) return true;
            if (field.ElementType is not StructSchema structure) return false;
            fields = structure.Fields;
            reserved = structure.Reserved;
        }
        return false;
    }
}
