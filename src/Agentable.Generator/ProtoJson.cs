using System.Text.Encodings.Web;
using System.Text.Json;
using Agentable.Core;

namespace Agentable.Generator;

internal static class ProtoJson
{
    internal static void Write(Stream stream, ExportSchema schema, IReadOnlyList<DataRow> rows)
    {
        using var json = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        json.WriteStartObject();
        json.WriteStartArray("rows");
        foreach (var row in rows)
            WriteObject(json, schema.Fields, row.Values);
        json.WriteEndArray();
        json.WriteEndObject();
        json.Flush();
        stream.WriteByte((byte)'\n');
    }

    private static void WriteObject(Utf8JsonWriter json, IReadOnlyList<Field> fields, IReadOnlyDictionary<string, object> values)
    {
        json.WriteStartObject();
        foreach (var field in fields)
        {
            if (field.Presence == FieldPresence.Optional && !values.ContainsKey(field.Name)) continue;
            json.WritePropertyName(field.JsonName);
            WriteValue(json, field.Type, values[field.Name]);
        }
        json.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter json, FieldType type, object value)
    {
        switch (type)
        {
            case ArrayFieldType array:
                json.WriteStartArray();
                foreach (var item in (object[])value) WriteValue(json, array.Element, item);
                json.WriteEndArray();
                break;
            case StructSchema structure:
                WriteObject(json, structure.Fields, (IReadOnlyDictionary<string, object>)value);
                break;
            case EnumSchema enumeration:
                json.WriteStringValue(ExportContract.Symbol(enumeration, (string)value));
                break;
            default:
                switch (value)
                {
                    case bool b: json.WriteBooleanValue(b); break;
                    case int i: json.WriteNumberValue(i); break;
                    case uint u: json.WriteNumberValue(u); break;
                    case float f: json.WriteNumberValue(f); break;
                    case double d: json.WriteNumberValue(d); break;
                    case string s: json.WriteStringValue(s); break;
                    case long or ulong: json.WriteStringValue(Scalars.Text(value)); break;
                    default: throw new TableError("PROTOJSON", $"Cannot write {type.Name} to ProtoJSON");
                }
                break;
        }
    }
}
