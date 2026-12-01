using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Exchange;

namespace BotMercati.Tests.Engine;

/// <summary>
/// Scripted exchange for tests (Tasks 16–22). Orders never fill on their own: call <see cref="Fill"/>.
/// Balances are never checked or reserved (ruling P25); a missing balance counts as 0 and may go negative.
/// </summary>
public sealed class FakeExchange : ICryptoExchange
{
    static readonly MarketRules DefaultRules = new(8, 1, 0.0001m, 0.5m);
    const decimal DefaultDepthEur = 100_000m;

    sealed class Entry { public required OrderRequest Request; public required OrderAck Ack; }

    readonly object _gate = new();
    readonly IClock _clock;
    readonly Dictionary<string, Quote> _quotes = new();
    readonly Dictionary<string, Entry> _orders = new();
    readonly List<string> _orderIds = new();                       // placement order
    readonly List<Fill> _fills = new();
    readonly Dictionary<string, Queue<Exception>> _failNext = new();
    int _tradeSeq;                                                  // final review F3: every fill gets a trade id

    public FakeExchange(IClock clock, string exchangeId = "fake", bool isPaper = false)
    {
        _clock = clock;
        ExchangeId = exchangeId;
        IsPaper = isPaper;
    }

    public string ExchangeId { get; }
    public bool IsPaper { get; }
    public ExchangeCapabilities Capabilities { get; set; } = new(true, true, true, 720, true);
    public long ServerTimeOffsetMs { get; set; }
    public Dictionary<string, MarketRules> Rules { get; } = new();
    public Dictionary<string, decimal> Balances { get; } = new();
    public Dictionary<string, List<Candle>> Candles { get; } = new();
    public Dictionary<string, OrderBookTop> Books { get; } = new();
    public List<OrderRequest> Placed { get; } = new();
    public List<string> Cancelled { get; } = new();
    public Exception? FailAlways { get; set; }
    /// <summary>When set, <see cref="GetFillsSinceAsync"/> returns at most this many fills, oldest first (an unpaginated exchange page).</summary>
    public int? FillsPageSize { get; set; }
    /// <summary>Awaited at the start of <see cref="GetDailyCandlesAsync"/> and <see cref="GetBalancesAsync"/> with the method name (tests of API edits racing a cycle).</summary>
    public Func<string, Task>? BeforeAsync { get; set; }
    /// <summary>Final review F24: daily candles come back as a <see cref="TruncatedCandles"/> page (the adapter hit its page cap).</summary>
    public bool TruncateCandles { get; set; }

    /// <summary>Time = clock.UtcNow; <paramref name="last"/> defaults to (bid + ask) / 2.</summary>
    public void SetQuote(string symbol, decimal bid, decimal ask, decimal? last = null)
    {
        lock (_gate) _quotes[symbol] = new Quote(symbol, bid, ask, last ?? (bid + ask) / 2, _clock.UtcNow);
    }

    /// <summary>Throws <paramref name="ex"/> once from the method named <paramref name="operation"/> (e.g. nameof(ICryptoExchange.GetQuoteAsync)).</summary>
    public void FailNext(string operation, Exception ex)
    {
        lock (_gate)
        {
            if (!_failNext.TryGetValue(operation, out var q)) _failNext[operation] = q = new Queue<Exception>();
            q.Enqueue(ex);
        }
    }

    /// <summary>Fills an open order: quantity defaults to the remaining quantity, price to the limit price.</summary>
    public void Fill(string clientOrderId, decimal? quantity = null, decimal? price = null, decimal fee = 0m)
    {
        lock (_gate)
        {
            if (!_orders.TryGetValue(clientOrderId, out var e)) throw new InvalidOperationException($"ordine sconosciuto: {clientOrderId}");
            if (e.Ack.State is not (OrderState.Open or OrderState.PartiallyFilled)) throw new InvalidOperationException($"ordine non aperto: {clientOrderId} ({e.Ack.State})");
            var r = e.Request;
            var remaining = r.Quantity - e.Ack.FilledQuantity;
            var qty = quantity ?? remaining;
            if (qty <= 0 || qty > remaining) throw new ArgumentOutOfRangeException(nameof(quantity), qty, $"quantità fuori dal residuo {remaining}");
            var px = price ?? r.LimitPrice;

            var filled = e.Ack.FilledQuantity + qty;
            var average = ((e.Ack.AveragePrice ?? 0m) * e.Ack.FilledQuantity + px * qty) / filled;
            e.Ack = e.Ack with { State = filled == r.Quantity ? OrderState.Filled : OrderState.PartiallyFilled, FilledQuantity = filled, AveragePrice = average };

            var slash = r.Symbol.IndexOf('/');
            var baseAsset = r.Symbol[..slash];
            var quoteAsset = r.Symbol[(slash + 1)..];
            if (r.Side == OrderSide.Buy) { Add(quoteAsset, -(qty * px + fee)); Add(baseAsset, qty); }
            else { Add(baseAsset, -qty); Add(quoteAsset, qty * px - fee); }
            _fills.Add(new Fill(clientOrderId, r.Symbol, r.Side, qty, px, fee, quoteAsset, _clock.UtcNow, $"t{++_tradeSeq}"));
        }
    }

    public Task<ExchangeCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Run(nameof(GetCapabilitiesAsync), () => Capabilities);

    public Task<long> GetServerTimeMsAsync(CancellationToken ct) =>
        Run(nameof(GetServerTimeMsAsync), () => _clock.UtcNow.ToUnixTimeMilliseconds() + ServerTimeOffsetMs);

    public Task<Quote> GetQuoteAsync(string symbol, CancellationToken ct) => Run(nameof(GetQuoteAsync), () => QuoteOf(symbol));

    public Task<OrderBookTop> GetBookAsync(string symbol, CancellationToken ct) => Run(nameof(GetBookAsync), () =>
    {
        if (Books.TryGetValue(symbol, out var book)) return book;
        var q = QuoteOf(symbol);
        return new OrderBookTop(q.Bid, q.Ask, DefaultDepthEur, DefaultDepthEur, q.Time);
    });

    public async Task<IReadOnlyList<Candle>> GetDailyCandlesAsync(string symbol, DateTimeOffset since, CancellationToken ct)
    {
        if (BeforeAsync is { } before) await before(nameof(GetDailyCandlesAsync));
        return await Run<IReadOnlyList<Candle>>(nameof(GetDailyCandlesAsync), () =>
        {
            var list = Candles.TryGetValue(symbol, out var l) ? l.Where(c => c.Time >= since).OrderBy(c => c.Time).ToList() : new List<Candle>();
            return TruncateCandles ? new TruncatedCandles(list) : list;
        });
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetBalancesAsync(CancellationToken ct)
    {
        if (BeforeAsync is { } before) await before(nameof(GetBalancesAsync));
        return await Run<IReadOnlyDictionary<string, decimal>>(nameof(GetBalancesAsync), () => new Dictionary<string, decimal>(Balances));
    }

    public Task<MarketRules> GetMarketRulesAsync(string symbol, CancellationToken ct) =>
        Run(nameof(GetMarketRulesAsync), () => Rules.TryGetValue(symbol, out var r) ? r : DefaultRules);

    // like both real adapters (ruling C04): a limit or stop price <= 0 throws synchronously and never reaches the "exchange"
    public Task<OrderAck> PlaceLimitOrderAsync(OrderRequest order, CancellationToken ct)
    {
        OrderPriceGuard.Check(order);
        return Run(nameof(PlaceLimitOrderAsync), () => Place(order, stop: false));
    }

    public Task<OrderAck> PlaceStopLimitOrderAsync(OrderRequest order, CancellationToken ct)
    {
        OrderPriceGuard.Check(order);
        return Run(nameof(PlaceStopLimitOrderAsync), () => Place(order, stop: true));
    }

    public Task<OrderAck> CancelOrderAsync(string clientOrderId, string symbol, CancellationToken ct) => Run(nameof(CancelOrderAsync), () =>
    {
        Cancelled.Add(clientOrderId);
        if (!_orders.TryGetValue(clientOrderId, out var e)) return new OrderAck(clientOrderId, null, OrderState.Rejected, 0m, null, "ordine non trovato");
        if (e.Ack.State is OrderState.Open or OrderState.PartiallyFilled) e.Ack = e.Ack with { State = OrderState.Cancelled };
        return e.Ack;
    });

    public Task<IReadOnlyList<OrderAck>> GetOpenOrdersAsync(string? symbol, CancellationToken ct) =>
        Run<IReadOnlyList<OrderAck>>(nameof(GetOpenOrdersAsync), () => _orderIds.Select(id => _orders[id])
            .Where(e => e.Ack.State is OrderState.Open or OrderState.PartiallyFilled && (symbol is null || e.Request.Symbol == symbol))
            .Select(e => e.Ack).ToList());

    public Task<IReadOnlyList<Fill>> GetFillsSinceAsync(string? symbol, DateTimeOffset since, CancellationToken ct) =>
        Run<IReadOnlyList<Fill>>(nameof(GetFillsSinceAsync), () => _fills.Where(f => f.Time >= since && (symbol is null || f.Symbol == symbol))
            .OrderBy(f => f.Time).Take(FillsPageSize ?? int.MaxValue).ToList());

    public Task<OrderAck?> FindOrderAsync(string clientOrderId, string symbol, CancellationToken ct) =>
        Run<OrderAck?>(nameof(FindOrderAsync), () => _orders.TryGetValue(clientOrderId, out var e) ? e.Ack : null);

    OrderAck Place(OrderRequest order, bool stop)
    {
        Placed.Add(order);
        if (_orders.TryGetValue(order.ClientOrderId, out var known)) return known.Ack;
        if (stop && (!Capabilities.StopLimit || order.StopPrice is null))                 // as both adapters
            return new OrderAck(order.ClientOrderId, null, OrderState.Rejected, 0m, null, $"stop-limit non supportato da {ExchangeId}");
        var e = new Entry { Request = order, Ack = new OrderAck(order.ClientOrderId, "fake-" + order.ClientOrderId, OrderState.Open, 0m, null) };
        _orders[order.ClientOrderId] = e;
        _orderIds.Add(order.ClientOrderId);
        return e.Ack;
    }

    Quote QuoteOf(string symbol) =>
        _quotes.TryGetValue(symbol, out var q) ? q : throw new ExchangeException("nessuna quotazione", transient: true);

    void Add(string asset, decimal delta) => Balances[asset] = Balances.GetValueOrDefault(asset) + delta;

    // Runs one operation under the lock; scripted failures and errors come back as faulted tasks, like a real async client.
    Task<T> Run<T>(string operation, Func<T> body)
    {
        try
        {
            lock (_gate)
            {
                if (FailAlways is { } always) throw always;
                if (_failNext.TryGetValue(operation, out var q) && q.Count > 0) throw q.Dequeue();
                return Task.FromResult(body());
            }
        }
        catch (Exception ex) { return Task.FromException<T>(ex); }
    }
}
