using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using AgentTable.Core;

namespace AgentTable.IO;

// Register shared definitions before binding references so discovery order never affects type lookup.
public sealed partial class SchemaXml(IEnumerable<string>? deferredFiles = null, IEnumerable<string>? targetNames = null,
    IReadOnlyDictionary<string, byte[]>? inputs = null)
{
    private readonly HashSet<string> targets = new(targetNames ?? [], StringComparer.Ordinal);
    private sealed class Declaration(string path, XElement element)
    {
        public string Path { get; } = path;
        public XElement Element { get; } = element;
        public NamedType? Type { get; set; }
        public bool Resolving { get; set; }
    }

    private readonly Dictionary<string, Declaration> shared = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> hashes = [];
    private readonly List<Field> references = [];
    public IReadOnlyList<Field> References => references;
    public SchemaSnapshot Declarations(IEnumerable<string> files) =>
        new(files.Distinct().ToDictionary(path => path, path => hashes[path]));
    // Single-table validation discovers file names first and opens only referenced shared XML.
    private readonly ILookup<string, string>? deferred = deferredFiles?.ToLookup(
        path => Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(path)), StringComparer.OrdinalIgnoreCase);

    public SchemaSnapshot Snapshot(string path, TableSchema table,
        IEnumerable<(string Xml, TableSchema Schema, string Workbook)>? related = null, IEnumerable<string>? rules = null)
    {
        Dictionary<string, byte[]> files = [];
        IncludeTable(path, table);
        foreach (var (xml, schema, workbook) in related ?? [])
        {
            IncludeTable(xml, schema);
            files.Add(workbook, SchemaSnapshot.FileHash(workbook));
        }
        foreach (var rule in rules ?? []) files.Add(rule, hashes[rule]);
        return new(files);

        void IncludeTable(string xml, TableSchema schema)
        {
            files.Add(xml, hashes[xml]);
            Include(schema.Fields);
            foreach (var local in schema.LocalTypes.OfType<StructSchema>()) Include(local.Fields);
        }

        void Include(IReadOnlyList<Field> fields)
        {
            foreach (var field in fields)
            {
                if (field.ElementType is not NamedType { Shared: true } type) continue;
                var source = shared[type.Name].Path;
                if (files.TryAdd(source, hashes[source]) && type is StructSchema structure)
                    Include(structure.Fields);
            }
        }
    }

    public void Register(string path)
    {
        Read(path, root =>
        {
            var kind = path.EndsWith(".struct.xml", StringComparison.Ordinal) ? "struct" : "enum";
            var name = DefinitionName(root, path, kind);
            RegisterDeclaration(shared, path, root, name);
            return name;
        });
    }

    public IEnumerable<string> SharedNames => shared.Keys;

    public bool HasShared(string name) => shared.ContainsKey(name) || deferred?.Contains(name) == true;

    public NamedType ResolveShared(string name) => Resolve(shared[name], null, 0);

    private static void RegisterDeclaration(Dictionary<string, Declaration> declarations, string path,
        XElement element, string name)
    {
        Names.CheckTable(name);
        if (!declarations.TryAdd(name, new(path, element)))
            throw new TableError("DUPLICATE_TYPE", $"Type {name} is already defined in {declarations[name].Path}",
                path, Line(element));
    }

    public TableSchema Load(string path) => Read(path, root =>
    {
        var name = DefinitionName(root, path, "table");
        Check(root, "name", "index", "comment", "target", "kind", "locale", "display");
        var scope = Targets(root);
        Dictionary<string, Declaration> local = new(StringComparer.OrdinalIgnoreCase);
        foreach (var node in root.Elements().Where(n => n.Name == "struct" || n.Name == "enum"))
        {
            var type = Required(node, "name");
            if (HasShared(type))
                throw new TableError("DUPLICATE_TYPE", $"Local type {type} conflicts with a shared definition", path, Line(node));
            RegisterDeclaration(local, path, node, type);
        }
        var types = local.Values.Select(d => Resolve(d, local, 0)).ToArray();
        var (fields, reserved) = Members(root, local, 0, path);
        if (scope != null)
        {
            foreach (var field in fields.Concat(types.OfType<StructSchema>().SelectMany(t => t.Fields)))
                if (field.Targets?.Except(scope).FirstOrDefault() is { } outside)
                    throw new TableError("TARGET", $"Target '{outside}' is outside the scope of table '{name}'",
                        path, Line(root), field.Name);
        }
        try
        {
            return new TableSchema(name, Required(root, "index"), fields, reserved, types,
                (string?)root.Attribute("comment"), scope, ReadRules(root, fields),
                (string?)root.Attribute("kind"), (string?)root.Attribute("locale"), (string?)root.Attribute("display"));
        }
        catch (TableError ex) when (ex.File == null && ex.Location == null)
        {
            throw new TableError(ex.Code, ex.Message, path, MemberLine(root, ex.Field), ex.Field);
        }
    });

    private static string MemberLine(XElement owner, string? field) =>
        Line(owner.Elements("field").FirstOrDefault(f => (string?)f.Attribute("name") == field) ?? owner);

    private string[]? Targets(XElement node)
    {
        if (node.Attribute("target") is not { } attr) return null;
        var names = attr.Value.Split(',', StringSplitOptions.TrimEntries);
        HashSet<string> seen = [];
        foreach (var name in names)
        {
            if (name.Length == 0) throw Invalid("Expected a nonempty target name");
            if (!targets.Contains(name)) throw Invalid($"Unknown target '{name}'");
            if (!seen.Add(name)) throw Invalid($"Duplicate target '{name}'");
        }
        return names;

        TableError Invalid(string message) => new("TARGET", message, location: Line(node),
            field: node.Name == "field" ? (string?)node.Attribute("name") : null);
    }

    public FieldType ResolveType(string text) => ParseType(text, null, 0);

    private FieldType ParseType(string text, Dictionary<string, Declaration>? local, int depth)
    {
        var array = text.EndsWith("[]", StringComparison.Ordinal);
        var name = array ? text[..^2] : text;
        FieldType type;
        if (Scalars.TypeOf(name) is { } scalar) type = new ScalarFieldType(scalar);
        else if (local != null && local.TryGetValue(name, out var declaration)) type = Resolve(declaration, local, depth);
        else
        {
            if (deferred != null && !shared.ContainsKey(name))
            {
                foreach (var path in deferred[name])
                {
                    try { Register(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new TableError("IO", ex.Message, path);
                    }
                }
            }
            if (!shared.TryGetValue(name, out declaration)) throw Unknown();
            type = Resolve(declaration, null, depth);
        }
        if (type.Name != name) throw Unknown();
        return array ? new ArrayFieldType(type) : type;

        TableError Unknown() => new("UNKNOWN_TYPE", $"Unknown field type '{text}'");
    }

    private NamedType Resolve(Declaration declaration, Dictionary<string, Declaration>? local, int depth)
    {
        if (declaration.Type != null) return declaration.Type;
        var node = declaration.Element;
        var name = Required(node, "name");
        if (declaration.Resolving)
            throw new TableError("TYPE_CYCLE", $"Recursive reference to {name}", declaration.Path, Line(node));
        if (depth >= LayoutCompiler.MaxDepth)
            throw new TableError("TYPE_DEPTH", $"Nesting exceeds {LayoutCompiler.MaxDepth} levels", declaration.Path, Line(node));
        declaration.Resolving = true;
        try
        {
            Check(node, "name", "comment");
            var comment = (string?)node.Attribute("comment");
            if (node.Name == "enum")
            {
                List<EnumValue> values = [];
                List<Reserved> reserved = [];
                foreach (var child in node.Elements())
                {
                    Leaf(child);
                    if (child.Name == "value")
                    {
                        Check(child, "no", "name", "comment");
                        values.Add(new(Number(child, "no"), Required(child, "name"), (string?)child.Attribute("comment")));
                    }
                    else if (child.Name == "reserved") reserved.Add(Reservation(child));
                    else throw Bad(child, $"Unknown enum element {child.Name}");
                }
                var enumeration = new EnumSchema(name, values, reserved, comment, local == null);
                enumeration.Validate();
                declaration.Type = enumeration;
            }
            else
            {
                var (fields, reserved) = Members(node, local, depth + 1, declaration.Path);
                TableSchema.ValidateFields(fields, reserved, false);
                declaration.Type = new StructSchema(name, fields, reserved, comment, local == null);
            }
            return declaration.Type;
        }
        catch (TableError ex) when (ex.File == null)
        {
            throw new TableError(ex.Code, ex.Message, declaration.Path, ex.Location ?? MemberLine(node, ex.Field), ex.Field);
        }
        finally { declaration.Resolving = false; }
    }

    private (List<Field>, List<Reserved>) Members(XElement root, Dictionary<string, Declaration>? local, int depth,
        string path)
    {
        List<Field> fields = [];
        List<Reserved> reserved = [];
        foreach (var node in root.Elements())
        {
            if (root.Name == "table" && (node.Name == "struct" || node.Name == "enum" || node.Name == "rules")) continue;
            Leaf(node);
            if (node.Name == "reserved") reserved.Add(Reservation(node));
            else if (node.Name == "field")
            {
                Check(node, "no", "name", "type", "comment", "default", "min", "max", "minLength", "maxLength",
                    "unique", "minItems", "maxItems", "layout", "target", "presence", "pattern", "uniqueItems", "uniqueBy", "ref", "sourceMaxLength");
                var name = Required(node, "name");
                try
                {
                    var type = ParseType(Required(node, "type"), local, depth);
                    if (node.Attribute("presence") != null && type is StructSchema or ArrayFieldType)
                        throw Bad(node, "Only scalar or enum fields can declare presence");
                    MemberPaths? uniqueBy = null;
                    if (node.Attribute("uniqueBy") is { } by)
                    {
                        if (type is not ArrayFieldType { Element: StructSchema element } || node.Attribute("uniqueItems") != null)
                            throw Bad(node, "uniqueBy requires a struct array without uniqueItems");
                        uniqueBy = new(element.Fields, Paths(by.Value));
                    }
                    if (node.Attribute("uniqueItems") != null && type is not ArrayFieldType { Element: ScalarFieldType or EnumSchema })
                        throw Bad(node, "uniqueItems requires a scalar or enum array");
                    fields.Add(new Field(Number(node, "no"), name, type,
                        (string?)node.Attribute("comment"), (string?)node.Attribute("default"),
                        (string?)node.Attribute("min"), (string?)node.Attribute("max"),
                        OptionalNumber(node, "minLength"), OptionalNumber(node, "maxLength"),
                        Flag(node, "unique"), OptionalNumber(node, "minItems"), OptionalNumber(node, "maxItems"),
                        (string?)node.Attribute("layout") switch
                        {
                            null => null,
                            "columns" => ArrayLayout.Columns,
                            "sheet" => ArrayLayout.Sheet,
                            _ => throw Bad(node, "The layout attribute must be columns or sheet")
                        }, Targets(node), (string?)node.Attribute("presence") switch
                        {
                            null or "required" => FieldPresence.Required,
                            "optional" => FieldPresence.Optional,
                            _ => throw Bad(node, "The presence attribute must be required or optional")
                        }, (string?)node.Attribute("pattern"), Flag(node, "uniqueItems"), uniqueBy,
                        node.Attribute("ref") == null ? null : Reference(node, path), OptionalNumber(node, "sourceMaxLength")));
                    if (fields[^1].Ref != null) references.Add(fields[^1]);
                }
                catch (TableError ex) when (ex.File == null)
                {
                    throw new TableError(ex.Code, ex.Message, location: ex.Location ?? Line(node), field: name);
                }
            }
            else throw Bad(node, $"Unknown element {node.Name}");
        }
        return (fields, reserved);
    }

    internal static XDocument Document(byte[] bytes, LoadOptions options)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var input = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        return XDocument.Load(input, options | LoadOptions.SetLineInfo);
    }

    private T Read<T>(string path, Func<XElement, T> parse)
    {
        try
        {
            var bytes = inputs == null ? File.ReadAllBytes(path) : inputs[path];
            hashes[path] = SHA256.HashData(bytes);
            var root = Document(bytes, LoadOptions.None).Root!;
            if ((root.Name == "rules" ? root : root.Element("rules")) is { } rules)
                ruleKeys[path] = rules.Elements().Select(RuleKey).ToArray();
            return parse(root);
        }
        catch (XmlException ex)
        {
            throw new TableError("XML", ex.Message, path, $"L{ex.LineNumber}");
        }
        catch (TableError ex) when (ex.File == null)
        {
            throw new TableError(ex.Code, ex.Message, path, ex.Location, ex.Field);
        }
    }

    private static string DefinitionName(XElement root, string path, string kind)
    {
        if (root.Name != kind) throw Bad(root, $"The root element must be {kind}");
        var name = Required(root, "name");
        if (Path.GetFileName(path) != $"{name}.{kind}.xml")
            throw Bad(root, $"The file must be named {name}.{kind}.xml");
        return name;
    }

    private static Reserved Reservation(XElement node)
    {
        Check(node, "no", "name");
        return new(Number(node, "no"), Required(node, "name"));
    }

    public void Create(string path, TableSchema schema)
    {
        var root = new XElement("table", new XAttribute("name", schema.Name), new XAttribute("index", schema.Index),
            Attr("kind", schema.Kind), Attr("locale", schema.Locale), Attr("display", schema.Display),
            Attr("comment", schema.Comment), Target(schema.Targets), schema.LocalTypes.Select(Definition),
            schema.Reserved.Select(Reserve), schema.Fields.Select(Member), WriteRules(schema.Rules));
        using var output = new MemoryStream();
        new XDocument(root).Save(output);
        var bytes = output.ToArray();
        SafeFiles.Create(path, bytes);
        hashes[path] = SHA256.HashData(bytes);

        static XElement Definition(NamedType type) => new(type is StructSchema ? "struct" : "enum",
            new XAttribute("name", type.Name), Attr("comment", type.Comment), type.Reserved.Select(Reserve),
            type is StructSchema s ? s.Fields.Select(Member) : ((EnumSchema)type).Values.Select(v =>
                new XElement("value", new XAttribute("no", v.No), new XAttribute("name", v.Name), Attr("comment", v.Comment))));

        static XElement Reserve(Reserved r) =>
            new("reserved", new XAttribute("no", r.No), new XAttribute("name", r.Name));

        static XElement Member(Field f) => new("field", new XAttribute("no", f.No),
            new XAttribute("name", f.Name), new XAttribute("type", f.TypeName), Attr("comment", f.Comment),
            Attr("default", f.Default), Attr("min", f.Min), Attr("max", f.Max),
            Attr("minLength", f.MinLength), Attr("maxLength", f.MaxLength), f.Unique ? Attr("unique", "true") : null,
            Attr("minItems", f.MinItems), Attr("maxItems", f.MaxItems), Attr("layout", f.Layout?.ToString().ToLowerInvariant()),
            Target(f.Targets), Attr("presence", f.Presence == FieldPresence.Optional ? "optional" : null),
            Attr("pattern", f.Pattern), f.UniqueItems ? Attr("uniqueItems", "true") : null,
            Attr("uniqueBy", f.UniqueBy == null ? null : string.Join(",", f.UniqueBy.Names)), Attr("ref", f.Ref),
            Attr("sourceMaxLength", f.SourceMaxLength));
        static XAttribute? Target(IReadOnlyList<string>? names) => names == null ? null : new("target", string.Join(',', names));
        static XAttribute? Attr(string key, object? value) => value == null ? null : new(key, value);
    }

    private static void Leaf(XElement node)
    {
        if (node.HasElements) throw Bad(node, $"{node.Name} cannot contain child elements");
    }

    private static void Check(XElement node, params string[] attributes)
    {
        foreach (var attr in node.Attributes())
            if (!attributes.Contains(attr.Name.ToString()))
                throw Bad(node, $"Unknown attribute {attr.Name}");
        if (node.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
            throw Bad(node, "Elements cannot contain text");
    }

    private static string Required(XElement node, string key) =>
        (string?)node.Attribute(key) ?? throw Bad(node, $"Missing required attribute {key}");

    private static int Number(XElement node, string key) =>
        int.TryParse(Required(node, key), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n : throw Bad(node, $"{key} must be a nonnegative integer");

    private static int? OptionalNumber(XElement node, string key) => node.Attribute(key) == null ? null : Number(node, key);
    private static string Line(XElement node) => $"L{((IXmlLineInfo)node).LineNumber}";
    private static TableError Bad(XElement element, string message) => new("XML", message, location: Line(element));
}
