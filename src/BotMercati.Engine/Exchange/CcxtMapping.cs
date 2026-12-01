using BotMercati.Core.Model;
using Cx = ccxt;

namespace BotMercati.Engine.Exchange;

/// <summary>Pure mapping from ccxt's typed structs (doubles) to our decimal model.</summary>
public static class CcxtMapping
{
    // ccxt precisionMode values
    internal const int DecimalPlaces = 2, SignificantDigits = 3, TickSize = 4;

    /// <summary>A value ≤ 0 counts as missing (C04/P73): bid/ask fall back to last, last to close; nothing valid → "ticker vuoto".</summary>
    public static Quote ToQuote(string symbol, Cx.Ticker t, DateTimeOffset fallbackTime)
    {
        var last = Pos(t.last) ?? Pos(t.close);
        var bid = Pos(t.bid) ?? last;
        var ask = Pos(t.ask) ?? last;
        if (bid is null || ask is null || last is null) throw new ExchangeException($"ticker vuoto per {symbol}", transient: true);
        return new Quote(symbol, bid.Value, ask.Value, last.Value, Time(t.timestamp) ?? fallbackTime);
    }

    /// <summary>
    /// Best levels and the EUR depth within 2 % of them (bids ≥ best bid × 0.98, asks ≤ best ask × 1.02).
    /// A level whose price or amount is ≤ 0 counts as missing; a side with no valid level → "book vuoto".
    /// </summary>
    public static OrderBookTop ToBookTop(Cx.OrderBook b, DateTimeOffset fallbackTime)
    {
        var bids = Levels(b.bids);
        var asks = Levels(b.asks);
        if (bids.Count == 0 || asks.Count == 0) throw new ExchangeException($"book vuoto per {b.symbol}", transient: true);
        var bestBid = bids[0].Price;
        var bestAsk = asks[0].Price;
        var bidDepth = bids.Where(l => l.Price >= bestBid * 0.98m).Sum(l => l.Price * l.Amount);
        var askDepth = asks.Where(l => l.Price <= bestAsk * 1.02m).Sum(l => l.Price * l.Amount);
        return new OrderBookTop(bestBid, bestAsk, bidDepth, askDepth, Time(b.timestamp) ?? fallbackTime);
    }

    /// <summary>Rows with a missing or non-finite value, a price ≤ 0 or a negative volume are skipped.</summary>
    public static IReadOnlyList<Candle> ToCandles(IEnumerable<Cx.OHLCV> rows)
    {
        var list = new List<Candle>();
        foreach (var r in rows)
        {
            if (r.timestamp is not { } ms || Dec(r.open) is not { } o || Dec(r.high) is not { } h || Dec(r.low) is not { } l
                || Dec(r.close) is not { } c || Dec(r.volume) is not { } v) continue;
            if (o <= 0 || h <= 0 || l <= 0 || c <= 0 || v < 0) continue;
            list.Add(new Candle(DateTimeOffset.FromUnixTimeMilliseconds(ms), o, h, l, c, v));
        }
        return list;
    }

    public static IReadOnlyDictionary<string, decimal> ToBalances(Cx.Balances b)
    {
        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (b.total is null) return result;
        foreach (var (asset, total) in b.total)
            if (Dec(total) is { } v && v > 0) result[asset] = v;
        return result;
    }

    /// <summary>
    /// TICK_SIZE (4): decimals of each tick (a non-power-of-ten tick such as 0.25 is approximated; the adapter logs a warning);
    /// DECIMAL_PLACES (2): the value itself; SIGNIFICANT_DIGITS (3) is not supported. Minimums from limits (null → 0; cost assumed in EUR).
    /// </summary>
    public static MarketRules ToRules(Cx.MarketInterface m, int precisionMode)
    {
        if (precisionMode == SignificantDigits) throw new NotSupportedException("precisione a cifre significative non supportata");
        if (precisionMode is not (TickSize or DecimalPlaces)) throw new NotSupportedException($"modalità di precisione {precisionMode} non supportata");
        var p = m.precision ?? throw NoPrecision(m);
        var amount = precisionMode == TickSize ? TickDecimals(p.amount, m) : Places(p.amount, m);
        var price = precisionMode == TickSize ? TickDecimals(p.price, m) : Places(p.price, m);
        return new MarketRules(amount, price, Dec(m.limits?.amount?.min) ?? 0m, Dec(m.limits?.cost?.min) ?? 0m);
    }

    /// <summary>ccxt status → our state: open (partially filled when filled > 0), closed, canceled/expired, rejected; anything else Pending.</summary>
    public static OrderAck ToAck(Cx.Order o, string clientOrderId)
    {
        var filled = Dec(o.filled) ?? 0m;
        var state = o.status?.ToLowerInvariant() switch
        {
            "open" => filled > 0 ? OrderState.PartiallyFilled : OrderState.Open,
            "closed" => OrderState.Filled,
            "canceled" or "cancelled" or "expired" => OrderState.Cancelled,
            "rejected" => OrderState.Rejected,
            _ => OrderState.Pending,
        };
        var average = Dec(o.average) ?? (filled > 0 ? Dec(o.price) : null);
        return new OrderAck(clientOrderId, o.id, state, filled, average, state == OrderState.Rejected ? "rifiutato dall'exchange" : null);
    }

    public static Fill ToFill(Cx.Trade t, string clientOrderId)
    {
        if (t.symbol is null || Dec(t.amount) is not { } qty || Dec(t.price) is not { } price || t.timestamp is not { } ms)
            throw new ExchangeException($"esecuzione incompleta dall'exchange (trade {t.id}, ordine {t.order})", transient: false);
        var side = t.side?.ToLowerInvariant() switch
        {
            "buy" => OrderSide.Buy,
            "sell" => OrderSide.Sell,
            _ => throw new ExchangeException($"lato sconosciuto '{t.side}' nel trade {t.id}", transient: false),
        };
        return new Fill(clientOrderId, t.symbol, side, qty, price, Dec(t.fee?.cost) ?? 0m, t.fee?.currency ?? QuoteCurrency(t.symbol),
            DateTimeOffset.FromUnixTimeMilliseconds(ms), string.IsNullOrEmpty(t.id) ? null : t.id);   // final review F3: the trade id keys the fill
    }

    /// <summary>features.spot.createOrder stopLossPrice → "stopLossPrice"; triggerPrice → "triggerPrice"; has.createStopLimitOrder true → "triggerPrice"; else null.</summary>
    public static string? StopParamName(Dictionary<string, object>? has, Dictionary<string, object>? spotCreateOrderFeatures)
    {
        if (IsTrue(spotCreateOrderFeatures, "stopLossPrice")) return "stopLossPrice";
        if (IsTrue(spotCreateOrderFeatures, "triggerPrice")) return "triggerPrice";
        if (IsTrue(has, "createStopLimitOrder")) return "triggerPrice";
        return null;
    }

    public static ExchangeCapabilities ToCapabilities(Dictionary<string, object>? has, Dictionary<string, object>? spotCreateOrderFeatures,
        IEnumerable<Cx.MarketInterface> markets, ExchangeProfile profile) =>
        new(ClientOrderId: profile.ClientIdStyle != ClientIdStyle.None,
            StopLimit: StopParamName(has, spotCreateOrderFeatures) != null,
            EurPairs: markets.Any(m => m.spot && m.quote == "EUR" && m.active != false),
            MaxCandlesPerRequest: profile.MaxCandlesPerRequest,
            FetchMyTrades: IsTrue(has, "fetchMyTrades"));

    /// <summary><c>true</c> only for a boxed bool true: "emulated", false and null do not count.</summary>
    internal static bool IsTrue(IDictionary<string, object>? d, string key) => d != null && d.TryGetValue(key, out var v) && v is true;

    internal static bool IsPowerOfTen(double tick)
    {
        if (!double.IsFinite(tick) || tick <= 0) return false;
        var t = Convert.ToDecimal(tick);
        while (t < 1m) t *= 10m;
        while (t > 1m && t % 10m == 0m) t /= 10m;
        return t == 1m;
    }

    internal static string QuoteCurrency(string symbol)
    {
        var slash = symbol.IndexOf('/');
        var quote = slash < 0 ? symbol : symbol[(slash + 1)..];
        var colon = quote.IndexOf(':');
        return colon < 0 ? quote : quote[..colon];
    }

    static int TickDecimals(double? tick, Cx.MarketInterface m)
    {
        if (tick is not { } d || !double.IsFinite(d) || d <= 0) throw NoPrecision(m);
        var t = Convert.ToDecimal(d);
        var places = 0;
        while (t != decimal.Truncate(t)) { t *= 10; places++; }
        return places;
    }

    static int Places(double? value, Cx.MarketInterface m)
    {
        if (value is not { } d || !double.IsFinite(d)) throw NoPrecision(m);
        return Math.Clamp((int)d, 0, 28);
    }

    static ExchangeException NoPrecision(Cx.MarketInterface m) => new($"precisione non disponibile per {m.symbol}", transient: false);

    static List<(decimal Price, decimal Amount)> Levels(List<List<double>>? rows) =>
        rows is null ? new() : rows.Where(r => r is { Count: >= 2 } && Pos(r[0]) is not null && Pos(r[1]) is not null)
            .Select(r => (Convert.ToDecimal(r[0]), Convert.ToDecimal(r[1]))).ToList();

    static decimal? Dec(double? v) => v is { } d && double.IsFinite(d) ? Convert.ToDecimal(d) : null;

    static decimal? Pos(double? v) => Dec(v) is { } d && d > 0 ? d : null;

    /// <summary>
    /// The client id an order carries: ccxt's <c>clientOrderId</c>, else OKX's <c>info.algoClOrdId</c>
    /// (ccxt 4.5.94 leaves clientOrderId empty for algo/trigger orders).
    /// </summary>
    internal static string? ClientIdOf(Cx.Order o)
    {
        if (!string.IsNullOrEmpty(o.clientOrderId)) return o.clientOrderId;
        return o.info != null && o.info.TryGetValue("algoClOrdId", out var v) && v is string s && s.Length > 0 ? s : null;
    }

    /// <summary>
    /// The client id a trade carries, for fills of an OKX algo stop's child order (new ordId): <c>info.algoClOrdId</c>
    /// when present, else null (the fill stays "ext-…"). Live check required before REALE on OKX (task 17 carry-over 6).
    /// </summary>
    internal static string? ClientIdOf(Cx.Trade t) =>
        t.info != null && t.info.TryGetValue("algoClOrdId", out var v) && v is string s && s.Length > 0 ? s : null;

    static DateTimeOffset? Time(long? ms) => ms is { } v ? DateTimeOffset.FromUnixTimeMilliseconds(v) : null;
}

/// <summary>Our client order ids are already UUIDs (spec 18.1); OKX wants 32 alphanumeric chars (no dashes).</summary>
public static class CcxtClientIds
{
    public static string ToExchange(string exchangeId, string clientOrderId) =>
        ExchangeCatalog.ProfileFor(exchangeId).ClientIdStyle == ClientIdStyle.Alnum ? clientOrderId.Replace("-", "", StringComparison.Ordinal) : clientOrderId;

    /// <summary>"clientOrderId" by default, "client_order_id" for Coinbase.</summary>
    public static string ParamName(string exchangeId) => ExchangeCatalog.ProfileFor(exchangeId).ClientIdParam;
}
