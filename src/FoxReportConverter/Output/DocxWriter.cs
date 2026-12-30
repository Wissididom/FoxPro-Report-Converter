using FoxReportConverter.Expressions;
using FoxReportConverter.Model;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FoxReportConverter.Output;

/// <summary>
/// Writes a Word document. Every band becomes one paragraph as tall as the band, to which its objects are anchored,
/// so bands can be moved, copied and deleted as a whole. Plain fields become merge fields.
/// </summary>
public sealed class DocxWriter : IReportWriter
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Pic = "http://schemas.openxmlformats.org/drawingml/2006/picture";
    private static readonly XNamespace Wps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Ct = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string RelBase = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    private const string TypeBase = "application/vnd.openxmlformats-officedocument.wordprocessingml.";

    public string FileExtension => ".docx";

    public void Write(Report report, Stream output, Diagnostics diagnostics)
    {
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        new Package(report, new PageFlow(report, "DOCX", diagnostics), archive).Write();
    }

    private sealed class Package(Report report, PageFlow flow, ZipArchive archive)
    {
        private readonly Dictionary<ImageData, string> _images = [];
        // Word numbers its own drawings from here on; much lower values confuse other applications.
        private const long FirstZOrder = 251658240;
        private int _nextId;

        /// <summary>One XML part with its own relationships.</summary>
        private sealed class Part
        {
            public List<(string Id, string Type, string Target)> Relations { get; } = [];
            public string Relate(string type, string target)
            {
                var existing = Relations.Find(r => r.Target == target);
                if (existing.Id is not null) return existing.Id;
                Relations.Add(($"rId{Relations.Count + 1}", RelBase + type, target));
                return Relations[^1].Id;
            }
        }

        public void Write()
        {
            var document = new Part();
            document.Relate("styles", "styles.xml");
            var overrides = new List<(string, string)> { ("/word/document.xml", TypeBase + "document.main+xml"), ("/word/styles.xml", TypeBase + "styles+xml") };
            var section = new XElement(W + "sectPr");

            void AddHeaderOrFooter(string kind, string type, string file, IReadOnlyList<Band> bands)
            {
                var part = new Part();
                var root = Root(kind == "header" ? "hdr" : "ftr", Paragraphs(bands, part));
                Save($"word/{file}.xml", root);
                SaveRelations($"word/_rels/{file}.xml.rels", part);
                overrides.Add(($"/word/{file}.xml", TypeBase + kind + "+xml"));
                section.Add(new XElement(W + (kind + "Reference"), new XAttribute(W + "type", type), new XAttribute(R + "id", document.Relate(kind, file + ".xml"))));
            }

            if (flow.HasTitle) AddHeaderOrFooter("header", "first", "header1", flow.FirstHeader);
            if (flow.Header.Count > 0) AddHeaderOrFooter("header", "default", "header2", flow.Header);
            if (flow.Footer.Count > 0)
            {
                if (flow.HasTitle && !flow.TitlePage) AddHeaderOrFooter("footer", "first", "footer1", flow.Footer);
                AddHeaderOrFooter("footer", "default", "footer2", flow.Footer);
            }

            var page = report.Page;
            section.Add(
                new XElement(W + "pgSz", Twips("w", page.Width), Twips("h", page.Height), page.Landscape ? new XAttribute(W + "orient", "landscape") : null),
                new XElement(W + "pgMar", Twips("top", page.MarginTop), new XAttribute(W + "right", 0), Twips("bottom", page.MarginBottom),
                    Twips("left", page.MarginLeft), Twips("header", page.MarginTop), Twips("footer", page.MarginBottom), new XAttribute(W + "gutter", 0)),
                flow.HasTitle ? new XElement(W + "titlePg") : null);

            var body = new List<XElement>();
            if (flow.TitlePage) body.Add(new XElement(W + "p", new XElement(W + "r", new XElement(W + "br", new XAttribute(W + "type", "page")))));
            body.AddRange(Paragraphs(flow.Body, document));
            Save("word/document.xml", Root("document", [new XElement(W + "body", body, section)]));
            SaveRelations("word/_rels/document.xml.rels", document);

            Save("word/styles.xml", new XElement(W + "styles", new XAttribute(XNamespace.Xmlns + "w", W),
                new XElement(W + "docDefaults",
                    new XElement(W + "rPrDefault", new XElement(W + "rPr", Fonts("Arial"), new XElement(W + "sz", new XAttribute(W + "val", 20)))),
                    new XElement(W + "pPrDefault", new XElement(W + "pPr", new XElement(W + "spacing", new XAttribute(W + "before", 0), new XAttribute(W + "after", 0), new XAttribute(W + "line", 240), new XAttribute(W + "lineRule", "auto"))))),
                new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "default", 1), new XAttribute(W + "styleId", "Normal"), new XElement(W + "name", new XAttribute(W + "val", "Normal")))));
            Save("_rels/.rels", new XElement(Rel + "Relationships", new XElement(Rel + "Relationship", new XAttribute("Id", "rId1"), new XAttribute("Type", RelBase + "officeDocument"), new XAttribute("Target", "word/document.xml"))));
            Save("[Content_Types].xml", new XElement(Ct + "Types",
                Default("rels", "application/vnd.openxmlformats-package.relationships+xml"), Default("xml", "application/xml"), Default("png", "image/png"), Default("jpeg", "image/jpeg"),
                overrides.Select(o => new XElement(Ct + "Override", new XAttribute("PartName", o.Item1), new XAttribute("ContentType", o.Item2)))));
        }

        private static XElement Default(string extension, string type) => new(Ct + "Default", new XAttribute("Extension", extension), new XAttribute("ContentType", type));

        private static XElement Root(string name, IEnumerable<XElement> content) => new(W + name,
            new XAttribute(XNamespace.Xmlns + "w", W), new XAttribute(XNamespace.Xmlns + "r", R), new XAttribute(XNamespace.Xmlns + "wp", Wp),
            new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute(XNamespace.Xmlns + "pic", Pic), new XAttribute(XNamespace.Xmlns + "wps", Wps), new XAttribute(XNamespace.Xmlns + "mc", Mc),
            content);

        private void Save(string path, XElement root)
        {
            using var stream = archive.CreateEntry(path).Open();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), root).Save(writer, SaveOptions.DisableFormatting);
        }

        private void SaveRelations(string path, Part part)
        {
            if (part.Relations.Count > 0)
                Save(path, new XElement(Rel + "Relationships", part.Relations.Select(r => new XElement(Rel + "Relationship", new XAttribute("Id", r.Id), new XAttribute("Type", r.Type), new XAttribute("Target", r.Target)))));
        }

        // ---- Bands ----

        private IEnumerable<XElement> Paragraphs(IReadOnlyList<Band> bands, Part part)
        {
            if (bands.Count == 0) return [BandParagraph(20, false, [])];
            return bands.Select(band => BandParagraph(Fru.ToTwips(band.Height), PageFlow.BreaksBefore(band), band.Items.SelectMany((item, index) => Finish(item, IsBackground(band.Items, index), Convert(item, part)))));
        }

        /// <summary>
        /// A filled box that covers nothing drawn before it can go to the layer behind the text. LibreOffice does not
        /// keep the order of many text boxes and filled shapes in the same layer, and would hide some of the texts.
        /// </summary>
        private static bool IsBackground(List<ReportItem> items, int index) =>
            items[index] is BoxItem { Fill: not FillStyle.None } box &&
            !items.Take(index).Where((other, i) => Overlap(other, box) && !Surrounds(other, box) && !IsBackground(items, i)).Any();

        private static bool Overlap(ReportItem a, ReportItem b) => a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

        /// <summary>The outer item is a mere outline around the inner one.</summary>
        private static bool Surrounds(ReportItem outer, ReportItem inner) => outer is BoxItem { Fill: FillStyle.None } &&
            outer.X <= inner.X && outer.Y <= inner.Y && outer.X + outer.Width >= inner.X + inner.Width && outer.Y + outer.Height >= inner.Y + inner.Height;

        private static IEnumerable<XElement> Finish(ReportItem item, bool background, IEnumerable<XElement> drawings)
        {
            var description = PageFlow.Describe(item);
            foreach (var drawing in drawings)
            {
                if (background) drawing.Descendants(Wp + "anchor").First().SetAttributeValue("behindDoc", 1);
                if (description is not null) drawing.Descendants(Wp + "docPr").First().Add(new XAttribute("descr", description));
                yield return drawing;
            }
        }

        private static XElement BandParagraph(int height, bool breakBefore, IEnumerable<XElement> drawings) => new(W + "p",
            new XElement(W + "pPr",
                breakBefore ? new XElement(W + "pageBreakBefore") : null,
                new XElement(W + "spacing", new XAttribute(W + "before", 0), new XAttribute(W + "after", 0), new XAttribute(W + "line", Math.Clamp(height, 20, 31680)), new XAttribute(W + "lineRule", "exact"))),
            drawings.Select(d => new XElement(W + "r", d)));

        private IEnumerable<XElement> Convert(ReportItem item, Part part)
        {
            switch (item)
            {
                case TextItem text:
                    var (x, width) = PageFlow.Bounds(text);
                    // The background keeps the original size; only the text gets extra room.
                    if (text is LabelItem && text.Background is { } back) yield return Shape(item.X, item.Y, item.Width, item.Height, "rect", null, SolidFill(back), NoLine(), null);
                    yield return Shape(x, item.Y, width, item.Height, "rect", null, text is FieldItem && text.Background is { } fill ? SolidFill(fill) : new XElement(A + "noFill"), NoLine(), TextContent(text));
                    break;
                case LineItem { Pen: not PenStyle.None } line:
                    yield return line.Horizontal
                        ? Shape(line.X, line.Y + line.PenWidth / 2, line.Width, 0, "line", null, null, Line(line.Pen, line.PenWidth, line.PenColor), null)
                        : Shape(line.X + line.PenWidth / 2, line.Y, 0, line.Height, "line", null, null, Line(line.Pen, line.PenWidth, line.PenColor), null);
                    break;
                case BoxItem box when box.Pen != PenStyle.None || box.Fill != FillStyle.None:
                    var shorter = Math.Max(1, Math.Min(box.Width, box.Height));
                    yield return Shape(box.X, box.Y, box.Width, box.Height, box.IsEllipse ? "ellipse" : box.Curvature > 0 ? "roundRect" : "rect",
                        box.Curvature > 0 && !box.IsEllipse ? (int)(box.CornerRadius / shorter * 100000) : null, Fill(box),
                        box.Pen == PenStyle.None ? NoLine() : Line(box.Pen, box.PenWidth, box.PenColor), null);
                    break;
                case PictureItem { Image: not null } picture: yield return Picture(picture, part); break;
                case PictureItem picture:
                    var font = new FontSpec("Arial", 7, false, false, false, false);
                    yield return Shape(picture.X, picture.Y, picture.Width, picture.Height, "rect", null, new XElement(A + "noFill"), Line(PenStyle.Solid, 50, new Rgb(128, 128, 128)),
                        [new XElement(W + "p", Run(PageFlow.PicturePlaceholder(picture), RunProperties(font, new Rgb(128, 128, 128))))]);
                    break;
            }
        }

        // ---- Text ----

        private static IEnumerable<XElement> TextContent(TextItem item)
        {
            var justify = item.Alignment switch { TextAlignment.Right => "right", TextAlignment.Center => "center", _ => null };
            var properties = new XElement(W + "pPr", item.RightToLeft ? new XElement(W + "bidi") : null, justify is null ? null : new XElement(W + "jc", new XAttribute(W + "val", justify)));
            var paragraph = new XElement(W + "p", properties);
            foreach (var segment in PageFlow.Content(item))
            {
                var format = RunProperties(item.Font, item.Color);
                var instruction = segment.Kind switch
                {
                    SegmentKind.PageNumber => "PAGE",
                    SegmentKind.PageCount => "NUMPAGES",
                    SegmentKind.Date => "DATE",
                    SegmentKind.Time => "TIME",
                    // Mail merge knows no aliases, only column names.
                    SegmentKind.Field when Regex.IsMatch(segment.Value, @"^(\w+\.)?\w+$") => "MERGEFIELD " + segment.Value.Split('.')[^1],
                    _ => null,
                };
                if (instruction is null)
                {
                    paragraph.Add(Run(segment.Display, format));
                    continue;
                }
                var shown = segment.Kind is SegmentKind.PageNumber or SegmentKind.PageCount ? "1" : segment.Display;
                paragraph.Add(
                    FieldMark("begin", format),
                    new XElement(W + "r", format, new XElement(W + "instrText", new XAttribute(XNamespace.Xml + "space", "preserve"), $" {instruction} ")),
                    FieldMark("separate", format), Run(shown, format), FieldMark("end", format));
            }
            return [paragraph];
        }

        private static XElement FieldMark(string type, XElement format) => new(W + "r", format, new XElement(W + "fldChar", new XAttribute(W + "fldCharType", type)));

        private static XElement Run(string text, XElement format)
        {
            var run = new XElement(W + "r", format);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) run.Add(new XElement(W + "br"));
                run.Add(new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), XmlText.Clean(lines[i])));
            }
            return run;
        }

        private static XElement Fonts(string family) => new(W + "rFonts", new XAttribute(W + "ascii", family), new XAttribute(W + "hAnsi", family), new XAttribute(W + "eastAsia", family), new XAttribute(W + "cs", family));

        private static XElement RunProperties(FontSpec font, Rgb color) => new(W + "rPr", Fonts(font.Family),
            font.Bold ? new XElement(W + "b") : null, font.Italic ? new XElement(W + "i") : null, font.Strikeout ? new XElement(W + "strike") : null,
            new XElement(W + "color", new XAttribute(W + "val", color.Hex)),
            new XElement(W + "sz", new XAttribute(W + "val", (int)Math.Round(font.Size * 2))), new XElement(W + "szCs", new XAttribute(W + "val", (int)Math.Round(font.Size * 2))),
            font.Underline ? new XElement(W + "u", new XAttribute(W + "val", "single")) : null);

        // ---- Drawing ----

        private static XAttribute Twips(string name, double fru) => new(W + name, Fru.ToTwips(fru));
        private static XElement SolidFill(Rgb color) => new(A + "solidFill", Srgb(color));
        private static XElement Srgb(Rgb color) => new(A + "srgbClr", new XAttribute("val", color.Hex));
        private static XElement NoLine() => new(A + "ln", new XElement(A + "noFill"));

        private static XElement Fill(BoxItem box)
        {
            if (box.SolidFill is { } solid) return SolidFill(solid);
            if (box.Fill == FillStyle.None) return new XElement(A + "noFill");
            var preset = box.Fill switch
            {
                FillStyle.Horizontal => "horz", FillStyle.Vertical => "vert", FillStyle.ForwardDiagonal => "dnDiag",
                FillStyle.BackwardDiagonal => "upDiag", FillStyle.Cross => "cross", _ => "diagCross",
            };
            return new XElement(A + "pattFill", new XAttribute("prst", preset), new XElement(A + "fgClr", Srgb(box.FillColor ?? box.PenColor ?? Rgb.Black)), new XElement(A + "bgClr", Srgb(Rgb.White)));
        }

        private static XElement Line(PenStyle pen, double width, Rgb? color) => new(A + "ln", new XAttribute("w", Fru.ToEmu(width)), SolidFill(color ?? Rgb.Black),
            pen == PenStyle.Solid ? null : new XElement(A + "prstDash", new XAttribute("val", pen switch
            {
                PenStyle.Dot => "sysDot", PenStyle.Dash => "dash", PenStyle.DashDot => "dashDot", _ => "sysDashDotDot",
            })));

        private XElement Shape(double x, double y, double width, double height, string geometry, int? adjust, XElement? fill, XElement line, IEnumerable<XElement>? text)
        {
            var shape = new XElement(Wps + "wsp",
                new XElement(Wps + "cNvSpPr", text is null ? null : new XAttribute("txBox", 1)),
                new XElement(Wps + "spPr", Transform(width, height),
                    new XElement(A + "prstGeom", new XAttribute("prst", geometry), new XElement(A + "avLst", adjust is null ? null : new XElement(A + "gd", new XAttribute("name", "adj"), new XAttribute("fmla", $"val {adjust}")))),
                    fill, line),
                text is null ? null : new XElement(Wps + "txbx", new XElement(W + "txbxContent", text)),
                new XElement(Wps + "bodyPr", new XAttribute("vertOverflow", "clip"), new XAttribute("horzOverflow", "clip"), new XAttribute("wrap", "square"),
                    new XAttribute("lIns", 0), new XAttribute("tIns", 0), new XAttribute("rIns", 0), new XAttribute("bIns", 0), new XAttribute("anchor", "t"), new XElement(A + "noAutofit")));
            // Applications without support for this extension skip the drawing.
            return new XElement(Mc + "AlternateContent", new XElement(Mc + "Choice", new XAttribute("Requires", "wps"), Anchor(x, y, width, height, text is null ? "Shape" : "Text", Wps.NamespaceName, shape)));
        }

        private XElement Picture(PictureItem picture, Part part)
        {
            if (!_images.TryGetValue(picture.Image!, out var name))
            {
                _images[picture.Image!] = name = $"media/image{_images.Count + 1}.{picture.Image!.Extension}";
                using var stream = archive.CreateEntry("word/" + name).Open();
                stream.Write(picture.Image.Bytes);
            }
            var fit = PageFlow.Fit(picture);
            var crop = new XElement(A + "srcRect");
            if (fit.CropRight > 0) crop.Add(new XAttribute("r", (int)(fit.CropRight * 100000)));
            if (fit.CropBottom > 0) crop.Add(new XAttribute("b", (int)(fit.CropBottom * 100000)));
            return Anchor(fit.X, fit.Y, fit.Width, fit.Height, "Picture", Pic.NamespaceName, new XElement(Pic + "pic",
                new XElement(Pic + "nvPicPr", new XElement(Pic + "cNvPr", new XAttribute("id", 0), new XAttribute("name", Path.GetFileName(name))), new XElement(Pic + "cNvPicPr")),
                new XElement(Pic + "blipFill", new XElement(A + "blip", new XAttribute(R + "embed", part.Relate("image", name))), crop, new XElement(A + "stretch", new XElement(A + "fillRect"))),
                new XElement(Pic + "spPr", Transform(fit.Width, fit.Height), new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst")))));
        }

        private static XElement Transform(double width, double height) => new(A + "xfrm",
            new XElement(A + "off", new XAttribute("x", 0), new XAttribute("y", 0)), new XElement(A + "ext", new XAttribute("cx", Fru.ToEmu(width)), new XAttribute("cy", Fru.ToEmu(height))));

        private XElement Anchor(double x, double y, double width, double height, string name, string uri, XElement content)
        {
            var id = ++_nextId;
            return new XElement(W + "drawing", new XElement(Wp + "anchor",
                new XAttribute("distT", 0), new XAttribute("distB", 0), new XAttribute("distL", 0), new XAttribute("distR", 0),
                new XAttribute("simplePos", 0), new XAttribute("relativeHeight", FirstZOrder + id * 1024L), new XAttribute("behindDoc", 0), new XAttribute("locked", 0), new XAttribute("layoutInCell", 1), new XAttribute("allowOverlap", 1),
                new XElement(Wp + "simplePos", new XAttribute("x", 0), new XAttribute("y", 0)),
                new XElement(Wp + "positionH", new XAttribute("relativeFrom", "column"), new XElement(Wp + "posOffset", Fru.ToEmu(x))),
                new XElement(Wp + "positionV", new XAttribute("relativeFrom", "paragraph"), new XElement(Wp + "posOffset", Fru.ToEmu(y))),
                new XElement(Wp + "extent", new XAttribute("cx", Fru.ToEmu(width)), new XAttribute("cy", Fru.ToEmu(height))),
                new XElement(Wp + "effectExtent", new XAttribute("l", 0), new XAttribute("t", 0), new XAttribute("r", 0), new XAttribute("b", 0)),
                new XElement(Wp + "wrapNone"),
                new XElement(Wp + "docPr", new XAttribute("id", id), new XAttribute("name", $"{name} {id}")),
                new XElement(Wp + "cNvGraphicFramePr"),
                new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", uri), content))));
        }
    }
}
