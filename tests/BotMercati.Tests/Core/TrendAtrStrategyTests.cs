using BotMercati.Core.Indicators;
using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using Xunit;
namespace BotMercati.Tests.Core;

public class TrendAtrStrategyTests
{
    static readonly Instrument Eni = new("ENI.MI", MarketKind.Stock, Venue.BorsaItaliana, "EUR", TaxCategory.Financial, "Eni");
    static readonly List<Candle> Up = SyntheticCandles.Zigzag(300, 100m, 0.015m, -0.01m);    // RSI ~ 61, above SMA200
    static MarketSnapshot Snap(List<Candle> c) { var l = c[^1].Close; var t = c[^1].Time.AddDays(1); return new(Eni, c, new Quote(Eni.Symbol, l, l, l, t), t); }
    static PortfolioContext Pf(decimal cash = 5_000m) => new(10_000m, cash, new Dictionary<string, decimal>(), DateTimeOffset.UnixEpoch);

    [Fact] public void Entry_AboveSma_MomentumPositive_RsiBelow75_SizedByRisk()
    {
        var s = new TrendAtrStrategy(new TrendAtrParams(MaxPositionWeight: 0.5m)).Evaluate(Snap(Up), null, Pf(cash: 10_000m));
        var price = Up[^1].Close;
        var dist = ExitRules.InitialStopDistance(Indicators.Atr(Up, 14)[^1], 3m);
        Assert.Equal((SignalAction.Buy, OrderPurpose.Entry), (s.Action, s.Purpose));
        Assert.Equal(100m / (dist / price), s.BuyAmountEur, 6);                       // 1 % of budget at risk
        Assert.Equal(price - dist, s.StopPrice!.Value, 6);
    }
    [Fact] public void Entry_CappedByWeightThenCash()
    {
        var strat = new TrendAtrStrategy(new TrendAtrParams(RiskPerTrade: 0.05m));
        Assert.Equal(1_000m, strat.Evaluate(Snap(Up), null, Pf()).BuyAmountEur);       // 10 % of 10 000
        Assert.Equal(300m, strat.Evaluate(Snap(Up), null, Pf(cash: 300m)).BuyAmountEur);
    }
    [Fact] public void NoEntry_WhenRsiHigh_BelowSma_OrShortHistory()
    {
        var strat = new TrendAtrStrategy(new TrendAtrParams());
        Assert.Equal(SignalAction.None, strat.Evaluate(Snap(SyntheticCandles.Zigzag(300, 100m, 0.01m, 0.01m)), null, Pf()).Action);   // RSI 100
        Assert.Equal(SignalAction.None, strat.Evaluate(Snap(SyntheticCandles.Zigzag(300, 100m, 0.01m, -0.015m)), null, Pf()).Action); // below SMA
        Assert.Equal(SignalAction.None, strat.Evaluate(Snap(Up.Take(150).ToList()), null, Pf()).Action);
    }
    [Fact] public void BelowSma_SellsHalfOnlyOnCrossingDay()
    {
        var closes = Enumerable.Repeat(100m, 259).Append(97m).ToList();
        var pos = new PositionState("ENI.MI", 10m, 100m, 100m, 9m, 0, "trend", true);
        var strat = new TrendAtrStrategy(new TrendAtrParams());
        var s = strat.Evaluate(Snap(SyntheticCandles.FromCloses(closes)), pos, Pf());
        Assert.Equal((SignalAction.Sell, 0.5m, "chiusura sotto SMA200"), (s.Action, s.SellFraction, s.Reason));
        Assert.Equal(SignalAction.None, strat.Evaluate(Snap(SyntheticCandles.FromCloses(closes.Append(97m))), pos, Pf()).Action);
    }
    [Fact] public void BelowSma_CrossingDay_DoesNotRetestLivePrice()
    {
        // ruling P03: the close crossed below SMA200, the live price bounced back above it; the half sale still fires.
        var closes = Enumerable.Repeat(100m, 259).Append(97m).ToList();
        var c = SyntheticCandles.FromCloses(closes);
        var t = c[^1].Time.AddDays(1);
        var snap = new MarketSnapshot(Eni, c, new Quote(Eni.Symbol, 101m, 101m, 101m, t), t);
        var pos = new PositionState("ENI.MI", 10m, 100m, 101m, 9m, 0, "trend", true);
        var s = new TrendAtrStrategy(new TrendAtrParams()).Evaluate(snap, pos, Pf());
        Assert.Equal((SignalAction.Sell, OrderPurpose.Rebalance, 0.5m, "chiusura sotto SMA200"), (s.Action, s.Purpose, s.SellFraction, s.Reason));
    }
    [Fact] public void HeldPosition_AboveMaxWeight_TrimmedBackToWeight()
    {
        var price = Up[^1].Close;                                                       // no stop, no take-profit, no SMA cross
        var pos = new PositionState("ENI.MI", 10m, price, price, price * 0.1m, 0, "trend", true);
        var strat = new TrendAtrStrategy(new TrendAtrParams());
        PortfolioContext Held(decimal v) => new(10_000m, 5_000m, new Dictionary<string, decimal> { ["ENI.MI"] = v }, DateTimeOffset.UnixEpoch);
        var s = strat.Evaluate(Snap(Up), pos, Held(1_500m));                             // 15 % > 10 % x 1.25
        Assert.Equal((SignalAction.Sell, OrderPurpose.Rebalance, "taglio al peso massimo"), (s.Action, s.Purpose, s.Reason));
        Assert.Equal(500m / 1_500m, s.SellFraction, 12);                                // back to 1 000
        Assert.Equal(SignalAction.None, strat.Evaluate(Snap(Up), pos, Held(1_200m)).Action);   // 12 %: inside the tolerance
    }
    [Fact] public void MomentumLookback_CryptoUsesCalendarDays()
    {
        Assert.Equal(126, TrendAtrStrategy.MomentumLookbackFor(MarketKind.Stock, 126));
        Assert.Equal(182, TrendAtrStrategy.MomentumLookbackFor(MarketKind.Crypto, 126));
        Assert.Equal(30, TrendAtrStrategy.MomentumLookbackFor(MarketKind.Crypto, 21));
    }
    [Fact] public void ParamsHash_StableAndSensitive()
    {
        var a = new TrendAtrStrategy(new TrendAtrParams());
        Assert.Equal(("trend", 64), (a.Id, a.ParamsHash.Length));
        Assert.Equal(a.ParamsHash, new TrendAtrStrategy(new TrendAtrParams(TakeProfitR: new[] { 2m, 3m })).ParamsHash);
        Assert.NotEqual(a.ParamsHash, new TrendAtrStrategy(new TrendAtrParams(RiskPerTrade: 0.02m)).ParamsHash);
    }
}
