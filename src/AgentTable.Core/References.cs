namespace AgentTable.Core;

// Field declarations carry their own XML location, including references in shared definitions.
public sealed record FieldReference(string Table, string Name, string File, string Location)
{
    public override string ToString() => $"{Table}.{Name}";

    public Field Resolve(Func<string, TableSchema?> find, bool allowUnique = false)
    {
        var table = find(Table);
        if (table == null || table.Name != Table)
            throw Error("REF_TABLE", $"Unknown reference table '{Table}'. Use the exact table name");
        if (table.IsTranslation)
            throw Error("LOCALIZATION_SCHEMA", $"Cannot reference translation table {Table}");
        var field = table.Fields.FirstOrDefault(f => f.Name == Name);
        if (field == null || (table.Index != Name && !(allowUnique && field.Unique)))
            throw Error("REF_FIELD", allowUnique
                ? $"'{this}' must be a primary key or unique top-level field"
                : $"'{this}' must be the primary key of {Table}");
        return field;
    }

    public void Validate(Func<string, TableSchema?> find, Field source)
    {
        var key = Resolve(find);
        if (source.SourceMaxLength != null && !find(Table)!.IsSource)
            throw Error("LOCALIZATION_SCHEMA", $"Invalid localization reference from {source.Name} to {this}", source.Name);
        if (source.ElementType != key.Type)
            throw Error("REF_TYPE", $"Field {source.Name} ({source.ElementType.Name}) cannot reference {this} ({key.TypeName})", source.Name);
    }

    public TableError Error(string code, string message, string? field = null) =>
        new(code, message, File, Location, field ?? Name);
}

public sealed record UniqueAcross(IReadOnlyList<FieldReference> Fields)
{
    public void Validate(Func<string, TableSchema?> find)
    {
        HashSet<(string, string)> seen = [];
        FieldType? type = null;
        foreach (var field in Fields)
        {
            if (!seen.Add((field.Table, field.Name)))
                throw field.Error("CONSTRAINT", $"Duplicate uniqueAcross field {field}");
            var member = field.Resolve(find, allowUnique: true);
            if (type != null && type != member.Type)
                throw field.Error("REF_TYPE", $"Expected {type.Name} for {field}, got {member.TypeName}");
            type = member.Type;
        }
        if (Fields.Select(f => f.Table).Distinct().Count() < 2)
            throw Fields[0].Error("CONSTRAINT", "uniqueAcross requires fields from at least two different tables");
    }
}

public sealed record RuleFile(string Name, string Path, IReadOnlyList<UniqueAcross> Rules);
