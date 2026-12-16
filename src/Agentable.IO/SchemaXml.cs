using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Agentable.Core;

namespace Agentable.IO;

public static class SchemaXml
{
    public static TableSchema Load(string path)
    {
        try
        {
            using var input = XmlReader.Create(path, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            var root = XDocument.Load(input, LoadOptions.SetLineInfo).Root!;
            if (root.Name != "table")
                throw Bad(root, "The root element must be table");
            Check(root, "name", "index", "comment");
            var name = Required(root, "name");
            if (Path.GetFileName(path) != name + ".table.xml")
                throw Bad(root, $"The file must be named {name}.table.xml");

            List<Field> fields = [];
            List<Reserved> reserved = [];
            foreach (var node in root.Elements())
            {
                if (node.HasElements)
                    throw Bad(node, "Nested elements are not supported");
                if (node.Name == "field")
                {
                    Check(node, "no", "name", "type", "comment", "default", "min", "max", "minLength", "maxLength", "unique");
                    fields.Add(new Field(Number(node, "no"), Required(node, "name"),
                        Scalars.TypeOf(Required(node, "type")), (string?)node.Attribute("comment"),
                        (string?)node.Attribute("default"), (string?)node.Attribute("min"), (string?)node.Attribute("max"),
                        OptionalNumber(node, "minLength"), OptionalNumber(node, "maxLength"),
                        (string?)node.Attribute("unique") switch
                        {
                            null or "false" => false,
                            "true" => true,
                            _ => throw Bad(node, "The unique attribute must be true or false")
                        }));
                }
                else if (node.Name == "reserved")
                {
                    Check(node, "no", "name");
                    reserved.Add(new Reserved(Number(node, "no"), Required(node, "name")));
                }
                else throw Bad(node, $"Unknown element {node.Name}");
            }
            var table = new TableSchema(name, Required(root, "index"), fields, reserved, (string?)root.Attribute("comment"));
            table.Validate();
            return table;
        }
        catch (XmlException ex)
        {
            throw new TableError("XML", ex.Message, path, $"L{ex.LineNumber}");
        }
        catch (TableError ex)
        {
            throw new TableError(ex.Code, ex.Message, path, ex.Location, ex.Field);
        }
    }

    public static void Create(string path, TableSchema schema)
    {
        schema.Validate();
        var root = new XElement("table", new XAttribute("name", schema.Name), new XAttribute("index", schema.Index),
            Attr("comment", schema.Comment),
            schema.Reserved.Select(r => new XElement("reserved", new XAttribute("no", r.No), new XAttribute("name", r.Name))),
            schema.Fields.Select(f => new XElement("field", new XAttribute("no", f.No),
                new XAttribute("name", f.Name), new XAttribute("type", f.TypeName), Attr("comment", f.Comment),
                Attr("default", f.Default), Attr("min", f.Min), Attr("max", f.Max),
                Attr("minLength", f.MinLength), Attr("maxLength", f.MaxLength), f.Unique ? Attr("unique", "true") : null)));
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        new XDocument(root).Save(output);
        static XAttribute? Attr(string key, object? value) => value == null ? null : new(key, value);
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
    private static TableError Bad(XElement element, string message) =>
        new("XML", message, location: $"L{((IXmlLineInfo)element).LineNumber}");
}
