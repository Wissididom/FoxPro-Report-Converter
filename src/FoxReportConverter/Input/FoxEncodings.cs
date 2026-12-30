using System.Text;

namespace FoxReportConverter.Input;

internal static class FoxEncodings
{
    static FoxEncodings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static Encoding Get(int codePage) => Encoding.GetEncoding(codePage);

    /// <summary>Maps the language driver byte (offset 29 of a DBF header) to a code page.</summary>
    public static int FromLanguageDriver(byte id) => id switch
    {
        0x01 => 437, 0x02 => 850, 0x03 => 1252, 0x04 => 10000,
        0x64 => 852, 0x65 => 866, 0x66 => 865, 0x67 => 861, 0x6A => 737, 0x6B => 857,
        0x78 => 950, 0x79 => 949, 0x7A => 936, 0x7B => 932, 0x7C => 874,
        0x7D => 1255, 0x7E => 1256, 0x96 => 10007, 0x97 => 10029, 0x98 => 10006,
        0xC8 => 1250, 0xC9 => 1251, 0xCA => 1254, 0xCB => 1253,
        _ => 1252,
    };

    /// <summary>Maps a Windows font charset (FRX field RESOID) to a code page, or null for "use the file's".</summary>
    public static int? FromCharset(int charset) => charset switch
    {
        128 => 932, 129 => 949, 134 => 936, 136 => 950, 161 => 1253, 162 => 1254, 163 => 1258,
        177 => 1255, 178 => 1256, 186 => 1257, 204 => 1251, 222 => 874, 238 => 1250,
        _ => null,
    };
}
