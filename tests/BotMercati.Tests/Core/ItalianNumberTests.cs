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
    [InlineData("0.123")] [InlineData("0.500")] [InlineData("00.123")] [InlineData("0.005")] [InlineData("-0.123,5")]   // final review F18: never read as 123
    public void TryParseDecimal_Invalid(string? text)
    {
        Assert.False(ItalianNumber.TryParseDecimal(text, out var v));
        Assert.Equal(0m, v);
    }
    [Theory]                                                                                        // UI polish U10: the article of the spoken number
    [InlineData("0,3%", "dello 0,3%")] [InlineData("0,0%", "dello 0,0%")]                            // zero
    [InlineData("1,0%", "dell'1,0%")] [InlineData("8,0%", "dell'8,0%")] [InlineData("11,4%", "dell'11,4%")]   // uno, otto, undici
    [InlineData("80,1%", "dell'80,1%")] [InlineData("89,9%", "dell'89,9%")] [InlineData("800,0%", "dell'800,0%")]
    [InlineData("8000,0%", "dell'8000,0%")] [InlineData("11.000,0%", "dell'11.000,0%")] [InlineData("1.000.000%", "dell'1.000.000%")]
    [InlineData("2,5%", "del 2,5%")] [InlineData("18,0%", "del 18,0%")] [InlineData("19,8%", "del 19,8%")]   // due, diciotto, diciannove
    [InlineData("90,0%", "del 90,0%")] [InlineData("100,0%", "del 100,0%")] [InlineData("111,0%", "del 111,0%")]
    [InlineData("1000,0%", "del 1000,0%")] [InlineData("1.100,0%", "del 1.100,0%")] [InlineData("2.000%", "del 2.000%")]
    public void WithDel_ArticleFollowsTheSpokenNumber(string shown, string expected) => Assert.Equal(expected, ItalianNumber.WithDel(shown));
    [Theory]                                                                                        // fix round 1 (4i): il / l' / lo
    [InlineData("8%", "l'8%")] [InlineData("8,0%", "l'8,0%")] [InlineData("11%", "l'11%")] [InlineData("80,5%", "l'80,5%")] [InlineData("1,0%", "l'1,0%")]
    [InlineData("0%", "lo 0%")] [InlineData("0,5%", "lo 0,5%")]
    [InlineData("20%", "il 20%")] [InlineData("20,0%", "il 20,0%")] [InlineData("18%", "il 18%")] [InlineData("100,0%", "il 100,0%")]
    public void WithIl_ArticleFollowsTheSpokenNumber(string shown, string expected) => Assert.Equal(expected, ItalianNumber.WithIl(shown));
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