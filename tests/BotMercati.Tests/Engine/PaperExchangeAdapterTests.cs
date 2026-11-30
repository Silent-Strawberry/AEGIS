using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using Cx = ccxt;

namespace BotMercati.Tests.Engine;

public class PaperExchangeAdapterTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
    readonly KvRepository _kv; readonly FakeExchange _public;
    public PaperExchangeAdapterTests()
    { var db = new Db(_dir.File("bm.db")); db.Migrate(); _kv = new KvRepository(db); _public = new FakeExchange(_clock, "kraken"); _public.SetQuote("BTC/EUR", 49_990m, 50_000m); }
    PaperExchangeAdapter Adapter() => new(_public, _kv, _clock, initialEur: 1_000m, feeRate: 0.004m);
    static OrderRequest Stop(string id) => new(id, "BTC/EUR", OrderSide.Sell, 0.01m, 44_800m, OrderPurpose.EmergencyStop, "stop", 45_000m);
    public void Dispose() => _dir.Dispose();

    [Fact] public async Task FillsOnPublicQuotes_PersistsAcrossRestart_NeverTouchesRealOrders()
    {
        var a = Adapter();
        Assert.Equal((true, "kraken"), (a.IsPaper, a.ExchangeId));
        Assert.Equal(OrderState.Open, (await a.PlaceLimitOrderAsync(new OrderRequest("bm-1", "BTC/EUR", OrderSide.Buy, 0.01m, 50_000m, OrderPurpose.Entry, "t"), default)).State);
        await a.GetQuoteAsync("BTC/EUR", default);                                               // ask 50 000 ≤ limit → fill
        var fill = Assert.Single(await a.GetFillsSinceAsync(null, DateTimeOffset.UnixEpoch, default));
        Assert.Equal((50_000m, 2m), (fill.Price, fill.Fee));
        var b = Adapter();                                                                       // engine restart
        var bal = await b.GetBalancesAsync(default);
        Assert.Equal((498m, 0.01m), (bal["EUR"], bal["BTC"]));
        await b.PlaceStopLimitOrderAsync(Stop("bm-2"), default);
        Assert.Equal("bm-2", Assert.Single(await Adapter().GetOpenOrdersAsync(null, default)).ClientOrderId);
        Assert.Empty(_public.Placed); Assert.Empty(_public.Cancelled);
    }
    [Fact] public async Task MirrorsPublicStopLimitCapability_ResetRestoresInitialBalance()
    {
        _public.Capabilities = _public.Capabilities with { StopLimit = false };
        var a = Adapter();
        Assert.False((await a.GetCapabilitiesAsync(default)).StopLimit);
        Assert.Equal(OrderState.Rejected, (await a.PlaceStopLimitOrderAsync(Stop("bm-3"), default)).State);
        await a.PlaceLimitOrderAsync(new OrderRequest("bm-4", "BTC/EUR", OrderSide.Buy, 0.001m, 40_000m, OrderPurpose.Entry, "t"), default);
        a.Reset(5_000m);
        Assert.Equal(5_000m, (await Adapter().GetBalancesAsync(default))["EUR"]);
        Assert.Empty(await Adapter().GetOpenOrdersAsync(null, default));
    }

    // ruling C04: a limit or stop price <= 0 never reaches PaperExchange.Place
    [Fact] public async Task PlaceLimit_NonPositivePrice_Throws()
    {
        var a = Adapter();
        var buy = new OrderRequest("bm-c04", "BTC/EUR", OrderSide.Buy, 0.01m, 0m, OrderPurpose.Entry, "t");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.PlaceLimitOrderAsync(buy, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.PlaceLimitOrderAsync(buy with { LimitPrice = -1m }, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.PlaceStopLimitOrderAsync(Stop("bm-c04s") with { LimitPrice = 0m }, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.PlaceStopLimitOrderAsync(Stop("bm-c04s") with { StopPrice = 0m }, default));
        Assert.Empty(await a.GetOpenOrdersAsync(null, default));
        Assert.Null(await a.FindOrderAsync("bm-c04", "BTC/EUR", default));
        Assert.Equal(1_000m, (await Adapter().GetBalancesAsync(default))["EUR"]);
    }

    // ruling P74: quotes with a value <= 0 are ignored; terminal states (fill-time rejection included) survive a restart
    [Fact] public async Task BadQuotesIgnored_TerminalStatesFoundAfterRestart()
    {
        var a = Adapter();
        static OrderRequest Buy(string id) => new(id, "BTC/EUR", OrderSide.Buy, 0.01m, 50_000m, OrderPurpose.Entry, "t");
        await a.PlaceLimitOrderAsync(Buy("bm-1"), default);                                      // 502 € needed, 1 000 € available
        await a.PlaceLimitOrderAsync(Buy("bm-2"), default);                                      // no reservation: also accepted
        _public.SetQuote("BTC/EUR", 0m, 49_000m);                                                // empty bid side: ignored
        await a.GetQuoteAsync("BTC/EUR", default);
        _public.SetQuote("BTC/EUR", 49_990m, 50_000m, last: 0m);                                 // last 0: ignored
        await a.GetQuoteAsync("BTC/EUR", default);
        Assert.Equal(2, (await a.GetOpenOrdersAsync(null, default)).Count);
        Assert.Empty(await a.GetFillsSinceAsync(null, DateTimeOffset.UnixEpoch, default));

        _public.SetQuote("BTC/EUR", 49_990m, 50_000m);                                           // bm-1 fills (498 € left), bm-2 is rejected at fill time
        await a.GetQuoteAsync("BTC/EUR", default);
        Assert.Empty(await a.GetOpenOrdersAsync(null, default));
        await a.PlaceLimitOrderAsync(new OrderRequest("bm-3", "BTC/EUR", OrderSide.Sell, 0.01m, 60_000m, OrderPurpose.TakeProfit, "t"), default);
        Assert.Equal(OrderState.Cancelled, (await a.CancelOrderAsync("bm-3", "BTC/EUR", default)).State);

        var b = Adapter();                                                                       // engine restart
        Assert.Equal(new OrderAck("bm-1", "paper-bm-1", OrderState.Filled, 0.01m, 50_000m), await b.FindOrderAsync("bm-1", "BTC/EUR", default));
        Assert.Equal(new OrderAck("bm-2", "paper-bm-2", OrderState.Rejected, 0m, null, "saldo insufficiente al momento dell'esecuzione"),
            await b.FindOrderAsync("bm-2", "BTC/EUR", default));
        Assert.Equal(OrderState.Cancelled, (await b.FindOrderAsync("bm-3", "BTC/EUR", default))!.State);
        Assert.Null(await b.FindOrderAsync("bm-9", "BTC/EUR", default));
        Assert.Equal(OrderState.Filled, (await b.PlaceLimitOrderAsync(Buy("bm-1"), default)).State);   // a known id is never placed again
        Assert.Equal(OrderState.Filled, (await b.CancelOrderAsync("bm-1", "BTC/EUR", default)).State);
        Assert.Empty(await b.GetOpenOrdersAsync(null, default));
        Assert.Equal((498m, 0.01m), ((await b.GetBalancesAsync(default))["EUR"], (await b.GetBalancesAsync(default))["BTC"]));
    }
}
