using FoxReportConverter.Model;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FoxReportConverter.Input;

/// <summary>Turns FRX records into a <see cref="Report"/>. Field meanings follow Microsoft's published ReportBuilder sources.</summary>
public static partial class ReportLoader
{
    // The designer draws a 20 pixel bar below every band, and VPOS values include those bars.
    private const double SeparatorHeight = 2083.333;
    // At run time an object belongs to the last band whose start is at most 18 pixels below it.
    private const double BandStartTolerance = 1875;
    private const double Pixel = 104.1667;

    public static Report Load(string path, ConversionOptions options, Diagnostics diagnostics)
    {
        var content = File.ReadAllBytes(path);
        FrxFile file;
        if (Fr2Reader.LooksLikeFr2(content))
            file = Fr2Reader.Read(content, options.CodePage);
        else if (content.Length > 0 && content[0] is 0x30 or 0x31 or 0x32)
            file = DbfReader.Read(content, FindMemo(path) is { } memo ? File.ReadAllBytes(memo) : null, options.CodePage);
        else if (content.Length > 0 && content[0] is 0xF5 or 0x03 or 0x83)
            throw new InvalidDataException("This report was made with FoxPro 2.x. Open and save it in Visual FoxPro 9 first.");
        else if (IsFastReport(content))
            throw new InvalidDataException("This .frx is already a FastReport file, not a FoxPro report.");
        else
            throw new InvalidDataException("Not a FoxPro report: neither a FoxPro table nor a FoxBin2Prg text file.");
        return Build(path, file, options, diagnostics);
    }

    private static bool IsFastReport(byte[] content) =>
        System.Text.Encoding.UTF8.GetString(content, 0, Math.Min(content.Length, 1024)).Contains("<Report", StringComparison.Ordinal);

    private static string? FindMemo(string path)
    {
        var extension = Path.GetExtension(path);
        var wanted = Path.GetFileNameWithoutExtension(path) + (extension.Length > 1 ? extension[..^1] + "t" : ".frt");
        return Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(path))!)
            .FirstOrDefault(f => Path.GetFileName(f).Equals(wanted, StringComparison.OrdinalIgnoreCase));
    }

    private static Report Build(string path, FrxFile file, ConversionOptions options, Diagnostics diagnostics)
    {
        // Reports migrated from older versions may still hold layouts for other platforms.
        var records = file.Records.Where(r => r.Text("PLATFORM").Trim().Equals("WINDOWS", StringComparison.OrdinalIgnoreCase)).ToList();
        if (records.Count == 0)
            throw new NotSupportedException("The report has no Windows layout. Open and save it in Visual FoxPro 9 first.");

        var (bands, starts) = BuildBands(records);
        if (bands.Count == 0) throw new InvalidDataException("The report contains no bands.");
        var images = new ImageLoader(path, options, diagnostics);
        foreach (var source in records)
        {
            var record = file.IsUnicode || !source.Flag("DOUBLE") || source.Int("OBJTYPE") is not (5 or 8) || FoxEncodings.FromCharset(source.Int("RESOID")) is not { } cp
                ? source : source.WithEncoding(FoxEncodings.Get(cp));
            PlaceItem(record, bands, starts, images, diagnostics);
        }

        var header = records.FirstOrDefault(r => r.Int("OBJTYPE") == 1);
        var contentWidth = bands.SelectMany(b => b.Items).Select(i => i.X + i.Width).DefaultIfEmpty(0).Max();
        return new Report
        {
            Name = Path.GetFileNameWithoutExtension(path),
            Bands = bands,
            Page = PageSetupReader.Read(header, contentWidth, options, diagnostics),
            MainAlias = FindMainAlias(records),
            Variables = records.Where(r => r.Int("OBJTYPE") == 18)
                .Select(r => new ReportVariable(r.Text("NAME").Trim(), Clean(r.Text("EXPR")), Clean(r.Text("TAG")), (TotalKind)r.Int("TOTALTYPE"), r.Int("RESETTOTAL")))
                .ToList(),
        };
    }

    private static (List<Band>, List<double>) BuildBands(List<FrxRecord> records)
    {
        var bands = new List<Band>();
        var starts = new List<double>();
        double position = 0;
        var openGroups = 0;
        foreach (var record in records.Where(r => r.Int("OBJTYPE") == 9))
        {
            var kind = (BandKind)record.Int("OBJCODE");
            var level = kind switch { BandKind.GroupHeader => ++openGroups, BandKind.GroupFooter => openGroups--, _ => 0 };
            var height = record.Number("HEIGHT");
            bands.Add(new Band
            {
                Kind = kind,
                Height = height,
                Expression = Clean(record.Text("EXPR")),
                GroupLevel = level,
                NewPage = record.Flag("PAGEBREAK"),
                NewColumn = record.Flag("COLBREAK"),
                ResetPageNumber = record.Flag("RESETPAGE"),
                RepeatOnEveryPage = record.Flag("NOREPEAT"),
                ConstantHeight = record.Flag("PLAIN"),
            });
            starts.Add(position);
            position += height + SeparatorHeight;
        }
        return (bands, starts);
    }

    private static void PlaceItem(FrxRecord r, List<Band> bands, List<double> starts, ImageLoader images, Diagnostics diagnostics)
    {
        var type = r.Int("OBJTYPE");
        if (type is not (5 or 6 or 7 or 8 or 17)) return;

        var top = r.Number("VPOS");
        var height = r.Number("HEIGHT");
        var first = starts.FindLastIndex(s => s - BandStartTolerance <= top);
        if (first < 0) first = 0;

        // An object that ends in a later band spans the designer's separator bars, which do not exist on paper.
        var last = first;
        while (last + 1 < bands.Count && top + height > starts[last + 1] - 2 * Pixel) last++;
        var y = Math.Max(0, top - starts[first]);
        if (last > first)
        {
            height = Math.Max(Pixel, height - (last - first) * SeparatorHeight);
            diagnostics.Warn($"A {(type == 7 ? "box" : type == 6 ? "line" : "control")} spans from the {bands[first].Kind} to the {bands[last].Kind} band; it is placed in the {bands[first].Kind} band with a fixed height.");
        }

        ReportItem item = type switch
        {
            5 => new LabelItem
            {
                X = r.Number("HPOS"), Y = y, Width = r.Number("WIDTH"), Height = height,
                PrintWhen = Clean(r.Text("SUPEXPR")), Floats = r.Flag("FLOAT"), FixedToBottom = r.Flag("BOTTOM"),
                RemoveLineIfBlank = r.Flag("NOREPEAT"), SuppressRepeated = !r.Flag("SUPALWAYS") || r.Flag("SUPVALCHNG"),
                PenColor = Color(r, "PEN"), FillColor = Color(r, "FILL"),
                Font = Font(r), Opaque = (r.Int("MODE") & 1) == 0, RightToLeft = (r.Int("MODE") & 2) != 0,
                Alignment = PictureAlignment(Unquote(r.Text("PICTURE"))) ?? TextAlignment.Left,
                Text = Unquote(r.Text("EXPR")).Replace("\r\n", "\n").Replace('\r', '\n'),
            },
            8 => new FieldItem
            {
                X = r.Number("HPOS"), Y = y, Width = r.Number("WIDTH"), Height = height,
                PrintWhen = Clean(r.Text("SUPEXPR")), Stretch = r.Flag("STRETCH"), Floats = r.Flag("FLOAT"), FixedToBottom = r.Flag("BOTTOM"),
                RemoveLineIfBlank = r.Flag("NOREPEAT"), SuppressRepeated = !r.Flag("SUPALWAYS") || r.Flag("SUPVALCHNG"),
                PenColor = Color(r, "PEN"), FillColor = Color(r, "FILL"),
                Font = Font(r), Opaque = (r.Int("MODE") & 1) == 0, RightToLeft = (r.Int("MODE") & 2) != 0,
                Alignment = PictureAlignment(Unquote(r.Text("PICTURE"))) ?? r.Int("OFFSET") switch { 1 => TextAlignment.Right, 2 => TextAlignment.Center, _ => TextAlignment.Left },
                Expression = Clean(r.Text("EXPR")), Picture = Unquote(r.Text("PICTURE")).Trim(),
                DataType = r.Text("FILLCHAR").Trim() is { Length: > 0 } c ? char.ToUpperInvariant(c[0]) : 'C',
                Total = (TotalKind)r.Int("TOTALTYPE"), ResetOn = r.Int("RESETTOTAL"),
            },
            6 => new LineItem
            {
                X = r.Number("HPOS"), Y = y, Width = r.Number("WIDTH"), Height = height,
                PrintWhen = Clean(r.Text("SUPEXPR")), Stretch = r.Flag("STRETCH") || r.Flag("STRETCHTOP"), Floats = r.Flag("FLOAT"), FixedToBottom = r.Flag("BOTTOM"),
                RemoveLineIfBlank = r.Flag("NOREPEAT"), PenColor = Color(r, "PEN"),
                Horizontal = r.Int("OFFSET") == 1, Pen = (PenStyle)r.Int("PENPAT"), PenWidth = PenWidth(r),
            },
            7 => new BoxItem
            {
                X = r.Number("HPOS"), Y = y, Width = r.Number("WIDTH"), Height = height,
                PrintWhen = Clean(r.Text("SUPEXPR")), Stretch = r.Flag("STRETCH") || r.Flag("STRETCHTOP"), Floats = r.Flag("FLOAT"), FixedToBottom = r.Flag("BOTTOM"),
                RemoveLineIfBlank = r.Flag("NOREPEAT"), PenColor = Color(r, "PEN"), FillColor = Color(r, "FILL"),
                Pen = (PenStyle)r.Int("PENPAT"), PenWidth = PenWidth(r), Curvature = r.Int("OFFSET"),
                Fill = (FillStyle)r.Int("FILLPAT"), Opaque = (r.Int("MODE") & 1) == 0,
            },
            _ => Picture(r, y, height, images),
        };
        bands[first].Items.Add(item);
    }

    private static PictureItem Picture(FrxRecord r, double y, double height, ImageLoader images)
    {
        // OFFSET: 0 = file name in PICTURE, 1 = general field, 2 = expression (both in NAME).
        var isFile = r.Int("OFFSET") == 0;
        var name = Clean(r.Text("NAME"));
        var fileName = isFile ? Unquote(r.Text("PICTURE")).Trim() : "";
        return new PictureItem
        {
            X = r.Number("HPOS"), Y = y, Width = r.Number("WIDTH"), Height = height,
            PrintWhen = Clean(r.Text("SUPEXPR")), Floats = r.Flag("FLOAT"), FixedToBottom = r.Flag("BOTTOM"), RemoveLineIfBlank = r.Flag("NOREPEAT"),
            FileName = fileName, Expression = isFile ? "" : name,
            Mode = (PictureMode)r.Int("GENERAL"), Centered = r.Flag("DOUBLE"),
            Image = fileName.Length > 0 ? images.Load(fileName) : null,
        };
    }

    // Pen sizes are in 1/96 inch; 0 is a hairline.
    private static double PenWidth(FrxRecord r) => r.Int("PENSIZE") is > 0 and var size ? size * Pixel : Pixel / 4;

    private static Rgb? Color(FrxRecord r, string prefix)
    {
        int red = r.Int(prefix + "RED"), green = r.Int(prefix + "GREEN"), blue = r.Int(prefix + "BLUE");
        return red < 0 || green < 0 || blue < 0 ? null : new Rgb((byte)red, (byte)green, (byte)blue);
    }

    private static FontSpec Font(FrxRecord r)
    {
        var style = r.Int("FONTSTYLE");
        var family = r.Text("FONTFACE").Trim();
        return new FontSpec(family.Length > 0 ? family : "Courier New", r.Number("FONTSIZE") is > 0 and var size ? size : 10,
            (style & 1) != 0, (style & 2) != 0, (style & 4) != 0, (style & 128) != 0);
    }

    /// <summary>The @I (center), @J (right) and @B (left) codes override the OFFSET field.</summary>
    private static TextAlignment? PictureAlignment(string picture)
    {
        if (!picture.StartsWith('@')) return null;
        var codes = picture.Split(' ')[0].ToUpperInvariant();
        return codes.Contains('I') ? TextAlignment.Center : codes.Contains('J') ? TextAlignment.Right : codes.Contains('B') ? TextAlignment.Left : null;
    }

    private static string Clean(string value) => value.Trim(' ', '\0', '\r', '\n', '\t');

    internal static string Unquote(string value)
    {
        value = Clean(value);
        return value.Length >= 2 && (value[0], value[^1]) is ('"', '"') or ('\'', '\'') or ('[', ']') ? value[1..^1] : value;
    }

    private static string? FindMainAlias(List<FrxRecord> records)
    {
        foreach (var environment in records.Where(r => r.Int("OBJTYPE") == 25))
            if (AliasPattern("InitialSelectedAlias").Match(environment.Text("EXPR")) is { Success: true } match) return match.Groups[1].Value;
        var cursors = records.Where(r => r.Int("OBJTYPE") == 26)
            .Select(r => AliasPattern("Alias").Match(r.Text("EXPR"))).Where(m => m.Success).Select(m => m.Groups[1].Value).ToList();
        return cursors.Count == 1 ? cursors[0] : null;
    }

    private static Regex AliasPattern(string property) => new($"""(?im)^\s*{property}\s*=\s*"([^"\r\n]+)["]""");
}

internal static class PageSetupReader
{
    private const double TypicalUnprintable = 1670; // about 4 mm

    // Windows DMPAPER_* numbers, portrait millimetres.
    private static readonly Dictionary<int, (double W, double H)> Papers = new()
    {
        [1] = (215.9, 279.4), [2] = (215.9, 279.4), [3] = (279.4, 431.8), [4] = (431.8, 279.4), [5] = (215.9, 355.6),
        [6] = (139.7, 215.9), [7] = (184.15, 266.7), [8] = (297, 420), [9] = (210, 297), [10] = (210, 297),
        [11] = (148, 210), [12] = (257, 364), [13] = (182, 257), [14] = (215.9, 330.2), [15] = (215, 275),
        [16] = (254, 355.6), [17] = (279.4, 431.8), [18] = (215.9, 279.4), [19] = (98.4, 225.4), [20] = (104.8, 241.3),
        [27] = (110, 220), [28] = (162, 229), [37] = (98.4, 190.5), [39] = (377.8, 279.4), [40] = (215.9, 304.8), [41] = (215.9, 330.2), [70] = (105, 148),
    };

    public static PageSetup Read(FrxRecord? header, double contentWidth, ConversionOptions options, Diagnostics diagnostics)
    {
        var printer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in header?.Text("EXPR").Split('\r', '\n') ?? [])
            if (line.Split('=', 2) is [var key, var text] && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                printer[key.Trim()] = value;

        // PAPERLENGTH/PAPERWIDTH (tenths of a millimetre) take precedence over the size number.
        (double W, double H) paper;
        var paperNumber = printer.GetValueOrDefault("PAPERSIZE");
        if (printer.GetValueOrDefault("PAPERWIDTH") > 0 && printer.GetValueOrDefault("PAPERLENGTH") > 0)
            paper = (printer["PAPERWIDTH"] / 10.0, printer["PAPERLENGTH"] / 10.0);
        else if (!Papers.TryGetValue(paperNumber, out paper))
        {
            paper = options.DefaultPaper.ToUpperInvariant() switch
            {
                "A3" => (297, 420), "A4" => (210, 297), "A5" => (148, 210), "LETTER" => (215.9, 279.4), "LEGAL" => (215.9, 355.6),
                _ => throw new ArgumentException($"Unknown paper size '{options.DefaultPaper}'. Use A3, A4, A5, Letter or Legal."),
            };
            diagnostics.Warn(paperNumber > 0
                ? $"Paper size number {paperNumber} is specific to the original printer driver; {options.DefaultPaper} is used instead."
                : $"The report does not record a paper size; {options.DefaultPaper} is used.");
        }
        double width = Fru.FromMillimeters(paper.W), height = Fru.FromMillimeters(paper.H);

        var leftMargin = Math.Max(0, header?.Number("HPOS") ?? 0);
        var columnWidth = header?.Number("WIDTH") ?? 0;
        var columns = Math.Max(1, header?.Int("VPOS") ?? 1);
        var needed = leftMargin + contentWidth;

        bool landscape;
        if (printer.TryGetValue("ORIENTATION", out var orientation)) landscape = orientation == 1;
        else
        {
            landscape = columns == 1 && needed > width * 1.01 && height > width;
            if (landscape) diagnostics.Warn("The report does not record an orientation; landscape is used because the layout is wider than the paper.");
        }
        if (landscape) (width, height) = (height, width);

        // Unless "whole page" was chosen, positions are relative to the printer's printable area. Its size is
        // not stored, but for single-column reports it follows from the column width.
        double unprintable = 0;
        if (header is not null && !header.Flag("TOP"))
        {
            unprintable = TypicalUnprintable;
            if (columns == 1 && columnWidth > 0 && (width - leftMargin - columnWidth) / 2 is >= 0 and <= 5000 and var derived) unprintable = derived;
            if (needed + unprintable > width) unprintable = Math.Max(0, width - needed);
        }
        if (needed > width * 1.01) diagnostics.Warn("The layout is wider than the paper; objects at the right edge may be cut off.");

        var spacing = header?.Number("HEIGHT") ?? 0;
        if (columnWidth <= 0) columnWidth = (width - 2 * unprintable - leftMargin - (columns - 1) * spacing) / columns;
        return new PageSetup
        {
            Width = width, Height = height, Landscape = landscape,
            MarginLeft = unprintable + leftMargin, MarginTop = unprintable, MarginBottom = unprintable,
            Columns = columns, ColumnWidth = columnWidth, ColumnSpacing = spacing,
        };
    }
}
