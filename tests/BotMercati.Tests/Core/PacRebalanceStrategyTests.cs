using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using Xunit;

namespace BotMercati.Tests.Core;

public class PacRebalanceStrategyTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    static MarketSnapshot Snap(string sym) => new(new Instrument(sym, MarketKind.Stock, Venue.BorsaItaliana, "EUR", TaxCategory.Fund, sym),
        Array.Empty<Candle>(), new Quote(sym, 100m, 100m, 100m, Now), Now);
    static PortfolioContext Pf(decimal cash, params (string Sym, decimal Value)[] pos) => new(10_000m, cash, pos.ToDictionary(x => x.Sym, x => x.Value), Now);
    static RebalanceStrategy Rb(params (string Sym, decimal W)[] t) => new(new RebalanceParams(t.ToDictionary(x => x.Sym, x => x.W)));

    [Fact] public void Pac_BuysWhenNeverBoughtOrDue_NeverSells()
    {
        DateTimeOffset? last = null;
        var pac = new PacStrategy(new PacParams(100m, 7), _ => last);
        var s = pac.Evaluate(Snap("BTC/EUR"), null, Pf(1_000m));
        Assert.Equal((SignalAction.Buy, 100m, OrderPurpose.Pac, "pac"), (s.Action, s.BuyAmountEur, s.Purpose, pac.Id));
        last = Now.AddDays(-7);                Assert.Equal(SignalAction.Buy, pac.Evaluate(Snap("BTC/EUR"), null, Pf(1_000m)).Action);
        // final review F6 (pinned case changed): calendar UTC dates, so a fill a minute after the evaluation 7 days ago is due today
        last = Now.AddDays(-7).AddMinutes(1);  Assert.Equal(SignalAction.Buy, pac.Evaluate(Snap("BTC/EUR"), null, Pf(1_000m)).Action);
        last = Now.AddDays(-6).AddHours(-9);   Assert.Equal(SignalAction.None, pac.Evaluate(Snap("BTC/EUR"), null, Pf(1_000m)).Action);   // 25 Nov 01:00: 6 dates
        last = null;                           Assert.Equal(SignalAction.None, pac.Evaluate(Snap("BTC/EUR"), null, Pf(99m)).Action);   // cash < amount
        last = Now.AddDays(-1);
        var losing = new PositionState("BTC/EUR", 1m, 500m, 500m, 0m, 0, "pac", true);
        Assert.Equal(SignalAction.None, pac.Evaluate(Snap("BTC/EUR"), losing, Pf(1_000m)).Action);   // never sells
        last = Now.AddDays(-7); Assert.Equal(SignalAction.Buy, pac.Evaluate(Snap("BTC/EUR"), losing, Pf(1_000m)).Action);   // due and losing: buys, never sells
    }
    [Fact] public void Rebalance_60PctTargetAt68Pct_SellsBackToTarget()
    {
        var rb = Rb(("VWCE.MI", 0.60m), ("XGLE.MI", 0.40m));
        var s = rb.Evaluate(Snap("VWCE.MI"), null, Pf(3_200m, ("VWCE.MI", 6_800m)));
        Assert.Equal((SignalAction.Sell, OrderPurpose.Rebalance, "rebalance"), (s.Action, s.Purpose, rb.Id));
        Assert.Equal(800m / 6_800m, s.SellFraction, 12);                                            // back to 6 000 €
        Assert.StartsWith("ribilanciamento", s.Reason);
        Assert.Equal(SignalAction.None, rb.Evaluate(Snap("VWCE.MI"), null, Pf(3_500m, ("VWCE.MI", 6_500m))).Action); // 65 % = band edge
        Assert.Equal(SignalAction.None, rb.Evaluate(Snap("ENI.MI"), null, Pf(3_500m, ("VWCE.MI", 6_500m))).Action);  // not targeted
    }
    [Theory, InlineData(290, SignalAction.Buy), InlineData(300, SignalAction.None), InlineData(500, SignalAction.None), InlineData(510, SignalAction.Sell)]
    public void Rebalance_Crypto4PctTarget_Band3To5(int btcValue, SignalAction expected)
    {
        var s = Rb(("BTC/EUR", 0.04m)).Evaluate(Snap("BTC/EUR"), null, Pf(10_000m - btcValue, ("BTC/EUR", btcValue)));
        Assert.Equal(expected, s.Action);
        if (expected == SignalAction.Buy) Assert.Equal(110m, s.BuyAmountEur);                       // up to 400 €
    }
    [Fact] public void Rebalance_ParamsHash_IgnoresInsertionOrder() =>
        Assert.Equal(Rb(("A", 0.5m), ("B", 0.5m)).ParamsHash, Rb(("B", 0.5m), ("A", 0.5m)).ParamsHash);
    [Fact] public void Factory_CreatesByKind_ElseThrows()
    {
        Assert.IsType<TrendAtrStrategy>(StrategyFactory.Create(new StrategyConfig("trend", null, null, null)));
        Assert.IsType<TrendAtrStrategy>(StrategyFactory.Create(new StrategyConfig("Trend", null, null, null)));
        Assert.IsType<PacStrategy>(StrategyFactory.Create(new StrategyConfig("pac", null, new PacParams(50m, 7), null)));
        Assert.IsType<RebalanceStrategy>(StrategyFactory.Create(new StrategyConfig("rebalance", null, null,
            new RebalanceParams(new Dictionary<string, decimal> { ["BTC/EUR"] = 0.04m }))));
        Assert.Throws<ArgumentException>(() => StrategyFactory.Create(new StrategyConfig("grid", null, null, null)));
        Assert.Throws<ArgumentException>(() => StrategyFactory.Create(new StrategyConfig("pac", null, null, null)));
    }
    [Fact] public void Factory_ValidatesParameterRanges()
    {
        var e = Assert.Throws<ArgumentException>(() => StrategyFactory.Create(new StrategyConfig("trend", new TrendAtrParams(SmaLong: 10), null, null)));
        Assert.Equal("Parametri della strategia non validi: SmaLong fuori dall'intervallo 20–400", e.Message);
        Assert.Throws<ArgumentException>(() => StrategyFactory.Create(new StrategyConfig("trend", new TrendAtrParams(SmaShort: 200, SmaLong: 150), null, null)));
        Assert.Throws<ArgumentException>(() => StrategyFactory.Create(new StrategyConfig("trend", new TrendAtrParams(TakeProfitR: new[] { 3m, 2m }), null, null)));
        e = Assert.Throws<ArgumentException>(() => StrategyFactory.Create(new StrategyConfig("pac", null, new PacParams(50m, 400), null)));
        Assert.Equal("Parametri della strategia non validi: EveryDays fuori dall'intervallo 1–365", e.Message);
        Assert.Throws<ArgumentException>(() => StrategyFactory.Create(new StrategyConfig("rebalance", null, null,
            new RebalanceParams(new Dictionary<string, decimal> { ["A"] = 0.7m, ["B"] = 0.4m }))));
    }
    [Fact] public void Rebalance_BuyWithNoCash_ReturnsNone()
    {
        var s = Rb(("BTC/EUR", 0.04m)).Evaluate(Snap("BTC/EUR"), null, Pf(0m, ("ETH/EUR", 1_000m)));
        Assert.Equal((SignalAction.None, "liquidità insufficiente per il ribilanciamento"), (s.Action, s.Reason));
    }
}
