namespace AgentTable.Core;

// A declaration belongs to a table, a table-local type or a shared type.
// Workbook paths are expanded only after the complete candidate has been bound.
public sealed record SchemaOwner(string? Table, string? Type = null)
{
    public override string ToString() => Table == null ? Type! : Type == null ? Table : Table + "." + Type;
}

public enum SchemaAction { Add, Update, Rename, Drop }

public abstract record SchemaEdit(SchemaAction Action)
{
    public int? SourceIndex { get; init; }
}

public sealed record FieldEdit(SchemaAction Action, SchemaOwner Owner, string Name,
    IReadOnlyDictionary<string, string>? Set = null, string[]? Unset = null, int? No = null, string? To = null,
    string? Fill = null, bool Convert = false, bool Drop = false, bool Relayout = false, bool Promote = false)
    : SchemaEdit(Action)
{
    public static readonly IReadOnlyList<string> Attributes = [
        "type", "comment", "default", "min", "max", "minLength", "maxLength", "unique", "minItems", "maxItems",
        "layout", "target", "presence", "pattern", "uniqueItems", "uniqueBy", "ref", "sourceMaxLength"
    ];
}

public sealed record TypeEdit(SchemaAction Action, SchemaOwner Owner, string? Kind = null, string? To = null,
    string? Comment = null, string? Directory = null) : SchemaEdit(Action);

public sealed record EnumEdit(SchemaAction Action, SchemaOwner Owner, string Name, int? No = null, string? Comment = null)
    : SchemaEdit(Action);

public sealed record RuleEdit(SchemaAction Action, string Scope, bool Global, string? Kind = null,
    IReadOnlyDictionary<string, string>? Attributes = null, int? Index = null, string? Expect = null,
    string? Directory = null) : SchemaEdit(Action);

public sealed record RekeyEdit(string Table, string Field) : SchemaEdit(SchemaAction.Update);
public sealed record DisplayEdit(string Table, string? Display) : SchemaEdit(SchemaAction.Update);

public sealed record SchemaDelta(string Op, string File, string Subject, string? Before, string? After);
public sealed record SchemaReference(string File, string Location, string Owner, string Attribute, string Value);
public sealed record FieldFill(SchemaOwner Owner, string Name, string Literal);
