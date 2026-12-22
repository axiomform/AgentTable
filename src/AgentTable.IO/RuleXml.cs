using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using AgentTable.Core;

namespace AgentTable.IO;

public sealed partial class SchemaXml
{
    private readonly Dictionary<string, string[]> ruleKeys = [];
    public IReadOnlyList<string> RuleKeys(string xml) => ruleKeys.GetValueOrDefault(xml) ?? [];

    internal static string RuleKey(XElement rule)
    {
        var copy = new XElement(rule);
        copy.DescendantNodes().Where(n => n is not XElement).Remove();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(copy.ToString(SaveOptions.DisableFormatting))));
    }

    private static bool Flag(XElement node, string name) => (string?)node.Attribute(name) switch
    {
        null or "false" => false,
        "true" => true,
        _ => throw Bad(node, $"The {name} attribute must be true or false")
    };

    private static string[] Paths(string value) => value.Split(',', StringSplitOptions.TrimEntries);

    private static FieldReference Reference(XElement node, string path)
    {
        var tokens = Required(node, "ref").Split('.');
        if (tokens.Length != 2 || tokens.Any(string.IsNullOrWhiteSpace))
            throw Bad(node, "Expected a reference of the form Table.field");
        return new(tokens[0], tokens[1], path, Line(node));
    }

    public RuleFile LoadRules(string path) => Read(path, root =>
    {
        var name = DefinitionName(root, path, "rules");
        Check(root, "name");
        List<UniqueAcross> rules = [];
        foreach (var node in root.Elements())
        {
            if (node.Name != "uniqueAcross") throw Bad(node, $"Unknown global rule {node.Name}");
            Check(node);
            var fields = new List<FieldReference>();
            foreach (var member in node.Elements())
            {
                if (member.Name != "field") throw Bad(member, "Expected a field reference");
                Check(member, "ref");
                Leaf(member);
                fields.Add(Reference(member, path));
            }
            if (fields.Count < 2) throw Bad(node, "uniqueAcross requires at least two fields");
            rules.Add(new UniqueAcross(fields));
        }
        if (rules.Count == 0) throw Bad(root, "Expected at least one global rule");
        return new RuleFile(name, path, rules);
    });

    private static IReadOnlyList<TableRule> ReadRules(XElement root, IReadOnlyList<Field> fields)
    {
        if (root.Element("rules") is not { } rules) return [];
        if (rules.ElementsAfterSelf("rules").FirstOrDefault() is { } another)
            throw Bad(another, "A table can have only one rules element");
        Check(rules);
        List<TableRule> result = [];
        foreach (var node in rules.Elements())
        {
            Leaf(node);
            try
            {
                if (node.Name == "unique")
                {
                    Check(node, "fields");
                    result.Add(new TableRule.Unique(new(fields, Paths(Required(node, "fields")), 2)));
                }
                else if (node.Name == "sequence")
                {
                    Check(node, "field", "start", "step", "groupBy");
                    result.Add(new TableRule.Sequence(fields, Required(node, "field"), Required(node, "start"),
                        (string?)node.Attribute("step") ?? "1",
                        node.Attribute("groupBy") is { } groups ? new MemberPaths(fields, Paths(groups.Value)) : null));
                }
                else if (node.Name == "rowCount")
                {
                    Check(node, "min", "max");
                    if (result.Any(r => r is TableRule.RowCount)) throw Bad(node, "Duplicate rowCount");
                    result.Add(new TableRule.RowCount(OptionalNumber(node, "min"), OptionalNumber(node, "max")));
                }
                else throw Bad(node, $"Unknown rule {node.Name}");
            }
            catch (TableError ex) when (ex.Location == null)
            {
                throw new TableError(ex.Code, ex.Message, location: Line(node), field: ex.Field);
            }
        }
        if (result.Count == 0) throw Bad(rules, "Expected at least one table rule");
        return result;
    }

    private static XElement? WriteRules(IReadOnlyList<TableRule> rules) => rules.Count == 0 ? null :
        new XElement("rules", rules.Select(rule => rule switch
        {
            TableRule.Unique u => new XElement("unique", new XAttribute("fields", string.Join(",", u.Fields.Names))),
            TableRule.Sequence s => new XElement("sequence", new XAttribute("field", s.Field),
                new XAttribute("start", s.Start), new XAttribute("step", s.Step),
                s.GroupBy == null ? null : new XAttribute("groupBy", string.Join(",", s.GroupBy.Names))),
            TableRule.RowCount r => new XElement("rowCount",
                r.Min == null ? null : new XAttribute("min", r.Min), r.Max == null ? null : new XAttribute("max", r.Max)),
            _ => throw new InvalidOperationException("Unknown table rule")
        }));
}
