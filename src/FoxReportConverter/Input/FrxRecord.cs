using System.Globalization;
using System.Text;

namespace FoxReportConverter.Input;

/// <summary>One row of an FRX table, independent of whether it came from the binary or the text form.</summary>
public sealed class FrxRecord(IReadOnlyDictionary<string, string> rawFields, Encoding encoding)
{
    /// <summary>Raw values hold one char per source byte (Latin-1) and are decoded on access.</summary>
    public string Text(string name) =>
        rawFields.TryGetValue(name, out var raw) ? encoding.GetString(Encoding.Latin1.GetBytes(raw)) : "";

    public double Number(string name) =>
        rawFields.TryGetValue(name, out var raw) &&
        double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;

    public int Int(string name) => (int)Math.Round(Number(name));

    public bool Flag(string name) =>
        rawFields.TryGetValue(name, out var raw) && raw.Trim().Trim('.').ToUpperInvariant() is "T" or "Y";

    public FrxRecord WithEncoding(Encoding other) => new(rawFields, other);
}

/// <summary>All rows of a report file plus the text encoding they were stored in.</summary>
public sealed record FrxFile(IReadOnlyList<FrxRecord> Records, bool IsUnicode);
