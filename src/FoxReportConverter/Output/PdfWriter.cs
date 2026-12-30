using FoxReportConverter.Expressions;
using FoxReportConverter.Model;
using SkiaSharp;
using System.Text;

namespace FoxReportConverter.Output;

/// <summary>Draws the layout with placeholders, similar to a print of the report designer.</summary>
public sealed class PdfWriter : IReportWriter
{
    public string FileExtension => ".pdf";

    public void Write(Report report, Stream output, Diagnostics diagnostics)
    {
        var flow = new PageFlow(report, "PDF", diagnostics);
        var pages = Paginate(report, flow);
        using var fonts = new FontCache(diagnostics);
        // SkiaSharp needs to own the end of the stream, so go through memory.
        using var buffer = new MemoryStream();
        using (var document = SKDocument.CreatePdf(buffer, new SKDocumentPdfMetadata { Title = report.Name, Creator = "FoxReportConverter" }))
        {
            for (var i = 0; i < pages.Count; i++)
            {
                using var canvas = document.BeginPage((float)Fru.ToPoints(report.Page.Width), (float)Fru.ToPoints(report.Page.Height));
                var painter = new Painter(canvas, fonts, i + 1, pages.Count);
                foreach (var (band, top) in pages[i]) painter.Draw(band, report.Page.MarginLeft, top);
                document.EndPage();
            }
            document.Close();
        }
        buffer.Position = 0;
        buffer.CopyTo(output);
    }

    private static List<List<(Band Band, double Top)>> Paginate(Report report, PageFlow flow)
    {
        var setup = report.Page;
        var footerTop = setup.Height - setup.MarginBottom - flow.Footer.Sum(b => b.Height);
        var pages = new List<List<(Band, double)>>();
        double y = 0;

        void NewPage(IReadOnlyList<Band> header, bool footer)
        {
            pages.Add([]);
            y = setup.MarginTop;
            foreach (var band in header) Place(band);
            if (!footer) return;
            var bottom = footerTop;
            foreach (var band in flow.Footer) { pages[^1].Add((band, bottom)); bottom += band.Height; }
        }
        void Place(Band band) { pages[^1].Add((band, y)); y += band.Height; }

        NewPage(flow.FirstHeader, footer: !flow.TitlePage);
        if (flow.TitlePage) NewPage(flow.Header, footer: true);
        var bodyTop = y;
        foreach (var band in flow.Body)
        {
            if (y > bodyTop && (PageFlow.BreaksBefore(band) || y + band.Height > footerTop + 1)) { NewPage(flow.Header, footer: true); bodyTop = y; }
            Place(band);
        }
        return pages;
    }

    private sealed class FontCache(Diagnostics diagnostics) : IDisposable
    {
        private readonly Dictionary<(string, bool, bool), SKTypeface> _typefaces = [];

        public SKFont Get(FontSpec spec)
        {
            var key = (spec.Family, spec.Bold, spec.Italic);
            if (!_typefaces.TryGetValue(key, out var typeface))
            {
                typeface = SKTypeface.FromFamilyName(spec.Family, spec.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal,
                    spec.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright) ?? SKTypeface.Default;
                if (typeface.GlyphCount == 0) throw new InvalidOperationException("No usable fonts were found on this system; PDF output needs at least one installed font.");
                if (!typeface.FamilyName.Equals(spec.Family, StringComparison.OrdinalIgnoreCase))
                    diagnostics.Warn($"PDF: font '{spec.Family}' is not installed; '{typeface.FamilyName}' is used.");
                _typefaces[key] = typeface;
            }
            return new SKFont(typeface, (float)spec.Size) { Subpixel = true, Hinting = SKFontHinting.None };
        }

        public void Dispose() { foreach (var typeface in _typefaces.Values) typeface.Dispose(); }
    }

    private sealed class Painter(SKCanvas canvas, FontCache fonts, int pageNumber, int pageCount)
    {
        private static float Pt(double fru) => (float)Fru.ToPoints(fru);
        private static SKColor Color(Rgb c) => new(c.R, c.G, c.B);

        public void Draw(Band band, double left, double top)
        {
            canvas.Save();
            canvas.Translate(Pt(left), Pt(top));
            foreach (var item in band.Items)
                switch (item)
                {
                    case TextItem text: DrawText(text); break;
                    case LineItem line: DrawLine(line); break;
                    case BoxItem box: DrawBox(box); break;
                    case PictureItem picture: DrawPicture(picture); break;
                }
            canvas.Restore();
        }

        // ---- Text ----

        private void DrawText(TextItem item)
        {
            using var font = fonts.Get(item.Font);
            using var paint = new SKPaint { Color = Color(item.Color), IsAntialias = true };
            var frame = SKRect.Create(Pt(item.X), Pt(item.Y), Pt(item.Width), Pt(item.Height));
            if (item.Background is { } background)
            {
                using var fill = new SKPaint { Color = Color(background) };
                canvas.DrawRect(frame, fill);
            }

            var content = string.Concat(PageFlow.Content(item).Select(s => s.Kind switch
            {
                SegmentKind.PageNumber => pageNumber.ToString(),
                SegmentKind.PageCount => pageCount.ToString(),
                _ => s.Display,
            })).Replace("\t", "    ");
            var metrics = font.Metrics;
            var lineHeight = metrics.Descent - metrics.Ascent;
            if (lineHeight <= 0) return;

            List<string> lines;
            canvas.Save();
            if (item is LabelItem) lines = [.. content.Split('\n')];
            else
            {
                lines = Wrap(content, font, frame.Width);
                var visible = Math.Max(1, (int)((frame.Height + lineHeight * 0.3f) / lineHeight));
                if (lines.Count > visible)
                {
                    lines = lines[..visible];
                    lines[^1] = Shorten(lines[^1] + "…", font, frame.Width);
                }
                canvas.ClipRect(SKRect.Create(frame.Left, frame.Top, frame.Width, Math.Max(frame.Height, lineHeight)));
            }

            var y = frame.Top - metrics.Ascent;
            foreach (var line in lines)
            {
                var width = font.MeasureText(line);
                var x = item.Alignment switch
                {
                    TextAlignment.Right => frame.Right - width,
                    TextAlignment.Center => frame.MidX - width / 2,
                    _ => frame.Left,
                };
                DrawRun(line, x, y, font, paint);
                var thickness = Math.Max(0.5f, font.Size / 18);
                if (item.Font.Underline) canvas.DrawRect(SKRect.Create(x, y + font.Size * 0.1f, width, thickness), paint);
                if (item.Font.Strikeout) canvas.DrawRect(SKRect.Create(x, y - font.Size * 0.3f, width, thickness), paint);
                y += lineHeight;
            }
            canvas.Restore();
        }

        /// <summary>Draws a line, switching to another font for characters the chosen one lacks.</summary>
        private void DrawRun(string text, float x, float y, SKFont font, SKPaint paint)
        {
            if (font.ContainsGlyphs(text)) { canvas.DrawText(text, x, y, SKTextAlign.Left, font, paint); return; }
            foreach (var rune in text.EnumerateRunes())
            {
                var piece = rune.ToString();
                using var substitute = font.ContainsGlyphs(piece) ? null : SKFontManager.Default.MatchCharacter(rune.Value);
                using var other = substitute is null ? null : new SKFont(substitute, font.Size) { Subpixel = true };
                canvas.DrawText(piece, x, y, SKTextAlign.Left, other ?? font, paint);
                x += (other ?? font).MeasureText(piece);
            }
        }

        private static string Shorten(string text, SKFont font, float width)
        {
            while (text.Length > 1 && font.MeasureText(text) > width) text = text[..^2] + "…";
            return text;
        }

        private static List<string> Wrap(string text, SKFont font, float width)
        {
            var lines = new List<string>();
            foreach (var paragraph in text.Split('\n'))
            {
                var line = new StringBuilder();
                foreach (var word in paragraph.Split(' '))
                {
                    if (line.Length > 0 && font.MeasureText(line + " " + word) > width) { lines.Add(line.ToString()); line.Clear().Append(word); }
                    else { if (line.Length > 0 || lines.Count == 0 && word.Length == 0) line.Append(' '); line.Append(word); }
                    // A single word that is too long is broken anywhere.
                    while (line.Length > 1 && font.MeasureText(line.ToString()) > width)
                    {
                        var fitting = Math.Clamp(font.BreakText(line.ToString(), width), 1, line.Length - 1);
                        lines.Add(line.ToString(0, fitting));
                        line.Remove(0, fitting);
                    }
                }
                lines.Add(line.ToString());
            }
            return lines;
        }

        // ---- Graphics ----

        private static SKPaint? Pen(PenStyle style, double width, Rgb? color)
        {
            if (style == PenStyle.None) return null;
            var w = Pt(width);
            var unit = Math.Max(w, 0.75f);
            float[]? dashes = style switch
            {
                PenStyle.Dot => [unit, unit * 2],
                PenStyle.Dash => [unit * 4, unit * 2],
                PenStyle.DashDot => [unit * 4, unit * 2, unit, unit * 2],
                PenStyle.DashDotDot => [unit * 4, unit * 2, unit, unit * 2, unit, unit * 2],
                _ => null,
            };
            return new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = w, Color = Color(color ?? Rgb.Black), IsAntialias = true, PathEffect = dashes is null ? null : SKPathEffect.CreateDash(dashes, 0) };
        }

        private void DrawLine(LineItem line)
        {
            using var pen = Pen(line.Pen, line.PenWidth, line.PenColor);
            if (pen is null) return;
            float x = Pt(line.X), y = Pt(line.Y), half = Pt(line.PenWidth) / 2;
            if (line.Horizontal) canvas.DrawLine(x, y + half, x + Pt(line.Width), y + half, pen);
            else canvas.DrawLine(x + half, y, x + half, y + Pt(line.Height), pen);
        }

        private void DrawBox(BoxItem box)
        {
            var half = box.Pen == PenStyle.None ? 0 : Pt(box.PenWidth) / 2;
            var rect = SKRect.Create(Pt(box.X) + half, Pt(box.Y) + half, Math.Max(0, Pt(box.Width) - 2 * half), Math.Max(0, Pt(box.Height) - 2 * half));
            using var shape = box.IsEllipse ? new SKRoundRect(rect, rect.Width / 2, rect.Height / 2) : new SKRoundRect(rect, Pt(box.CornerRadius));
            if (box.SolidFill is { } solid)
            {
                using var fill = new SKPaint { Color = Color(solid), IsAntialias = true };
                canvas.DrawRoundRect(shape, fill);
            }
            else if (box.Fill > FillStyle.Solid) DrawHatch(box, shape);
            using var pen = Pen(box.Pen, box.PenWidth, box.PenColor);
            if (pen is not null) canvas.DrawRoundRect(shape, pen);
        }

        private void DrawHatch(BoxItem box, SKRoundRect shape)
        {
            const float step = 6;
            using var pen = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 0.5f, Color = Color(box.FillColor ?? box.PenColor ?? Rgb.Black), IsAntialias = true };
            var r = shape.Rect;
            canvas.Save();
            canvas.ClipRoundRect(shape);
            if (box.Fill is FillStyle.Horizontal or FillStyle.Cross) for (var y = r.Top; y < r.Bottom; y += step) canvas.DrawLine(r.Left, y, r.Right, y, pen);
            if (box.Fill is FillStyle.Vertical or FillStyle.Cross) for (var x = r.Left; x < r.Right; x += step) canvas.DrawLine(x, r.Top, x, r.Bottom, pen);
            if (box.Fill is FillStyle.ForwardDiagonal or FillStyle.DiagonalCross) for (var x = r.Left - r.Height; x < r.Right; x += step) canvas.DrawLine(x, r.Top, x + r.Height, r.Bottom, pen);
            if (box.Fill is FillStyle.BackwardDiagonal or FillStyle.DiagonalCross) for (var x = r.Left - r.Height; x < r.Right; x += step) canvas.DrawLine(x, r.Bottom, x + r.Height, r.Top, pen);
            canvas.Restore();
        }

        private void DrawPicture(PictureItem picture)
        {
            if (picture.Image is null)
            {
                using var pen = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 0.5f, Color = SKColors.Gray };
                canvas.DrawRect(Pt(picture.X), Pt(picture.Y), Pt(picture.Width), Pt(picture.Height), pen);
                DrawText(new LabelItem { X = picture.X + 100, Y = picture.Y + 100, Width = picture.Width, Height = picture.Height, Text = PageFlow.PicturePlaceholder(picture), Font = new FontSpec("Arial", 7, false, false, false, false), PenColor = new Rgb(128, 128, 128) });
                return;
            }
            using var image = SKImage.FromEncodedData(picture.Image.Bytes);
            var fit = PageFlow.Fit(picture);
            var source = new SKRect(0, 0, (float)(image.Width * (1 - fit.CropRight)), (float)(image.Height * (1 - fit.CropBottom)));
            canvas.DrawImage(image, source, SKRect.Create(Pt(fit.X), Pt(fit.Y), Pt(fit.Width), Pt(fit.Height)), new SKSamplingOptions(SKCubicResampler.Mitchell));
        }
    }
}
