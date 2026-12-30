using System.Xml;

namespace FoxReportConverter.Output;

internal static class XmlText
{
    /// <summary>Drops control characters that XML cannot represent.</summary>
    public static string Clean(string text) => text.All(IsValid) ? text : string.Concat(text.Where(IsValid));
    private static bool IsValid(char c) => XmlConvert.IsXmlChar(c) || char.IsSurrogate(c);
}
