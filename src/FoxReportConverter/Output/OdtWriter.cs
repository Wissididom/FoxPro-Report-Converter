using FoxReportConverter.Expressions;
using FoxReportConverter.Model;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace FoxReportConverter.Output;

/// <summary>Writes an OpenDocument text (.odt) or text template (.ott), structured like the Word output.</summary>
public sealed class OdtWriter(bool template) : IReportWriter
{
    private static readonly XNamespace Office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static readonly XNamespace Style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
    private static readonly XNamespace Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static readonly XNamespace Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private static readonly XNamespace Fo = "urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0";
    private static readonly XNamespace Svg = "urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0";
    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";
    private static readonly XNamespace Manifest = "urn:oasis:names:tc:opendocument:xmlns:manifest:1.0";

    public string FileExtension => template ? ".ott" : ".odt";
    private string MimeType => "application/vnd.oasis.opendocument.text" + (template ? "-template" : "");

    public void Write(Report report, Stream output, Diagnostics diagnostics)
    {
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        // The type must be the first entry and uncompressed.
        using (var stream = archive.CreateEntry("mimetype", CompressionLevel.NoCompression).Open()) stream.Write(Encoding.ASCII.GetBytes(MimeType));
        new Package(report, new PageFlow(report, template ? "OTT" : "ODT", diagnostics), archive, MimeType).Write();
    }

    private static string Cm(double fru) => (Fru.ToMillimeters(fru) / 10).ToString("0.####", CultureInfo.InvariantCulture) + "cm";
    private static string Pt(double points) => points.ToString("0.##", CultureInfo.InvariantCulture) + "pt";

    /// <summary>Automatic styles of one file, with duplicates merged.</summary>
    private sealed class StyleSheet(string prefix)
    {
        private readonly Dictionary<string, string> _names = [];
        public List<XElement> Elements { get; } = [];

        public string Add(string family, params object?[] content)
        {
            var style = new XElement(Style + "style", new XAttribute(Style + "family", family), content);
            var key = style.ToString(SaveOptions.DisableFormatting);
            if (_names.TryGetValue(key, out var name)) return name;
            _names[key] = name = prefix + (_names.Count + 1);
            style.SetAttributeValue(Style + "name", name);
            Elements.Add(style);
            return name;
        }
    }

    private sealed class Package(Report report, PageFlow flow, ZipArchive archive, string mimeType)
    {
        private readonly Dictionary<ImageData, string> _images = [];
        private readonly List<string> _families = [];
        // Named definitions (dashes, hatches) must live in styles.xml.
        private readonly Dictionary<string, XElement> _definitions = [];
        private int _zIndex;

        public void Write()
        {
            var contentStyles = new StyleSheet("C");
            var body = new List<XElement>();
            if (flow.TitlePage)
                body.Add(new XElement(Text + "p", new XAttribute(Text + "style-name", contentStyles.Add("paragraph", new XElement(Style + "paragraph-properties", new XAttribute(Fo + "break-after", "page"))))));
            body.AddRange(Paragraphs(flow.Body, contentStyles));

            var pageStyles = new StyleSheet("M");
            var master = new XElement(Style + "master-page", new XAttribute(Style + "name", "Standard"), new XAttribute(Style + "page-layout-name", "PageLayout"));
            // The schema prescribes this order.
            if (flow.Header.Count > 0 || flow.HasTitle) master.Add(new XElement(Style + "header", Paragraphs(flow.Header, pageStyles)));
            if (flow.HasTitle) master.Add(new XElement(Style + "header-first", Paragraphs(flow.FirstHeader, pageStyles)));
            if (flow.Footer.Count > 0) master.Add(new XElement(Style + "footer", Paragraphs(flow.Footer, pageStyles)));
            if (flow.Footer.Count > 0 && flow.HasTitle) master.Add(new XElement(Style + "footer-first", Paragraphs(flow.TitlePage ? [] : flow.Footer, pageStyles)));

            Save("content.xml", Root("document-content", FontFaces(), new XElement(Office + "automatic-styles", contentStyles.Elements),
                new XElement(Office + "body", new XElement(Office + "text", body))));

            var page = report.Page;
            static XElement Area(string name) => new(Style + name, new XElement(Style + "header-footer-properties", new XAttribute(Fo + "min-height", "0cm"),
                new XAttribute(Fo + (name == "header-style" ? "margin-bottom" : "margin-top"), "0cm"), new XAttribute(Style + "dynamic-spacing", "false")));
            var layout = new XElement(Style + "page-layout", new XAttribute(Style + "name", "PageLayout"),
                new XElement(Style + "page-layout-properties", new XAttribute(Fo + "page-width", Cm(page.Width)), new XAttribute(Fo + "page-height", Cm(page.Height)),
                    new XAttribute(Style + "print-orientation", page.Landscape ? "landscape" : "portrait"),
                    new XAttribute(Fo + "margin-top", Cm(page.MarginTop)), new XAttribute(Fo + "margin-bottom", Cm(page.MarginBottom)),
                    new XAttribute(Fo + "margin-left", Cm(page.MarginLeft)), new XAttribute(Fo + "margin-right", "0cm")),
                Area("header-style"), Area("footer-style"));
            Save("styles.xml", Root("document-styles", FontFaces(),
                new XElement(Office + "styles", _definitions.Values,
                    // Without a parent style LibreOffice turns frames into drawing shapes, which neither clip nor hold fields.
                    new XElement(Style + "style", new XAttribute(Style + "name", "Frame"), new XAttribute(Style + "family", "graphic"), new XElement(Style + "graphic-properties", new XAttribute(Text + "anchor-type", "paragraph"))),
                    new XElement(Style + "default-style", new XAttribute(Style + "family", "paragraph"),
                        new XElement(Style + "paragraph-properties", new XAttribute(Fo + "margin-top", "0cm"), new XAttribute(Fo + "margin-bottom", "0cm")))),
                new XElement(Office + "automatic-styles", layout, pageStyles.Elements),
                new XElement(Office + "master-styles", master)));

            XElement Entry(string path, string type) => new(Manifest + "file-entry", new XAttribute(Manifest + "full-path", path), new XAttribute(Manifest + "media-type", type));
            Save("META-INF/manifest.xml", new XElement(Manifest + "manifest", new XAttribute(XNamespace.Xmlns + "manifest", Manifest), new XAttribute(Manifest + "version", "1.3"),
                Entry("/", mimeType), Entry("content.xml", "text/xml"), Entry("styles.xml", "text/xml"),
                _images.Select(i => Entry(i.Value, "image/" + i.Key.Extension))));
        }

        private XElement FontFaces() => new(Office + "font-face-decls", _families.Select(f =>
            new XElement(Style + "font-face", new XAttribute(Style + "name", f), new XAttribute(Svg + "font-family", f.Contains(' ') ? $"'{f}'" : f))));

        private static XElement Root(string name, params object[] content) => new(Office + name,
            new XAttribute(XNamespace.Xmlns + "office", Office), new XAttribute(XNamespace.Xmlns + "style", Style), new XAttribute(XNamespace.Xmlns + "text", Text),
            new XAttribute(XNamespace.Xmlns + "draw", Draw), new XAttribute(XNamespace.Xmlns + "fo", Fo), new XAttribute(XNamespace.Xmlns + "svg", Svg), new XAttribute(XNamespace.Xmlns + "xlink", XLink),
            new XAttribute(Office + "version", "1.3"), content);

        private void Save(string path, XElement root)
        {
            using var stream = archive.CreateEntry(path).Open();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            new XDocument(new XDeclaration("1.0", "UTF-8", null), root).Save(writer, SaveOptions.DisableFormatting);
        }

        // ---- Bands ----

        private IEnumerable<XElement> Paragraphs(IReadOnlyList<Band> bands, StyleSheet styles)
        {
            if (bands.Count == 0) return [BandParagraph(10, false, [], styles)];
            return bands.Select(b => BandParagraph(Math.Max(b.Height, 10), PageFlow.BreaksBefore(b), b.Items.SelectMany(i => Describe(i, Convert(i, styles))), styles)).ToList();
        }

        private static IEnumerable<XElement> Describe(ReportItem item, IEnumerable<XElement> drawings)
        {
            var description = PageFlow.Describe(item);
            foreach (var drawing in drawings)
            {
                // The description follows a frame's content, but precedes anything else in a shape.
                if (description is not null) drawing.Add(new XElement(Svg + "desc", description));
                yield return drawing;
            }
        }

        private static XElement BandParagraph(double height, bool breakBefore, IEnumerable<XElement> drawings, StyleSheet styles) => new(Text + "p",
            new XAttribute(Text + "style-name", styles.Add("paragraph",
                new XElement(Style + "paragraph-properties", new XAttribute(Fo + "line-height", Cm(height)), breakBefore ? new XAttribute(Fo + "break-before", "page") : null),
                new XElement(Style + "text-properties", new XAttribute(Fo + "font-size", "2pt")))),
            drawings);

        private IEnumerable<XElement> Convert(ReportItem item, StyleSheet styles)
        {
            switch (item)
            {
                case TextItem text:
                    var (x, width) = PageFlow.Bounds(text);
                    if (text is LabelItem && text.Background is { } back)
                        yield return Rectangle(item.X, item.Y, item.Width, item.Height, 0, styles, new XAttribute(Draw + "stroke", "none"), new XAttribute(Draw + "fill", "solid"), new XAttribute(Draw + "fill-color", "#" + back.Hex));
                    yield return Frame(x, item.Y, width, item.Height, FrameStyle(styles, text is FieldItem ? text.Background : null), new XElement(Draw + "text-box", TextContent(text, styles)));
                    break;
                case LineItem { Pen: not PenStyle.None } line:
                    double lx = line.Horizontal ? line.X : line.X + line.PenWidth / 2, ly = line.Horizontal ? line.Y + line.PenWidth / 2 : line.Y;
                    yield return new XElement(Draw + "line", ShapeAttributes(styles, Pen(line.Pen, line.PenWidth, line.PenColor)),
                        new XAttribute(Svg + "x1", Cm(lx)), new XAttribute(Svg + "y1", Cm(ly)),
                        new XAttribute(Svg + "x2", Cm(line.Horizontal ? lx + line.Width : lx)), new XAttribute(Svg + "y2", Cm(line.Horizontal ? ly : ly + line.Height)));
                    break;
                case BoxItem box when box.Pen != PenStyle.None || box.Fill != FillStyle.None:
                    yield return Rectangle(box.X, box.Y, box.Width, box.Height, box.CornerRadius, styles, [.. Pen(box.Pen, box.PenWidth, box.PenColor), .. Fill(box)]) is var shape && box.IsEllipse
                        ? new XElement(Draw + "ellipse", shape.Attributes().Where(a => a.Name != Draw + "corner-radius")) : shape;
                    break;
                case PictureItem { Image: not null } picture: yield return Picture(picture, styles); break;
                case PictureItem picture:
                    var label = new LabelItem { Text = PageFlow.PicturePlaceholder(picture), Font = new FontSpec("Arial", 7, false, false, false, false), PenColor = new Rgb(128, 128, 128) };
                    yield return Rectangle(picture.X, picture.Y, picture.Width, picture.Height, 0, styles, [.. Pen(PenStyle.Solid, 50, label.PenColor), new XAttribute(Draw + "fill", "none")]);
                    yield return Frame(picture.X, picture.Y, picture.Width, picture.Height, FrameStyle(styles, null), new XElement(Draw + "text-box", TextContent(label, styles)));
                    break;
            }
        }

        // ---- Text ----

        private IEnumerable<XElement> TextContent(TextItem item, StyleSheet styles)
        {
            var font = item.Font;
            if (!_families.Contains(font.Family)) _families.Add(font.Family);
            var style = styles.Add("paragraph",
                new XElement(Style + "paragraph-properties",
                    new XAttribute(Fo + "text-align", item.Alignment switch { TextAlignment.Right => "end", TextAlignment.Center => "center", _ => "start" }),
                    item.RightToLeft ? new XAttribute(Style + "writing-mode", "rl-tb") : null),
                new XElement(Style + "text-properties", new XAttribute(Style + "font-name", font.Family), new XAttribute(Fo + "font-size", Pt(font.Size)), new XAttribute(Fo + "color", "#" + item.Color.Hex),
                    font.Bold ? new XAttribute(Fo + "font-weight", "bold") : null, font.Italic ? new XAttribute(Fo + "font-style", "italic") : null,
                    font.Underline ? new XAttribute(Style + "text-underline-style", "solid") : null, font.Strikeout ? new XAttribute(Style + "text-line-through-style", "solid") : null));
            var paragraph = new XElement(Text + "p", new XAttribute(Text + "style-name", style));
            foreach (var segment in PageFlow.Content(item))
                paragraph.Add(segment.Kind switch
                {
                    SegmentKind.Text => PlainText(segment.Value),
                    SegmentKind.PageNumber => new XElement(Text + "page-number", new XAttribute(Text + "select-page", "current"), "1"),
                    SegmentKind.PageCount => new XElement(Text + "page-count", "1"),
                    SegmentKind.Date => new XElement(Text + "date", segment.Display),
                    SegmentKind.Time => new XElement(Text + "time", segment.Display),
                    // Not a text:placeholder, because LibreOffice leaves those out when printing.
                    _ => PlainText(segment.Display),
                });
            return [paragraph];
        }

        /// <summary>ODF collapses runs of blanks unless they are marked up.</summary>
        private static List<object> PlainText(string text)
        {
            var nodes = new List<object>();
            var plain = new StringBuilder();
            void Flush() { if (plain.Length > 0) { nodes.Add(new XText(plain.ToString())); plain.Clear(); } }
            text = XmlText.Clean(text);
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n') { Flush(); nodes.Add(new XElement(Text + "line-break")); }
                else if (text[i] == '\t') { Flush(); nodes.Add(new XElement(Text + "tab")); }
                else if (text[i] == ' ' && (i == 0 || i == text.Length - 1 || text[i - 1] is ' ' or '\n'))
                {
                    var count = 1;
                    while (i + 1 < text.Length && text[i + 1] == ' ') { count++; i++; }
                    Flush();
                    nodes.Add(new XElement(Text + "s", new XAttribute(Text + "c", count)));
                }
                else plain.Append(text[i]);
            }
            Flush();
            return nodes;
        }

        // ---- Drawing ----

        private static object[] Placement() =>
        [
            new XAttribute(Style + "wrap", "run-through"), new XAttribute(Style + "run-through", "foreground"),
            new XAttribute(Style + "horizontal-pos", "from-left"), new XAttribute(Style + "horizontal-rel", "paragraph"),
            new XAttribute(Style + "vertical-pos", "from-top"), new XAttribute(Style + "vertical-rel", "paragraph"),
        ];

        private static string FrameStyle(StyleSheet styles, Rgb? background, string? clip = null) => styles.Add("graphic", new XAttribute(Style + "parent-style-name", "Frame"), new XElement(Style + "graphic-properties", Placement(),
            new XAttribute(Draw + "stroke", "none"), new XAttribute(Fo + "padding", "0cm"), new XAttribute(Fo + "border", "none"), new XAttribute(Fo + "margin", "0cm"),
            background is { } b ? [new XAttribute(Draw + "fill", "solid"), new XAttribute(Draw + "fill-color", "#" + b.Hex), new XAttribute(Fo + "background-color", "#" + b.Hex)] : new object[] { new XAttribute(Draw + "fill", "none"), new XAttribute(Fo + "background-color", "transparent"), new XAttribute(Style + "background-transparency", "100%") },
            clip is null ? null : new XAttribute(Fo + "clip", clip)));

        private XElement Frame(double x, double y, double width, double height, string style, XElement content) => new(Draw + "frame",
            new XAttribute(Draw + "style-name", style), new XAttribute(Text + "anchor-type", "paragraph"), new XAttribute(Draw + "z-index", _zIndex++),
            new XAttribute(Svg + "x", Cm(x)), new XAttribute(Svg + "y", Cm(y)), new XAttribute(Svg + "width", Cm(width)), new XAttribute(Svg + "height", Cm(height)), content);

        private object[] ShapeAttributes(StyleSheet styles, params object[] properties) =>
        [
            new XAttribute(Draw + "style-name", styles.Add("graphic", new XElement(Style + "graphic-properties", Placement(), properties))),
            new XAttribute(Text + "anchor-type", "paragraph"), new XAttribute(Draw + "z-index", _zIndex++),
        ];

        private XElement Rectangle(double x, double y, double width, double height, double radius, StyleSheet styles, params object[] properties) => new(Draw + "rect",
            ShapeAttributes(styles, properties),
            new XAttribute(Svg + "x", Cm(x)), new XAttribute(Svg + "y", Cm(y)), new XAttribute(Svg + "width", Cm(width)), new XAttribute(Svg + "height", Cm(height)),
            radius > 0 ? new XAttribute(Draw + "corner-radius", Cm(radius)) : null);

        private object[] Pen(PenStyle pen, double width, Rgb? color)
        {
            if (pen == PenStyle.None) return [new XAttribute(Draw + "stroke", "none")];
            List<object> result = [new XAttribute(Svg + "stroke-width", Cm(width)), new XAttribute(Svg + "stroke-color", "#" + (color ?? Rgb.Black).Hex)];
            if (pen == PenStyle.Solid) return [.. result, new XAttribute(Draw + "stroke", "solid")];
            var name = pen.ToString();
            var (dots, dashes) = pen switch { PenStyle.Dot => (1, 0), PenStyle.Dash => (0, 1), PenStyle.DashDot => (1, 1), _ => (2, 1) };
            _definitions.TryAdd("dash" + name, new XElement(Draw + "stroke-dash", new XAttribute(Draw + "name", name), new XAttribute(Draw + "style", "rect"),
                dots > 0 ? [new XAttribute(Draw + "dots1", dots), new XAttribute(Draw + "dots1-length", "0.03cm")] : Array.Empty<object>(),
                dashes > 0 ? [new XAttribute(Draw + "dots2", dashes), new XAttribute(Draw + "dots2-length", "0.12cm")] : Array.Empty<object>(),
                new XAttribute(Draw + "distance", "0.05cm")));
            return [.. result, new XAttribute(Draw + "stroke", "dash"), new XAttribute(Draw + "stroke-dash", name)];
        }

        private object[] Fill(BoxItem box)
        {
            if (box.SolidFill is { } solid) return [new XAttribute(Draw + "fill", "solid"), new XAttribute(Draw + "fill-color", "#" + solid.Hex)];
            if (box.Fill == FillStyle.None) return [new XAttribute(Draw + "fill", "none")];
            var color = (box.FillColor ?? box.PenColor ?? Rgb.Black).Hex;
            var name = $"Hatch{box.Fill}{color}";
            var rotation = box.Fill switch { FillStyle.Vertical => 900, FillStyle.ForwardDiagonal => 3150, FillStyle.BackwardDiagonal or FillStyle.DiagonalCross => 450, _ => 0 };
            _definitions.TryAdd(name, new XElement(Draw + "hatch", new XAttribute(Draw + "name", name),
                new XAttribute(Draw + "style", box.Fill is FillStyle.Cross or FillStyle.DiagonalCross ? "double" : "single"),
                new XAttribute(Draw + "color", "#" + color), new XAttribute(Draw + "distance", "0.21cm"), new XAttribute(Draw + "rotation", rotation)));
            return [new XAttribute(Draw + "fill", "hatch"), new XAttribute(Draw + "fill-hatch-name", name)];
        }

        private XElement Picture(PictureItem picture, StyleSheet styles)
        {
            var image = picture.Image!;
            if (!_images.TryGetValue(image, out var path))
            {
                _images[image] = path = $"Pictures/image{_images.Count + 1}.{image.Extension}";
                using var stream = archive.CreateEntry(path).Open();
                stream.Write(image.Bytes);
            }
            var fit = PageFlow.Fit(picture);
            double fullWidth = image.PixelWidth * Fru.PerInch / 96, fullHeight = image.PixelHeight * Fru.PerInch / 96;
            var clip = fit.CropRight > 0 || fit.CropBottom > 0 ? $"rect(0cm, {Cm(fullWidth * fit.CropRight)}, {Cm(fullHeight * fit.CropBottom)}, 0cm)" : null;
            return Frame(fit.X, fit.Y, fit.Width, fit.Height, FrameStyle(styles, null, clip),
                new XElement(Draw + "image", new XAttribute(XLink + "href", path), new XAttribute(XLink + "type", "simple"), new XAttribute(XLink + "show", "embed"), new XAttribute(XLink + "actuate", "onLoad")));
        }
    }
}
