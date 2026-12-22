using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using AgentTable.Core;

namespace AgentTable.IO;

public sealed partial class SchemaDocuments
{
    private static string Op(string kind, SchemaAction action) => kind + "." + action.ToString().ToLowerInvariant();

    private static int NextNumber(XElement owner)
    {
        var max = owner.Elements().Where(n => n.Name == "field" || n.Name == "reserved")
            .Select(e => (int)e.Attribute("no")!).DefaultIfEmpty().Max();
        var next = max == 18999 ? 20000 : max + 1;
        if (!Field.IsValidNumber(next))
            throw new TableError("FIELD_NUMBER", "No higher field number is available. Provide an unused number explicitly");
        return next;
    }

    private void EditField(FieldEdit edit)
    {
        var owner = Owner(edit.Owner);
        if (edit.Action == SchemaAction.Rename && owner.Attribute("kind") != null &&
            (HasRole(edit.Name) || HasRole(edit.To)))
            throw Invalid("Cannot repurpose a catalog field through a rename");

        bool HasRole(string? name) => (string?)owner.Attribute("kind") == "localizationSource"
            ? name is "key" or "source" or "context" or "standalone"
            : name is "key" or "text" or "source_revision" or "confirmation";
        if (owner.Name == "enum") throw Invalid("An enum cannot declare fields");
        Names.CheckField(edit.Name);
        var added = edit.Action == SchemaAction.Add;
        var field = added ? new XElement("field", new XAttribute("no", edit.No ?? NextNumber(owner)),
            new XAttribute("name", edit.Name)) : Member(owner, edit.Name);
        var before = added ? null : Xml(field);
        var subject = $"{edit.Owner}.{edit.Name}";
        string? after;
        switch (edit.Action)
        {
            case SchemaAction.Add:
                PatchField(field, edit);
                if (field.Attribute("type") == null) throw Invalid("A new field needs a type");
                if (members.ContainsKey((owner, edit.Name))) throw Invalid($"Field {subject} already exists");
                if (edit.Fill != null)
                {
                    if (((string)field.Attribute("type")!).EndsWith("[]", StringComparison.Ordinal) ||
                        ElementType(edit.Owner.Table, field)?.Name == "struct")
                        throw Invalid("Fill a new scalar or enum member with a literal");
                    fills.Add((owner, field, edit.Fill));
                }
                Append(owner, field);
                after = Xml(field);
                break;
            case SchemaAction.Update:
                var original = new XElement(field);
                PatchField(field, edit);
                ValidateFieldChange(edit, original, field);
                after = Xml(field);
                break;
            case SchemaAction.Rename:
                if (edit.To == null) throw Invalid("Specify the new field name");
                Names.CheckField(edit.To);
                if (members.ContainsKey((owner, edit.To))) throw Invalid($"Field {edit.Owner}.{edit.To} already exists");
                field.SetAttributeValue("name", edit.To);
                renamed.Add(field, edit.To);
                after = Xml(field);
                break;
            case SchemaAction.Drop:
                after = Reserve(field);
                break;
            default: throw Invalid("Unknown field action");
        }
        changes.Add(new(Op("field", edit.Action), FileOf(owner).Path, subject, before, after));
    }

    private static string Reserve(XElement member)
    {
        var reserved = new XElement("reserved", new XAttribute("no", (string)member.Attribute("no")!),
            new XAttribute("name", Name(member)));
        member.ReplaceWith(reserved);
        return Xml(reserved);
    }

    private void PatchField(XElement field, FieldEdit edit)
    {
        var seen = new HashSet<string>();
        foreach (var name in edit.Unset ?? [])
        {
            if (name == "type" || !FieldEdit.Attributes.Contains(name) || !seen.Add(name) || field.Attribute(name) == null)
                throw Invalid($"Cannot unset missing, required or repeated attribute '{name}'");
            field.Attribute(name)!.Remove();
        }
        if (edit.Set != null)
            foreach (var (name, value) in edit.Set.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!FieldEdit.Attributes.Contains(name) || !seen.Add(name))
                    throw Invalid($"Unknown or overlapping field attribute '{name}'");
                if (field.Attribute(name) is { } original) uses.Remove(original);
                field.SetAttributeValue(name, XmlConvert.VerifyXmlChars(value));
            }
        if (seen.Count == 0) throw Invalid("Specify set or unset attributes");
    }

    private void ValidateFieldChange(FieldEdit edit, XElement before, XElement after)
    {
        var oldType = (string)before.Attribute("type")!;
        var newType = (string)after.Attribute("type")!;
        if (edit.Convert != (oldType != newType))
            throw Invalid("Specify --convert exactly when changing a field type");
        var oldArray = oldType.EndsWith("[]", StringComparison.Ordinal);
        var newArray = newType.EndsWith("[]", StringComparison.Ordinal);
        var sheet = (string?)after.Attribute("layout") == "sheet";
        var move = sheet != ((string?)before.Attribute("layout") == "sheet");
        var keys = (edit.Set?.Keys ?? []).Concat(edit.Unset ?? []);
        if (edit.Relayout != move || move && (edit.Convert || !oldArray ||
            keys.Any(k => k is not ("layout" or "maxItems"))))
            throw Invalid("Use --relayout only for a separate array layout and capacity change");
        if (edit.Promote != (!oldArray && newArray) || oldArray && !newArray)
            throw Invalid("Use --promote to map a scalar to slot zero. An array cannot become a scalar");
        if (edit.Convert && (ElementType(edit.Owner.Table, before)?.Name == "struct" ||
                             ElementType(edit.Owner.Table, after)?.Name == "struct"))
            throw Invalid("Converting a struct requires an explicit member migration");
        if (edit.Convert && before.Attribute("default") is { } original &&
            (string?)after.Attribute("default") == original.Value && Scalars.TypeOf(newType) is { } scalar)
            Scalars.CheckConversion(Scalars.TypeOf(oldType), new Field(1, edit.Name, new ScalarFieldType(scalar)), original.Value);
        var shrinking = !sheet && !move && oldArray &&
            int.TryParse((string?)before.Attribute("maxItems"), NumberStyles.None, CultureInfo.InvariantCulture, out var oldMax) &&
            int.TryParse((string?)after.Attribute("maxItems"), NumberStyles.None, CultureInfo.InvariantCulture, out var newMax) &&
            newMax < oldMax;
        if (edit.Drop != shrinking) throw Invalid("Use --drop exactly when removing trailing array columns");
    }

    private void EditType(TypeEdit edit)
    {
        var name = edit.Owner.Type ?? throw Invalid("Expected a type name");
        Names.CheckTable(name);
        var table = edit.Owner.Table == null ? null : Owner(new(edit.Owner.Table));
        var subject = edit.Owner.ToString();
        if (edit.Action == SchemaAction.Add)
        {
            if (edit.Kind is not ("struct" or "enum") || table != null && edit.Directory != null)
                throw Invalid("Expected a struct or enum. Only shared types can have a directory");
            if (definitions.ContainsKey(edit.Owner)) throw Invalid($"Type {subject} already exists");
            var added = table == null ? NewSource(name, edit.Kind, edit.Directory) :
                new XElement(edit.Kind, new XAttribute("name", name));
            if (table != null) Append(table, added);
            if (edit.Comment != null) added.SetAttributeValue("comment", XmlConvert.VerifyXmlChars(edit.Comment));
            definitions.Add(edit.Owner, added);
            changes.Add(new("type.add", FileOf(added).Path, subject, null, Xml(added)));
            return;
        }
        var type = Owner(edit.Owner);
        var file = FileOf(type);
        var before = Xml(type);
        switch (edit.Action)
        {
            case SchemaAction.Update:
                type.SetAttributeValue("comment", edit.Comment == null ? null : XmlConvert.VerifyXmlChars(edit.Comment));
                break;
            case SchemaAction.Rename:
                if (edit.To == null) throw Invalid("Specify the new type name");
                Names.CheckTable(edit.To);
                if (definitions.ContainsKey(new(edit.Owner.Table, edit.To))) throw Invalid($"Type {edit.To} already exists");
                if (table == null)
                {
                    var path = Path.Combine(Path.GetDirectoryName(file.Path)!, $"{edit.To}.{type.Name}.xml");
                    CheckNew(path);
                    file.Path = path;
                }
                type.SetAttributeValue("name", edit.To);
                renamed.Add(type, edit.To);
                break;
            case SchemaAction.Drop:
                removedTypes.Add(type);
                if (table == null) sources.Remove(file);
                else Remove(type);
                break;
            default: throw Invalid("Unknown type action");
        }
        changes.Add(new(Op("type", edit.Action), file.Path, subject, before,
            edit.Action == SchemaAction.Drop ? null : Xml(type)));
    }

    private void EditEnum(EnumEdit edit)
    {
        var owner = Owner(edit.Owner);
        if (owner.Name != "enum") throw Invalid($"Expected an enum definition for '{edit.Owner}'");
        var subject = $"{edit.Owner}.{edit.Name}";
        var added = edit.Action == SchemaAction.Add;
        var value = added ? new XElement("value",
            new XAttribute("no", edit.No ?? throw Invalid("Specify the enum number")),
            new XAttribute("name", XmlConvert.VerifyXmlChars(edit.Name))) : Member(owner, edit.Name);
        var before = added ? null : Xml(value);
        string after;
        if (edit.Action == SchemaAction.Drop) after = Reserve(value);
        else
        {
            if (edit.Action == SchemaAction.Rename) throw Invalid("Enum symbols cannot be renamed");
            value.SetAttributeValue("comment", edit.Comment == null ? null : XmlConvert.VerifyXmlChars(edit.Comment));
            if (added) Append(owner, value);
            after = Xml(value);
        }
        changes.Add(new(Op("enum", edit.Action), FileOf(owner).Path, subject, before, after));
    }
}
