using System.Xml;
using System.Xml.Linq;
using AgentTable.Core;

namespace AgentTable.IO;

public sealed partial class SchemaDocuments
{
    private void EditRule(RuleEdit edit)
    {
        Names.CheckTable(edit.Scope);
        XElement owner;
        if (!edit.Global) owner = Owner(new(edit.Scope));
        else if (globals.TryGetValue(edit.Scope, out var existing))
        {
            if (edit.Directory != null) throw Invalid("Only a new global rule file accepts a directory");
            owner = existing;
        }
        else
        {
            if (edit.Action != SchemaAction.Add) throw Invalid($"Unknown rules file '{edit.Scope}'");
            owner = NewSource(edit.Scope, "rules", edit.Directory);
            globals.Add(edit.Scope, owner);
        }
        if (!edit.Global && edit.Directory != null) throw Invalid("Only a new global rule file accepts a directory");
        var block = edit.Global ? owner : owner.Element("rules");
        var subject = edit.Scope;
        XElement? original = null;
        if (edit.Action != SchemaAction.Add)
        {
            var list = rules.GetValueOrDefault(owner) ?? [];
            if (edit.Index is not int index || index < 0 || index >= list.Length)
                throw Invalid("Specify the zero-based index of an existing rule");
            original = list[index];
            subject += $"[{index}]";
            if (edit.Expect != SchemaXml.RuleKey(original))
                throw new TableError("CONFLICT", "Rule content differs from --expect. Inspect the original rules again",
                    FileOf(owner).Path);
        }
        var rule = edit.Action == SchemaAction.Drop ? null : BuildRule(edit);
        changes.Add(new(Op("rule", edit.Action), FileOf(owner).Path, subject,
            original == null ? null : Xml(original), rule == null ? null : Xml(rule)));
        if (original == null)
        {
            if (block == null) Append(owner, block = new XElement("rules"));
            Append(block, rule!);
        }
        else if (rule == null) Remove(original);
        else original.ReplaceWith(rule);
    }

    private static XElement BuildRule(RuleEdit edit)
    {
        var attributes = edit.Attributes ?? throw Invalid("Specify the rule attributes");
        var kind = edit.Kind;
        string[] allowed = kind switch
        {
            "uniqueAcross" when edit.Global => ["fields"],
            "unique" when !edit.Global => ["fields"],
            "sequence" when !edit.Global => ["field", "start", "step", "groupBy"],
            "rowCount" when !edit.Global => ["min", "max"],
            _ => throw Invalid("Expected a table rule or a global uniqueAcross rule")
        };
        if (attributes.Keys.Except(allowed).FirstOrDefault() is { } unknown)
            throw Invalid($"Unexpected {kind} attribute '{unknown}'");
        if (edit.Global)
        {
            if (!attributes.TryGetValue("fields", out var names)) throw Invalid("Specify the uniqueAcross fields");
            return new XElement("uniqueAcross", names.Split(',', StringSplitOptions.TrimEntries)
                .Select(name => new XElement("field", new XAttribute("ref", XmlConvert.VerifyXmlChars(name)))));
        }
        return new XElement(kind, allowed.Where(attributes.ContainsKey)
            .Select(name => new XAttribute(name, XmlConvert.VerifyXmlChars(attributes[name]))));
    }
}
