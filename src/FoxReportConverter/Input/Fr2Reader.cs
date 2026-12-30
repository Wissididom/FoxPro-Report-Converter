using System.Text;
using System.Text.RegularExpressions;

namespace FoxReportConverter.Input;

/// <summary>
/// Reads the text form that FoxBin2Prg writes for an FRX. It resembles XML but is not:
/// the attribute values are unescaped, the prologue is a FoxPro comment and there is no root element.
/// </summary>
internal static partial class Fr2Reader
{
    private static readonly string[] MemoTags = ["picture", "tag", "tag2", "penred", "style", "expr", "supexpr", "comment", "user"];

    public static bool LooksLikeFr2(byte[] content) =>
        Encoding.Latin1.GetString(content, 0, Math.Min(content.Length, 4096)).Contains("<Reportes", StringComparison.OrdinalIgnoreCase);

    public static FrxFile Read(byte[] content, int? codePage)
    {
        var text = Encoding.Latin1.GetString(content);
        var isUnicode = codePage is null && IsUtf8(content);
        var declared = CodePagePattern().Match(text);
        var encoding = isUnicode
            ? Encoding.UTF8
            : FoxEncodings.Get(codePage ?? (declared.Success && int.Parse(declared.Groups[1].Value) is > 0 and var cp ? cp : 1252));

        var records = new List<FrxRecord>();
        var position = 0;
        while ((position = text.IndexOf("<Reportes", position, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            position += "<Reportes".Length;
            records.Add(new FrxRecord(ReadRecord(text, ref position), encoding));
        }
        if (records.Count == 0) throw new InvalidDataException("No <Reportes> records were found in the FR2 file.");
        return new FrxFile(records, isUnicode);
    }

    private static Dictionary<string, string> ReadRecord(string text, ref int position)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Attributes run up to the first memo element.
        var firstMemo = text.IndexOf("<picture>", position, StringComparison.OrdinalIgnoreCase);
        if (firstMemo < 0) throw new InvalidDataException("The FR2 file is truncated.");
        foreach (Match match in AttributePattern().Matches(text[position..firstMemo]))
            fields[match.Groups[1].Value] = match.Groups[2].Value;
        position = firstMemo;

        foreach (var tag in MemoTags)
        {
            var open = $"<{tag}><![CDATA[";
            var start = SkipWhitespace(text, position);
            if (string.Compare(text, start, open, 0, open.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
            start += open.Length;
            var end = text.IndexOf("]]>", start, StringComparison.Ordinal);
            if (end < 0) throw new InvalidDataException($"The FR2 file is truncated inside <{tag}>.");
            fields[tag] = text[start..end];
            position = end + 3;
            // Some FoxBin2Prg versions also write the closing tag.
            var close = $"</{tag}>";
            if (string.Compare(text, position, close, 0, close.Length, StringComparison.OrdinalIgnoreCase) == 0) position += close.Length;
        }

        if (fields.TryGetValue("tag", out var tagValue))
            fields["tag"] = ControlCodePattern().Replace(tagValue, m =>
                int.Parse(m.Groups[1].Value) is var code and < 32 ? ((char)code).ToString() : m.Value);
        // TAG2 is plain text for labels, fields and lines/bands of type 5, 6 and 8; Base64 otherwise.
        if (fields.TryGetValue("tag2", out var tag2) && fields.GetValueOrDefault("objtype")?.Trim() is not ("5" or "6" or "8"))
            fields["tag2"] = DecodeBase64(tag2);
        return fields;
    }

    private static int SkipWhitespace(string text, int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
        return position;
    }

    private static string DecodeBase64(string value)
    {
        var buffer = new byte[value.Length];
        return Convert.TryFromBase64String(value, buffer, out var count) ? Encoding.Latin1.GetString(buffer, 0, count) : value;
    }

    private static bool IsUtf8(byte[] content)
    {
        if (content.All(b => b < 0x80)) return false;
        try { new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(content); return true; }
        catch (DecoderFallbackException) { return false; }
    }

    [GeneratedRegex("""CPID="(\d+)["]""")] private static partial Regex CodePagePattern();
    [GeneratedRegex("""(\w+)="([^"]*)["]""")] private static partial Regex AttributePattern();
    [GeneratedRegex(@"\{(\d{1,2})\}")] private static partial Regex ControlCodePattern();
}
