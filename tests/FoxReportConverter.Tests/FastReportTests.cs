using System.Data;
using System.Globalization;
using FastReport;

namespace FoxReportConverter.Tests;

/// <summary>Runs the converted reports in the real FastReport engine.</summary>
public class FastReportTests : FolderTest
{
    private static List<string> Run(byte[] converted, DataTable data, Action<FastReport.Report>? setup = null)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        using var report = new FastReport.Report();
        report.Load(new MemoryStream(converted));
        report.RegisterData(data, data.TableName);
        setup?.Invoke(report);
        Assert.True(report.Prepare());
        return [.. Enumerable.Range(0, report.PreparedPages.Count).SelectMany(i => report.PreparedPages.GetPage(i).AllObjects.OfType<TextObject>().Where(t => t.Visible)
            .OrderBy(t => t.AbsTop).ThenBy(t => t.AbsLeft).Select(t => t.Text))];
    }

    private static DataTable Orders()
    {
        var table = new DataTable("orders") { Columns = { { "city", typeof(string) }, { "name", typeof(string) }, { "amount", typeof(double) } } };
        table.Rows.Add("Rome", "Bob   ", 1000.5);
        table.Rows.Add("Rome", "Ann", 0);
        table.Rows.Add("Bern", "Cid", 20);
        return table;
    }

    [Fact]
    public void GroupsTotalsFormatsAndConditionsWork()
    {
        var output = Run(ReportConverter.Convert(ReportConverter.Load(Fixture.Invoice().WriteFr2(Folder)), OutputFormat.FastReport), Orders());
        // Title before header; Ann's zero amount is suppressed by its print-when; groups keep the source order.
        Assert.Equal(["Übersicht [2024]", "Name", "Rome", "Bob", "1,000.50", "Ann", "1,000.50", "Bern", "Cid", "20.00", "20.00", "1020.5", "Seite 1 / 1"], output.Where(t => t.Length > 0));
    }

    /// <summary>Expected values follow the Visual FoxPro documentation.</summary>
    [Theory]
    [InlineData("ALLTRIM(s) + '|'", "abc def|")]
    [InlineData("LEFT(s, 4) + '|'", " abc|")]
    [InlineData("SUBSTR('abcdef', 3) + RIGHT('abcdef', 2)", "cdefef")]
    [InlineData("STR(n) + '|'", "        13|")]
    [InlineData("STR(n, 6, 2)", " 12.50")]
    [InlineData("STR(123456, 3)", "***")]
    [InlineData("PADL('7', 3, '0')", "007")]
    [InlineData("TRANSFORM('12345678901', '@R 99-99999999-9')", "12-34567890-1")]
    [InlineData("TRANSFORM(1234.5, '999,999.99')", "1,234.50")]
    [InlineData("IIF(n > 10 AND s = ' abc', 'yes', 'no')", "yes")]
    [InlineData("IIF(s == ' abc', 'yes', 'no')", "no")]
    [InlineData("IIF(EMPTY(d), 'none', DTOS(d))", "20240131")]
    [InlineData("DTOS(d + 1)", "20240201")]
    [InlineData("STR(d - {^2024-01-01}, 3)", " 30")]
    [InlineData("STR(MOD(-7, 3), 1) + STR(ROUND(2.5, 0), 1)", "23")]
    [InlineData("STR(VAL('12abc'), 2) + STR(AT('c', 'abc'), 1)", "123")]
    [InlineData("IIF(INLIST(n, 1, 12.5), 'in', 'out') + IIF('b' $ 'abc', '1', '0')", "in1")]
    [InlineData("CHRTRAN('a-b.c', '-.', '_') + STRTRAN('aXbX', 'X', '1')", "a_bca1b1")]
    [InlineData("STR(n / 0, 1) + STR(2 ^ 3, 1)", "08")]
    [InlineData("'[' + UPPER(LEFT(ALLTRIM(s), 1)) + ']{\"}'", "[A]{\"}")]
    [InlineData("m.user + thisform.box.value", "u1b2")]
    public void ExpressionsKeepTheirMeaning(string expression, string expected)
    {
        var path = new Fixture().Header().Band(4, 2000).Field(expression).Field("n", 1000, 300, ("fillchar", "N")).Field("d", 1000, 400, ("fillchar", "D")).Field("s", 1000, 500).WriteFr2(Folder);
        var diagnostics = new Diagnostics();
        var converted = ReportConverter.Convert(ReportConverter.Load(path), OutputFormat.FastReport, diagnostics);
        var data = new DataTable("Data") { Columns = { { "s", typeof(string) }, { "n", typeof(decimal) }, { "d", typeof(DateTime) } } };
        data.Rows.Add(" abc def ", 12.5m, new DateTime(2024, 1, 31));
        var output = Run(converted, data, r => { r.SetParameterValue("user", "u1"); r.SetParameterValue("thisform_box_value", "b2"); });
        Assert.Equal(expected, output[0]);
        Assert.DoesNotContain(diagnostics.Warnings, w => w.Contains("not converted ("));
    }

    [Fact]
    public void UnknownFunctionsBecomeStubsAndBadExpressionsStayVisible()
    {
        var path = new Fixture().Header().Band(4, 2000).Field("my_udf(n, 1)").Field("a ? b", 1000, 900).WriteFr2(Folder);
        var diagnostics = new Diagnostics();
        var converted = ReportConverter.Convert(ReportConverter.Load(path), OutputFormat.FastReport, diagnostics);
        var data = new DataTable("Data") { Columns = { { "n", typeof(string) } } };
        data.Rows.Add("x");
        Assert.Contains("«a ? b»", Run(converted, data));
        Assert.Contains(diagnostics.Warnings, w => w.Contains("my_udf"));
        Assert.Contains(diagnostics.Warnings, w => w.Contains("a ? b"));
    }

    [Fact]
    public void ReportVariablesAreTotalsOrInlined()
    {
        var path = new Fixture().Header().Band(4, 2000).Field("full").Band(8, 2000).Field("STR(total, 5)")
            .Add(18, ("name", "full"), ("expr", "orders.name + '!'")).Add(18, ("name", "total"), ("expr", "orders.amount"), ("totaltype", 2), ("resettotal", 1)).WriteFr2(Folder);
        var output = Run(ReportConverter.Convert(ReportConverter.Load(path), OutputFormat.FastReport), Orders());
        Assert.Equal(["Bob   !", "Ann!", "Cid!", " 1021"], output);
    }
}
