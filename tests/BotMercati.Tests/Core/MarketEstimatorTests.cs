using System.Globalization;
using BotMercati.Core.Estimates;
using BotMercati.Core.Indicators;
using BotMercati.Core.Model;
using BotMercati.Core.Text;
using Xunit;

namespace BotMercati.Tests.Core;

public class MarketEstimatorTests
{
    static readonly Instrument Eni = new("ENI.MI", MarketKind.Stock, Venue.BorsaItaliana, "EUR", TaxCategory.Financial, "Eni");
    static readonly Instrument Btc = new("BTC/EUR", MarketKind.Crypto, Venue.Crypto, "EUR", TaxCategory.Crypto, "Bitcoin");

    [Fact] public void Range_LognormalAroundLast()
    {
        var r = MarketEstimator.Range(100, 0.5, 365, 365);
        Assert.Equal(100 * Math.Exp(-0.5), r.Low68, 9);  Assert.Equal(100 * Math.Exp(0.5), r.High68, 9);
        Assert.Equal(100 * Math.Exp(-0.98), r.Low95, 9); Assert.Equal(100 * Math.Exp(0.98), r.High95, 9);
        var flat = MarketEstimator.Range(100, 0, 30, 365);
        Assert.Equal((100.0, 100.0), (flat.Low95, flat.High95));
    }
    [Fact] public void Uptrend_IsGreen()
    {
        var e = MarketEstimator.Estimate(Eni, SyntheticCandles.Zigzag(300, 100m, 0.015m, -0.01m));
        Assert.True(e.AboveSma200 == true && e.Mom6m > 0 && e.Rsi14 < 70);
        Assert.Equal(TrafficLight.Green, e.Light);
        Assert.Contains("Semaforo verde: tendenza e momentum positivi.", e.Explanations);
        Assert.Contains(e.Explanations, x => x.StartsWith("Negli ultimi 6 mesi il prezzo è salito del "));
    }
    [Fact] public void Downtrend_IsRed_Overbought_IsYellow()
    {
        var down = MarketEstimator.Estimate(Eni, SyntheticCandles.Zigzag(300, 100m, 0.01m, -0.015m));
        Assert.Equal(TrafficLight.Red, down.Light);
        Assert.Contains("Il prezzo è sotto la media degli ultimi 200 giorni: tendenza di fondo debole.", down.Explanations);
        var hot = MarketEstimator.Estimate(Eni, SyntheticCandles.Zigzag(300, 100m, 0.01m, 0.01m));     // RSI 100
        Assert.Equal(TrafficLight.Yellow, hot.Light);
        Assert.Contains("RSI sopra 70: il prezzo è salito molto in poco tempo (ipercomprato).", hot.Explanations);
    }
    [Fact] public void Horizons_Volatility_Momentum_UseMarketCalendar()
    {
        var c = SyntheticCandles.Zigzag(400, 100m, 0.015m, -0.01m);
        var closes = Indicators.Closes(c);
        var s = MarketEstimator.Estimate(Eni, c);
        Assert.Equal(Indicators.AnnualizedVolatility(closes.TakeLast(253).ToList(), 252), s.AnnualVol, 12);
        Assert.Equal(MarketEstimator.Range(s.Last, s.AnnualVol, 5, 252), s.Week);
        Assert.Equal(MarketEstimator.Range(s.Last, s.AnnualVol, 21, 252), s.Month);
        Assert.Equal(Indicators.Momentum(closes, 126), s.Mom6m, 12);
        var k = MarketEstimator.Estimate(Btc, c);
        Assert.Equal(MarketEstimator.Range(k.Last, k.AnnualVol, 7, 365), k.Week);
        Assert.Equal(MarketEstimator.Range(k.Last, k.AnnualVol, 30, 365), k.Month);
        Assert.Equal(Indicators.Momentum(closes, 182), k.Mom6m, 12);
        Assert.Equal(Indicators.HighLow(closes, 365).High, k.High52w, 12);
    }
    [Fact] public void ShortHistory_NaNFields_Yellow_Explained()
    {
        var e = MarketEstimator.Estimate(Eni, SyntheticCandles.Zigzag(50, 100m, 0.015m, -0.01m));
        Assert.Null(e.AboveSma200); Assert.True(double.IsNaN(e.Mom6m));   // UI polish E2: unknown, not "below" Assert.Equal(TrafficLight.Yellow, e.Light);
        Assert.Contains("Dati insufficienti per la media a 200 giorni.", e.Explanations);
        Assert.Throws<ArgumentException>(() => MarketEstimator.Estimate(Eni, Array.Empty<Candle>()));
    }
    [Fact] public void Explanations_ArticleFollowsTheSpokenPercentage()                                // UI polish U10
    {
        var g = Math.Pow(1.08, 1.0 / 126);                                                          // +8 % over 6 months, no volatility
        var e = MarketEstimator.Estimate(Eni, SyntheticCandles.FromCloses(Enumerable.Range(0, 300).Select(i => (decimal)(100 * Math.Pow(g, i)))));
        Assert.Contains("Negli ultimi 6 mesi il prezzo è salito dell'8,0%.", e.Explanations);
        Assert.Contains("Volatilità annua dello 0,0%: più è alta, più la forbice di prezzo è ampia.", e.Explanations);
        var up = MarketEstimator.Estimate(Eni, SyntheticCandles.Zigzag(300, 100m, 0.015m, -0.01m));
        string Shown(double x) => (Math.Abs(x) * 100).ToString("0.0", CultureInfo.GetCultureInfo("it-IT")) + "%";
        Assert.Contains($"Negli ultimi 6 mesi il prezzo è salito {ItalianNumber.WithDel(Shown(up.Mom6m))}.", up.Explanations);
    }
    [Fact] public void Crypto_HalvingCycleMonths()
    {
        var c = MarketEstimator.Crypto(new DateOnly(2026, 11, 30), 22, "Extreme Fear", null);
        Assert.Equal((31, 16), (c.MonthsSinceHalving, c.MonthsToNextHalving));
        Assert.Equal(((int?)22, "Extreme Fear", (double?)null), (c.FearGreed, c.FearGreedLabel, c.FundingRate));
        Assert.Equal(0, MarketEstimator.Crypto(new DateOnly(2028, 5, 1), null, null, null).MonthsToNextHalving);
    }
}
