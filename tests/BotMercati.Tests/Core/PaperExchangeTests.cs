using BotMercati.Core.Model;
using BotMercati.Core.Paper;
using BotMercati.Core.Time;
using Xunit;

namespace BotMercati.Tests.Core;

public class PaperExchangeTests
{
    readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
    PaperExchange Ex(decimal eur = 1_000m) => new(eur, 0.001m, _clock);
    static OrderRequest Buy(string id, decimal qty, decimal limit) => new(id, "BTC/EUR", OrderSide.Buy, qty, limit, OrderPurpose.Entry, "t");
    static OrderRequest Sell(string id, decimal qty, decimal limit, decimal? stop = null) =>
        new(id, "BTC/EUR", OrderSide.Sell, qty, limit, stop is null ? OrderPurpose.TakeProfit : OrderPurpose.EmergencyStop, "t", stop);
    static Quote Q(decimal bid, decimal ask, decimal last) => new("BTC/EUR", bid, ask, last, DateTimeOffset.UnixEpoch);
    PaperExchange WithBtc() { var ex = Ex(); ex.Place(Buy("b0", 0.01m, 50_000m)); ex.OnQuote(Q(49_990m, 50_000m, 50_000m)); ex.DrainFills(); return ex; }

    [Fact] public void LimitBuy_FillsWhenAskAtOrBelowLimit_AtLimitPrice_FeeInEur()
    {
        var ex = Ex();
        Assert.Equal(OrderState.Open, ex.Place(Buy("b1", 0.01m, 50_000m)).State);
        ex.OnQuote(Q(49_990m, 50_001m, 50_000m));
        Assert.Empty(ex.DrainFills());
        _clock.Advance(TimeSpan.FromMinutes(1));
        ex.OnQuote(Q(49_990m, 50_000m, 49_995m));
        var f = Assert.Single(ex.DrainFills());
        Assert.Equal((50_000m, 0.01m, 0.5m, "EUR", _clock.UtcNow), (f.Price, f.Quantity, f.Fee, f.FeeCurrency, f.Time));
        Assert.Equal((499.5m, 0.01m), (ex.Balances["EUR"], ex.Balances["BTC"]));
        Assert.Empty(ex.OpenOrders);
        Assert.Empty(ex.DrainFills());                                   // each fill is returned once
    }
    [Fact] public void LimitSell_FillsWhenBidAtOrAboveLimit()
    {
        var ex = WithBtc();
        ex.Place(Sell("s1", 0.01m, 52_000m));
        ex.OnQuote(Q(51_999m, 52_010m, 52_000m));
        Assert.Empty(ex.DrainFills());
        ex.OnQuote(Q(52_000m, 52_010m, 52_005m));
        Assert.Equal(0.52m, Assert.Single(ex.DrainFills()).Fee);
        Assert.Equal((1_018.98m, 0m), (ex.Balances["EUR"], ex.Balances["BTC"]));     // 499,50 + 520 − 0,52
    }
    [Fact] public void InsufficientBalance_Rejected()
    {
        var ex = Ex(100m);
        var ack = ex.Place(Buy("b1", 0.01m, 50_000m));                    // needs 500,50 €
        Assert.Equal(OrderState.Rejected, ack.State); Assert.NotNull(ack.Error);
        Assert.Equal(OrderState.Rejected, ex.Place(Sell("s1", 1m, 50_000m)).State);
        Assert.Equal(OrderState.Rejected, ex.Place(Buy("u1", 1m, 1m) with { Symbol = "BTC/USDT" }).State);
        Assert.Empty(ex.OpenOrders);
    }
    [Fact] public void StopLimit_TriggersOnLastAtOrBelowStop_ThenActsAsLimit()
    {
        var ex = WithBtc();
        ex.Place(Sell("e1", 0.01m, 44_800m, stop: 45_000m));
        ex.OnQuote(Q(45_090m, 45_110m, 45_100m));  Assert.Empty(ex.DrainFills());   // bid ≥ limit but not triggered
        ex.OnQuote(Q(44_700m, 44_750m, 45_000m));  Assert.Empty(ex.DrainFills());   // triggered, bid below limit
        ex.OnQuote(Q(44_800m, 44_850m, 44_820m));
        Assert.Equal(44_800m, Assert.Single(ex.DrainFills()).Price);
        Assert.Equal(OrderState.Rejected, ex.Place(Buy("b9", 0.001m, 40_000m) with { StopPrice = 39_000m }).State);
    }
    [Fact] public void Cancel_RemovesOpenOrder_UnknownIdRejected()
    {
        var ex = Ex();
        ex.Place(Buy("b1", 0.01m, 50_000m));
        Assert.Equal(OrderState.Cancelled, ex.Cancel("b1").State);
        ex.OnQuote(Q(49_000m, 49_500m, 49_200m));
        Assert.Empty(ex.DrainFills()); Assert.Empty(ex.OpenOrders);
        Assert.Equal(OrderState.Rejected, ex.Cancel("nope").State);
    }
    [Fact] public void SameClientOrderIdTwice_ReturnsExistingOrder()
    {
        var ex = Ex();
        ex.Place(Buy("b1", 0.01m, 50_000m));
        var b = ex.Place(Buy("b1", 0.01m, 50_000m));
        Assert.Equal(("paper-b1", OrderState.Open), (b.ExchangeOrderId, b.State));
        Assert.Single(ex.OpenOrders);
    }
    [Fact] public void Restore_RebuildsBalancesAndOpenOrders()
    {
        var ex = PaperExchange.Restore(new Dictionary<string, decimal> { ["EUR"] = 100m, ["BTC"] = 0.01m }, new[] { Sell("s1", 0.01m, 52_000m) }, 0.001m, _clock);
        Assert.Equal("s1", Assert.Single(ex.OpenOrders).ClientOrderId);
        ex.OnQuote(Q(52_000m, 52_010m, 52_005m));
        Assert.Single(ex.DrainFills());
        Assert.Equal(619.48m, ex.Balances["EUR"]);
    }

    [Fact] public void KnownId_ReturnsCurrentAck_CancelledNeverReopened()   // ruling P07
    {
        var ex = Ex();
        ex.Place(Buy("b1", 0.01m, 50_000m));
        ex.Cancel("b1");
        var again = ex.Place(Buy("b1", 0.01m, 50_000m));
        Assert.Equal(("paper-b1", OrderState.Cancelled), (again.ExchangeOrderId, again.State));
        Assert.Empty(ex.OpenOrders);
        ex.OnQuote(Q(49_000m, 49_500m, 49_200m));
        Assert.Empty(ex.DrainFills());
        ex.Place(Buy("b2", 0.01m, 50_000m));
        ex.OnQuote(Q(49_990m, 50_000m, 50_000m));
        ex.DrainFills();
        var filled = ex.Place(Buy("b2", 0.01m, 50_000m));
        Assert.Equal((OrderState.Filled, 0.01m, (decimal?)50_000m), (filled.State, filled.FilledQuantity, filled.AveragePrice));
        Assert.Empty(ex.OpenOrders);
    }
    [Fact] public void Fills_AtTouchCappedByLimit()                          // ruling P08
    {
        var ex = Ex();
        ex.Place(Buy("b1", 0.01m, 50_500m));
        ex.OnQuote(Q(49_990m, 50_000m, 50_000m));
        var f = Assert.Single(ex.DrainFills());
        Assert.Equal((50_000m, 0.5m), (f.Price, f.Fee));
        Assert.Equal(499.5m, ex.Balances["EUR"]);
        var ex2 = WithBtc();
        ex2.Place(Sell("s1", 0.01m, 51_000m));
        ex2.OnQuote(Q(52_000m, 52_010m, 52_000m));
        Assert.Equal(52_000m, Assert.Single(ex2.DrainFills()).Price);
    }
}
