using System.Globalization;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Data;
using Microsoft.Extensions.Logging;
using Cx = ccxt;

namespace BotMercati.Engine.Exchange;

/// <summary>
/// Live exchange through the official ccxt C# client (spec 17.5, 18). Read methods throw <see cref="ExchangeException"/>;
/// place/cancel never throw for exchange errors (Rejected = definite refusal, Pending "esito incerto" = unknown outcome).
/// It never calls <c>cancelOrdersAfter</c> or any dead-man switch: that would cancel the emergency stops while NERV is off.
/// </summary>
public sealed class CcxtExchangeAdapter : ICryptoExchange
{
    /// <summary>Fixed Bitvavo operatorId (mandatory for order calls) that tags the bot's orders.</summary>
    public const long BitvavoOperatorId = 20261130;

    static readonly TimeSpan MarketsMaxAge = TimeSpan.FromHours(24);
    static readonly TimeSpan ClosedLookback = TimeSpan.FromDays(7);
    const int MaxCandlePages = 20;
    const long DayMs = 86_400_000;

    sealed record MarketsCache(Dictionary<string, Cx.MarketInterface> Markets, DateTimeOffset LoadedAt);

    readonly Cx.Exchange _cx;
    readonly ExchangeCredentials? _credentials;
    readonly OrderRepository? _orders;
    readonly IClock _clock;
    readonly ILogger? _log;
    readonly ExchangeProfile _profile;
    readonly SemaphoreSlim _marketsGate = new(1, 1);
    volatile MarketsCache? _markets;
    readonly HashSet<string> _warned = new();
    readonly Action<string, string?>? _alert;

    /// <param name="credentials">null = public data only (orders are refused with "chiavi API non impostate").</param>
    /// <param name="alert">Final review F14: a journal alert (message, symbol) for a skipped market or trade.</param>
    public CcxtExchangeAdapter(string exchangeId, ExchangeCredentials? credentials, OrderRepository? orders, IClock clock, ILogger? log = null,
        Action<string, string?>? alert = null)
        : this(exchangeId, CreateClient(exchangeId, credentials), credentials, orders, clock, log, alert) { }

    /// <summary>Test seam: an offline ccxt client whose calls are scripted.</summary>
    internal CcxtExchangeAdapter(string exchangeId, Cx.Exchange client, ExchangeCredentials? credentials, OrderRepository? orders, IClock clock, ILogger? log = null,
        Action<string, string?>? alert = null)
    {
        ExchangeId = exchangeId;
        _cx = client;
        _credentials = credentials;
        _orders = orders;
        _clock = clock;
        _log = log;
        _alert = alert;
        _profile = ExchangeCatalog.ProfileFor(exchangeId);
    }

    public string ExchangeId { get; }
    public bool IsPaper => false;

    /// <summary>Constructor only, no network. Ids outside <see cref="ExchangeCatalog.All"/> throw <see cref="ArgumentException"/>.</summary>
    public static Cx.Exchange CreateClient(string exchangeId, ExchangeCredentials? credentials)
    {
        if (!ExchangeCatalog.All.Any(e => e.Id == exchangeId))
            throw new ArgumentException($"exchange non supportato: {exchangeId}", nameof(exchangeId));
        return (Cx.Exchange)Cx.BaseExchange.DynamicallyCreateInstance(exchangeId, ClientConfig(exchangeId, credentials), false, false);
    }

    /// <summary>
    /// The ccxt constructor config (also used by the offline request-builder tests). Note: <c>adjustForTimeDifference</c>
    /// has no effect on Bitvavo (its fetchMarkets never loads the time difference); clock skew is guarded by MaxClockSkewMs.
    /// </summary>
    internal static Dictionary<string, object> ClientConfig(string exchangeId, ExchangeCredentials? credentials)
    {
        var options = new Dictionary<string, object> { ["adjustForTimeDifference"] = true };
        if (exchangeId == "bitvavo") options["operatorId"] = BitvavoOperatorId;
        var config = new Dictionary<string, object> { ["enableRateLimit"] = true, ["timeout"] = 15000, ["options"] = options };
        if (credentials != null)
        {
            config["apiKey"] = credentials.ApiKey;
            config["secret"] = credentials.Secret;
            if (!string.IsNullOrEmpty(credentials.Passphrase)) config["password"] = credentials.Passphrase;
        }
        return config;
    }

    // ---- reads ----

    public async Task<ExchangeCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        var markets = await MarketsAsync(ct).ConfigureAwait(false);
        return CcxtMapping.ToCapabilities(_cx.has, SpotCreateOrderFeatures(), markets.Values, _profile);
    }

    public async Task<long> GetServerTimeMsAsync(CancellationToken ct)
    {
        if (CcxtMapping.IsTrue(_cx.has, "fetchTime")) return await Read(() => _cx.FetchTime(), ct).ConfigureAwait(false);
        if (FirstTime("fetchTime")) _log?.LogInformation("{Exchange} non fornisce l'ora del server: uso l'ora locale", ExchangeId);
        return _clock.UtcNow.ToUnixTimeMilliseconds();
    }

    public async Task<Quote> GetQuoteAsync(string symbol, CancellationToken ct)
    {
        var ticker = await Read(() => _cx.FetchTicker(symbol), ct).ConfigureAwait(false);
        return CcxtMapping.ToQuote(symbol, ticker, _clock.UtcNow);
    }

    public async Task<OrderBookTop> GetBookAsync(string symbol, CancellationToken ct)
    {
        var book = await Read(() => _cx.FetchOrderBook(symbol, 100), ct).ConfigureAwait(false);
        return CcxtMapping.ToBookTop(book, _clock.UtcNow);
    }

    /// <summary>
    /// Paged: next since = last candle + 1 day; stops at today, on an empty page after some candles, or after 20 pages.
    /// A short page is not the end: ccxt asks Bitvavo (and Coinbase) for the window [since, since + limit days), so a window
    /// that starts before the exchange's first candle comes back short; an empty one before any candle moves on a window (Task 29).
    /// </summary>
    public async Task<IReadOnlyList<Candle>> GetDailyCandlesAsync(string symbol, DateTimeOffset since, CancellationToken ct)
    {
        var limit = _profile.MaxCandlesPerRequest;
        var nowMs = _clock.UtcNow.ToUnixTimeMilliseconds();
        var sinceMs = since.ToUnixTimeMilliseconds();
        var byTime = new SortedDictionary<DateTimeOffset, Candle>();
        var capped = true;
        for (var page = 0; page < MaxCandlePages; page++)
        {
            var from = sinceMs;
            var rows = await Read(() => _cx.FetchOHLCV(symbol, "1d", from, limit), ct).ConfigureAwait(false);
            var candles = CcxtMapping.ToCandles(rows);
            foreach (var c in candles) byTime[c.Time] = c;
            if (candles.Count == 0)
            {
                var windowEnd = sinceMs + limit * DayMs;
                if (byTime.Count > 0 || windowEnd > nowMs) { capped = false; break; }
                sinceMs = windowEnd;
                continue;
            }
            var next = candles.Max(c => c.Time).ToUnixTimeMilliseconds() + DayMs;
            if (next > nowMs || next <= sinceMs) { capped = false; break; }
            sinceMs = next;
        }
        if (!capped) return byTime.Values.ToList();
        // final review F24: the page cap cut the history short; the backtest loader turns this into a warning
        _log?.LogWarning("{Exchange} {Symbol}: storico giornaliero troncato dopo {Pages} pagine", ExchangeId, symbol, MaxCandlePages);
        return new TruncatedCandles(byTime.Values);
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetBalancesAsync(CancellationToken ct) =>
        CcxtMapping.ToBalances(await Read(() => _cx.FetchBalance(), ct).ConfigureAwait(false));

    public async Task<MarketRules> GetMarketRulesAsync(string symbol, CancellationToken ct)
    {
        var markets = await MarketsAsync(ct).ConfigureAwait(false);
        if (!markets.TryGetValue(symbol, out var m)) throw new ExchangeException($"mercato {symbol} non disponibile su {ExchangeId}", transient: false);
        var mode = Convert.ToInt32(_cx.precisionMode, CultureInfo.InvariantCulture);
        MarketRules rules;
        try { rules = CcxtMapping.ToRules(m, mode); }
        catch (NotSupportedException ex) { throw new ExchangeException(ex.Message, transient: false, ex); }
        if (mode == CcxtMapping.TickSize && m.precision is { } p
            && !(p.amount is { } a && CcxtMapping.IsPowerOfTen(a) && p.price is { } pr && CcxtMapping.IsPowerOfTen(pr))
            && FirstTime("tick:" + symbol))
            _log?.LogWarning("{Exchange} {Symbol}: passo non decimale (quantità {Amount}, prezzo {Price}); arrotondamento approssimato a {AmountDecimals}/{PriceDecimals} decimali",
                ExchangeId, symbol, p.amount, p.price, rules.AmountDecimals, rules.PriceDecimals);
        return rules;
    }

    /// <summary>Bitvavo needs a symbol: with <paramref name="symbol"/> null it asks once per symbol of the bot's known orders and merges.</summary>
    public async Task<IReadOnlyList<Fill>> GetFillsSinceAsync(string? symbol, DateTimeOffset since, CancellationToken ct)
    {
        var sinceMs = since.ToUnixTimeMilliseconds();
        var ids = new OurIds(this);
        IEnumerable<string?> symbols = symbol is null && _profile.TradesNeedSymbol ? ids.KnownSymbols() : new[] { symbol };
        var fills = new List<Fill>();
        var loaded = _markets?.Markets;                                         // final review F14: only a set the rules lookups loaded (no request here)
        foreach (var s in symbols)
        {
            if (s is not null && loaded is not null && !loaded.ContainsKey(s)) { SkipSymbol(s, "mercato non più presente"); continue; }
            List<Cx.Trade> trades;
            try { trades = await Read(() => _cx.FetchMyTrades(s!, sinceMs), ct).ConfigureAwait(false); }   // ccxt: null symbol = all markets
            catch (ExchangeException e) when (s is not null && e.InnerException is Cx.BadSymbol) { SkipSymbol(s, e.Message); continue; }
            foreach (var t in trades)
            {
                Fill fill;
                try { fill = CcxtMapping.ToFill(t, ids.For(t.order, CcxtMapping.ClientIdOf(t), t.id)); }
                catch (ExchangeException e)                                    // final review F14: one malformed trade never blocks the others
                {
                    if (FirstTime("trade:" + (t.id ?? t.order))) _alert?.Invoke($"Esecuzione illeggibile da {ExchangeId} ignorata: {e.Message}", t.symbol);
                    continue;
                }
                if (fill.Time >= since) fills.Add(fill);
            }
        }
        return fills.OrderBy(f => f.Time).ToList();
    }

    void SkipSymbol(string symbol, string why)
    {
        if (FirstTime("market:" + symbol))
            _alert?.Invoke($"Esecuzioni di {symbol} non lette da {ExchangeId} ({why}): il simbolo viene saltato, controlla il conto sull'exchange", symbol);
    }

    /// <summary>OKX stops are algo orders: they are listed only with <c>trigger = true</c>, so both lists are merged.</summary>
    public async Task<IReadOnlyList<OrderAck>> GetOpenOrdersAsync(string? symbol, CancellationToken ct)
    {
        var list = await Read(() => _cx.FetchOpenOrders(symbol!), ct).ConfigureAwait(false);                 // ccxt: null symbol = all markets
        if (_profile.StopsAreTriggerOrders)
            list = list.Concat(await Read(() => _cx.FetchOpenOrders(symbol!, null, null, Trigger()), ct).ConfigureAwait(false)).ToList();
        var ids = new OurIds(this);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var acks = new List<OrderAck>();
        foreach (var o in list)
        {
            if (o.id != null && !seen.Add(o.id)) continue;
            acks.Add(CcxtMapping.ToAck(o, ids.For(o.id, CcxtMapping.ClientIdOf(o))));
        }
        return acks;
    }

    /// <summary>Ruling P26: <c>null</c> only after closed orders were checked; otherwise a non-transient <see cref="ExchangeException"/>.</summary>
    public async Task<OrderAck?> FindOrderAsync(string clientOrderId, string symbol, CancellationToken ct)
    {
        var exchangeClientId = CcxtClientIds.ToExchange(ExchangeId, clientOrderId);
        var trigger = IsTriggerStop(OwnRecord(clientOrderId));
        var closedChecked = false;
        var hasClosed = CcxtMapping.IsTrue(_cx.has, "fetchClosedOrders");
        // final review F17: Bitvavo has no fetchClosedOrders and its lookup by clientOrderId may see open orders only; its order history
        // (fetchOrders, 7 days) is the closed-order check. OrderNotFound alone counts only on an exchange with neither list.
        var hasHistory = !hasClosed && CcxtMapping.IsTrue(_cx.has, "fetchOrders");

        if (CcxtMapping.IsTrue(_cx.has, "fetchOrder"))
        {
            var p = trigger ? Trigger() : new Dictionary<string, object>();
            p[CcxtClientIds.ParamName(ExchangeId)] = exchangeClientId;
            ct.ThrowIfCancellationRequested();
            try
            {
                var o = await _cx.FetchOrder("", symbol, p).WaitAsync(ct).ConfigureAwait(false);
                var answered = CcxtMapping.ClientIdOf(o);
                if (answered is null || answered == exchangeClientId) return CcxtMapping.ToAck(o, clientOrderId);
                _log?.LogWarning("{Exchange}: la ricerca di {ClientOrderId} ha restituito l'ordine {OtherClientOrderId}; controllo gli elenchi", ExchangeId, clientOrderId, answered);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Cx.OrderNotFound) { closedChecked = !hasClosed && !hasHistory; }
            catch (Exception ex) when (IsNetwork(ex)) { throw new ExchangeException(Describe(ex), transient: true, ex); }
            catch (Exception ex) { _log?.LogWarning(ex, "{Exchange}: ricerca di {ClientOrderId} per client id non riuscita; controllo gli elenchi", ExchangeId, clientOrderId); }
        }

        var scans = new List<Func<Task<List<Cx.Order>>>> { () => _cx.FetchOpenOrders(symbol) };
        if (_profile.StopsAreTriggerOrders) scans.Add(() => _cx.FetchOpenOrders(symbol, null, null, Trigger()));
        var sinceMs = (_clock.UtcNow - ClosedLookback).ToUnixTimeMilliseconds();
        if (hasClosed)
        {
            scans.Add(() => _cx.FetchClosedOrders(symbol, sinceMs));
            if (_profile.StopsAreTriggerOrders) scans.Add(() => _cx.FetchClosedOrders(symbol, sinceMs, null, Trigger()));
        }
        else if (hasHistory) scans.Add(() => _cx.FetchOrders(symbol, sinceMs));
        foreach (var scan in scans)
        {
            var found = (await Read(scan, ct).ConfigureAwait(false)).Where(o => CcxtMapping.ClientIdOf(o) == exchangeClientId).ToList();
            if (found.Count > 0) return CcxtMapping.ToAck(found[0], clientOrderId);
        }
        if (hasClosed || hasHistory) closedChecked = true;                     // every scan answered (a failed one threw)
        if (!closedChecked) throw new ExchangeException($"impossibile verificare l'ordine {clientOrderId} su {ExchangeId}", transient: false);
        return null;
    }

    // ---- orders ----

    public Task<OrderAck> PlaceLimitOrderAsync(OrderRequest order, CancellationToken ct)
    {
        OrderPriceGuard.Check(order);
        return PlaceAsync(order, stop: false, ct);
    }

    public Task<OrderAck> PlaceStopLimitOrderAsync(OrderRequest order, CancellationToken ct)
    {
        OrderPriceGuard.Check(order);
        return PlaceAsync(order, stop: true, ct);
    }

    async Task<OrderAck> PlaceAsync(OrderRequest order, bool stop, CancellationToken ct)
    {
        var id = order.ClientOrderId;
        if (_credentials is null) return Rejected(id, "chiavi API non impostate");
        var p = new Dictionary<string, object>();
        if (_profile.ClientIdStyle != ClientIdStyle.None) p[CcxtClientIds.ParamName(ExchangeId)] = CcxtClientIds.ToExchange(ExchangeId, id);
        if (stop)                                                     // ruling P27: only stop-limits carry the stop param
        {
            var stopParam = CcxtMapping.StopParamName(_cx.has, SpotCreateOrderFeatures());
            if (order.StopPrice is not { } stopPrice || stopParam is null) return Rejected(id, $"stop-limit non supportato da {ExchangeId}");
            if (_profile.StopsAreTriggerOrders)
            {
                // OKX: stopLossPrice would build a margin-mode ("cross") "conditional" algo order that the trigger listings
                // (ordType=trigger) never show; triggerPrice builds a spot "trigger" algo order found by its algoClOrdId.
                stopParam = "triggerPrice";
                p["tdMode"] = "cash";
                p["algoClOrdId"] = CcxtClientIds.ToExchange(ExchangeId, id);
            }
            p[stopParam] = (double)stopPrice;
        }
        ct.ThrowIfCancellationRequested();
        try
        {
            var o = await _cx.CreateOrder(order.Symbol, "limit", order.Side == OrderSide.Buy ? "buy" : "sell", (double)order.Quantity, (double)order.LimitPrice, p)
                .ConfigureAwait(false);
            return CcxtMapping.ToAck(o, id);
        }
        catch (Exception ex) when (IsUncertain(ex))
        {
            _log?.LogWarning(ex, "{Exchange}: ordine {ClientOrderId} con esito incerto", ExchangeId, id);
            return Uncertain(id, ex);
        }
        catch (Cx.BaseError ex)
        {
            _log?.LogWarning("{Exchange}: ordine {ClientOrderId} rifiutato: {Error}", ExchangeId, id, Describe(ex));
            return Rejected(id, Describe(ex));
        }
    }

    public async Task<OrderAck> CancelOrderAsync(string clientOrderId, string symbol, CancellationToken ct)
    {
        if (_credentials is null) return Rejected(clientOrderId, "chiavi API non impostate");
        var rec = OwnRecord(clientOrderId);
        var p = IsTriggerStop(rec) ? Trigger() : new Dictionary<string, object>();
        var exchangeOrderId = rec?.ExchangeOrderId ?? (clientOrderId.StartsWith("ext-", StringComparison.Ordinal) ? clientOrderId[4..] : null);
        if (exchangeOrderId is null && _profile.ClientIdStyle == ClientIdStyle.None) return Rejected(clientOrderId, "ordine non trovato");
        ct.ThrowIfCancellationRequested();
        try
        {
            var o = exchangeOrderId != null
                ? await _cx.CancelOrder(exchangeOrderId, symbol, p).ConfigureAwait(false)
                : await _cx.CancelOrderWithClientOrderId(CcxtClientIds.ToExchange(ExchangeId, clientOrderId), symbol, p).ConfigureAwait(false);
            var ack = CcxtMapping.ToAck(o, clientOrderId);
            // the call returned, so the exchange accepted the cancel even when its answer carries no (or a stale) status
            var state = ack.State is OrderState.Pending or OrderState.Open or OrderState.PartiallyFilled ? OrderState.Cancelled : ack.State;
            return ack with { ExchangeOrderId = ack.ExchangeOrderId ?? exchangeOrderId, State = state };
        }
        catch (Cx.OrderNotFound) { return Rejected(clientOrderId, "ordine non trovato"); }
        catch (Exception ex) when (IsUncertain(ex))
        {
            _log?.LogWarning(ex, "{Exchange}: annullamento di {ClientOrderId} con esito incerto", ExchangeId, clientOrderId);
            return Uncertain(clientOrderId, ex);
        }
        catch (Cx.BaseError ex) { return Rejected(clientOrderId, Describe(ex)); }
    }

    // ---- helpers ----

    async Task<Dictionary<string, Cx.MarketInterface>> MarketsAsync(CancellationToken ct)
    {
        if (_markets is { } fresh && _clock.UtcNow - fresh.LoadedAt < MarketsMaxAge) return fresh.Markets;
        await _marketsGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cached = _markets;
            if (cached != null && _clock.UtcNow - cached.LoadedAt < MarketsMaxAge) return cached.Markets;
            var markets = await Read(async () =>
            {
                if (cached != null) await _cx.loadMarkets(true).ConfigureAwait(false);   // 24 h old: reload
                return await _cx.LoadMarkets().ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            _markets = new MarketsCache(markets, _clock.UtcNow);
            return markets;
        }
        finally { _marketsGate.Release(); }
    }

    /// <summary>features["spot"]["createOrder"], or null.</summary>
    Dictionary<string, object>? SpotCreateOrderFeatures()
    {
        if (_cx.features is null || !_cx.features.TryGetValue("spot", out var spot) || spot is not IDictionary<string, object> s) return null;
        if (!s.TryGetValue("createOrder", out var create) || create is not IDictionary<string, object> c) return null;
        return c as Dictionary<string, object> ?? new Dictionary<string, object>(c);
    }

    OrderRecord? OwnRecord(string clientOrderId) =>
        _orders?.GetByClientId(clientOrderId) is { IsPaper: false } r && r.ExchangeId == ExchangeId ? r : null;

    bool IsTriggerStop(OrderRecord? rec) => _profile.StopsAreTriggerOrders && rec?.Request.Purpose == OrderPurpose.EmergencyStop;

    static Dictionary<string, object> Trigger() => new() { ["trigger"] = true };

    static async Task<T> Read<T>(Func<Task<T>> call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { return await call().WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ExchangeException) { throw; }
        catch (Exception ex) { throw new ExchangeException(Describe(ex), IsNetwork(ex), ex); }
    }

    /// <summary>Network, timeout, rate limit (ccxt NetworkError and its subclasses) or an HTTP failure below ccxt.</summary>
    static bool IsNetwork(Exception ex) => ex is Cx.NetworkError or HttpRequestException or TimeoutException or TaskCanceledException;

    /// <summary>
    /// After a send, only a specific ccxt ExchangeError subclass (InvalidOrder, InsufficientFunds, AuthenticationError …) is a
    /// definite refusal. The bare catch-all <c>ExchangeError</c> (e.g. Bitvavo errorCode 101 "Operation may or may not have
    /// succeeded"), OperationFailed (NetworkError, RequestTimeout, BadResponse, NullResponse …) and any non-ccxt failure
    /// leave the outcome unknown (controller ruling; spec 18.2: look the order up before sending it again).
    /// </summary>
    static bool IsUncertain(Exception ex) => ex is Cx.OperationFailed || ex is not Cx.BaseError || ex.GetType() == typeof(Cx.ExchangeError);

    static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";

    static OrderAck Rejected(string clientOrderId, string error) => new(clientOrderId, null, OrderState.Rejected, 0m, null, error);

    static OrderAck Uncertain(string clientOrderId, Exception ex) => new(clientOrderId, null, OrderState.Pending, 0m, null, "esito incerto: " + Describe(ex));

    bool FirstTime(string key) { lock (_warned) return _warned.Add(key); }

    /// <summary>
    /// Our id for an exchange order or trade: (1) the order row with that exchange order id; (2) the row whose client id,
    /// as sent to this exchange, equals the order's clientOrderId; (3) "ext-" + exchange order id (not placed by the bot).
    /// </summary>
    sealed class OurIds(CcxtExchangeAdapter a)
    {
        List<OrderRecord>? _known;

        List<OrderRecord> Known => _known ??= a._orders is null ? new List<OrderRecord>()
            : a._orders.GetOpen(false).Concat(a._orders.GetClosed(false, 200)).Where(r => r.ExchangeId == a.ExchangeId).ToList();

        public IEnumerable<string?> KnownSymbols() => Known.Select(r => r.Request.Symbol).Distinct(StringComparer.Ordinal);

        public string For(string? exchangeOrderId, string? exchangeClientId, string? fallbackId = null)
        {
            if (exchangeOrderId != null && a._orders?.GetByExchangeOrderId(exchangeOrderId) is { IsPaper: false } r && r.ExchangeId == a.ExchangeId)
                return r.Request.ClientOrderId;
            if (exchangeClientId != null)
                foreach (var x in Known)
                    if (CcxtClientIds.ToExchange(a.ExchangeId, x.Request.ClientOrderId) == exchangeClientId) return x.Request.ClientOrderId;
            return "ext-" + (exchangeOrderId ?? fallbackId ?? exchangeClientId);
        }
    }
}
