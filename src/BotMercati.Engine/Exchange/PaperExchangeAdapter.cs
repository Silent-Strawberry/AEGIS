using BotMercati.Core.Model;
using BotMercati.Core.Paper;
using BotMercati.Core.Time;
using BotMercati.Engine.Data;

namespace BotMercati.Engine.Exchange;

/// <summary>
/// SIMULAZIONE of the connected exchange (spec 17.7): public data from the real exchange, orders in a
/// <see cref="PaperExchange"/>. It never sends orders, cancels or private calls to the real exchange.
/// State lives in kv <c>paper.state.&lt;exchangeId&gt;</c>; every mutation runs under one lock and saves.
/// </summary>
public sealed class PaperExchangeAdapter : ICryptoExchange
{
    const string FillTimeRejection = "saldo insufficiente al momento dell'esecuzione";
    static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    /// <summary>
    /// A terminal order (Filled, Cancelled, rejected at fill time). <see cref="PaperExchange.Restore"/> keeps only open
    /// orders, so the adapter tracks these itself for <see cref="FindOrderAsync"/> (ruling P74).
    /// </summary>
    internal sealed record ClosedOrder(string ClientOrderId, string Symbol, OrderState State, decimal FilledQuantity, decimal? AveragePrice, string? Error, DateTimeOffset Time)
    {
        public OrderAck ToAck() => new(ClientOrderId, "paper-" + ClientOrderId, State, FilledQuantity, AveragePrice, Error);
    }

    internal sealed class PaperState
    {
        public Dictionary<string, decimal> Balances { get; set; } = new();
        public List<OrderRequest> OpenOrders { get; set; } = new();
        public List<Fill> Fills { get; set; } = new();
        public List<ClosedOrder> ClosedOrders { get; set; } = new();
        /// <summary>Final review F3: the last paper trade id handed out (fills get "paper-{n}").</summary>
        public long FillSeq { get; set; }
    }

    readonly ICryptoExchange _public;
    readonly KvRepository _kv;
    readonly IClock _clock;
    readonly decimal _feeRate;
    readonly string _key;
    readonly object _gate = new();
    readonly List<Fill> _fills = new();
    readonly Dictionary<string, ClosedOrder> _closed = new(StringComparer.Ordinal);
    PaperExchange _paper;
    long _fillSeq;

    /// <param name="feeRate">Default 0.0025 = Bitvavo base taker fee (spec 18).</param>
    public PaperExchangeAdapter(ICryptoExchange publicData, KvRepository kv, IClock clock, decimal initialEur, decimal feeRate = 0.0025m)
    {
        _public = publicData;
        _kv = kv;
        _clock = clock;
        _feeRate = feeRate;
        ExchangeId = publicData.ExchangeId;
        _key = $"paper.state.{ExchangeId}";
        var saved = kv.GetJson<PaperState>(_key);
        if (saved is null)
        {
            _paper = new PaperExchange(initialEur, feeRate, clock);
            return;
        }
        _paper = PaperExchange.Restore(saved.Balances, saved.OpenOrders, feeRate, clock);
        _fills.AddRange(saved.Fills);
        foreach (var c in saved.ClosedOrders) _closed[c.ClientOrderId] = c;
        _fillSeq = saved.FillSeq;
    }

    public string ExchangeId { get; }
    public bool IsPaper => true;

    // ---- public data (delegated) ----

    /// <summary>The real exchange's capabilities; StopLimit mirrors it so 7 days of SIMULAZIONE behave like REALE.</summary>
    public async Task<ExchangeCapabilities> GetCapabilitiesAsync(CancellationToken ct) =>
        (await _public.GetCapabilitiesAsync(ct).ConfigureAwait(false)) with { ClientOrderId = true, FetchMyTrades = true };

    public Task<long> GetServerTimeMsAsync(CancellationToken ct) => _public.GetServerTimeMsAsync(ct);

    public async Task<Quote> GetQuoteAsync(string symbol, CancellationToken ct)
    {
        var quote = await _public.GetQuoteAsync(symbol, ct).ConfigureAwait(false);
        OnQuote(quote);
        return quote;
    }

    public Task<OrderBookTop> GetBookAsync(string symbol, CancellationToken ct) => _public.GetBookAsync(symbol, ct);

    public Task<IReadOnlyList<Candle>> GetDailyCandlesAsync(string symbol, DateTimeOffset since, CancellationToken ct) => _public.GetDailyCandlesAsync(symbol, since, ct);

    public Task<MarketRules> GetMarketRulesAsync(string symbol, CancellationToken ct) => _public.GetMarketRulesAsync(symbol, ct);

    /// <summary>Feeds a public quote to the simulation. Quotes with Last, Bid or Ask ≤ 0 are ignored (ruling P74).</summary>
    public void OnQuote(Quote quote)
    {
        if (quote.Last <= 0 || quote.Bid <= 0 || quote.Ask <= 0) return;
        lock (_gate)
        {
            var before = _paper.OpenOrders.Where(o => o.Symbol == quote.Symbol).ToList();
            if (before.Count == 0) return;
            _paper.OnQuote(quote);
            var fills = _paper.DrainFills().Select(f => f with { TradeId = $"paper-{++_fillSeq}" }).ToList();   // final review F3
            var stillOpen = _paper.OpenOrders.Select(o => o.ClientOrderId).ToHashSet(StringComparer.Ordinal);
            var changed = fills.Count > 0;
            foreach (var o in before.Where(o => !stillOpen.Contains(o.ClientOrderId)))
            {
                var own = fills.Where(f => f.ClientOrderId == o.ClientOrderId).ToList();
                // PaperExchange drops an order it cannot pay at execution time as Rejected, silently and without a fill
                _closed[o.ClientOrderId] = own.Count > 0
                    ? Filled(o.ClientOrderId, o.Symbol, own)
                    : new ClosedOrder(o.ClientOrderId, o.Symbol, OrderState.Rejected, 0m, null, FillTimeRejection, _clock.UtcNow);
                changed = true;
            }
            _fills.AddRange(fills);
            if (changed) Save();
        }
    }

    // ---- orders (never sent to the real exchange) ----

    public Task<OrderAck> PlaceLimitOrderAsync(OrderRequest order, CancellationToken ct)
    {
        OrderPriceGuard.Check(order);
        lock (_gate) return Task.FromResult(KnownAck(order.ClientOrderId) ?? Place(order with { StopPrice = null }));   // ruling P27
    }

    public Task<OrderAck> PlaceStopLimitOrderAsync(OrderRequest order, CancellationToken ct)
    {
        OrderPriceGuard.Check(order);
        return PlaceStopLimitCoreAsync(order, ct);
    }

    async Task<OrderAck> PlaceStopLimitCoreAsync(OrderRequest order, CancellationToken ct)
    {
        lock (_gate) { if (KnownAck(order.ClientOrderId) is { } known) return known; }
        bool supported;
        try { supported = (await _public.GetCapabilitiesAsync(ct).ConfigureAwait(false)).StopLimit; }
        catch (ExchangeException ex) { return Rejected(order.ClientOrderId, $"capacità di {ExchangeId} non disponibili: {ex.Message}"); }
        if (!supported || order.StopPrice is null) return Rejected(order.ClientOrderId, $"stop-limit non supportato da {ExchangeId}");
        lock (_gate) return KnownAck(order.ClientOrderId) ?? Place(order);
    }

    public Task<OrderAck> CancelOrderAsync(string clientOrderId, string symbol, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_closed.TryGetValue(clientOrderId, out var closed)) return Task.FromResult(closed.ToAck());
            var open = _paper.OpenOrders.FirstOrDefault(o => o.ClientOrderId == clientOrderId);
            var ack = _paper.Cancel(clientOrderId);
            if (ack.State == OrderState.Cancelled)
            {
                _closed[clientOrderId] = new ClosedOrder(clientOrderId, open?.Symbol ?? symbol, OrderState.Cancelled, ack.FilledQuantity, ack.AveragePrice, null, _clock.UtcNow);
                Save();
            }
            return Task.FromResult(ack);
        }
    }

    public Task<IReadOnlyList<OrderAck>> GetOpenOrdersAsync(string? symbol, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<OrderAck>>(_paper.OpenOrders.Where(o => symbol is null || o.Symbol == symbol).Select(o => OpenAck(o.ClientOrderId)).ToList());
    }

    public Task<IReadOnlyDictionary<string, decimal>> GetBalancesAsync(CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_paper.Balances);
    }

    public Task<IReadOnlyList<Fill>> GetFillsSinceAsync(string? symbol, DateTimeOffset since, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<Fill>>(_fills.Where(f => f.Time >= since && (symbol is null || f.Symbol == symbol)).ToList());
    }

    /// <summary>Open → Open ack; a terminal order → its ack (fill-time rejection: Rejected "saldo insufficiente al momento dell'esecuzione"); fills → Filled; else null.</summary>
    public Task<OrderAck?> FindOrderAsync(string clientOrderId, string symbol, CancellationToken ct)
    {
        lock (_gate)
        {
            if (KnownAck(clientOrderId) is { } known) return Task.FromResult<OrderAck?>(known);
            var own = _fills.Where(f => f.ClientOrderId == clientOrderId).ToList();
            return Task.FromResult<OrderAck?>(own.Count > 0 ? Filled(clientOrderId, own[0].Symbol, own).ToAck() : null);
        }
    }

    /// <summary>New simulated portfolio: <paramref name="initialEur"/> in EUR, no orders, no fills.</summary>
    public void Reset(decimal initialEur)
    {
        lock (_gate)
        {
            _paper = new PaperExchange(initialEur, _feeRate, _clock);
            _fills.Clear();
            _closed.Clear();
            Save();
        }
    }

    // ---- helpers (callers hold the lock) ----

    OrderAck? KnownAck(string clientOrderId)
    {
        if (_closed.TryGetValue(clientOrderId, out var closed)) return closed.ToAck();
        return _paper.OpenOrders.Any(o => o.ClientOrderId == clientOrderId) ? OpenAck(clientOrderId) : null;
    }

    OrderAck Place(OrderRequest order)
    {
        var ack = _paper.Place(order);
        if (ack.State == OrderState.Open) Save();
        return ack;
    }

    static ClosedOrder Filled(string clientOrderId, string symbol, IReadOnlyList<Fill> fills)
    {
        var qty = fills.Sum(f => f.Quantity);
        var average = qty > 0 ? fills.Sum(f => f.Quantity * f.Price) / qty : (decimal?)null;
        return new ClosedOrder(clientOrderId, symbol, OrderState.Filled, qty, average, null, fills.Max(f => f.Time));
    }

    void Save()
    {
        var cutoff = _clock.UtcNow - Retention;
        _fills.RemoveAll(f => f.Time < cutoff);
        foreach (var old in _closed.Values.Where(c => c.Time < cutoff).Select(c => c.ClientOrderId).ToList()) _closed.Remove(old);
        _kv.SetJson(_key, new PaperState
        {
            Balances = new Dictionary<string, decimal>(_paper.Balances),
            OpenOrders = _paper.OpenOrders.ToList(),
            Fills = _fills.ToList(),
            ClosedOrders = _closed.Values.ToList(),
            FillSeq = _fillSeq,
        });
    }

    static OrderAck OpenAck(string clientOrderId) => new(clientOrderId, "paper-" + clientOrderId, OrderState.Open, 0m, null);

    static OrderAck Rejected(string clientOrderId, string error) => new(clientOrderId, null, OrderState.Rejected, 0m, null, error);
}
