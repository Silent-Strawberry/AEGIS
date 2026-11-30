using System.Globalization;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using Cx = ccxt;

namespace BotMercati.Tests.Engine;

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
    public override async Task<List<Cx.Trade>> FetchMyTrades(string? symbol = null, long? since = null, long? limit = null, IDictionary<string, object>? parameters = null)
    { await Task.Yield(); Record("fetchMyTrades", symbol, parameters); return OnTrades(symbol); }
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
}
