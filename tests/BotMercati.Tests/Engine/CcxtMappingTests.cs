using BotMercati.Core.Model;
using BotMercati.Engine.Exchange;
using Cx = ccxt;

namespace BotMercati.Tests.Engine;

public class CcxtMappingTests
{
    static readonly DateTimeOffset T0 = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);
    const long Ms = 1795996800000;
    [Fact] public void Ticker_Book_Ohlcv_Trade()
    {
        Assert.Equal(new Quote("BTC/EUR", 50_000.1m, 50_000.2m, 50_000.15m, T0),
            CcxtMapping.ToQuote("BTC/EUR", new Cx.Ticker { bid = 50_000.1, ask = 50_000.2, last = 50_000.15, timestamp = Ms }, T0.AddHours(1)));
        var lastOnly = CcxtMapping.ToQuote("BTC/EUR", new Cx.Ticker { last = 49_000 }, T0);
        Assert.Equal((49_000m, 49_000m), (lastOnly.Bid, lastOnly.Ask));
        Assert.Throws<ExchangeException>(() => CcxtMapping.ToQuote("BTC/EUR", new Cx.Ticker(), T0));
        Assert.Equal(new OrderBookTop(100m, 101m, 298m, 407m, T0),
            CcxtMapping.ToBookTop(new Cx.OrderBook { bids = [[100, 1], [99, 2], [97, 5]], asks = [[101, 1], [102, 3], [104, 9]], timestamp = Ms }, T0.AddHours(1)));
        Assert.Equal(new Candle(T0, 1m, 2m, 0.5m, 1.5m, 10m), Assert.Single(CcxtMapping.ToCandles(
            [new Cx.OHLCV { timestamp = Ms, open = 1, high = 2, low = 0.5, close = 1.5, volume = 10 }, new Cx.OHLCV { timestamp = Ms + 86_400_000, open = 1 }])));
        Assert.Equal(new Fill("bm-x", "BTC/EUR", OrderSide.Sell, 0.01m, 52_000m, 0.52m, "EUR", T0),
            CcxtMapping.ToFill(new Cx.Trade { symbol = "BTC/EUR", side = "sell", amount = 0.01, price = 52_000, timestamp = Ms, fee = new Cx.Fee { cost = 0.52, currency = "EUR" } }, "bm-x"));
    }
    // controller ruling (C04/P73): a ticker or book value <= 0 counts as missing, never as a price
    [Fact] public void NonPositiveTickerAndBookValues_TreatedAsMissing()
    {
        Assert.Equal(new Quote("BTC/EUR", 50_000.15m, 50_000.2m, 50_000.15m, T0),
            CcxtMapping.ToQuote("BTC/EUR", new Cx.Ticker { bid = 0, ask = 50_000.2, last = 50_000.15 }, T0));                  // bid 0 → last
        Assert.Equal(new Quote("BTC/EUR", 48_990m, 49_000m, 49_000m, T0),
            CcxtMapping.ToQuote("BTC/EUR", new Cx.Ticker { bid = 48_990, ask = -1, last = 0, close = 49_000 }, T0));          // last 0 → close; ask -1 → last
        Assert.Throws<ExchangeException>(() => CcxtMapping.ToQuote("BTC/EUR", new Cx.Ticker { bid = 100, ask = 101, last = 0, close = 0 }, T0));
        Assert.Throws<ExchangeException>(() => CcxtMapping.ToQuote("BTC/EUR", new Cx.Ticker { bid = -5, ask = -4, last = -4.5 }, T0));
        Assert.Equal(new OrderBookTop(100m, 101m, 298m, 101m, T0),
            CcxtMapping.ToBookTop(new Cx.OrderBook { bids = [[0, 5], [100, 1], [99, 2], [99.5, 0]], asks = [[-1, 3], [101, 1], [101.5, -2]] }, T0));
        Assert.Throws<ExchangeException>(() => CcxtMapping.ToBookTop(new Cx.OrderBook { bids = [[0, 1], [-1, 2]], asks = [[101, 1]] }, T0));
        Assert.Throws<ExchangeException>(() => CcxtMapping.ToBookTop(new Cx.OrderBook { bids = [[100, 1]], asks = [[101, 0]] }, T0));
    }
    [Fact] public void Market_ToRules_TickSizeAndDecimalPlaces()
    {
        var limits = new Cx.Limits { amount = new Cx.MinMax { min = 0.0001 }, cost = new Cx.MinMax { min = 0.5 } };
        Assert.Equal(new MarketRules(8, 1, 0.0001m, 0.5m), CcxtMapping.ToRules(new Cx.MarketInterface { precision = new Cx.Precision { amount = 1e-8, price = 0.1 }, limits = limits }, precisionMode: 4));
        Assert.Equal(new MarketRules(8, 1, 0.0001m, 0.5m), CcxtMapping.ToRules(new Cx.MarketInterface { precision = new Cx.Precision { amount = 8, price = 1 }, limits = limits }, precisionMode: 2));
        Assert.Equal(new MarketRules(2, 2, 0m, 0m), CcxtMapping.ToRules(new Cx.MarketInterface { precision = new Cx.Precision { amount = 0.25, price = 0.01 } }, 4));
    }
    [Theory]
    [InlineData("open", 0.0, OrderState.Open)] [InlineData("open", 0.4, OrderState.PartiallyFilled)] [InlineData("closed", 1.0, OrderState.Filled)]
    [InlineData("canceled", 0.0, OrderState.Cancelled)] [InlineData("expired", 0.0, OrderState.Cancelled)] [InlineData("rejected", 0.0, OrderState.Rejected)] [InlineData(null, 0.0, OrderState.Pending)]
    public void Order_StatusMapping(string? status, double filled, OrderState expected)
    {
        var ack = CcxtMapping.ToAck(new Cx.Order { id = "OX1", status = status, filled = filled, amount = 1, price = 100, average = filled > 0 ? 100 : null }, "bm-0123456789abcdef0123");
        Assert.Equal(("bm-0123456789abcdef0123", "OX1", expected, (decimal)filled), (ack.ClientOrderId, ack.ExchangeOrderId, ack.State, ack.FilledQuantity));
    }
    [Fact] public void Capabilities_StopParam_ClientIds()
    {
        var has = new Dictionary<string, object> { ["createStopLimitOrder"] = true, ["fetchMyTrades"] = true };
        var krakenFeatures = new Dictionary<string, object> { ["stopLossPrice"] = true, ["triggerPrice"] = false };
        Assert.Equal(new ExchangeCapabilities(true, true, true, 720, true),
            CcxtMapping.ToCapabilities(has, krakenFeatures, [new Cx.MarketInterface { spot = true, quote = "EUR", active = true }], ExchangeCatalog.ProfileFor("kraken")));
        Assert.False(CcxtMapping.ToCapabilities(new(), null, [new Cx.MarketInterface { spot = true, quote = "USDT" }], ExchangeCatalog.ProfileFor("binance")).EurPairs);
        Assert.Equal("stopLossPrice", CcxtMapping.StopParamName(has, krakenFeatures));
        Assert.Equal("triggerPrice", CcxtMapping.StopParamName(new Dictionary<string, object> { ["createStopLimitOrder"] = true }, null));
        Assert.Null(CcxtMapping.StopParamName(new Dictionary<string, object> { ["createStopLimitOrder"] = "emulated" }, new Dictionary<string, object> { ["triggerPrice"] = false }));
        const string id = "3f2b8c1e-9a4d-4e7b-8c21-5d6f7a8b9c0d";                                 // ClientOrderIds.For output (spec 18.1)
        Assert.Equal((id, id, id, id), (CcxtClientIds.ToExchange("bitvavo", id), CcxtClientIds.ToExchange("kraken", id),
            CcxtClientIds.ToExchange("coinbase", id), CcxtClientIds.ToExchange("bitstamp", id)));
        Assert.Equal("3f2b8c1e9a4d4e7b8c215d6f7a8b9c0d", CcxtClientIds.ToExchange("myokx", id));   // OKX: 32 alphanumeric chars
        Assert.Equal(("clientOrderId", "client_order_id"), (CcxtClientIds.ParamName("bitvavo"), CcxtClientIds.ParamName("coinbase")));
    }
    // task 17 carry-over 6: a fill of an OKX algo stop's child order is matched through info.algoClOrdId, else it stays ext-…
    [Fact] public void Trade_ClientIdFromAlgoClOrdId()
    {
        Assert.Equal("3f2b8c1e9a4d4e7b8c215d6f7a8b9c0d",
            CcxtMapping.ClientIdOf(new Cx.Trade { info = new Dictionary<string, object> { ["algoClOrdId"] = "3f2b8c1e9a4d4e7b8c215d6f7a8b9c0d", ["ordId"] = "child-1" } }));
        Assert.Null(CcxtMapping.ClientIdOf(new Cx.Trade { info = new Dictionary<string, object> { ["algoClOrdId"] = "" } }));
        Assert.Null(CcxtMapping.ClientIdOf(new Cx.Trade()));
    }
}
