using FoxReportConverter.Expressions;
using FoxReportConverter.Model;

namespace FoxReportConverter.Output;

/// <summary>Assigns the bands to page header, body and footer the way FoxPro prints them. Shared by all document formats.</summary>
internal sealed class PageFlow
{
    public IReadOnlyList<Band> FirstHeader { get; }
    public IReadOnlyList<Band> Header { get; }
    public IReadOnlyList<Band> Body { get; }
    public IReadOnlyList<Band> Footer { get; }
    /// <summary>The title has a page of its own, without page header.</summary>
    public bool TitlePage { get; }

    public PageFlow(Report report, string format, Diagnostics diagnostics)
    {
        IReadOnlyList<Band> Pick(params BandKind[] kinds) => report.Bands.Where(b => kinds.Contains(b.Kind) && (b.Height > 0 || b.Items.Count > 0)).ToList();
        var title = Pick(BandKind.Title);
        Header = Pick(BandKind.PageHeader, BandKind.ColumnHeader);
        Footer = Pick(BandKind.ColumnFooter, BandKind.PageFooter);
        Body = Pick(BandKind.GroupHeader, BandKind.DetailHeader, BandKind.Detail, BandKind.DetailFooter, BandKind.GroupFooter, BandKind.Summary);
        TitlePage = title.Any(b => b.NewPage);
        FirstHeader = TitlePage ? title : [.. title, .. Header];

        if (report.Page.Columns > 1) diagnostics.Warn($"{format}: the report has {report.Page.Columns} columns; the template shows only the first.");
        if (report.Items.Any(i => i.PrintWhen.Length > 0)) diagnostics.Warn($"{format}: print-when conditions have no effect in a template; they are only noted in each object's description.");
    }

    public bool HasTitle => FirstHeader.Count != Header.Count || TitlePage;

    /// <summary>A page break belongs before this body band.</summary>
    public static bool BreaksBefore(Band band) => band.NewPage && band.Kind == BandKind.Summary;

    /// <summary>
    /// Labels were sized with 96 dpi screen metrics and have no spare room, so give them some
    /// on the side(s) away from their alignment edge.
    /// </summary>
    public static (double X, double Width) Bounds(TextItem item)
    {
        if (item is not LabelItem) return (item.X, item.Width);
        var extra = item.Width * 0.15 + 200;
        return item.Alignment switch
        {
            TextAlignment.Right => (item.X - extra, item.Width + extra),
            TextAlignment.Center => (item.X - extra / 2, item.Width + extra),
            _ => (item.X, item.Width + extra),
        };
    }

    public static IReadOnlyList<Segment> Content(TextItem item) => item switch
    {
        LabelItem label => [new Segment(SegmentKind.Text, label.Text)],
        FieldItem field => TemplateContent.Of(field),
        _ => [],
    };

    /// <summary>What the visible placeholder cannot show in full; stored as the object's description (alternative text).</summary>
    public static string? Describe(ReportItem item)
    {
        var lines = new List<string>();
        if (item is FieldItem field)
        {
            lines.Add("Expression: " + (field.Total == TotalKind.None ? field.Expression : $"{field.Total.ToString().ToUpperInvariant()}({field.Expression})"));
            if (field.Picture.Length > 0) lines.Add("Format: " + field.Picture);
        }
        if (item is PictureItem { Expression.Length: > 0 } picture) lines.Add("Picture: " + picture.Expression);
        if (item.PrintWhen.Length > 0) lines.Add("Print when: " + item.PrintWhen);
        return lines.Count == 0 ? null : XmlText.Clean(string.Join("\n", lines));
    }

    public static string PicturePlaceholder(PictureItem picture) =>
        $"«{(picture.FileName.Length > 0 ? picture.FileName : picture.Expression)}»";

    /// <summary>
    /// Where the image goes inside its frame, and which part of it is visible (as fractions of the image).
    /// </summary>
    public static (double X, double Y, double Width, double Height, double CropRight, double CropBottom) Fit(PictureItem p)
    {
        // FoxPro treats pictures as 96 dpi.
        double w = p.Image!.PixelWidth * Fru.PerInch / 96, h = p.Image.PixelHeight * Fru.PerInch / 96;
        switch (p.Mode)
        {
            case PictureMode.Stretch: return (p.X, p.Y, p.Width, p.Height, 0, 0);
            case PictureMode.Zoom:
                var scale = Math.Min(p.Width / w, p.Height / h);
                (w, h) = (w * scale, h * scale);
                return p.Centered ? (p.X + (p.Width - w) / 2, p.Y + (p.Height - h) / 2, w, h, 0, 0) : (p.X, p.Y, w, h, 0, 0);
            default:
                double shownW = Math.Min(w, p.Width), shownH = Math.Min(h, p.Height);
                return (p.X, p.Y, shownW, shownH, 1 - shownW / w, 1 - shownH / h);
        }
    }
}
