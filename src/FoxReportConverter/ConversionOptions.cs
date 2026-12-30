namespace FoxReportConverter;

public sealed class ConversionOptions
{
    /// <summary>Overrides the code page recorded in the file.</summary>
    public int? CodePage { get; init; }
    /// <summary>Additional folders to search for pictures.</summary>
    public IReadOnlyList<string> ImageFolders { get; init; } = [];
    /// <summary>Paper to assume if the report does not record one.</summary>
    public string DefaultPaper { get; init; } = "A4";
}

/// <summary>Collects things that could not be carried over exactly.</summary>
public sealed class Diagnostics
{
    private readonly List<string> _warnings = [];
    public IReadOnlyList<string> Warnings => _warnings;
    public void Warn(string message) { if (!_warnings.Contains(message)) _warnings.Add(message); }
}
