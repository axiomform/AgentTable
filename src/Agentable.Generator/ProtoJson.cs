using System.Text.Encodings.Web;
using System.Text.Json;
using Agentable.Core;

namespace Agentable.Generator;

public static class ProtoJson
{
    public static void Write(Stream stream, TableData table)
    {
        var names = table.Schema.Fields.Select(f => (f.Name, f.JsonName)).ToArray();
        using var json = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        json.WriteStartObject();
        json.WriteStartArray("rows");
        foreach (var row in table.Rows)
        {
            json.WriteStartObject();
            foreach (var (key, jsonName) in names)
            {
                var value = row.Values[key];
                switch (value)
                {
                    case bool b: json.WriteBoolean(jsonName, b); break;
                    case int i: json.WriteNumber(jsonName, i); break;
                    case uint u: json.WriteNumber(jsonName, u); break;
                    case float f: json.WriteNumber(jsonName, f); break;
                    case double d: json.WriteNumber(jsonName, d); break;
                    case string s: json.WriteString(jsonName, s); break;
                    case long or ulong: json.WriteString(jsonName, Scalars.Text(value)); break;
                    default: throw new TableError("PROTOJSON", $"Cannot write field {key} to ProtoJSON");
                }
            }
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
        json.Flush();
        stream.WriteByte((byte)'\n');
    }
}
