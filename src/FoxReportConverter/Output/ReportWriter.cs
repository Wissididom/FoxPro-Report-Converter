using FoxReportConverter.Model;

namespace FoxReportConverter.Output;

public interface IReportWriter
{
    string FileExtension { get; }
    void Write(Report report, Stream output, Diagnostics diagnostics);
}
