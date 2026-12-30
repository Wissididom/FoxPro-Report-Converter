using FoxReportConverter.Model;

namespace FoxReportConverter.Tests;

public class LoaderTests : FolderTest
{
    [Fact]
    public void BinaryAndTextFormsGiveTheSameReport()
    {
        var outputs = new[] { Fixture.Invoice().WriteFr2(Folder, "a.fr2"), Fixture.Invoice().WriteFrx(Folder, "a.frx") }
            .Select(p => ReportConverter.Convert(ReportConverter.Load(p), OutputFormat.FastReport)).ToList();
        Assert.Equal(outputs[0], outputs[1]);
    }

    [Fact]
    public void ObjectsAreAssignedToTheirBands()
    {
        var report = ReportConverter.Load(Fixture.Invoice().WriteFrx(Folder));
        var detail = report.Find(BandKind.Detail)!;
        Assert.Equal(["ALLT(orders.name)", "orders.amount"], detail.Items.Cast<FieldItem>().Select(f => f.Expression));
        Assert.All(detail.Items, i => Assert.Equal(200, i.Y, 0.01));
        Assert.Equal("Übersicht [2024]", Assert.IsType<LabelItem>(Assert.Single(report.Find(BandKind.Title)!.Items)).Text);
        Assert.Equal(1, report.Find(BandKind.GroupFooter)!.GroupLevel);
    }

    [Fact]
    public void PageSetupComesFromThePrinterSettings()
    {
        var page = ReportConverter.Load(new Fixture().Header("ORIENTATION=1\r\nPAPERSIZE=1").Band(4, 1000).WriteFr2(Folder)).Page;
        Assert.True(page.Landscape);
        Assert.Equal(110000, page.Width, 1.0);
        Assert.Equal(85000, page.Height, 1.0);
    }

    [Fact]
    public void ABoxAcrossBandsLosesTheDesignersSeparator()
    {
        var diagnostics = new Diagnostics();
        var report = ReportConverter.Load(new Fixture().Header().Band(1, 3000).Add(7, ("objcode", 4), ("vpos", 1000), ("hpos", 0), ("width", 5000), ("height", 5083.333), ("penpat", 8)).Band(4, 2000).WriteFr2(Folder), null, diagnostics);
        Assert.Equal(3000, Assert.Single(report.Items).Height, 0.1);
        Assert.Contains(diagnostics.Warnings, w => w.Contains("spans from the PageHeader to the Detail"));
    }

    [Fact]
    public void FontCharsetOverridesTheCodePage()
    {
        // "Привет" stored in code page 1251 looks like this when read as 1252.
        var text = Fixture.Cp1252.GetString(System.Text.Encoding.GetEncoding(1251).GetBytes("Привет"));
        var report = ReportConverter.Load(new Fixture().Header().Band(4, 2000).Label(text, more: [("double", true), ("resoid", 204)]).WriteFr2(Folder));
        Assert.Equal("Привет", Assert.IsType<LabelItem>(Assert.Single(report.Items)).Text);
    }

    [Fact]
    public void FoxPro2ReportsAreRejectedWithAdvice()
    {
        var path = Fixture.Invoice().WriteFrx(Folder);
        var bytes = File.ReadAllBytes(path);
        bytes[0] = 0xF5;
        File.WriteAllBytes(path, bytes);
        Assert.Contains("2.x", Assert.Throws<InvalidDataException>(() => ReportConverter.Load(path)).Message);
    }

    [Fact]
    public void MissingMemoFileIsReported()
    {
        var path = Fixture.Invoice().WriteFrx(Folder);
        File.Delete(Path.ChangeExtension(path, ".frt"));
        Assert.Contains(".frt", Assert.Throws<FileNotFoundException>(() => ReportConverter.Load(path)).Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("<?xml version=\"1.0\"?><Report ScriptLanguage=\"CSharp\"/>")]
    [InlineData("<Reportes objtype=\"1\"")]
    [InlineData("0")] // the first byte of a Visual FoxPro table
    public void OtherFilesAreRejected(string content)
    {
        var path = Path.Combine(Folder, "x.frx");
        File.WriteAllText(path, content);
        Assert.Throws<InvalidDataException>(() => ReportConverter.Load(path));
    }
}
