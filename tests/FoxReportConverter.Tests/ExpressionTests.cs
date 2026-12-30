using FoxReportConverter.Expressions;

namespace FoxReportConverter.Tests;

public class ExpressionTests
{
    [Theory]
    [InlineData("a.b")]
    [InlineData("a->b + c")]
    [InlineData("iif(x=1.and.!y, 'a', [b])")]
    [InlineData("arr[1, 2] + arr(3)")]
    [InlineData("thisform.o.op3.value=1 or thisform.o.op1.value=1")]
    [InlineData("thisform.combo.List(thisform.combo.ListItemId)")]
    [InlineData("fecha#{}")]
    [InlineData("{^2024-01-31} - 1")]
    [InlineData("-x ** 2 && comment")]
    [InlineData("thisform.txtaño.value")]
    [InlineData("not .f. and .null. = x")]
    public void Parses(string source) => Assert.NotNull(ExpressionParser.Parse(source));

    [Theory]
    [InlineData("")]
    [InlineData("a +")]
    [InlineData("'open")]
    [InlineData("f(1")]
    [InlineData("a b")]
    [InlineData("{01/02/03}")]
    public void Rejects(string source) => Assert.Throws<ExpressionException>(() => ExpressionParser.Parse(source));

    [Fact]
    public void PrecedenceFollowsFoxPro()
    {
        var or = Assert.IsType<Binary>(ExpressionParser.Parse("a = 1 + 2 * 3 or b and not c"));
        Assert.Equal("OR", or.Operator);
        Assert.Equal("AND", Assert.IsType<Binary>(or.Right).Operator);
        Assert.Equal("=", Assert.IsType<Binary>(or.Left).Operator);
    }

    [Theory]
    [InlineData("'Page ' + ALLT(STR(_PAGENO)) + ' of ' + Trans(_pagetotal)", "Text:Page |PageNumber:_PAGENO|Text: of |PageCount:_pagetotal")]
    [InlineData("textmerge(\"Page <<_PAGENO>> x\")", "Text:Page |PageNumber:_PAGENO|Text: x")]
    [InlineData("a.x + '-' + right(b, 2)", "Field:a.x|Text:-|Expression:right(b, 2)")]
    [InlineData("price + tax", "Expression:price + tax")]
    [InlineData("dtoc(date())", "Date:date")]
    public void SplitsIntoSegments(string source, string expected) =>
        Assert.Equal(expected, string.Join('|', TemplateContent.Of(ExpressionParser.Parse(source), source).Select(s => $"{s.Kind}:{s.Value}")));
}
