using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using AgentTable.Application;
using AgentTable.Core;

namespace AgentTable.Cli;

public sealed partial class CliApp
{
    private static Option<string> SchemaOption(string flag, string description) => new(flag) { Description = description };

    private void SchemaWrite(Command parent, Command command, Func<ParseResult, IReadOnlyList<SchemaEdit>>? edits,
        Argument<string>? restoreId = null)
    {
        var preview = new Option<bool>("--dry-run") { Description = "Validate the plan and return data.planRevision without writing" };
        var match = SchemaOption("--if-match", "Required to publish. Use data.planRevision from the same preview");
        command.Add(preview);
        command.Add(match);
        command.SetAction(p =>
        {
            var path = p.GetValue(workspace)!;
            var dryRun = p.GetValue(preview);
            var revision = p.GetValue(match);
            if (edits != null) Print(p, Workspace.EditSchema(path, edits(p), dryRun, revision));
            else Print(p, Workspace.RestoreSchema(path, restoreId == null ? null : p.GetValue(restoreId), dryRun, revision));
        });
        parent.Add(command);
    }

    private void RegisterSchemaChanges(Command schema)
    {
        var name = new Argument<string>("name");
        var member = SchemaOption("--field", "Limit the query to one field or enum symbol");
        var local = SchemaOption("--local", "Inspect this type declared inside the named table");
        var refs = new Command("refs", "Find bound XML references and physical column occurrences") { name, member, local };
        refs.SetAction(p => Print(p, Workspace.SchemaReferences(p.GetValue(workspace)!, p.GetValue(name)!,
            p.GetValue(local), p.GetValue(member))));
        schema.Add(refs);

        var file = SchemaOption("--file", "UTF-8 JSON operations relative to the process directory");
        var stdin = new Option<bool>("--stdin") { Description = "Read JSON operations from standard input" };
        var apply = new Command("apply", "Validate and publish one workspace-wide batch of schema changes") { file, stdin };
        examples[apply] = """
            Supply exactly one of --file and --stdin. Example for a table named Item
            {"operations":[
              {"op":"field.add","table":"Item","name":"weight","type":"int","min":"0","default":"0"},
              {"op":"rule.add","table":"Item","rule":{"type":"rowCount","min":0}}
            ]}

            Use field, type, enum and rule operations. Address existing declarations by original names.
            Preview with --dry-run --json. Review changes, files, tables and exports.
            Publish the same batch with --if-match set to data.planRevision.
            """;
        SchemaWrite(schema, apply, p => SchemaJson.Read(p.GetValue(file), p.GetValue(stdin), input));

        var table = new Argument<string>("table");
        var key = new Argument<string>("field");
        SchemaWrite(schema, new("rekey", "Change a table's primary key and verify dependent keys") { table, key },
            p => [new RekeyEdit(p.GetValue(table)!, p.GetValue(key)!)]);
        var backup = new Argument<string>("id") { Description = "The backup.id returned by schema publication" };
        SchemaWrite(schema, new("restore", "Restore an unchanged schema backup group and back up the replaced files") { backup },
            null, backup);
        SchemaWrite(schema, new("recover", "Roll back an interrupted schema publication using its journal"), null);
        RegisterFieldChanges(schema);
        RegisterTypeChanges(schema);
        RegisterRuleChanges(schema);
    }

    private static Dictionary<string, Option<string>> Properties(IEnumerable<string> names) =>
        names.ToDictionary(name => name, name =>
            SchemaOption("--" + JsonNamingPolicy.KebabCaseLower.ConvertName(name), $"Set the XML {name} attribute"));

    private static Dictionary<string, string> Values(ParseResult parse, Dictionary<string, Option<string>> options) =>
        options.Where(pair => parse.GetResult(pair.Value) != null).ToDictionary(p => p.Key, p => parse.GetValue(p.Value)!);

    private void RegisterFieldChanges(Command schema)
    {
        var group = new Command("field", "Edit fields in tables and in shared or local structs");
        schema.Add(group);
        var owner = new Argument<string>("owner") { Description = "Table name or shared struct name with --shared" };
        var field = new Argument<string>("field");
        var shared = new Option<bool>("--shared") { Description = "Use the named shared struct as owner" };
        var local = SchemaOption("--local", "Use this struct inside the named table");
        SchemaOwner Scope(ParseResult p)
        {
            var name = p.GetValue(owner)!;
            if (p.GetValue(shared) && p.GetValue(local) != null)
                throw new TableError("ARGUMENT", "Choose either --shared or --local");
            return p.GetValue(shared) ? new(null, name) : new(name, p.GetValue(local));
        }

        var options = Properties(FieldEdit.Attributes);
        options["type"].Description = "Scalar, named type or array type";
        var no = new Option<int?>("--no") { Description = "Unused field number, otherwise allocate the next legal number" };
        var fill = SchemaOption("--fill", "Write one literal to the new scalar or enum member on existing elements");
        var add = new Command("add", "Append a field and migrate its columns") { owner, field, shared, local, no, fill };
        foreach (var option in options.Values) add.Add(option);
        SchemaWrite(group, add, p => [new FieldEdit(SchemaAction.Add, Scope(p), p.GetValue(field)!, Values(p, options),
            No: p.GetValue(no), Fill: p.GetValue(fill))]);

        var unset = Many("--unset", "Remove an XML attribute using its exact XML name");
        var convert = new Option<bool>("--convert") { Description = "Confirm a lossless type conversion" };
        var drop = new Option<bool>("--drop") { Description = "Confirm removal of trailing array columns and their data" };
        var relayout = new Option<bool>("--relayout") { Description = "Move an array between columns and a sheet" };
        var promote = new Option<bool>("--promote") { Description = "Map a scalar to array slot zero (requires --convert)" };
        var update = new Command("update", "Set or remove field attributes")
            { owner, field, shared, local, unset, convert, drop, relayout, promote };
        foreach (var option in options.Values) update.Add(option);
        SchemaWrite(group, update, p => [new FieldEdit(SchemaAction.Update, Scope(p), p.GetValue(field)!,
            Values(p, options), p.GetValue(unset), Convert: p.GetValue(convert), Drop: p.GetValue(drop),
            Relayout: p.GetValue(relayout), Promote: p.GetValue(promote))]);

        var to = new Argument<string>("to");
        SchemaWrite(group, new("rename", "Keep the field number, data and bound references")
            { owner, field, to, shared, local }, p => [new FieldEdit(SchemaAction.Rename, Scope(p), p.GetValue(field)!, To: p.GetValue(to))]);
        SchemaWrite(group, new("drop", "Remove the field and its data, reserving its number and name")
            { owner, field, shared, local }, p => [new FieldEdit(SchemaAction.Drop, Scope(p), p.GetValue(field)!)]);
    }

    private void RegisterTypeChanges(Command schema)
    {
        var types = new Command("type", "Manage shared or table-local type definitions");
        var symbols = new Command("enum", "Edit enum values while preserving reserved numbers and names");
        schema.Add(types);
        schema.Add(symbols);
        var name = new Argument<string>("type");
        var table = SchemaOption("--table", "Select a local type in this table (shared by default)");
        var directory = SchemaOption("--dir", "Workspace-relative directory for a new shared type");
        var kind = Required("--kind", "Definition kind, struct or enum");
        var members = Many("--field", "Struct field name:type or name:type[]:maxItems");
        var values = Many("--value", "Enum symbol and number as SYMBOL=0");
        var comment = SchemaOption("--comment", "Literal XML comment attribute");
        var unset = SchemaOption("--unset", "Remove the comment attribute");
        SchemaOwner Scope(ParseResult p) => new(p.GetValue(table), p.GetValue(name));
        string? Comment(ParseResult p)
        {
            if (p.GetValue(unset) == "comment" && p.GetValue(comment) == null) return null;
            if (p.GetValue(unset) == null && p.GetValue(comment) is { } value) return value;
            throw new TableError("ARGUMENT", "Specify --comment or --unset comment");
        }
        SchemaWrite(types, new("add", "Declare a struct with --field or an enum with --value")
            { name, table, directory, kind, members, values, comment }, p =>
        {
            var owner = Scope(p);
            var definition = p.GetValue(kind)!;
            List<SchemaEdit> changes = [new TypeEdit(SchemaAction.Add, owner, definition, Comment: p.GetValue(comment),
                Directory: p.GetValue(directory))];
            foreach (var spec in p.GetValue(members) ?? [])
            {
                var parts = spec.Split(':');
                if (definition != "struct" || parts.Length is not (2 or 3))
                    throw new TableError("ARGUMENT", "Use --field name:type or name:type[]:maxItems for a struct");
                var attributes = new Dictionary<string, string> { ["type"] = parts[1] };
                if (parts.Length == 3) attributes.Add("maxItems", parts[2]);
                changes.Add(new FieldEdit(SchemaAction.Add, owner, parts[0], attributes));
            }
            foreach (var (symbol, literal) in Pairs(p, values))
            {
                if (definition != "enum" || !int.TryParse(literal, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                    throw new TableError("ARGUMENT", "Use --value SYMBOL=number for an enum");
                changes.Add(new EnumEdit(SchemaAction.Add, owner, symbol, number));
            }
            return changes;
        });
        SchemaWrite(types, new("update", "Set or remove a type comment") { name, table, comment, unset },
            p => [new TypeEdit(SchemaAction.Update, Scope(p), Comment: Comment(p))]);
        var to = new Argument<string>("to");
        SchemaWrite(types, new("rename", "Rename a type and its bound uses") { name, to, table },
            p => [new TypeEdit(SchemaAction.Rename, Scope(p), To: p.GetValue(to))]);
        SchemaWrite(types, new("drop", "Remove a type with no remaining uses") { name, table },
            p => [new TypeEdit(SchemaAction.Drop, Scope(p))]);

        var value = new Argument<string>("symbol");
        var no = new Option<int>("--no") { Required = true, Description = "Unused enum number" };
        SchemaWrite(symbols, new("add", "Append an enum symbol") { name, value, table, no, comment },
            p => [new EnumEdit(SchemaAction.Add, Scope(p), p.GetValue(value)!, p.GetValue(no), p.GetValue(comment))]);
        SchemaWrite(symbols, new("update", "Set or remove an enum symbol comment") { name, value, table, comment, unset },
            p => [new EnumEdit(SchemaAction.Update, Scope(p), p.GetValue(value)!, Comment: Comment(p))]);
        SchemaWrite(symbols, new("drop", "Retire an unused symbol and reserve its number and name") { name, value, table },
            p => [new EnumEdit(SchemaAction.Drop, Scope(p), p.GetValue(value)!)]);
    }

    private void RegisterRuleChanges(Command schema)
    {
        var group = new Command("rule", "Manage table rules and workspace-wide uniqueAcross rules");
        schema.Add(group);
        var name = new Argument<string>("owner") { Description = "Table name or rules file stem with --global" };
        var global = new Option<bool>("--global") { Description = "Edit a workspace rules file" };
        var directory = SchemaOption("--dir", "Workspace-relative directory for a new global rules file");
        var type = Required("--type", "unique, sequence, rowCount or uniqueAcross");
        var index = new Argument<int>("index") { Description = "Original zero-based rule index" };
        var expect = Required("--expect", "Rule digest from schema show or schema rules");
        var options = Properties(["fields", "field", "start", "step", "groupBy", "min", "max"]);
        var add = new Command("add", "Append a rule") { name, global, directory, type };
        var update = new Command("update", "Replace the complete selected rule") { name, index, global, expect, type };
        foreach (var option in options.Values)
        {
            add.Add(option);
            update.Add(option);
        }
        SchemaWrite(group, add, p => [new RuleEdit(SchemaAction.Add, p.GetValue(name)!, p.GetValue(global),
            p.GetValue(type), Values(p, options), Directory: p.GetValue(directory))]);
        SchemaWrite(group, update, p => [new RuleEdit(SchemaAction.Update, p.GetValue(name)!, p.GetValue(global),
            p.GetValue(type), Values(p, options), p.GetValue(index), p.GetValue(expect))]);
        SchemaWrite(group, new("drop", "Remove the selected rule") { name, index, global, expect },
            p => [new RuleEdit(SchemaAction.Drop, p.GetValue(name)!, p.GetValue(global),
                Index: p.GetValue(index), Expect: p.GetValue(expect))]);
    }
}
