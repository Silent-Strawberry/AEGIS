using System.Globalization;
using BotMercati.Core.Text;

namespace BotMercati.Tests.Core;

public class ItalianNumberTests
{
    [Theory]
    [InlineData("1.234,56", "1234.56")] [InlineData("0,5", "0.5")] [InlineData("€ 12", "12")]
    [InlineData("-3,2", "-3.2")] [InlineData("12 €", "12")] [InlineData(" 1.000 ", "1000")]
    [InlineData("1234,5", "1234.5")] [InlineData("1.234.567,891", "1234567.891")] [InlineData("-1.234,50\u00A0€", "-1234.50")]
    public void TryParseDecimal_Valid(string text, string expected)
    {
        Assert.True(ItalianNumber.TryParseDecimal(text, out var v));
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), v);
    }
    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("   ")] [InlineData("abc")] [InlineData("€")]
    [InlineData("1,2,3")] [InlineData("12.5")] [InlineData("1.23,4")] [InlineData("1,234.56")] [InlineData("12a")]
    public void TryParseDecimal_Invalid(string? text)
    {
        Assert.False(ItalianNumber.TryParseDecimal(text, out var v));
        Assert.Equal(0m, v);
    }
    [Fact]
    public void Format_ItalianStyle_RoundTrips()
    {
        Assert.Equal("1.234,56 €", ItalianNumber.FormatEur(1234.56m));
        Assert.Equal("0,00 €", ItalianNumber.FormatEur(0m));
        Assert.Equal("-3,20 €", ItalianNumber.FormatEur(-3.2m));
        Assert.Equal("1.234.567,89 €", ItalianNumber.FormatEur(1234567.891m));
        Assert.True(ItalianNumber.TryParseDecimal(ItalianNumber.FormatEur(-1234.5m), out var v));
        Assert.Equal(-1234.50m, v);
        Assert.Equal("12,3%", ItalianNumber.FormatPercent(0.1234));
        Assert.Equal("-5,00%", ItalianNumber.FormatPercent(-0.05, 2));
        Assert.Equal("—", ItalianNumber.FormatPercent(double.NaN));
    }
}