namespace AgentTable.Core;

public readonly record struct ReferenceValue(string Path, Field Field, object Key);

// Traverse the supplied fields, which may be a target projection. Values have
// already been joined by owner and position and include applied defaults.
public static class ReferenceValues
{
    public static IEnumerable<ReferenceValue> Walk(IReadOnlyList<Field> fields,
        IReadOnlyDictionary<string, object> values, string prefix = "")
    {
        foreach (var field in fields)
        {
            if (!values.TryGetValue(field.Name, out var value)) continue;
            if (field.Ref == null && field.ElementType is not StructSchema) continue;
            var path = prefix + field.Name;
            if (value is object[] items)
            {
                for (int i = 0; i < items.Length; i++)
                    foreach (var leaf in Visit(field, items[i], $"{path}[{i}]")) yield return leaf;
            }
            else
                foreach (var leaf in Visit(field, value, path)) yield return leaf;
        }
    }

    private static IEnumerable<ReferenceValue> Visit(Field field, object value, string path)
    {
        if (field.Ref != null) yield return new(path, field, value);
        if (field.ElementType is StructSchema type)
            foreach (var leaf in Walk(type.Fields, (IReadOnlyDictionary<string, object>)value, path + ".")) yield return leaf;
    }

    public static bool Selected(string path, IReadOnlyList<string> select) =>
        select.Count == 0 || select.Any(p => p == path || path.StartsWith(p + ".", StringComparison.Ordinal) ||
            path.StartsWith(p + "[", StringComparison.Ordinal));
}
