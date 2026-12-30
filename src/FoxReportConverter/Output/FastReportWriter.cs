using FoxReportConverter.Expressions;
using FoxReportConverter.Model;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ValueType = FoxReportConverter.Expressions.ValueType;

namespace FoxReportConverter.Output;

/// <summary>Writes a FastReport .NET report. Its extension is also .frx, but it is XML and unrelated to FoxPro's format.</summary>
public sealed class FastReportWriter : IReportWriter
{
    public string FileExtension => ".fastreport.frx";

    public void Write(Report report, Stream output, Diagnostics diagnostics)
    {
        var document = new Builder(report, diagnostics).Build();
        using var writer = XmlWriter.Create(output, new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(true) });
        document.Save(writer);
    }

    private sealed class Builder
    {
        private readonly Report _report;
        private readonly Diagnostics _diagnostics;
        private readonly string _mainSource;
        private readonly CSharpTranslator _translator;
        private readonly Dictionary<string, int> _counters = [];
        private readonly Dictionary<Band, string> _bandNames = [];
        private readonly List<XElement> _totals = [];
        private bool _needsPageCount;

        public Builder(Report report, Diagnostics diagnostics)
        {
            _report = report;
            _diagnostics = diagnostics;
            _mainSource = FindMainSource(report);
            _translator = new CSharpTranslator(report, _mainSource);
            foreach (var band in report.Bands) _bandNames[band] = UniqueName(ElementName(band.Kind).Replace("Band", ""));
            LearnTypes();
        }

        private static string FindMainSource(Report report)
        {
            if (report.MainAlias is { } alias) return alias;
            // Otherwise prefer the alias used most in the detail band, then anywhere.
            static IEnumerable<string> In(IEnumerable<Band> bands) =>
                bands.SelectMany(b => b.Items.OfType<FieldItem>().Select(f => f.Expression).Append(b.Kind == BandKind.GroupHeader ? b.Expression : ""));
            foreach (var expressions in new[] { In(report.Bands.Where(b => b.Kind == BandKind.Detail)), In(report.Bands).Concat(report.Variables.Select(v => v.Expression)) })
            {
                var used = expressions.Select(ExpressionParser.TryParse).OfType<Expr>().SelectMany(Aliases)
                    .GroupBy(a => a, StringComparer.OrdinalIgnoreCase).MaxBy(g => g.Count());
                if (used is not null) return used.Key;
            }
            return "Data";
        }

        private static IEnumerable<string> Aliases(Expr node) => node switch
        {
            NameRef { Parts: [var alias, _] } when alias.ToUpperInvariant() is not ("M" or "THISFORM" or "THIS" or "THISFORMSET") && !alias.StartsWith('_') => [alias],
            Unary u => Aliases(u.Operand),
            Binary b => Aliases(b.Left).Concat(Aliases(b.Right)),
            Call c => c.Arguments.SelectMany(Aliases),
            _ => [],
        };

        private void LearnTypes()
        {
            // Two passes, so that what the later expressions reveal helps the earlier ones.
            for (var pass = 0; pass < 2; pass++)
            {
                foreach (var item in _report.Items)
                {
                    if (item is FieldItem field)
                        Learn(field.Expression, field.Total is not TotalKind.None and not TotalKind.Count || IsNumericPicture(field) ? ValueType.Number
                            : field.DataType switch { 'N' => ValueType.Number, 'D' => ValueType.Date, _ => ValueType.Unknown });
                    Learn(item.PrintWhen, ValueType.Logical);
                }
                foreach (var band in _report.Bands.Where(b => b.Kind == BandKind.GroupHeader)) Learn(band.Expression, ValueType.Unknown);
                foreach (var variable in _report.Variables)
                    Learn(variable.Expression, variable.Total is TotalKind.None or TotalKind.Count ? ValueType.Unknown : ValueType.Number);
            }
        }

        private void Learn(string expression, ValueType expected)
        {
            if (expression.Length > 0 && ExpressionParser.TryParse(expression) is { } tree) _translator.Learn(tree, expected);
        }

        private string UniqueName(string prefix) => prefix + (_counters[prefix] = _counters.GetValueOrDefault(prefix) + 1);

        // ---- Document ----

        public XDocument Build()
        {
            var page = BuildPage();
            foreach (var variable in _report.Variables.Where(v => v.Total != TotalKind.None))
                AddTotal(CSharpTranslator.TotalName(variable), variable.Total, variable.Expression, ResetBand(variable.ResetOn), true);
            foreach (var detail in _report.Bands.Where(b => b.Kind == BandKind.Detail)) SourceOf(detail);

            var dictionary = new XElement("Dictionary");
            foreach (var (alias, columns) in _translator.Sources)
                dictionary.Add(new XElement("TableDataSource", new XAttribute("Name", alias), new XAttribute("ReferenceName", alias),
                    new XAttribute("DataType", "System.Int32"), new XAttribute("Enabled", "true"),
                    columns.Values.Select(c => new XElement("Column", new XAttribute("Name", c.Name), new XAttribute("DataType", ClrType(c.Type))))));
            foreach (var parameter in _translator.Parameters)
                dictionary.Add(new XElement("Parameter", new XAttribute("Name", parameter.Name), new XAttribute("DataType", ClrType(parameter.Type)),
                    new XAttribute("Expression", DefaultValue(parameter.Type))));
            dictionary.Add(_totals);

            if (_translator.Parameters.Any())
                _diagnostics.Warn($"FastReport: {_translator.Parameters.Count()} memory variables or form properties became report parameters that your application must set.");
            if (_translator.Stubs.Any())
                _diagnostics.Warn("FastReport: these functions are unknown and became empty stubs in the report script: " + string.Join(", ", _translator.Stubs.Select(s => s.Name["Fox_".Length..])));

            return new XDocument(new XElement("Report",
                new XAttribute("ScriptLanguage", "CSharp"),
                _needsPageCount ? new XAttribute("DoublePass", "true") : null,
                new XAttribute("ReportInfo.Name", _report.Name),
                new XAttribute("ReportInfo.Description", "Converted from a Visual FoxPro report"),
                new XElement("ScriptText", Script()),
                dictionary, page));
        }

        private static string ClrType(ValueType type) => type switch
        {
            ValueType.Number => "System.Decimal", ValueType.Date => "System.DateTime", ValueType.Logical => "System.Boolean", _ => "System.String",
        };

        private static string DefaultValue(ValueType type) => type switch
        {
            ValueType.Number => "0m", ValueType.Date => "DateTime.MinValue", ValueType.Logical => "false", _ => "\"\"",
        };

        private string Script()
        {
            var members = _translator.HelperCode.Concat(_translator.Stubs.Select(s => $$"""
                // TODO: port this FoxPro function.
                private {{s.Type switch { ValueType.Number => "decimal", ValueType.Date => "DateTime", ValueType.Logical => "bool", _ => "string" }}} {{s.Name}}(params object[] arguments) { return {{DefaultValue(s.Type)}}; }
                """));
            var body = string.Join("\n\n", members).ReplaceLineEndings("\n").Replace("\n", "\n    ");
            return $$"""
                using System;
                using System.Collections;
                using System.Collections.Generic;
                using System.ComponentModel;
                using System.Data;
                using System.Globalization;
                using System.Text;
                using System.Text.RegularExpressions;
                using FastReport;
                using FastReport.Data;
                using FastReport.Utils;

                namespace FastReport
                {
                  public class ReportScript
                  {
                    {{body}}
                  }
                }

                """.ReplaceLineEndings("\r\n");
        }

        // ---- Page and bands ----

        private XElement BuildPage()
        {
            var setup = _report.Page;
            var printedWidth = setup.Columns > 1 ? setup.Columns * setup.ColumnWidth + (setup.Columns - 1) * setup.ColumnSpacing : _report.Items.Select(i => i.X + i.Width).DefaultIfEmpty(0).Max();
            var right = Math.Clamp(setup.Width - setup.MarginLeft - printedWidth, 0, Math.Max(setup.MarginTop, 0));
            var page = new XElement("ReportPage", new XAttribute("Name", "Page1"),
                setup.Landscape ? new XAttribute("Landscape", "true") : null,
                Millimeters("PaperWidth", setup.Width), Millimeters("PaperHeight", setup.Height),
                Millimeters("LeftMargin", setup.MarginLeft), Millimeters("TopMargin", setup.MarginTop),
                Millimeters("RightMargin", right), Millimeters("BottomMargin", setup.MarginBottom),
                // FoxPro prints the title above the first page header.
                new XAttribute("TitleBeforeHeader", "true"));
            if (setup.Columns > 1)
                page.Add(new XAttribute("Columns.Count", setup.Columns), Millimeters("Columns.Width", setup.ColumnWidth),
                    new XAttribute("Columns.Positions", string.Join(",", Enumerable.Range(0, setup.Columns).Select(i => Number(Fru.ToMillimeters(i * (setup.ColumnWidth + setup.ColumnSpacing)))))));
            var width = Fru.ToPixels(setup.Width - setup.MarginLeft - right);

            void AddBand(BandKind kind, XElement parent)
            {
                foreach (var band in _report.Bands.Where(b => b.Kind == kind)) parent.Add(BuildBand(band, width));
            }

            AddBand(BandKind.Title, page);
            AddBand(BandKind.PageHeader, page);
            AddBand(BandKind.ColumnHeader, page);
            var innermost = page;
            foreach (var group in _report.Bands.Where(b => b.Kind == BandKind.GroupHeader))
            {
                var header = BuildBand(group, width);
                innermost.Add(header);
                innermost = header;
            }
            XElement? data = null;
            var pendingHeaders = new List<XElement>();
            foreach (var band in _report.Bands.Where(b => b.Kind is BandKind.Detail or BandKind.DetailHeader or BandKind.DetailFooter))
            {
                var element = BuildBand(band, width);
                if (band.Kind == BandKind.DetailHeader) pendingHeaders.Add(element);
                else if (band.Kind == BandKind.DetailFooter) (data ?? innermost).Add(element);
                else { innermost.Add(data = element); data.Add(pendingHeaders); pendingHeaders.Clear(); }
            }
            foreach (var footer in _report.Bands.Where(b => b.Kind == BandKind.GroupFooter))
            {
                innermost.Add(BuildBand(footer, width));
                innermost = innermost.Parent ?? page;
            }
            AddBand(BandKind.Summary, page);
            AddBand(BandKind.ColumnFooter, page);
            AddBand(BandKind.PageFooter, page);

            // The Top values only matter for the designer.
            double top = 0;
            foreach (var band in page.Descendants().Where(e => e.Name.LocalName.EndsWith("Band", StringComparison.Ordinal)))
            {
                band.SetAttributeValue("Top", Number(top));
                top += double.Parse(band.Attribute("Height")!.Value, CultureInfo.InvariantCulture) + 4;
            }
            return page;
        }

        private static string ElementName(BandKind kind) => kind switch
        {
            BandKind.Title => "ReportTitleBand", BandKind.PageHeader => "PageHeaderBand", BandKind.ColumnHeader => "ColumnHeaderBand",
            BandKind.GroupHeader => "GroupHeaderBand", BandKind.Detail => "DataBand", BandKind.GroupFooter => "GroupFooterBand",
            BandKind.ColumnFooter => "ColumnFooterBand", BandKind.PageFooter => "PageFooterBand", BandKind.Summary => "ReportSummaryBand",
            BandKind.DetailHeader => "DataHeaderBand", BandKind.DetailFooter => "DataFooterBand",
            _ => throw new NotSupportedException($"Unknown band type {(int)kind}."),
        };

        private string SourceOf(Band detail)
        {
            // In reports with several detail bands, each may name its own table.
            var alias = Regex.Match(detail.Expression, @"^[""']?(\w+)[""']?$") is { Success: true } m ? m.Groups[1].Value : _mainSource;
            return _translator.Sources.Keys.FirstOrDefault(k => k.Equals(alias, StringComparison.OrdinalIgnoreCase)) ?? "";
        }

        private XElement BuildBand(Band band, double width)
        {
            var element = new XElement(ElementName(band.Kind), new XAttribute("Name", _bandNames[band]),
                new XAttribute("Width", Number(width)), Pixels("Height", band.Height));
            if (!band.ConstantHeight && band.Items.Any(i => i.Stretch)) element.Add(new XAttribute("CanGrow", "true"));
            switch (band.Kind)
            {
                case BandKind.GroupHeader:
                    element.Add(new XAttribute("Condition", TranslateOr(band.Expression, ValueType.Unknown, "group expression") ?? "true"),
                        // FoxPro never sorts; the cursor has to arrive in group order.
                        new XAttribute("SortOrder", "None"));
                    if (band.NewPage) element.Add(new XAttribute("StartNewPage", "true"), new XAttribute("FirstRowStartsNewPage", "false"));
                    if (band.ResetPageNumber) element.Add(new XAttribute("ResetPageNumber", "true"));
                    if (band.RepeatOnEveryPage) element.Add(new XAttribute("RepeatOnEveryPage", "true"));
                    if (band.NewColumn) _diagnostics.Warn("FastReport: \"start group on new column\" is not converted.");
                    break;
                case BandKind.Detail:
                    var source = SourceOf(band);
                    if (source.Length > 0) element.Add(new XAttribute("DataSource", source));
                    break;
                case BandKind.Summary when band.NewPage:
                    element.Add(new XAttribute("StartNewPage", "true"));
                    break;
                case BandKind.Title when band.NewPage:
                    _diagnostics.Warn("FastReport: the page break after the title band is not converted.");
                    break;
            }
            if (band.Items.Any(i => i.RemoveLineIfBlank && i is FieldItem))
                _diagnostics.Warn("FastReport: \"remove line if blank\" is not converted; blank lines keep their height.");
            foreach (var item in band.Items) element.Add(BuildItem(item, band));
            return element;
        }

        // ---- Objects ----

        private XElement? BuildItem(ReportItem item, Band band)
        {
            var element = item switch
            {
                LabelItem label => BuildLabel(label),
                FieldItem field => BuildField(field, band),
                LineItem line => BuildLine(line),
                BoxItem box => BuildBox(box),
                PictureItem picture => BuildPicture(picture),
                _ => null,
            };
            if (element is null) return null;
            // By default FastReport would also move objects that merely stand beside a growing field.
            element.Add(new XAttribute("ShiftMode", item.Floats ? "WhenOverlapped" : "Never"));
            if (item.FixedToBottom) element.Add(new XAttribute("Anchor", "Bottom, Left"));
            if (item.PrintWhen.Length > 0 && TranslateOr(item.PrintWhen, ValueType.Logical, "print-when condition") is { } condition)
                element.Add(new XAttribute("VisibleExpression", condition));
            return element;
        }

        private XElement TextObject(TextItem item, string text)
        {
            var font = item.Font;
            var styles = new[] { (font.Bold, "Bold"), (font.Italic, "Italic"), (font.Underline, "Underline"), (font.Strikeout, "Strikeout") }.Where(s => s.Item1).Select(s => s.Item2).ToList();
            var element = new XElement("TextObject", new XAttribute("Name", UniqueName("Text")),
                Pixels("Left", item.X), Pixels("Top", item.Y), Pixels("Width", item.Width), Pixels("Height", item.Height),
                new XAttribute("Text", text), new XAttribute("Padding", "0, 0, 0, 0"),
                new XAttribute("Font", $"{font.Family}, {Number(font.Size)}pt" + (styles.Count > 0 ? ", style=" + string.Join(", ", styles) : "")));
            if (item.Alignment != TextAlignment.Left) element.Add(new XAttribute("HorzAlign", item.Alignment));
            if (item.Color != Rgb.Black) element.Add(new XAttribute("TextFill.Color", Color(item.Color)));
            if (item.Background is { } background) element.Add(new XAttribute("Fill.Color", Color(background)));
            if (item.RightToLeft) element.Add(new XAttribute("RightToLeft", "true"));
            return element;
        }

        private XElement BuildLabel(LabelItem label)
        {
            var element = TextObject(label, label.Text);
            element.Add(new XAttribute("WordWrap", "false"), new XAttribute("Clip", "false"));
            if (label.Text.Contains('[')) element.Add(new XAttribute("AllowExpressions", "false"));
            return element;
        }

        private XElement BuildField(FieldItem field, Band band)
        {
            string text;
            var brackets = "[,]";
            var failed = false;
            if (field.Total != TotalKind.None)
            {
                var reset = ResetBand(field.ResetOn);
                var name = UniqueName(field.Total.ToString());
                AddTotal(name, field.Total, field.Expression, band.Kind == BandKind.Detail ? null : band, reset == band || reset is null);
                text = $"[{name}]";
            }
            else if (FieldText(field) is { } converted) (text, brackets) = converted;
            else (text, failed) = ($"«{field.Expression}»", true);

            var element = TextObject(field, text);
            if (failed) element.Add(new XAttribute("AllowExpressions", "false"));
            if (brackets != "[,]") element.Add(new XAttribute("Brackets", brackets));
            if (field.Stretch) element.Add(new XAttribute("CanGrow", "true"));
            if (field.SuppressRepeated && band.Kind == BandKind.Detail) element.Add(new XAttribute("Duplicates", "Hide"));
            if (!failed) AddFormat(element, field);
            return element;
        }

        private (string Text, string Brackets)? FieldText(FieldItem field)
        {
            Expr tree;
            try { tree = ExpressionParser.Parse(field.Expression); }
            catch (ExpressionException e) { return Fail(field.Expression, e, "field"); }

            try
            {
                if (HasCharacterFormat(field))
                {
                    var wrapped = new Call(["TRANSFORM"], [tree, new StringLiteral(field.Picture)]);
                    return ($"[{_translator.Translate(wrapped).Code}]", "[,]");
                }
                var segments = TemplateContent.Of(tree, field.Expression);
                if (segments is [{ Kind: SegmentKind.Field or SegmentKind.Expression or SegmentKind.Date or SegmentKind.Time }]) return ($"[{Code(tree)}]", "[,]");

                // Text next to expressions reads better than one long concatenation.
                var needsOtherBrackets = segments.Any(s => s.Kind == SegmentKind.Text && s.Value.AsSpan().IndexOfAny('[', ']') >= 0);
                var (open, close) = needsOtherBrackets ? ("<%", "%>") : ("[", "]");
                var text = new StringBuilder();
                foreach (var segment in segments)
                    text.Append(segment.Kind switch
                    {
                        SegmentKind.Text => segment.Value,
                        SegmentKind.PageNumber => $"{open}{(needsOtherBrackets ? "[Page#]" : "Page#")}{close}",
                        SegmentKind.PageCount => $"{open}{(needsOtherBrackets ? "[TotalPages#]" : "TotalPages#")}{close}",
                        SegmentKind.Date => $"{open}{Code(new Call(["DTOC"], [new Call(["DATE"], [])]))}{close}",
                        SegmentKind.Time => $"{open}{Code(new Call(["TIME"], []))}{close}",
                        _ => $"{open}{Code(segment.Node!)}{close}",
                    });
                if (segments.Any(s => s.Kind == SegmentKind.PageCount)) _needsPageCount = true;
                return (text.ToString(), needsOtherBrackets ? "<%,%>" : "[,]");
            }
            catch (ExpressionException e) { return Fail(field.Expression, e, "field"); }

            // "[[Table.Column]]" would be read as an expression that starts with a bracket; a lone reference needs one pair only.
            string Code(Expr node)
            {
                var code = _translator.Translate(node).Code;
                if (code.Contains("[TotalPages]")) _needsPageCount = true;
                return code.StartsWith('[') && code.IndexOf(']') == code.Length - 1 ? code[1..^1] : code;
            }
        }

        private (string, string)? Fail(string expression, ExpressionException e, string role)
        {
            _diagnostics.Warn($"FastReport: {role} not converted ({e.Message}): {expression}");
            return null;
        }

        private string? TranslateOr(string expression, ValueType type, string role)
        {
            try
            {
                var code = _translator.As(ExpressionParser.Parse(expression), type);
                if (code.Contains("[TotalPages]")) _needsPageCount = true;
                return code;
            }
            catch (ExpressionException e) { Fail(expression, e, role); return null; }
        }

        // ---- Formats ----

        private static string PictureCodes(string picture) => picture.StartsWith('@') ? picture.Split(' ')[0].ToUpperInvariant() : "";
        private static string PictureMask(string picture) => !picture.StartsWith('@') ? picture : picture.IndexOf(' ') is > 0 and var i ? picture[(i + 1)..].Trim() : "";

        private static bool IsNumericPicture(FieldItem field)
        {
            var mask = PictureMask(field.Picture);
            return !PictureCodes(field.Picture).Contains('R') && mask.Contains('9') && mask.AsSpan().IndexOfAnyExcept("9.,$*# ") < 0 && (field.DataType == 'N' || mask.AsSpan().IndexOfAny(".,") >= 0);
        }

        /// <summary>True for pictures that rearrange text, such as "@R 99-9999" or "@!".</summary>
        private static bool HasCharacterFormat(FieldItem field) =>
            !IsNumericPicture(field) && field.DataType != 'D' && (PictureMask(field.Picture).Length > 0 || PictureCodes(field.Picture).Contains('!'));

        private void AddFormat(XElement element, FieldItem field)
        {
            // The designer's data type is only a hint and often outdated, so check what the expression yields.
            if (field.Total == TotalKind.None && _translator.Translate(ExpressionParser.Parse(field.Expression)).Type == ValueType.Date) { element.Add(new XAttribute("Format", "Date"), new XAttribute("Format.Format", "d")); return; }
            if (!IsNumericPicture(field)) return;
            var mask = PictureMask(field.Picture);
            var codes = PictureCodes(field.Picture);
            var point = mask.LastIndexOf('.');
            var decimals = point < 0 ? 0 : mask[(point + 1)..].Count(c => c is '9' or '#');
            var symbol = codes.Contains('$') || mask.Contains('$') ? "\\$" : "";
            var format = symbol + (mask.Contains(',') ? "#,##0" : "0") + (decimals > 0 ? "." + new string('0', decimals) : "");
            element.Add(new XAttribute("Format", "Custom"), new XAttribute("Format.Format", format));
            if (codes.Contains('Z')) element.Add(new XAttribute("HideZeros", "true"));
        }

        // ---- Totals ----

        /// <summary>1 = report, 2 = page, 3 = column, 5 + n = group n.</summary>
        private Band? ResetBand(int resetOn) => resetOn switch
        {
            1 => _report.Find(BandKind.Summary),
            2 => _report.Find(BandKind.PageFooter),
            3 => _report.Find(BandKind.ColumnFooter),
            > 5 and < 80 => _report.Bands.FirstOrDefault(b => b.Kind == BandKind.GroupFooter && b.GroupLevel == resetOn - 5),
            _ => null,
        };

        private void AddTotal(string name, TotalKind kind, string expression, Band? printOn, bool reset)
        {
            var type = kind switch { TotalKind.Sum => "Sum", TotalKind.Average => "Avg", TotalKind.Count => "Count", TotalKind.Lowest => "Min", TotalKind.Highest => "Max", _ => null };
            if (type is null)
            {
                _diagnostics.Warn($"FastReport: {kind} is not available as a total; Sum is used for: {expression}");
                type = "Sum";
            }
            var code = kind == TotalKind.Count ? null : TranslateOr(expression, ValueType.Number, "total");
            if (code is null && kind != TotalKind.Count) code = "0m";
            var evaluator = _report.Find(BandKind.Detail);
            _totals.Add(new XElement("Total", new XAttribute("Name", name), new XAttribute("TotalType", type),
                code is null ? null : new XAttribute("Expression", code),
                evaluator is null ? null : new XAttribute("Evaluator", _bandNames[evaluator]),
                printOn is null ? null : new XAttribute("PrintOn", _bandNames[printOn]),
                reset ? null : new XAttribute("ResetAfterPrint", "false")));
        }

        // ---- Graphics ----

        private XElement? BuildLine(LineItem line)
        {
            if (line.Pen == PenStyle.None) return null;
            var element = new XElement("LineObject", new XAttribute("Name", UniqueName("Line")),
                Pixels("Left", line.Horizontal ? line.X : line.X + line.PenWidth / 2), Pixels("Top", line.Horizontal ? line.Y + line.PenWidth / 2 : line.Y),
                Pixels("Width", line.Horizontal ? line.Width : 0), Pixels("Height", line.Horizontal ? 0 : line.Height));
            AddPen(element, line.Pen, line.PenWidth, line.PenColor);
            if (line.Stretch && !line.Horizontal) element.Add(new XAttribute("GrowToBottom", "true"));
            return element;
        }

        private XElement? BuildBox(BoxItem box)
        {
            if (box.Pen == PenStyle.None && box.Fill == FillStyle.None) return null;
            var element = new XElement("ShapeObject", new XAttribute("Name", UniqueName("Shape")),
                Pixels("Left", box.X), Pixels("Top", box.Y), Pixels("Width", box.Width), Pixels("Height", box.Height));
            if (box.IsEllipse) element.Add(new XAttribute("Shape", "Ellipse"));
            else if (box.Curvature > 0) element.Add(new XAttribute("Shape", "RoundRectangle"), 
                // FastReport stores the arc diameter in units of 10 pixels.
                new XAttribute("Curve", Number(Fru.ToPixels(box.CornerRadius) * 2 / 10)));
            AddPen(element, box.Pen, box.PenWidth, box.PenColor);
            if (box.SolidFill is { } fill) element.Add(new XAttribute("Fill.Color", Color(fill)));
            else if (box.Fill > FillStyle.Solid)
                element.Add(new XAttribute("Fill", "Hatch"), new XAttribute("Fill.ForeColor", Color(box.FillColor ?? box.PenColor ?? Rgb.Black)),
                    new XAttribute("Fill.BackColor", box.Opaque ? "White" : "Transparent"), new XAttribute("Fill.Style", box.Fill));
            if (box.Stretch) element.Add(new XAttribute("GrowToBottom", "true"));
            return element;
        }

        private static void AddPen(XElement element, PenStyle pen, double width, Rgb? color)
        {
            if (pen == PenStyle.None) { element.Add(new XAttribute("Border.Color", "Transparent")); return; }
            if (pen != PenStyle.Solid) element.Add(new XAttribute("Border.Style", pen));
            element.Add(Pixels("Border.Width", width));
            if (color is { } c && c != Rgb.Black) element.Add(new XAttribute("Border.Color", Color(c)));
        }

        private XElement BuildPicture(PictureItem picture)
        {
            var element = new XElement("PictureObject", new XAttribute("Name", UniqueName("Picture")),
                Pixels("Left", picture.X), Pixels("Top", picture.Y), Pixels("Width", picture.Width), Pixels("Height", picture.Height),
                new XAttribute("SizeMode", picture.Mode switch { PictureMode.Clip => "Normal", PictureMode.Zoom => "Zoom", _ => "StretchImage" }));
            if (picture.Mode == PictureMode.Zoom && !picture.Centered) element.Add(new XAttribute("ImageAlign", "Top_Left"));
            if (picture.Image is { } image) element.Add(new XAttribute("Image", Convert.ToBase64String(image.Bytes)));
            else if (picture.FileName.Length > 0) element.Add(new XAttribute("ImageLocation", picture.FileName));
            else if (ExpressionParser.TryParse(picture.Expression) is NameRef name && TranslateOr(picture.Expression, ValueType.Unknown, "picture") is { } code)
            {
                if (code.Contains('.')) element.Add(new XAttribute("DataColumn", code.Trim('[', ']')));
                else element.Add(new XAttribute("ImageLocation", code));
            }
            else _diagnostics.Warn($"FastReport: picture source not converted: {picture.Expression}");
            return element;
        }

        // ---- Attribute helpers ----

        private static string Number(double value) => Math.Round(value, 2).ToString(CultureInfo.InvariantCulture);
        private static XAttribute Pixels(string name, double fru) => new(name, Number(Fru.ToPixels(fru)));
        private static XAttribute Millimeters(string name, double fru) => new(name, Number(Fru.ToMillimeters(fru)));
        private static string Color(Rgb c) => $"{c.R}, {c.G}, {c.B}";
    }
}
