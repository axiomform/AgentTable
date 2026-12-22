using System.Xml;
using System.Xml.Linq;
using AgentTable.Core;

namespace AgentTable.IO;

public sealed partial class SchemaDocuments
{
    private sealed record Link(XElement Target, int Start, int Length);
    private sealed record Use(string Original, List<Link> Links);
    private readonly Dictionary<XAttribute, Use> uses = [];
    private readonly HashSet<XElement> removedTypes = [];
    private readonly Dictionary<(XElement Owner, string Name), XElement> members = [];

    public SchemaReference[] References(SchemaOwner owner, string? member)
    {
        var definition = Owner(owner);
        var target = member == null ? definition : Member(definition, member);
        return uses.Where(pair => pair.Value.Links.Any(l => l.Target == target)).Select(pair =>
        {
            var attr = pair.Key;
            return new SchemaReference(FileOf(attr).Path, $"L{((IXmlLineInfo)attr).LineNumber}",
                Subject(attr.Parent!), attr.Name.LocalName, attr.Value);
        }).ToArray();
    }

    private XElement Member(XElement owner, string name) =>
        members.TryGetValue((owner, name), out var member) ? member :
            throw Invalid($"Unknown member '{Subject(owner)}.{name}'. Use the original, exact name");

    private XElement? ElementType(string? table, XElement field)
    {
        var name = ((string)field.Attribute("type")!).TrimEnd('[', ']');
        return definitions.GetValueOrDefault(new(table, name)) ?? definitions.GetValueOrDefault(new(null, name));
    }

    private void BindReferences()
    {
        foreach (var node in definitions.Values)
            foreach (var child in node.Elements().Where(n => n.Name == "field" || n.Name == "value"))
                members.Add((node, Name(child)), child);

        foreach (var (owner, node) in definitions)
        {
            if (node.Attribute("index") is { } index) Paths(index, node, owner.Table);
            if (node.Attribute("display") is { } display) Paths(display, node, owner.Table);
            foreach (var field in node.Elements("field"))
            {
                if (field.Attribute("ref") is { } reference) Reference(reference);
                if (ElementType(owner.Table, field) is not { } type) continue;
                Bind(field.Attribute("type")!, type, 0);
                if (field.Attribute("default") is { } symbol && type.Name == "enum")
                    Bind(symbol, Member(type, symbol.Value), 0);
                if (field.Attribute("uniqueBy") is { } by) Paths(by, type, owner.Table);
            }
            if (node.Element("rules") is not { } rules) continue;
            foreach (var attr in rules.Elements().Attributes())
                if (attr.Name.LocalName is "fields" or "field" or "groupBy") Paths(attr, node, owner.Table);
        }

        foreach (var file in globals.Values)
            foreach (var attr in file.Descendants("field").Attributes("ref")) Reference(attr);

        void Reference(XAttribute attr)
        {
            var path = attr.Value.Split('.');
            var table = Owner(new(path[0]));
            Bind(attr, table, 0);
            Bind(attr, Member(table, path[1]), path[0].Length + 1);
        }

        void Paths(XAttribute attr, XElement start, string? table)
        {
            var offset = 0;
            foreach (var path in attr.Value.Split(',', StringSplitOptions.TrimEntries))
            {
                var current = start;
                foreach (var part in path.Split('.'))
                {
                    var member = Member(current, part);
                    offset = attr.Value.IndexOf(part, offset, StringComparison.Ordinal);
                    Bind(attr, member, offset);
                    offset += part.Length;
                    current = ElementType(table, member)!;
                }
            }
        }

        void Bind(XAttribute attr, XElement target, int start)
        {
            if (!uses.TryGetValue(attr, out var use)) uses.Add(attr, use = new(attr.Value, []));
            use.Links.Add(new(target, start, Name(target).Length));
        }
    }

    // Replace only bound tokens, from right to left, retaining separators and
    // whitespace. Explicitly replaced attributes and rules use final names.
    private void RewriteReferences()
    {
        foreach (var (attribute, use) in uses)
        {
            if (attribute.Document == null || attribute.Value != use.Original ||
                removedTypes.Contains(attribute.Document.Root!)) continue;
            var value = use.Original;
            foreach (var link in use.Links.OrderByDescending(l => l.Start))
            {
                if (removedTypes.Contains(link.Target))
                    throw new TableError("UNKNOWN_TYPE", $"Cannot drop type {Name(link.Target)} while it is used by {Subject(attribute.Parent!)}",
                        FileOf(attribute).Path, $"L{((IXmlLineInfo)attribute).LineNumber}");
                if (renamed.TryGetValue(link.Target, out var name))
                    value = value.Remove(link.Start, link.Length).Insert(link.Start, name);
            }
            if (value == use.Original) continue;
            changes.Add(new("reference.update", FileOf(attribute).Path,
                $"{Subject(attribute.Parent!)}@{attribute.Name}", use.Original, value));
            attribute.Value = value;
        }
    }
}
