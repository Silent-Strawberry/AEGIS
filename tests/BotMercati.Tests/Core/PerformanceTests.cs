using BotMercati.Core.Backtest;
using BotMercati.Core.Model;
using Xunit;

namespace BotMercati.Tests.Core;

public class PerformanceTests
{
    static readonly DateTimeOffset T0 = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    static readonly BacktestTrade[] NoTrades = Array.Empty<BacktestTrade>();
    static List<(DateTimeOffset, decimal)> Curve(params decimal[] eq) => eq.Select((e, i) => (T0.AddDays(i), e)).ToList();

    [Fact] public void Cagr_FromFirstLastAndDays()
    {
        var s = Performance.Compute(new List<(DateTimeOffset, decimal)> { (T0, 100m), (T0.AddDays(731), 121m) }, NoTrades, 1.0);
        Assert.Equal(Math.Pow(1.21, 365.25 / 731.0) - 1, s.Cagr, 9);
        Assert.Equal(121m, s.FinalEquity);
    }
    [Fact] public void MaxDrawdown_IsWorstPeakToTrough_Negative() =>
        Assert.Equal(-0.25, Performance.Compute(Curve(100m, 120m, 90m, 130m), NoTrades, 1.0).MaxDrawdown, 12);
    [Fact] public void Sharpe_DailyReturnsTimesSqrt252()
    {
        var s = Performance.Compute(Curve(100m, 102m, 100.98m, 102.9996m, 101.969604m), NoTrades, 1.0);   // +2 %, −1 %, +2 %, −1 %
        Assert.Equal(0.005 / Math.Sqrt(0.0003) * Math.Sqrt(252), s.Sharpe, 6);
        Assert.Equal(0.0, Performance.Compute(Curve(100m, 100m, 100m), NoTrades, 0).Sharpe);
    }
    [Fact] public void WinRate_OnClosedSells_TradeCountAndExposurePassThrough()
    {
        var t = new[] { new BacktestTrade(T0, "X", OrderSide.Buy, 10m, 100m, 0m, 0m, "in"),
                        new BacktestTrade(T0.AddDays(1), "X", OrderSide.Sell, 5m, 110m, 0m, 0m, "tp"),
                        new BacktestTrade(T0.AddDays(2), "X", OrderSide.Sell, 5m, 90m, 0m, 0m, "stop") };
        var s = Performance.Compute(Curve(100m, 101m, 99m), t, 0.4);
        Assert.Equal((0.5, 3, 0.4), (s.WinRate, s.TradeCount, s.Exposure));
    }
    // ruling P11: a sell with no tracked quantity counts in TradeCount only, never in the WinRate denominator
    [Fact] public void WinRate_SellWithNoTrackedQuantity_OnlyInTradeCount()
    {
        var t = new[] { new BacktestTrade(T0, "X", OrderSide.Sell, 5m, 90m, 0m, 0m, "fuori campione"),
                        new BacktestTrade(T0.AddDays(1), "Y", OrderSide.Buy, 10m, 100m, 1m, 0m, "in"),
                        new BacktestTrade(T0.AddDays(2), "Y", OrderSide.Sell, 10m, 110m, 1m, 0m, "out") };
        var s = Performance.Compute(Curve(100m, 101m, 102m), t, 0.5);
        Assert.Equal((1.0, 3), (s.WinRate, s.TradeCount));
    }
    // ruling C03: prior trades seed the positions of the WinRate walk but are never counted
    [Fact] public void WinRate_PriorTradesSeedPositions_NotCounted()
    {
        var prior = new[] { new BacktestTrade(T0, "X", OrderSide.Buy, 10m, 100m, 0m, 0m, "in"),
                            new BacktestTrade(T0.AddDays(1), "X", OrderSide.Sell, 5m, 90m, 0m, 0m, "loss") };
        var t = new[] { new BacktestTrade(T0.AddDays(2), "X", OrderSide.Sell, 5m, 120m, 0m, 0m, "win") };
        var s = Performance.Compute(Curve(100m, 101m), t, 0.5, prior);
        Assert.Equal((1.0, 1), (s.WinRate, s.TradeCount));
    }
}
