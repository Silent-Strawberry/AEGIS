using System.Globalization;
using System.Text.Json;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using Cx = ccxt;

namespace BotMercati.Tests.Engine;

/// <summary>
/// The REAL ccxt.myokx request builder with the transport cut off (strict network rule): every url of the client points at
/// http://127.0.0.1:9 from the constructor on, before any call, and <c>fetch</c> never calls the base implementation.
/// Each request is recorded and answered with canned OKX JSON parsed by ccxt's own JsonHelper.
/// </summary>
sealed class OfflineOkx : Cx.myokx
{
    public const string Origin = "http://127.0.0.1:9";
    public sealed record Request(string Method, string Url, string? Body);
    public List<Request> Requests { get; } = new();
    public Func<Request, string> Respond { get; set; } = _ => """{"code":"0","msg":"","data":[]}""";

    public OfflineOkx(Dictionary<string, object> config) : base(config)
    {
        Redirect(urls);
        hostname = "127.0.0.1:9";
    }

    static void Redirect(IDictionary<string, object> d)
    {
        foreach (var k in d.Keys.ToList())
        {
            if (d[k] is string s && s.StartsWith("http", StringComparison.Ordinal)) d[k] = Origin;
            else if (d[k] is IDictionary<string, object> sub) Redirect(sub);
        }
    }

    public override Task<object> fetch(object url2, object? method2 = null, object? headers2 = null, object? body2 = null)
    {
        var r = new Request(method2?.ToString() ?? "GET", url2.ToString()!, body2?.ToString());
        Requests.Add(r);
        if (!r.Url.StartsWith(Origin + "/", StringComparison.Ordinal))
            return Task.FromException<object>(new InvalidOperationException("richiesta non intercettata: " + r.Url));
        return Task.FromResult(Cx.JsonHelper.Deserialize(Respond(r)));
    }
}

/// <summary>Offline ccxt client: every call the adapter makes is overridden, recorded and answered by a script.</summary>
sealed class ScriptedCcxt : Cx.Exchange
{
    public sealed record Call(string Method, string? Arg, Dictionary<string, object> Params);
    public List<Call> Calls { get; } = new();
    public Func<Dictionary<string, object>, Cx.Order> OnCreate = _ => throw new Cx.NotSupported("createOrder");
    public Func<Dictionary<string, object>, Cx.Order> OnCancel = _ => throw new Cx.NotSupported("cancelOrder");
    public Func<Dictionary<string, object>, Cx.Order> OnFetchOrder = _ => throw new Cx.NotSupported("fetchOrder");
    public Func<Dictionary<string, object>, List<Cx.Order>> OnOpen = _ => new();
    public Func<Dictionary<string, object>, List<Cx.Order>> OnClosed = _ => new();
    public Func<string?, List<Cx.Trade>> OnTrades = _ => new();
    public Func<long?, long?, List<Cx.OHLCV>> OnOhlcv = (_, _) => new();

    public ScriptedCcxt(bool stopLossPrice = true) : base(new Dictionary<string, object>())
    {
        has = new Dictionary<string, object>();
        features = new Dictionary<string, object> { ["spot"] = new Dictionary<string, object> { ["createOrder"] = new Dictionary<string, object> { ["stopLossPrice"] = stopLossPrice } } };
    }

    Dictionary<string, object> Record(string method, string? arg, IDictionary<string, object>? p)
    { var copy = p is null ? new Dictionary<string, object>() : new Dictionary<string, object>(p); Calls.Add(new(method, arg, copy)); return copy; }

    public override async Task<Cx.Order> CreateOrder(string symbol, string type, string side, double amount, double? price = null, IDictionary<string, object>? parameters = null)
    { await Task.Yield(); return OnCreate(Record("createOrder", string.Create(CultureInfo.InvariantCulture, $"{symbol} {type} {side} {amount} {price}"), parameters)); }
    public override async Task<Cx.Order> CancelOrder(string id, string? symbol = null, IDictionary<string, object>? parameters = null)
    { await Task.Yield(); return OnCancel(Record("cancelOrder", id, parameters)); }
    public override async Task<Cx.Order> CancelOrderWithClientOrderId(string clientOrderId, string? symbol = null, IDictionary<string, object>? parameters = null)
    { await Task.Yield(); return OnCancel(Record("cancelOrderWithClientOrderId", clientOrderId, parameters)); }
    public override async Task<Cx.Order> FetchOrder(string id, string? symbol = null, IDictionary<string, object>? parameters = null)
    { await Task.Yield(); return OnFetchOrder(Record("fetchOrder", id, parameters)); }
    public override async Task<List<Cx.Order>> FetchOpenOrders(string? symbol = null, long? since = null, long? limit = null, IDictionary<string, object>? parameters = null)
    { await Task.Yield(); return OnOpen(Record("fetchOpenOrders", symbol, parameters)); }
    public override async Task<List<Cx.Order>> FetchClosedOrders(string? symbol = null, long? since = null, long? limit = null, IDictionary<string, object>? parameters = null)
    { await Task.Yield(); return OnClosed(Record("fetchClosedOrders", symbol + "@" + since, parameters)); }
    public Func<Dictionary<string, object>, List<Cx.Order>> OnOrders = _ => new();
    public override async Task<List<Cx.Order>> FetchOrders(string? symbol = null, long? since = null, long? limit = null, IDictionary<string, object>? parameters = null)
    { await Task.Yield(); return OnOrders(Record("fetchOrders", symbol + "@" + since, parameters)); }
    public override async Task<List<Cx.Trade>> FetchMyTrades(string? symbol = null, long? since = null, long? limit = null, IDictionary<string, object>? parameters = null)
    { await Task.Yield(); Record("fetchMyTrades", symbol, parameters); return OnTrades(symbol); }
    public override async Task<List<Cx.OHLCV>> FetchOHLCV(string symbol, string timeframe = "1m", long? since = null, long? limit = null, IDictionary<string, object>? parameters = null)
    { await Task.Yield(); Record("fetchOHLCV", string.Create(CultureInfo.InvariantCulture, $"{symbol} {timeframe} {since} {limit}"), parameters); return OnOhlcv(since, limit); }
}

public class CcxtExchangeAdapterTests
{
    static readonly FakeClock Clock = new(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
    static readonly ExchangeCredentials Creds = new("placeholder-key", "placeholder-secret", null);   // never sent: the scripted client has no network
    const string Id = "3f2b8c1e-9a4d-4e7b-8c21-5d6f7a8b9c0d";
    static OrderRequest Buy(decimal limit = 50_000m) => new(Id, "BTC/EUR", OrderSide.Buy, 0.01m, limit, OrderPurpose.Entry, "t");
    static readonly OrderRequest Stop = new(Id, "BTC/EUR", OrderSide.Sell, 0.01m, 44_800m, OrderPurpose.EmergencyStop, "stop", 45_000m);

    // ruling C04: a limit or stop price <= 0 throws before the keys check and before any ccxt call
    [Fact] public async Task PlaceLimit_NonPositivePrice_Throws()
    {
        var pub = new CcxtExchangeAdapter("bitvavo", null, null, Clock);                       // real client, constructor only
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => pub.PlaceLimitOrderAsync(Buy(0m), default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => pub.PlaceLimitOrderAsync(Buy(-1m), default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => pub.PlaceStopLimitOrderAsync(Stop with { StopPrice = 0m }, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => pub.PlaceStopLimitOrderAsync(Stop with { LimitPrice = 0m }, default));
        Assert.Equal(new OrderAck(Id, null, OrderState.Rejected, 0m, null, "chiavi API non impostate"), await pub.PlaceLimitOrderAsync(Buy(), default));
        var cx = new ScriptedCcxt();
        var a = new CcxtExchangeAdapter("bitvavo", cx, Creds, null, Clock);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.PlaceLimitOrderAsync(Buy(0m), default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.PlaceStopLimitOrderAsync(Stop with { StopPrice = -5m }, default));
        Assert.Empty(cx.Calls);
    }

    [Fact] public async Task Place_ClientIdAndStopParams_OutcomesNeverThrow()
    {
        var cx = new ScriptedCcxt { OnCreate = _ => new Cx.Order { id = "OX1", status = "open", filled = 0, amount = 0.01, price = 50_000 } };
        var a = new CcxtExchangeAdapter("bitvavo", cx, Creds, null, Clock);
        Assert.Equal(new OrderAck(Id, "OX1", OrderState.Open, 0m, null), await a.PlaceLimitOrderAsync(Buy() with { StopPrice = 45_000m }, default));
        var limit = Assert.Single(cx.Calls);                                                    // ruling P27: a limit order never carries the stop param
        Assert.Equal(("BTC/EUR limit buy 0.01 50000", (object)Id), (limit.Arg, limit.Params["clientOrderId"]));
        Assert.Equal(new[] { "clientOrderId" }, limit.Params.Keys);
        await a.PlaceStopLimitOrderAsync(Stop, default);
        Assert.Equal(("BTC/EUR limit sell 0.01 44800", (object)45_000.0), (cx.Calls[1].Arg, cx.Calls[1].Params["stopLossPrice"]));

        cx.OnCreate = _ => throw new Cx.RequestTimeout("bitvavo POST order timed out");
        var timeout = await a.PlaceLimitOrderAsync(Buy(), default);
        Assert.Equal((OrderState.Pending, (string?)null), (timeout.State, timeout.ExchangeOrderId)); Assert.StartsWith("esito incerto: ", timeout.Error);
        cx.OnCreate = _ => throw new Cx.BadResponse("bitvavo unreadable answer");               // sent, answer unreadable: outcome unknown
        Assert.StartsWith("esito incerto: ", (await a.PlaceLimitOrderAsync(Buy(), default)).Error);
        cx.OnCreate = _ => throw new HttpRequestException("connection reset");
        Assert.Equal(OrderState.Pending, (await a.PlaceLimitOrderAsync(Buy(), default)).State);
        cx.OnCreate = _ => throw new Cx.InsufficientFunds("bitvavo saldo insufficiente");
        var funds = await a.PlaceLimitOrderAsync(Buy(), default);
        Assert.Equal(OrderState.Rejected, funds.State); Assert.Contains("saldo insufficiente", funds.Error);
        cx.OnCreate = _ => new Cx.Order { id = "OX2", status = "rejected" };
        Assert.Equal(OrderState.Rejected, (await a.PlaceLimitOrderAsync(Buy(), default)).State);
        // controller ruling: ccxt maps Bitvavo errorCode 101 to the bare catch-all ExchangeError: the order may exist
        cx.OnCreate = _ => throw new Cx.ExchangeError("bitvavo {\"errorCode\":101,\"error\":\"Unknown error. Operation may or may not have succeeded.\"}");
        var unknown = await a.PlaceLimitOrderAsync(Buy(), default);
        Assert.Equal((OrderState.Pending, (string?)null), (unknown.State, unknown.ExchangeOrderId)); Assert.StartsWith("esito incerto: ExchangeError: ", unknown.Error);
        cx.OnCreate = _ => throw new Cx.InvalidOrder("bitvavo amount too small");                 // a specific subclass stays a definite refusal
        Assert.Equal(OrderState.Rejected, (await a.PlaceLimitOrderAsync(Buy(), default)).State);

        var noStops = new ScriptedCcxt(stopLossPrice: false);
        var b = new CcxtExchangeAdapter("bitvavo", noStops, Creds, null, Clock);
        Assert.Equal(new OrderAck(Id, null, OrderState.Rejected, 0m, null, "stop-limit non supportato da bitvavo"), await b.PlaceStopLimitOrderAsync(Stop, default));
        Assert.Equal("stop-limit non supportato da bitvavo", (await b.PlaceStopLimitOrderAsync(Stop with { StopPrice = null }, default)).Error);
        Assert.Empty(noStops.Calls);

        var okx = new ScriptedCcxt { OnCreate = _ => new Cx.Order { id = "OK1", status = "open" } };
        await new CcxtExchangeAdapter("myokx", okx, Creds, null, Clock).PlaceLimitOrderAsync(Buy(), default);
        Assert.Equal("3f2b8c1e9a4d4e7b8c215d6f7a8b9c0d", okx.Calls[0].Params["clientOrderId"]);
        var cb = new ScriptedCcxt { OnCreate = _ => new Cx.Order { id = "CB1", status = "open" } };
        await new CcxtExchangeAdapter("coinbase", cb, Creds, null, Clock).PlaceLimitOrderAsync(Buy(), default);
        Assert.Equal(new[] { "client_order_id" }, cb.Calls[0].Params.Keys.ToArray());
    }

    [Fact] public async Task Cancel_OutcomesNeverThrow()
    {
        var cx = new ScriptedCcxt { OnCancel = _ => new Cx.Order { id = "OX1" } };              // the cancel answer carries no status
        var a = new CcxtExchangeAdapter("bitvavo", cx, Creds, null, Clock);
        Assert.Equal(new OrderAck(Id, "OX1", OrderState.Cancelled, 0m, null), await a.CancelOrderAsync(Id, "BTC/EUR", default));
        Assert.Equal(("cancelOrderWithClientOrderId", (string?)Id), (cx.Calls[0].Method, cx.Calls[0].Arg));
        cx.OnCancel = _ => throw new Cx.OrderNotFound("bitvavo no order");
        Assert.Equal(new OrderAck(Id, null, OrderState.Rejected, 0m, null, "ordine non trovato"), await a.CancelOrderAsync(Id, "BTC/EUR", default));
        cx.OnCancel = _ => throw new Cx.NetworkError("bitvavo connection reset");
        var net = await a.CancelOrderAsync(Id, "BTC/EUR", default);
        Assert.Equal(OrderState.Pending, net.State); Assert.StartsWith("esito incerto: ", net.Error);
        cx.OnCancel = _ => throw new Cx.ExchangeError("bitvavo {\"errorCode\":101,\"error\":\"Unknown error. Operation may or may not have succeeded.\"}");
        var unknown = await a.CancelOrderAsync(Id, "BTC/EUR", default);
        Assert.Equal(OrderState.Pending, unknown.State); Assert.StartsWith("esito incerto: ExchangeError: ", unknown.Error);
        cx.OnCancel = _ => throw new Cx.PermissionDenied("bitvavo key cannot trade");
        Assert.Equal(OrderState.Rejected, (await a.CancelOrderAsync(Id, "BTC/EUR", default)).State);
        cx.OnCancel = _ => new Cx.Order { id = "OX7", status = "canceled" };
        Assert.Equal(OrderState.Cancelled, (await a.CancelOrderAsync("ext-OX7", "BTC/EUR", default)).State);   // not ours: cancelled by exchange id
        Assert.Equal(("cancelOrder", (string?)"OX7"), (cx.Calls[^1].Method, cx.Calls[^1].Arg));
        Assert.Equal("chiavi API non impostate", (await new CcxtExchangeAdapter("bitvavo", cx, null, null, Clock).CancelOrderAsync(Id, "BTC/EUR", default)).Error);
        Assert.Equal("ExchangeCredentials(****)", Creds.ToString());                         // secrets never reach a log line
    }

    // ruling P26: null only after closed orders were checked; otherwise the adapter cannot verify and throws
    [Fact] public async Task FindOrder_NullOnlyAfterClosedOrdersChecked()
    {
        var cx = new ScriptedCcxt();
        cx.has["fetchOrder"] = true;
        var a = new CcxtExchangeAdapter("bitvavo", cx, Creds, null, Clock);
        cx.OnFetchOrder = _ => throw new Cx.OrderNotFound("bitvavo no order");
        Assert.Null(await a.FindOrderAsync(Id, "BTC/EUR", default));                           // OrderNotFound covers closed orders
        Assert.Equal(("fetchOrder", (string?)"", (object)Id), (cx.Calls[0].Method, cx.Calls[0].Arg, cx.Calls[0].Params["clientOrderId"]));
        Assert.Equal("fetchOpenOrders", cx.Calls[1].Method);

        cx.OnFetchOrder = _ => throw new Cx.ExchangeError("bitvavo lookup by client id refused");
        var unverified = await Assert.ThrowsAsync<ExchangeException>(() => a.FindOrderAsync(Id, "BTC/EUR", default));
        Assert.Equal((false, $"impossibile verificare l'ordine {Id} su bitvavo"), (unverified.Transient, unverified.Message));

        cx.has["fetchClosedOrders"] = true;
        cx.OnClosed = _ => [new Cx.Order { id = "OX9", clientOrderId = Id, status = "closed", filled = 0.01, amount = 0.01, price = 50_000, average = 49_990 }];
        Assert.Equal(new OrderAck(Id, "OX9", OrderState.Filled, 0.01m, 49_990m), await a.FindOrderAsync(Id, "BTC/EUR", default));
        Assert.Equal("BTC/EUR@" + Clock.UtcNow.AddDays(-7).ToUnixTimeMilliseconds(), cx.Calls[^1].Arg);
        cx.OnClosed = _ => new();
        Assert.Null(await a.FindOrderAsync(Id, "BTC/EUR", default));                           // closed orders checked: the order does not exist

        cx.has["fetchOrder"] = false;
        cx.OnOpen = _ => [new Cx.Order { id = "OX3", clientOrderId = "someone-else", status = "open" }, new Cx.Order { id = "OX4", clientOrderId = Id, status = "open", filled = 0.004, amount = 0.01, price = 50_000 }];
        Assert.Equal(new OrderAck(Id, "OX4", OrderState.PartiallyFilled, 0.004m, 50_000m), await a.FindOrderAsync(Id, "BTC/EUR", default));

        cx.has["fetchOrder"] = true;
        cx.OnFetchOrder = _ => throw new Cx.RequestTimeout("bitvavo timeout");
        Assert.True((await Assert.ThrowsAsync<ExchangeException>(() => a.FindOrderAsync(Id, "BTC/EUR", default))).Transient);
        cx.OnFetchOrder = _ => throw new Cx.OrderNotFound("bitvavo no order");
        cx.OnOpen = _ => throw new Cx.NetworkError("bitvavo reset");
        Assert.True((await Assert.ThrowsAsync<ExchangeException>(() => a.FindOrderAsync(Id, "BTC/EUR", default))).Transient);
        cx.OnOpen = _ => throw new Cx.ExchangeError("bitvavo refused");
        Assert.False((await Assert.ThrowsAsync<ExchangeException>(() => a.FindOrderAsync(Id, "BTC/EUR", default))).Transient);
        cx.OnFetchOrder = _ => new Cx.Order { id = "OX1", clientOrderId = Id, status = "canceled", filled = 0 };
        Assert.Equal(new OrderAck(Id, "OX1", OrderState.Cancelled, 0m, null), await a.FindOrderAsync(Id, "BTC/EUR", default));
    }

    [Fact] public async Task OkxStops_TriggerParam_OpenOrdersUseOurIds()
    {
        using var dir = new TempDir();
        var db = new Db(dir.File("bm.db")); db.Migrate(); var orders = new OrderRepository(db);
        const string StopId = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d";
        orders.Upsert(new OrderRecord(Buy(), "myokx", false, OrderState.Open, "OX1", 0m, null, null, Clock.UtcNow, Clock.UtcNow));
        orders.Upsert(new OrderRecord(Stop with { ClientOrderId = StopId }, "myokx", false, OrderState.Pending, null, 0m, null, "esito incerto: timeout", Clock.UtcNow, Clock.UtcNow));
        var cx = new ScriptedCcxt
        {
            OnOpen = p => p.ContainsKey("trigger")
                ? [new Cx.Order { id = "AL2", clientOrderId = StopId.Replace("-", ""), status = "open" }]
                : [new Cx.Order { id = "OX1", status = "open" }, new Cx.Order { id = "OX3", status = "open" }],
            OnCancel = _ => new Cx.Order { id = "AL2" },
        };
        var okx = new CcxtExchangeAdapter("myokx", cx, Creds, orders, Clock);
        Assert.Equal(new[] { (Id, "OX1"), ("ext-OX3", "OX3"), (StopId, "AL2") }, (await okx.GetOpenOrdersAsync(null, default)).Select(o => (o.ClientOrderId, o.ExchangeOrderId!)));
        Assert.Equal(new object[] { true }, cx.Calls.Where(c => c.Method == "fetchOpenOrders").Select(c => c.Params.GetValueOrDefault("trigger")).OfType<object>());

        await okx.CancelOrderAsync(StopId, "BTC/EUR", default);                                // emergency stop: algo order, cancelled with trigger = true
        Assert.Equal(("cancelOrderWithClientOrderId", (string?)StopId.Replace("-", ""), (object)true), (cx.Calls[^1].Method, cx.Calls[^1].Arg, cx.Calls[^1].Params["trigger"]));
        await okx.CancelOrderAsync(Id, "BTC/EUR", default);                                    // known exchange id, plain order
        Assert.Equal(("cancelOrder", (string?)"OX1", false), (cx.Calls[^1].Method, cx.Calls[^1].Arg, cx.Calls[^1].Params.ContainsKey("trigger")));
    }

    // Task 29 e2e Step 6: ccxt asks Bitvavo for the window [since, since + limit days). A backtest from 01/01/2019 got a short
    // first page (08/03/2019 → 10/12/2022, Bitvavo's history starts later) and paging stopped there: a 3-year hole up to the
    // bot's cached last 400 days. A page that ends before today is not the end of the history.
    [Fact] public async Task DailyCandles_PageCapHit_ReturnedAsTruncated()                                             // final review F24
    {
        List<Cx.OHLCV> Ten(long? since, long? limit)                                            // a stingy exchange: 10 days per page, whatever the limit
        {
            var first = (since!.Value + 86_400_000L - 1) / 86_400_000L * 86_400_000L;
            return Enumerable.Range(0, 10).Select(i => new Cx.OHLCV { timestamp = first + i * 86_400_000L, open = 1, high = 2, low = 0.5, close = 1.5, volume = 10 }).ToList();
        }
        var a = new CcxtExchangeAdapter("bitvavo", new ScriptedCcxt { OnOhlcv = Ten }, null, null, Clock);
        var long_ = await a.GetDailyCandlesAsync("BTC/EUR", Clock.UtcNow.AddDays(-1000), default);
        Assert.IsType<TruncatedCandles>(long_);
        Assert.Equal(200, long_.Count);                                                          // 20 pages of 10
        Assert.IsNotType<TruncatedCandles>(await a.GetDailyCandlesAsync("BTC/EUR", Clock.UtcNow.AddDays(-30), default));
    }
    [Fact] public async Task DailyCandles_WindowStartingBeforeListing_PagesOnToToday()
    {
        var listing = new DateTimeOffset(2019, 3, 8, 0, 0, 0, TimeSpan.Zero);
        var today = new DateTimeOffset(Clock.UtcNow.UtcDateTime.Date, TimeSpan.Zero);
        List<Cx.OHLCV> Window(long? since, long? limit)                                       // Bitvavo: [start, start + limit days), today's candle included
        {
            var rows = new List<Cx.OHLCV>();
            var end = since!.Value + limit!.Value * 86_400_000L;
            var firstDay = (since.Value + 86_400_000L - 1) / 86_400_000L * 86_400_000L;          // candles open at 00:00 UTC
            for (var t = DateTimeOffset.FromUnixTimeMilliseconds(firstDay); t.ToUnixTimeMilliseconds() < end && t <= today; t = t.AddDays(1))
                if (t >= listing) rows.Add(new Cx.OHLCV { timestamp = t.ToUnixTimeMilliseconds(), open = 1, high = 2, low = 0.5, close = 1.5, volume = 10 });
            return rows;
        }
        static void AssertDaily(IReadOnlyList<Candle> c, DateTimeOffset first, DateTimeOffset last)
        {
            Assert.Equal((first, last), (c[0].Time, c[^1].Time));
            Assert.Equal((int)(last - first).TotalDays + 1, c.Count);                           // one candle per day, no hole
        }

        var cx = new ScriptedCcxt { OnOhlcv = Window };
        var a = new CcxtExchangeAdapter("bitvavo", cx, null, null, Clock);
        AssertDaily(await a.GetDailyCandlesAsync("BTC/EUR", new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero), default), listing, today);

        cx.Calls.Clear();                                                                       // a window entirely before the listing is empty, not the end
        AssertDaily(await a.GetDailyCandlesAsync("BTC/EUR", new DateTimeOffset(2014, 1, 1, 0, 0, 0, TimeSpan.Zero), default), listing, today);

        cx.Calls.Clear();                                                                       // the bot's daily fetch stays one request
        AssertDaily(await a.GetDailyCandlesAsync("BTC/EUR", Clock.UtcNow.AddDays(-400), default), today.AddDays(-399), today);
        Assert.Single(cx.Calls);
    }

    [Fact] public async Task Fills_BitvavoAsksEveryKnownSymbol_ForeignTradesAreExt()
    {
        using var dir = new TempDir();
        var db = new Db(dir.File("bm.db")); db.Migrate(); var orders = new OrderRepository(db);
        orders.Upsert(new OrderRecord(Buy(), "bitvavo", false, OrderState.Filled, "OX1", 0.01m, 50_000m, null, Clock.UtcNow, Clock.UtcNow));
        orders.Upsert(new OrderRecord(Stop with { ClientOrderId = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", Symbol = "ETH/EUR" }, "bitvavo", false, OrderState.Open, "OX2", 0m, null, null, Clock.UtcNow, Clock.UtcNow));
        var ms = Clock.UtcNow.ToUnixTimeMilliseconds();
        var cx = new ScriptedCcxt
        {
            OnTrades = s => s switch
            {
                "BTC/EUR" => [new Cx.Trade { order = "OX1", symbol = "BTC/EUR", side = "buy", amount = 0.01, price = 50_000, timestamp = ms - 60_000 }],
                "ETH/EUR" => [new Cx.Trade { order = "OX5", symbol = "ETH/EUR", side = "sell", amount = 0.5, price = 3_000, timestamp = ms - 120_000, fee = new Cx.Fee { cost = 3.75, currency = "EUR" } }],
                _ => throw new Cx.ArgumentsRequired("bitvavo fetchMyTrades() requires a symbol"),
            },
        };
        var fills = await new CcxtExchangeAdapter("bitvavo", cx, Creds, orders, Clock).GetFillsSinceAsync(null, Clock.UtcNow.AddDays(-1), default);
        Assert.Equal(new[] { ("ext-OX5", "ETH/EUR", 3.75m), (Id, "BTC/EUR", 0m) }, fills.Select(f => (f.ClientOrderId, f.Symbol, f.Fee)));
        Assert.Equal(new[] { "BTC/EUR", "ETH/EUR" }, cx.Calls.Select(c => c.Arg!).Order());
    }

    [Fact] public void Bitvavo_HasFetchOrders_NotFetchClosedOrders_CheckedOffline()                                     // final review F17
    {
        var cx = CcxtExchangeAdapter.CreateClient("bitvavo", null);                                                   // constructor only: no request
        Assert.True(BotMercati.Engine.Exchange.CcxtMapping.IsTrue(cx.has, "fetchOrders"));
        Assert.False(BotMercati.Engine.Exchange.CcxtMapping.IsTrue(cx.has, "fetchClosedOrders"));
    }
    [Fact] public async Task FindOrder_OrderNotFoundButTheHistoryListsIt_ReturnsTheFill_NullOnlyAfterTheHistoryScan()  // final review F17
    {
        var cx = new ScriptedCcxt();
        cx.has["fetchOrder"] = true; cx.has["fetchOrders"] = true;                                                     // Bitvavo: no fetchClosedOrders
        cx.OnFetchOrder = _ => throw new Cx.OrderNotFound("bitvavo: lookup by clientOrderId sees open orders only");
        cx.OnOrders = _ => [new Cx.Order { id = "OX7", clientOrderId = Id, status = "closed", filled = 0.01, amount = 0.01, price = 50_000, average = 49_995 }];
        var a = new CcxtExchangeAdapter("bitvavo", cx, Creds, null, Clock);
        Assert.Equal(new OrderAck(Id, "OX7", OrderState.Filled, 0.01m, 49_995m), await a.FindOrderAsync(Id, "BTC/EUR", default));
        Assert.Equal("BTC/EUR@" + Clock.UtcNow.AddDays(-7).ToUnixTimeMilliseconds(), cx.Calls.Single(c => c.Method == "fetchOrders").Arg);
        cx.OnOrders = _ => new();
        Assert.Null(await a.FindOrderAsync(Id, "BTC/EUR", default));                                                    // the history was read: it does not exist
        cx.OnOrders = _ => throw new Cx.ExchangeError("bitvavo refused");
        Assert.False((await Assert.ThrowsAsync<ExchangeException>(() => a.FindOrderAsync(Id, "BTC/EUR", default))).Transient);   // OrderNotFound alone is not enough
    }
    [Fact] public async Task Fills_DelistedSymbolAndMalformedTrade_Skipped_OneAlertEach_OthersApplied()               // final review F14
    {
        using var dir = new TempDir();
        var db = new Db(dir.File("bm.db")); db.Migrate(); var orders = new OrderRepository(db);
        orders.Upsert(new OrderRecord(Buy(), "bitvavo", false, OrderState.Filled, "OX1", 0.01m, 50_000m, null, Clock.UtcNow, Clock.UtcNow));
        orders.Upsert(new OrderRecord(Stop with { ClientOrderId = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", Symbol = "LUNA/EUR" }, "bitvavo", false, OrderState.Filled, "OX2", 0m, null, null, Clock.UtcNow, Clock.UtcNow));
        var ms = Clock.UtcNow.ToUnixTimeMilliseconds();
        var cx = new ScriptedCcxt
        {
            OnTrades = s => s switch
            {
                "BTC/EUR" => [new Cx.Trade { id = "T1", order = "OX1", symbol = "BTC/EUR", side = "buy", amount = 0.01, price = 50_000, timestamp = ms - 60_000 },
                              new Cx.Trade { id = "T2", order = "OX1", symbol = "BTC/EUR", side = "buy", amount = null, price = 50_000, timestamp = ms - 50_000 }],
                "LUNA/EUR" => throw new Cx.BadSymbol("bitvavo does not have market symbol LUNA/EUR"),
                _ => throw new Cx.ArgumentsRequired("bitvavo fetchMyTrades() requires a symbol"),
            },
        };
        var alerts = new List<string>();
        var a = new CcxtExchangeAdapter("bitvavo", cx, Creds, orders, Clock, alert: (m, _) => alerts.Add(m));
        for (var i = 0; i < 2; i++)
        {
            var fills = await a.GetFillsSinceAsync(null, Clock.UtcNow.AddDays(-1), default);
            Assert.Equal((Id, (string?)"T1"), (Assert.Single(fills).ClientOrderId, fills[0].TradeId));
        }
        Assert.Equal(2, alerts.Count);                                                                      // once per symbol, once per trade id
        Assert.Contains(alerts, m => m.Contains("LUNA/EUR"));
        Assert.Contains(alerts, m => m.Contains("T2"));
    }

    // review fix 1: on OKX the emergency stop must be a SPOT "trigger" algo order that the trigger listings and the
    // algoClOrdId lookup see. Drives the real ccxt.myokx request builder; nothing leaves the machine (OfflineOkx).
    [Fact] public async Task Okx_EmergencyStop_IsSpotTriggerAlgoOrder_SeenByListingAndLookup()
    {
        const string StopId = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d", StopOkx = "9a1b2c3d4e5f4a6b8c7d0e1f2a3b4c5d";
        const string AlgoOrder = """{"code":"0","msg":"","data":[{"algoId":"AL1","algoClOrdId":"9a1b2c3d4e5f4a6b8c7d0e1f2a3b4c5d","clOrdId":"","instId":"BTC-EUR","instType":"SPOT","ordType":"trigger","side":"sell","sz":"0.01","tdMode":"cash","state":"live","triggerPx":"45000","orderPx":"44800","cTime":"1796119200000","uTime":"1796119200000","actualSz":"","actualPx":"","fee":"","feeCcy":"","tag":""}]}""";
        static string Answer(OfflineOkx.Request r) => r.Url switch
        {
            var u when u.Contains("/api/v5/public/time") => """{"code":"0","msg":"","data":[{"ts":"1796119200000"}]}""",
            var u when u.Contains("/api/v5/public/instruments") && u.Contains("instType=SPOT") =>
                """{"code":"0","msg":"","data":[{"alias":"","baseCcy":"BTC","category":"1","ctMult":"","ctType":"","ctVal":"","ctValCcy":"","expTime":"","instFamily":"","instId":"BTC-EUR","instType":"SPOT","lever":"","listTime":"1606468572000","lotSz":"0.00000001","maxLmtSz":"9999999999","minSz":"0.00001","optType":"","quoteCcy":"EUR","settleCcy":"","state":"live","stk":"","tickSz":"0.1","uly":""}]}""",
            var u when r.Method == "POST" && u.EndsWith("/api/v5/trade/order-algo", StringComparison.Ordinal) =>
                """{"code":"0","msg":"","data":[{"algoId":"AL1","algoClOrdId":"9a1b2c3d4e5f4a6b8c7d0e1f2a3b4c5d","clOrdId":"","sCode":"0","sMsg":"","tag":""}]}""",
            var u when r.Method == "POST" && u.EndsWith("/api/v5/trade/batch-orders", StringComparison.Ordinal) =>
                """{"code":"0","msg":"","data":[{"ordId":"OX1","clOrdId":"3f2b8c1e9a4d4e7b8c215d6f7a8b9c0d","sCode":"0","sMsg":"","tag":""}]}""",
            var u when u.Contains("/api/v5/trade/orders-algo-pending") || (r.Method == "GET" && u.Contains("/api/v5/trade/order-algo?")) => AlgoOrder,
            _ => """{"code":"0","msg":"","data":[]}""",
        };
        static JsonElement Body(OfflineOkx.Request r) => JsonDocument.Parse(r.Body!).RootElement;
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetString() : null;

        using var dir = new TempDir();
        var db = new Db(dir.File("bm.db")); db.Migrate(); var orders = new OrderRepository(db);
        var creds = new ExchangeCredentials("placeholder-key", "placeholder-secret", "placeholder-pass");   // signed locally, never sent
        var okx = new OfflineOkx(CcxtExchangeAdapter.ClientConfig("myokx", creds)) { Respond = Answer };
        Assert.Equal(OfflineOkx.Origin, ((IDictionary<string, object>)okx.urls["api"])["rest"]);             // redirected before the first call
        Assert.Empty(okx.Requests);
        var a = new CcxtExchangeAdapter("myokx", okx, creds, orders, Clock);

        var stop = Stop with { ClientOrderId = StopId };
        var ack = await a.PlaceStopLimitOrderAsync(stop, default);
        Assert.Equal(("AL1", (string?)null), (ack.ExchangeOrderId, ack.Error));
        var place = Assert.Single(okx.Requests, r => r.Method == "POST");
        Assert.Equal(OfflineOkx.Origin + "/api/v5/trade/order-algo", place.Url);
        var body = Body(place);
        Assert.Equal(("trigger", "cash", StopOkx, "45000", "44800", "sell"),
            (S(body, "ordType"), S(body, "tdMode"), S(body, "algoClOrdId"), S(body, "triggerPx"), S(body, "orderPx"), S(body, "side")));
        Assert.Null(S(body, "slTriggerPx"));                                                                // not a "conditional" order

        // the bot stored the stop without its exchange id (e.g. after an "esito incerto"): it is found by its algoClOrdId
        orders.Upsert(new OrderRecord(stop, "myokx", false, OrderState.Pending, null, 0m, null, "esito incerto: timeout", Clock.UtcNow, Clock.UtcNow));
        var open = Assert.Single(await a.GetOpenOrdersAsync(null, default));
        Assert.Equal((StopId, "AL1", OrderState.Open), (open.ClientOrderId, open.ExchangeOrderId, open.State));
        var listing = Assert.Single(okx.Requests, r => r.Url.Contains("/api/v5/trade/orders-algo-pending"));
        Assert.Contains("ordType=trigger", listing.Url);                                                     // the same ordType as the placement

        var found = await a.FindOrderAsync(StopId, "BTC/EUR", default);
        Assert.Equal((OrderState.Open, "AL1"), (found!.State, found.ExchangeOrderId));
        var lookup = okx.Requests[^1];
        Assert.Equal("GET", lookup.Method);
        Assert.StartsWith(OfflineOkx.Origin + "/api/v5/trade/order-algo?", lookup.Url);
        Assert.Contains("algoClOrdId=" + StopOkx, lookup.Url);

        Assert.Equal("OX1", (await a.PlaceLimitOrderAsync(Buy(), default)).ExchangeOrderId);            // a plain limit stays a spot (cash) order
        var limit = okx.Requests[^1];
        Assert.Equal(OfflineOkx.Origin + "/api/v5/trade/batch-orders", limit.Url);                        // ccxt 4.5.94 sends single OKX orders as a batch of one
        var order = Assert.Single(Body(limit).EnumerateArray());
        Assert.Equal(("limit", "cash", "3f2b8c1e9a4d4e7b8c215d6f7a8b9c0d"), (S(order, "ordType"), S(order, "tdMode"), S(order, "clOrdId")));

        Assert.All(okx.Requests, r => Assert.StartsWith(OfflineOkx.Origin + "/", r.Url));                // every request intercepted
    }
}
