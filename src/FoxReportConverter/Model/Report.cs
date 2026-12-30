namespace FoxReportConverter.Model;

/// <summary>FoxPro Report Units: 1/10000 inch. All model geometry uses them.</summary>
public static class Fru
{
    public const double PerInch = 10000;
    public static double ToPoints(double fru) => fru * 72 / PerInch;
    public static double ToMillimeters(double fru) => fru * 25.4 / PerInch;
    public static double ToPixels(double fru) => fru * 96 / PerInch;
    public static long ToEmu(double fru) => (long)Math.Round(fru * 914400 / PerInch);
    public static int ToTwips(double fru) => (int)Math.Round(fru * 1440 / PerInch);
    public static double FromMillimeters(double mm) => mm * PerInch / 25.4;
}

public enum BandKind { Title, PageHeader, ColumnHeader, GroupHeader, Detail, GroupFooter, ColumnFooter, PageFooter, Summary, DetailHeader, DetailFooter }
public enum TextAlignment { Left, Right, Center }
public enum PenStyle { None = 0, Dot = 1, Dash = 2, DashDot = 3, DashDotDot = 4, Solid = 8 }
public enum FillStyle { None, Solid, Horizontal, Vertical, ForwardDiagonal, BackwardDiagonal, Cross, DiagonalCross }
public enum PictureMode { Clip, Zoom, Stretch }
public enum TotalKind { None, Count, Sum, Average, Lowest, Highest, StandardDeviation, Variance }

public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static readonly Rgb Black = new(0, 0, 0);
    public static readonly Rgb White = new(255, 255, 255);
    public string Hex => $"{R:X2}{G:X2}{B:X2}";
}

public sealed record FontSpec(string Family, double Size, bool Bold, bool Italic, bool Underline, bool Strikeout);

public sealed class Report
{
    public required string Name { get; init; }
    public required PageSetup Page { get; init; }
    public required IReadOnlyList<Band> Bands { get; init; }
    public required IReadOnlyList<ReportVariable> Variables { get; init; }
    /// <summary>Alias that unqualified field names refer to, if the report's data environment names one.</summary>
    public string? MainAlias { get; init; }
    public IEnumerable<ReportItem> Items => Bands.SelectMany(b => b.Items);
    public Band? Find(BandKind kind) => Bands.FirstOrDefault(b => b.Kind == kind);
}

public sealed class PageSetup
{
    public double Width { get; init; }
    public double Height { get; init; }
    public bool Landscape { get; init; }
    /// <summary>Distance from the paper edge to x = 0 of the layout.</summary>
    public double MarginLeft { get; init; }
    public double MarginTop { get; init; }
    public double MarginBottom { get; init; }
    public int Columns { get; init; } = 1;
    public double ColumnWidth { get; init; }
    public double ColumnSpacing { get; init; }
}

public sealed class Band
{
    public required BandKind Kind { get; init; }
    public double Height { get; init; }
    /// <summary>Group expression, or the target alias of a detail band.</summary>
    public string Expression { get; init; } = "";
    /// <summary>1-based nesting level, for group headers and footers.</summary>
    public int GroupLevel { get; init; }
    public bool NewPage { get; init; }
    public bool NewColumn { get; init; }
    public bool ResetPageNumber { get; init; }
    public bool RepeatOnEveryPage { get; init; }
    public bool ConstantHeight { get; init; }
    public List<ReportItem> Items { get; } = [];
}

public abstract class ReportItem
{
    public double X { get; init; }
    /// <summary>Offset from the top of the owning band.</summary>
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public string PrintWhen { get; init; } = "";
    public bool Stretch { get; init; }
    public bool Floats { get; init; }
    public bool FixedToBottom { get; init; }
    public bool RemoveLineIfBlank { get; init; }
    public bool SuppressRepeated { get; init; }
    public Rgb? PenColor { get; init; }
    public Rgb? FillColor { get; init; }
}

public abstract class TextItem : ReportItem
{
    public required FontSpec Font { get; init; }
    public TextAlignment Alignment { get; init; }
    public bool Opaque { get; init; }
    public bool RightToLeft { get; init; }
    public Rgb Color => PenColor ?? Rgb.Black;
    public Rgb? Background => Opaque ? FillColor ?? Rgb.White : null;
}

public sealed class LabelItem : TextItem
{
    public required string Text { get; init; }
}

public sealed class FieldItem : TextItem
{
    public required string Expression { get; init; }
    /// <summary>The format string without its delimiters, e.g. <c>@R 99-9999</c>.</summary>
    public string Picture { get; init; } = "";
    /// <summary>C, N or D as recorded by the report designer.</summary>
    public char DataType { get; init; }
    public TotalKind Total { get; init; }
    public int ResetOn { get; init; }
}

public sealed class LineItem : ReportItem
{
    public bool Horizontal { get; init; }
    public PenStyle Pen { get; init; }
    public double PenWidth { get; init; }
}

public sealed class BoxItem : ReportItem
{
    public PenStyle Pen { get; init; }
    public double PenWidth { get; init; }
    public FillStyle Fill { get; init; }
    public bool Opaque { get; init; }
    /// <summary>Corner radius in 1/96 inch; 99 makes the box an ellipse.</summary>
    public int Curvature { get; init; }
    public Rgb? SolidFill => Fill == FillStyle.Solid ? FillColor ?? Rgb.White : null;
    public bool IsEllipse => Curvature >= 99;
    public double CornerRadius => Math.Min(Curvature * Fru.PerInch / 96, Math.Min(Width, Height) / 2);
}

public sealed class PictureItem : ReportItem
{
    /// <summary>Literal file name as stored in the report, or empty if <see cref="Expression"/> is used.</summary>
    public string FileName { get; init; } = "";
    public string Expression { get; init; } = "";
    public PictureMode Mode { get; init; }
    public bool Centered { get; init; }
    public ImageData? Image { get; init; }
}

/// <summary>A picture in a format all targets accept (PNG or JPEG).</summary>
public sealed record ImageData(byte[] Bytes, string Extension, int PixelWidth, int PixelHeight);

public sealed record ReportVariable(string Name, string Expression, string InitialValue, TotalKind Total, int ResetOn);
