using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Exchange;
using Cx = ccxt;

namespace BotMercati.Tests.Engine;

public class ExchangeLayerTests
{
    [Fact] public void RoundsToMarketPrecision()
    {
        var btc = new MarketRules(AmountDecimals: 8, PriceDecimals: 1, MinAmount: 0.0001m, MinCostEur: 0.5m);
        Assert.Equal(0.12345678m, btc.RoundAmount(0.123456789m));
        Assert.Equal(50_000.1m, btc.RoundPrice(50_000.19m, OrderSide.Buy));          // buy: floor, never above the computed limit
        Assert.Equal(50_000.2m, btc.RoundPrice(50_000.11m, OrderSide.Sell));         // sell: ceiling, never below the computed limit
        Assert.Equal(50_000.1m, btc.RoundPrice(50_000.1m, OrderSide.Sell));
        var eth = new MarketRules(4, 2, 0.002m, 5m);
        Assert.Equal((1.2345m, 0m), (eth.RoundAmount(1.23459m), eth.RoundAmount(0.00009m)));
        Assert.Equal((2_999.99m, 3_000.00m), (eth.RoundPrice(2_999.999m, OrderSide.Buy), eth.RoundPrice(2_999.991m, OrderSide.Sell)));
        var whole = new MarketRules(0, 0, 1m, 0m);
        Assert.Equal((12m, 13m), (whole.RoundAmount(12.9m), whole.RoundPrice(12.1m, OrderSide.Sell)));
    }
    [Fact] public void BelowMinimum_SkippedWithReason()
    {
        var btc = new MarketRules(8, 1, 0.0001m, 0.5m);
        Assert.StartsWith("sotto il minimo dell'exchange", btc.Validate(0.00005m, 50_000m));      // amount < 0,0001
        Assert.StartsWith("sotto il minimo dell'exchange", btc.Validate(0.0001m, 4_000m));        // cost 0,40 € < 0,50 €
        Assert.StartsWith("sotto il minimo dell'exchange", btc.Validate(0m, 50_000m));
        Assert.Null(btc.Validate(0.001m, 50_000m));
    }
    [Fact] public void Catalog_EuExchangesWithMicaNotes_BinanceFlagged_AllCreatableOffline()
    {
        Assert.Equal(new[] { "bitvavo", "myokx", "kraken", "coinbase", "bitstamp", "onetrading", "binance" }, ExchangeCatalog.All.Select(e => e.Id));   // spec 18 order
        foreach (var e in ExchangeCatalog.All.Where(e => e.Id != "binance")) { Assert.True(e.MicaAuthorizedHint); Assert.Contains("verifica nel registro ESMA dei CASP", e.Note); }
        Assert.Equal(new ExchangeInfo("binance", "Binance", false, "non autorizzata in Italia (MiCA)"), ExchangeCatalog.All[^1]);
        Assert.Equal(("Bitpanda / One Trading", "OKX UE"), (ExchangeCatalog.All.Single(e => e.Id == "onetrading").Name, ExchangeCatalog.All.Single(e => e.Id == "myokx").Name));
        foreach (var e in ExchangeCatalog.All)
        {
            var cx = CcxtExchangeAdapter.CreateClient(e.Id, credentials: null);                   // constructor only, no network
            Assert.Equal("ccxt." + e.Id, cx.GetType().FullName, ignoreCase: true);
            Assert.True(cx.enableRateLimit);
        }
    }
    [Fact] public async Task FakeExchange_ScriptedQuotesFillsAndFailures()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var fx = new FakeExchange(clock); fx.Balances["EUR"] = 1_000m; fx.SetQuote("BTC/EUR", 49_990m, 50_000m);
        var buy = new OrderRequest("bm-1", "BTC/EUR", OrderSide.Buy, 0.01m, 50_000m, OrderPurpose.Entry, "t");
        Assert.Equal(OrderState.Open, (await fx.PlaceLimitOrderAsync(buy, default)).State);
        Assert.Equal(OrderState.Open, (await fx.PlaceLimitOrderAsync(buy, default)).State);        // same id: existing order returned
        Assert.Equal(2, fx.Placed.Count); Assert.Single(await fx.GetOpenOrdersAsync(null, default));
        fx.Fill("bm-1", fee: 0.5m);
        Assert.Empty(await fx.GetOpenOrdersAsync(null, default));
        Assert.Equal((499.5m, 0.01m), (fx.Balances["EUR"], fx.Balances["BTC"]));
        Assert.Equal(50_000m, Assert.Single(await fx.GetFillsSinceAsync("BTC/EUR", clock.UtcNow.AddMinutes(-1), default)).Price);
        Assert.Equal(OrderState.Filled, (await fx.FindOrderAsync("bm-1", "BTC/EUR", default))!.State);   // closed orders are found too
        Assert.Null(await fx.FindOrderAsync("bm-unknown", "BTC/EUR", default));
        fx.FailNext(nameof(ICryptoExchange.GetQuoteAsync), new ExchangeException("timeout", transient: true));
        await Assert.ThrowsAsync<ExchangeException>(() => fx.GetQuoteAsync("BTC/EUR", default));
        Assert.Equal(50_000m, (await fx.GetQuoteAsync("BTC/EUR", default)).Ask);
        Assert.Equal(new MarketRules(8, 1, 0.0001m, 0.5m), await fx.GetMarketRulesAsync("ETH/EUR", default));
    }

    // controller ruling: the fake refuses what both real adapters refuse, so Task 17 tests stay faithful
    [Fact] public async Task FakeExchange_RefusesWhatTheAdaptersRefuse()
    {
        var fx = new FakeExchange(new FakeClock(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero)));
        var buy = new OrderRequest("bm-1", "BTC/EUR", OrderSide.Buy, 0.01m, 0m, OrderPurpose.Entry, "t");
        var stop = new OrderRequest("bm-2", "BTC/EUR", OrderSide.Sell, 0.01m, 44_800m, OrderPurpose.EmergencyStop, "stop", 45_000m);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fx.PlaceLimitOrderAsync(buy, default));                          // C04
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fx.PlaceLimitOrderAsync(buy with { LimitPrice = -1m }, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fx.PlaceStopLimitOrderAsync(stop with { StopPrice = 0m }, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fx.PlaceStopLimitOrderAsync(stop with { LimitPrice = 0m }, default));
        Assert.Empty(fx.Placed);
        Assert.Equal(new OrderAck("bm-2", null, OrderState.Rejected, 0m, null, "stop-limit non supportato da fake"),
            await fx.PlaceStopLimitOrderAsync(stop with { StopPrice = null }, default));
        Assert.Null(await fx.FindOrderAsync("bm-2", "BTC/EUR", default));
        Assert.Equal(OrderState.Open, (await fx.PlaceStopLimitOrderAsync(stop, default)).State);
    }
}
