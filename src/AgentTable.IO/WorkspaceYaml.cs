using System.Text.RegularExpressions;
using AgentTable.Core;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace AgentTable.IO;

public static class WorkspaceYaml
{
    public static WorkspaceSettings Load(string root) => Load(root, out _);

    public static WorkspaceSettings Load(string root, out byte[] hash)
    {
        hash = [];
        var path = Path.Combine(root, "agenttable.yaml");
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new TableError("YAML", "Expected a regular workspace configuration file", path);
        }
        catch (FileNotFoundException) { return FromBytes(root, null); }
        var bytes = File.ReadAllBytes(path);
        hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return FromBytes(root, bytes);
    }

    public static WorkspaceSettings FromBytes(string root, byte[]? bytes)
    {
        Dictionary<string, string> options = new(StringComparer.Ordinal);
        Dictionary<string, OutputDirectories> targets = new(StringComparer.Ordinal);
        var settings = new WorkspaceSettings(WorkspaceSettings.DefaultPackage, options, targets);
        if (bytes == null) return settings;
        var path = Path.Combine(root, "agenttable.yaml");
        using var input = new StreamReader(new MemoryStream(bytes, writable: false));
        var parser = new Parser(input);
        try
        {
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            foreach (var key in Keys(parser))
            {
                switch (key.Value)
                {
                    case "package":
                        var package = Read<Scalar>(parser);
                        try { WorkspaceSettings.CheckPackage(package.Value); }
                        catch (TableError ex) { throw At(package, ex.Code, ex.Message); }
                        settings = settings with { Package = package.Value };
                        break;
                    case "options":
                        foreach (var option in Keys(parser))
                        {
                            var value = Read<Scalar>(parser);
                            try { WorkspaceSettings.CheckOption(option.Value, value.Value); }
                            catch (TableError ex) { throw At(option, ex.Code, ex.Message); }
                            options.Add(option.Value, value.Value);
                        }
                        break;
                    case "localization":
                        Dictionary<string, LocalePolicy> locales = [];
                        foreach (var section in Keys(parser))
                        {
                            if (section.Value != "locales") throw At(section, "YAML", "Expected locales");
                            foreach (var locale in Keys(parser))
                            {
                                if (!CatalogSchema.ValidLocale(locale.Value)) throw At(locale, "LOCALE", $"Invalid locale '{locale.Value}'");
                                foreach (var entry in Keys(parser))
                                {
                                    if (entry.Value != "enabled") throw At(entry, "YAML", "Expected enabled");
                                    var value = Read<Scalar>(parser);
                                    if (value.Value is not ("true" or "false")) throw At(value, "YAML", "Expected true or false");
                                    locales.Add(locale.Value, new(value.Value == "true"));
                                }
                                if (!locales.ContainsKey(locale.Value)) throw At(locale, "YAML", $"Missing enabled for {locale.Value}");
                            }
                        }
                        settings = settings with { Localization = new(locales) };
                        break;
                    case "targets":
                        foreach (var target in Keys(parser))
                        {
                            var name = target.Value;
                            if (!Regex.IsMatch(name, @"\A[A-Za-z][A-Za-z0-9_-]*\z"))
                                throw At(target, "YAML", $"Invalid target name '{name}'");
                            var paths = ReadOutput(parser, target, root);
                            try { settings.CheckDirectories(name, paths); }
                            catch (TableError ex) { throw At(target, ex.Code, ex.Message); }
                            targets.Add(name, paths);
                        }
                        break;
                    default: throw At(key, "YAML", $"Unknown workspace property '{key.Value}'");
                }
            }
            parser.Consume<DocumentEnd>();
            parser.Consume<StreamEnd>();
            return settings;
        }
        catch (YamlException ex)
        {
            throw new TableError("YAML", ex.Message, path, $"L{ex.Start.Line}");
        }
        catch (TableError ex)
        {
            throw new TableError(ex.Code, ex.Message, path, ex.Location);
        }
    }

    private static OutputDirectories ReadOutput(IParser parser, Scalar target, string root)
    {
        string? proto = null, json = null, mode = null;
        foreach (var option in Keys(parser))
        {
            if (option.Value == "localization")
            {
                mode = Read<Scalar>(parser).Value;
                if (mode is not ("all" or "source" or "none"))
                    throw At(option, "LOCALIZATION_TARGET", $"Invalid localization mode for target '{target.Value}'");
                continue;
            }
            if (option.Value is not ("protoOut" or "jsonOut"))
                throw At(option, "YAML", $"Unknown target property '{option.Value}'");
            var directory = Read<Scalar>(parser);
            string output;
            try { output = OutputDirectories.Resolve(directory.Value, root); }
            catch (TableError ex) { throw At(directory, ex.Code, ex.Message); }
            if (File.Exists(output)) throw At(directory, "OUTPUT", $"Output path '{output}' is a file");
            if (option.Value == "protoOut") proto = output;
            else json = output;
        }
        if (proto == null || json == null)
            throw At(target, "YAML", $"Target '{target.Value}' requires both protoOut and jsonOut");
        return new(proto, json) { Localization = mode };
    }

    // Only consume the fixed mapping structure and literal strings. Never resolve aliases or application tags.
    private static IEnumerable<Scalar> Keys(IParser parser)
    {
        Read<MappingStart>(parser);
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            var key = Read<Scalar>(parser);
            if (!names.Add(key.Value)) throw At(key, "YAML", $"Duplicate key '{key.Value}'");
            yield return key;
        }
    }

    private static T Read<T>(IParser parser) where T : NodeEvent
    {
        var node = parser.Consume<T>();
        if (!node.Anchor.IsEmpty || !node.Tag.IsEmpty)
            throw At(node, "YAML", "YAML anchors and tags are unsupported");
        return node;
    }

    private static TableError At(NodeEvent node, string code, string message) =>
        new(code, message, location: $"L{node.Start.Line}");
}
