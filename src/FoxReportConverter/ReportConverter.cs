using FoxReportConverter.Input;
using FoxReportConverter.Model;
using FoxReportConverter.Output;

namespace FoxReportConverter;

public enum OutputFormat { FastReport, Docx, Odt, Ott, Pdf }

/// <summary>Entry point of the library.</summary>
public static class ReportConverter
{
    public static IReportWriter CreateWriter(OutputFormat format) => format switch
    {
        OutputFormat.FastReport => new FastReportWriter(),
        OutputFormat.Docx => new DocxWriter(),
        OutputFormat.Odt => new OdtWriter(template: false),
        OutputFormat.Ott => new OdtWriter(template: true),
        OutputFormat.Pdf => new PdfWriter(),
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    /// <summary>Reads a binary report (.frx with its .frt) or a FoxBin2Prg text file (.fr2). The content decides, not the extension.</summary>
    public static Report Load(string path, ConversionOptions? options = null, Diagnostics? diagnostics = null) =>
        ReportLoader.Load(path, options ?? new ConversionOptions(), diagnostics ?? new Diagnostics());

    public static byte[] Convert(Report report, OutputFormat format, Diagnostics? diagnostics = null)
    {
        using var output = new MemoryStream();
        CreateWriter(format).Write(report, output, diagnostics ?? new Diagnostics());
        return output.ToArray();
    }
}
