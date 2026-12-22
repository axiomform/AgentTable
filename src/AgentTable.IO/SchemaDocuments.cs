using System.Text;
using System.Xml;
using System.Xml.Linq;
using AgentTable.Core;

namespace AgentTable.IO;

public sealed record EditedSchema(IReadOnlyDictionary<string, byte[]> Files, SchemaDelta[] Changes, FieldFill[] Fills);

// Keep the source tree alongside the bound model. A model serialization would lose
// XML comments, explicit attributes, whitespace and the original declaration order.
public sealed partial class SchemaDocuments
{
    private sealed class Source
    {
        public string Path { get; set; }
        public XDocument Document { get; }
        private readonly byte[]? original;
        private XDocument? before;

        public Source(string path, XDocument document, byte[]? bytes = null)
        {
            Path = path;
            Document = document;
            original = bytes;
            document.AddAnnotation(this);
            if (original != null) document.Changing += (_, _) => before ??= new XDocument(document);
        }

        public byte[] Bytes()
        {
            // LINQ to XML raises change events even for assignments of the same
            // value. Never rewrite a file just to normalize its quoting or spacing.
            if (original != null && (before == null || XNode.DeepEquals(before, Document))) return original;
            var encoding = SourceEncoding();
            using var output = new MemoryStream();
            using (var writer = XmlWriter.Create(output, new XmlWriterSettings
            {
                Encoding = encoding,
                Indent = original == null,
                OmitXmlDeclaration = Document.Declaration == null,
                NewLineChars = original != null && encoding.GetString(original).Contains("\r\n") ? "\r\n" : "\n"
            })) Document.Save(writer);
            return output.ToArray();
        }

        private Encoding SourceEncoding()
        {
            if (original != null)
            {
                if (original.AsSpan().StartsWith(Encoding.Unicode.Preamble)) return Encoding.Unicode;
                if (original.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble)) return Encoding.BigEndianUnicode;
            }
            return new UTF8Encoding(original != null && original.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        }
    }

    private readonly string root;
    private readonly List<Source> sources = [];
    private readonly Dictionary<SchemaOwner, XElement> definitions = [];
    private readonly Dictionary<string, XElement> globals = [];
    private readonly Dictionary<XElement, XElement[]> rules = [];
    private readonly Dictionary<XElement, string> renamed = [];
    private readonly List<SchemaDelta> changes = [];
    private readonly List<(XElement Owner, XElement Field, string Value)> fills = [];

    // Inputs have already passed SchemaXml binding. Index the original identities
    // once so a later operation cannot accidentally address a shifted rule or name.
    public SchemaDocuments(string root, IReadOnlyDictionary<string, byte[]> declarations)
    {
        this.root = root;
        foreach (var (path, bytes) in declarations.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var doc = SchemaXml.Document(bytes, LoadOptions.PreserveWhitespace);
            sources.Add(new(path, doc, bytes));
            var node = doc.Root!;
            var name = Name(node);
            if (node.Name == "table")
            {
                definitions.Add(new(name), node);
                foreach (var type in node.Elements().Where(IsType)) definitions.Add(new(name, Name(type)), type);
                if (node.Element("rules") is { } local) rules.Add(node, local.Elements().ToArray());
            }
            else if (node.Name == "rules")
            {
                globals.Add(name, node);
                rules.Add(node, node.Elements().ToArray());
            }
            else definitions.Add(new(null, name), node);
        }
        BindReferences();
    }

    private static bool IsType(XElement element) => element.Name == "struct" || element.Name == "enum";
    private static Source FileOf(XObject node) => node.Document!.Annotation<Source>()!;
    private static string Name(XElement node) => (string)node.Attribute("name")!;
    private static string Xml(XElement element) => element.ToString(SaveOptions.DisableFormatting);
    private static string Subject(XElement node) =>
        string.Join(".", node.AncestorsAndSelf().Reverse().Select(e => (string?)e.Attribute("name")).OfType<string>());

    private XElement Owner(SchemaOwner owner) => definitions.TryGetValue(owner, out var element)
        ? element : throw Invalid($"Unknown declaration '{owner}'. Use the original, exact name");

    private static TableError Invalid(string message) => new("SCHEMA_EDIT", message);

    private XElement NewSource(string name, string kind, string? directory)
    {
        Names.CheckTable(name);
        var dir = directory ?? ".";
        if (dir.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || Path.IsPathRooted(dir) || dir.Split('/', '\\').Contains(".."))
            throw new TableError("DIRECTORY", "Expected a directory inside the workspace");
        var path = Path.GetFullPath(Path.Combine(root, dir, $"{name}.{kind}.xml"));
        CheckNew(path);
        var element = new XElement(kind, new XAttribute("name", name));
        sources.Add(new(path, new XDocument(new XDeclaration("1.0", "utf-8", null), element)));
        return element;
    }

    private void CheckNew(string path)
    {
        SchemaTransaction.CheckDestination(root, path);
        if (Path.Exists(path) || sources.Any(s => s.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            throw new TableError("EXISTS", "The new XML path is occupied", path);
    }

    private static void Append(XElement parent, XElement node)
    {
        var suffix = parent.LastNode as XText;
        if (suffix == null || !suffix.Value.Contains('\n'))
        {
            parent.Add(node);
            return;
        }
        var indent = parent.Elements().LastOrDefault()?.PreviousNode as XText;
        suffix.AddBeforeSelf(new XText(indent?.Value ?? suffix.Value + "  "), node);
    }

    private static void Remove(XElement node)
    {
        if (node.PreviousNode is XText whitespace && string.IsNullOrWhiteSpace(whitespace.Value)) whitespace.Remove();
        node.Remove();
    }

    public EditedSchema Apply(IReadOnlyList<SchemaEdit> edits)
    {
        if (edits.Count == 0) throw Invalid("Expected at least one schema operation");
        if (edits.Any(e => e is FieldEdit { Relayout: true }) && edits.Any(e => e is not FieldEdit { Relayout: true }))
            throw Invalid("Relayout requires a separate batch");
        foreach (var drop in edits.OfType<TypeEdit>().Where(e => e.Action == SchemaAction.Drop))
            if (edits.Any(e => e is FieldEdit f && f.Owner == drop.Owner || e is EnumEdit v && v.Owner == drop.Owner))
                throw Invalid("Cannot edit members of a type being dropped");
        Dictionary<(string Kind, SchemaOwner Scope, string Name), HashSet<SchemaAction>> touched = [];
        // Register new types first to support forward references and member operations.
        foreach (var (edit, i) in edits.Select((e, i) => (e, i)).OrderByDescending(p => p.e is TypeEdit { Action: SchemaAction.Add }))
        {
            try
            {
                switch (edit)
                {
                    case FieldEdit f:
                        Touch("field", f.Owner, f.Name);
                        EditField(f);
                        break;
                    case TypeEdit t:
                        Touch("type", t.Owner, "");
                        EditType(t);
                        break;
                    case EnumEdit e:
                        Touch("enum", e.Owner, e.Name);
                        EditEnum(e);
                        break;
                    case RuleEdit r:
                        if (r.Index != null) Touch("rule", r.Global ? new(null, r.Scope) : new(r.Scope), r.Index.ToString()!);
                        EditRule(r);
                        break;
                    case DisplayEdit d:
                        Touch("display", new(d.Table), "");
                        var definition = Owner(new(d.Table));
                        var attribute = definition.Attribute("display");
                        if (definition.Attribute("kind") != null) throw Invalid("A catalog has a fixed display contract");
                        if (attribute == null && d.Display == null) throw Invalid("No display field to unset");
                        if (attribute != null) uses.Remove(attribute);
                        changes.Add(new("table.update", FileOf(definition).Path, d.Table + "@display", attribute?.Value, d.Display));
                        definition.SetAttributeValue("display", d.Display);
                        break;
                    case RekeyEdit k:
                        Touch("key", new(k.Table), "");
                        Names.CheckField(k.Field);
                        var table = Owner(new(k.Table));
                        if (table.Attribute("kind") != null) throw Invalid("Cannot rekey a catalog");
                        var key = (string)table.Attribute("index")!;
                        if (key == k.Field) throw Invalid("The primary key is unchanged");
                        changes.Add(new("table.rekey", FileOf(table).Path, k.Table, key, k.Field));
                        table.SetAttributeValue("index", k.Field);
                        break;
                    default: throw Invalid("Unknown schema operation");
                }
            }
            catch (TableError ex)
            {
                throw new TableError(ex.Code, ex.Message, ex.File, ex.Location ?? $"operations[{edit.SourceIndex ?? i}]", ex.Field);
            }
            catch (XmlException ex)
            {
                throw new TableError("XML", ex.Message, location: $"operations[{edit.SourceIndex ?? i}]");
            }

            void Touch(string kind, SchemaOwner scope, string name)
            {
                var item = (kind, scope, name);
                if (!touched.TryGetValue(item, out var actions)) touched[item] = actions = [];
                if (actions.Add(edit.Action) && (actions.Count == 1 ||
                    kind == "field" && actions.SetEquals([SchemaAction.Update, SchemaAction.Rename]))) return;
                throw Invalid($"Conflicting edits to {kind} '{scope}.{name}'");
            }
        }
        RewriteReferences();
        foreach (var block in sources.Select(s => s.Document.Root!.Element("rules")).OfType<XElement>().ToArray())
            if (!block.HasElements) Remove(block);
        sources.RemoveAll(s => s.Document.Root!.Name == "rules" && !s.Document.Root.HasElements);
        var files = sources.ToDictionary(s => s.Path, s => s.Bytes());
        var literals = fills.Select(f =>
        {
            var scope = f.Owner.Name == "table" ? new SchemaOwner(Name(f.Owner)) :
                new SchemaOwner(f.Owner.Parent == null ? null : Name(f.Owner.Parent), Name(f.Owner));
            return new FieldFill(scope, Name(f.Field), f.Value);
        }).ToArray();
        return new(files, changes.Where(c => c.Before != c.After).ToArray(), literals);
    }
}
