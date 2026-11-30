using BotMercati.Core.Indicators;
using BotMercati.Core.Model;

namespace BotMercati.Tests.Core;

public class IndicatorsTests
{
    static void AssertSeries(double?[] expected, double[] actual)   // null = NaN
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
            if (expected[i] is null) Assert.True(double.IsNaN(actual[i]), $"index {i} should be NaN");
            else Assert.Equal(expected[i]!.Value, actual[i], 6);
    }
    static Candle C(int day, double h, double l, double c) =>
        new(new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero), (decimal)c, (decimal)h, (decimal)l, (decimal)c, 0m);
    [Fact]
    public void Sma_And_Ema_WarmupNaN()
    {
        AssertSeries(new double?[] { null, null, 4, 6, 26.0 / 3 }, Indicators.Sma(new double[] { 2, 4, 6, 8, 12 }, 3));
        AssertSeries(new double?[] { null, null, 4, 6, 9 }, Indicators.Ema(new double[] { 2, 4, 6, 8, 12 }, 3));
        AssertSeries(new double?[] { null, null }, Indicators.Sma(new double[] { 1, 2 }, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => Indicators.Sma(new double[] { 1 }, 0));
    }
    [Fact]
    public void Rsi_Wilder_HandComputed()
    {
        AssertSeries(new double?[] { null, null, null, 75, 100 - 100 / 5.5, 100 - 1300.0 / 31 },
            Indicators.Rsi(new double[] { 10, 11, 10, 12, 13, 12 }, 3));
        Assert.Equal(100, Indicators.Rsi(new double[] { 1, 2, 3, 4, 5 }, 3)[^1], 6);
    }
    [Fact]
    public void Atr_WilderTrueRange_HandComputed()
    {
        var candles = new[] { C(1, 10, 8, 9), C(2, 11, 9, 10), C(3, 14, 12, 13), C(4, 13, 11, 12), C(5, 12, 6, 7), C(6, 9, 8, 8.5) };
        AssertSeries(new double?[] { null, null, null, 8.0 / 3, 34.0 / 9, 86.0 / 27 }, Indicators.Atr(candles, 3));
        Assert.Equal(new double[] { 9, 10, 13, 12, 7, 8.5 }, Indicators.Closes(candles));
        var withVolume = candles.Select((c, i) => c with { Volume = 100m * (i + 1) }).ToList();          // 100 … 600
        Assert.Equal(500, Indicators.AverageVolume(withVolume, 3), 9);                                 // (400 + 500 + 600) / 3
        Assert.Equal(350, Indicators.AverageVolume(withVolume, 20), 9);                                // whole series when shorter
        Assert.True(double.IsNaN(Indicators.AverageVolume(Array.Empty<Candle>(), 20)));
    }
    [Fact]
    public void ScalarIndicators()
    {
        Assert.Equal(0.3, Indicators.Momentum(new double[] { 100, 110, 120, 130 }, 3), 9);
        Assert.True(double.IsNaN(Indicators.Momentum(new double[] { 100, 110, 120, 130 }, 4)));
        Assert.Equal(1.747064, Indicators.AnnualizedVolatility(new double[] { 100, 110, 100, 110, 100 }, 252), 6);
        Assert.True(double.IsNaN(Indicators.AnnualizedVolatility(new double[] { 100, 110 }, 252)));
        Assert.Equal(-0.25, Indicators.DrawdownFromMax(new double[] { 100, 120, 90 }), 9);
        Assert.Equal(0, Indicators.DrawdownFromMax(new double[] { 100, 120 }), 9);
        Assert.Equal((9.0, 3.0), Indicators.HighLow(new double[] { 5, 1, 9, 3, 4 }, 3));
        Assert.Equal((9.0, 1.0), Indicators.HighLow(new double[] { 5, 1, 9, 3, 4 }, 10));
    }
}
