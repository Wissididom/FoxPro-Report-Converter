using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using SkiaSharp;

namespace FoxReportConverter.Tests;

public class DocumentTests : FolderTest
{
    private Model.Report Report()
    {
        using (var bitmap = new SKBitmap(20, 10))
        using (var png = bitmap.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(Path.Combine(Folder, "Logo.PNG"), png.ToArray());
        var fixture = Fixture.Invoice();
        for (var i = 0; i < 3; i++)
            fixture.Add(17, ("vpos", 100), ("hpos", 30000 + i * 5000), ("width", 1500), ("height", 900), ("general", i), ("picture", "\"c:\\old\\logo.png\""));
        foreach (var curve in new[] { 0, 16, 99 })
            fixture.Add(7, ("objcode", 4), ("vpos", 200), ("hpos", 50000), ("width", 5000), ("height", 3000), ("pensize", 1), ("penpat", curve == 0 ? 2 : 8), ("fillpat", curve == 0 ? 1 : 7), ("offset", curve));
        return ReportConverter.Load(fixture.WriteFr2(Folder));
    }

    private static string Entry(byte[] package, string name)
    {
        using var archive = new ZipArchive(new MemoryStream(package));
        using var reader = new StreamReader(archive.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    [Fact]
    public void DocxIsValidAndKeepsFieldsLive()
    {
        var bytes = ReportConverter.Convert(Report(), OutputFormat.Docx);
        using var document = WordprocessingDocument.Open(new MemoryStream(bytes), false);
        Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Microsoft365).Validate(document).Select(e => $"{e.Path?.XPath}: {e.Description}"));

        var body = Entry(bytes, "word/document.xml");
        Assert.Contains("MERGEFIELD city", body);
        Assert.Contains("Print when: orders.amount # 0", body);
        Assert.Contains("«SUM(orders.amount)»", body);
        Assert.Contains(" PAGE ", Entry(bytes, "word/footer1.xml"));
        // The title belongs to the first page only.
        Assert.Contains("Übersicht [2024]", Entry(bytes, "word/header1.xml"));
        Assert.DoesNotContain("Übersicht", Entry(bytes, "word/header2.xml"));
    }

    [Theory]
    [InlineData(OutputFormat.Odt, "application/vnd.oasis.opendocument.text")]
    [InlineData(OutputFormat.Ott, "application/vnd.oasis.opendocument.text-template")]
    public void OpenDocumentHasTheRequiredStructure(OutputFormat format, string type)
    {
        var bytes = ReportConverter.Convert(Report(), format);
        // The type has to be readable at a fixed position: first entry, not compressed.
        Assert.Equal("mimetype" + type, Encoding.ASCII.GetString(bytes, 30, 8 + type.Length));
        using var archive = new ZipArchive(new MemoryStream(bytes));
        var listed = XDocument.Parse(Entry(bytes, "META-INF/manifest.xml")).Root!.Elements().Select(e => e.Attributes().First(a => a.Name.LocalName == "full-path").Value);
        Assert.Equal(archive.Entries.Select(e => e.FullName).Where(n => n is not "mimetype" and not "META-INF/manifest.xml").Append("/").Order(), listed.Order());
        Assert.Contains("«orders.city»", Entry(bytes, "content.xml"));
        Assert.Contains("page-count", Entry(bytes, "styles.xml"));
    }

    [Fact]
    public void PdfIsWritten()
    {
        var bytes = ReportConverter.Convert(Report(), OutputFormat.Pdf);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(bytes, 0, 5));
        Assert.Contains("%%EOF", Encoding.ASCII.GetString(bytes[^32..]));
    }
}
