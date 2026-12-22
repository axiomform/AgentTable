using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AgentTable.Core;

public sealed record SourceText(string Key, string Source, string? Context, string SourceRevision,
    IReadOnlySet<string> Parameters, int Row, bool Standalone)
{
    public static SourceText Read(string locale, DataRow row)
    {
        var key = (string)row.Values["key"];
        var source = (string)row.Values["source"];
        var context = (string?)row.Values.GetValueOrDefault("context");
        return new(key, source, context, Digest("agenttable.source.v1", locale, key, source, context ?? ""),
            ParametersOf(source), row.SourceRow, row.Values.GetValueOrDefault("standalone") is true);
    }

    public static void CheckLiteral(TableSchema schema, string field, string text)
    {
        if (schema.IsEvidence(field) && (text.Length != 64 || !text.All(char.IsAsciiHexDigitLower)))
            throw new TableError("TRANSLATION_EVIDENCE", $"Invalid {field} for {schema.Locale}, expected 64 lowercase hexadecimal digits");
        if (schema.IsSource && field == "source" || schema.IsTranslation && field == "text")
        {
            if (string.IsNullOrWhiteSpace(text)) throw new TableError("REQUIRED", $"Blank {field} for {schema.Locale}");
            if (schema.IsSource) ParametersOf(text);
        }
    }

    private static HashSet<string> ParametersOf(string text)
    {
        HashSet<string> names = [];
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('{' or '}')) continue;
            if (i + 1 < text.Length && text[i + 1] == text[i]) { i++; continue; }
            var offset = i;
            if (text[i] == '{' && ++i < text.Length && char.IsAsciiLetterLower(text[i]))
            {
                while (++i < text.Length && (char.IsAsciiLetterLower(text[i]) || char.IsAsciiDigit(text[i]) || text[i] == '_')) { }
                if (i < text.Length && text[i] == '}')
                {
                    names.Add(text[(offset + 1)..i]);
                    continue;
                }
            }
            throw new TableError("SOURCE_TEMPLATE", $"Invalid template at UTF-16 offset {offset}");
        }
        return names;
    }

    private static string Digest(params string[] parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var part in parts)
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public string Confirm(string locale, string text) =>
        Digest("agenttable.confirm.v1", locale, Key, SourceRevision, text);

    public Translation Review(string locale, DataRow? translation)
    {
        if (translation == null) return new("Missing", null, null, ["Missing translation row"]);
        var values = translation.Values;
        var text = (string)values["text"];
        var revision = (string?)values.GetValueOrDefault("source_revision");
        var confirmation = (string?)values.GetValueOrDefault("confirmation");
        List<string> reasons = [];
        try
        {
            var actual = ParametersOf(text);
            Difference("Missing", Parameters.Except(actual));
            Difference("Unexpected", actual.Except(Parameters));
        }
        catch (TableError error) { reasons.Add(error.Message); }
        var invalid = reasons.Count > 0;
        var changed = revision != null && revision != SourceRevision;
        if (changed) reasons.Add("Source text or context changed");
        if (revision == null) reasons.Add("Missing source_revision");
        if (confirmation == null) reasons.Add("Missing confirmation");
        else if (revision != null && confirmation != Digest("agenttable.confirm.v1", locale, Key, revision, text))
            reasons.Add("Translation changed since confirmation");
        return new(invalid ? "Invalid" : changed ? "Changed" : reasons.Count > 0 ? "Unconfirmed" : "Current",
            text, revision, reasons);

        void Difference(string label, IEnumerable<string> names)
        {
            var list = names.Order(StringComparer.Ordinal).ToArray();
            if (list.Length > 0) reasons.Add($"{label} parameters: {string.Join(", ", list)}");
        }
    }
}

public sealed record Translation(string Status, string? Text, string? RecordedSourceRevision, IReadOnlyList<string> Reasons)
{
    public static readonly IReadOnlyList<string> States = ["Missing", "Invalid", "Changed", "Unconfirmed", "Current"];
    public string Code => "TRANSLATION_" + Status.ToUpperInvariant();
}

public sealed record TextEdit(string Op, string Key, string SourceRevision, string? Expect, string? Text);
public sealed record TextValue(string? Text, string Status);
public sealed record TextChange(string Op, string Key, TextValue Before, TextValue After);
public sealed record TextImpact(int Added, int Updated, int Confirmed);
public sealed record TextWrite(string Revision, string? Backup, TextImpact Impact, IReadOnlyList<TextChange> Changes);
