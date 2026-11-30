using BotMercati.Core.Model;
using BotMercati.Core.Time;

namespace BotMercati.Core.Paper;

/// <summary>In-memory simulated exchange (SIMULAZIONE). Thread-safe: every public member takes one lock.</summary>
public sealed class PaperExchange
{
    private sealed class Entry
    {
        public required OrderRequest Request;
        public OrderState State;
        public bool Triggered;
        public decimal FilledQuantity;
        public decimal? AveragePrice;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, decimal> _balances = new();
    private readonly Dictionary<string, Entry> _orders = new();
    private readonly List<string> _order = new();          // placement order
    private readonly List<Fill> _fills = new();
    private readonly decimal _feeRate;
    private readonly IClock _clock;

    public PaperExchange(decimal initialEur, decimal feeRate, IClock clock)
    {
        _balances["EUR"] = initialEur;
        _feeRate = feeRate;
        _clock = clock;
    }

    public static PaperExchange Restore(IReadOnlyDictionary<string, decimal> balances, IEnumerable<OrderRequest> openOrders, decimal feeRate, IClock clock)
    {
        var ex = new PaperExchange(0m, feeRate, clock);
        ex._balances.Clear();
        foreach (var (k, v) in balances) ex._balances[k] = v;
        if (!ex._balances.ContainsKey("EUR")) ex._balances["EUR"] = 0m;
        foreach (var o in openOrders)
        {
            if (ex._orders.ContainsKey(o.ClientOrderId)) continue;
            ex._orders[o.ClientOrderId] = new Entry { Request = o, State = OrderState.Open };
            ex._order.Add(o.ClientOrderId);
        }
        return ex;
    }

    public OrderAck Place(OrderRequest order)
    {
        lock (_gate)
        {
            if (_orders.TryGetValue(order.ClientOrderId, out var known)) return AckOf(known);
            var id = order.ClientOrderId;
            if (!order.Symbol.EndsWith("/EUR", StringComparison.Ordinal) || order.Symbol.Length <= 4)
                return Reject(id, "solo coppie in EUR");
            if (order.Quantity <= 0 || order.LimitPrice <= 0)
                return Reject(id, "quantità o prezzo non validi");
            if (order.StopPrice != null && order.Side == OrderSide.Buy)
                return Reject(id, "stop-limit solo in vendita");
            if (order.Side == OrderSide.Buy)
            {
                if (Balance("EUR") < order.Quantity * order.LimitPrice * (1 + _feeRate)) return Reject(id, "saldo insufficiente");
            }
            else if (Balance(BaseOf(order.Symbol)) < order.Quantity) return Reject(id, "saldo insufficiente");

            var e = new Entry { Request = order, State = OrderState.Open };
            _orders[id] = e;
            _order.Add(id);
            return AckOf(e);
        }
    }

    public OrderAck Cancel(string clientOrderId)
    {
        lock (_gate)
        {
            if (!_orders.TryGetValue(clientOrderId, out var e))
                return new OrderAck(clientOrderId, null, OrderState.Rejected, 0m, null, "ordine non trovato");
            if (e.State == OrderState.Open) e.State = OrderState.Cancelled;
            return AckOf(e);
        }
    }

    public void OnQuote(Quote quote)
    {
        lock (_gate)
        {
            foreach (var id in _order)
            {
                var e = _orders[id];
                if (e.State != OrderState.Open || e.Request.Symbol != quote.Symbol) continue;
                var r = e.Request;
                if (r.StopPrice is { } stop && !e.Triggered)
                {
                    if (quote.Last <= stop) e.Triggered = true; else continue;
                }
                decimal price;
                if (r.Side == OrderSide.Buy) { if (quote.Ask > r.LimitPrice) continue; price = Math.Min(r.LimitPrice, quote.Ask); }
                else { if (quote.Bid < r.LimitPrice) continue; price = Math.Max(r.LimitPrice, quote.Bid); }

                var notional = r.Quantity * price;
                var fee = _feeRate * notional;
                var baseAsset = BaseOf(r.Symbol);
                if (r.Side == OrderSide.Buy)
                {
                    if (Balance("EUR") < notional + fee) { e.State = OrderState.Rejected; continue; }
                    _balances["EUR"] = Balance("EUR") - notional - fee;
                    _balances[baseAsset] = Balance(baseAsset) + r.Quantity;
                }
                else
                {
                    if (Balance(baseAsset) < r.Quantity) { e.State = OrderState.Rejected; continue; }
                    _balances[baseAsset] = Balance(baseAsset) - r.Quantity;
                    _balances["EUR"] = Balance("EUR") + notional - fee;
                }
                _fills.Add(new Fill(r.ClientOrderId, r.Symbol, r.Side, r.Quantity, price, fee, "EUR", _clock.UtcNow));
                e.State = OrderState.Filled;
                e.FilledQuantity = r.Quantity;
                e.AveragePrice = price;
            }
        }
    }

    public IReadOnlyList<Fill> DrainFills()
    {
        lock (_gate) { var copy = _fills.ToList(); _fills.Clear(); return copy; }
    }

    public IReadOnlyDictionary<string, decimal> Balances
    {
        get { lock (_gate) return new Dictionary<string, decimal>(_balances); }
    }

    public IReadOnlyList<OrderRequest> OpenOrders
    {
        get { lock (_gate) return _order.Select(i => _orders[i]).Where(e => e.State == OrderState.Open).Select(e => e.Request).ToList(); }
    }

    private decimal Balance(string asset) => _balances.TryGetValue(asset, out var v) ? v : 0m;
    private static string BaseOf(string symbol) => symbol[..symbol.IndexOf('/')];
    private static OrderAck Reject(string id, string error) => new(id, null, OrderState.Rejected, 0m, null, error);
    private static OrderAck AckOf(Entry e) =>
        new(e.Request.ClientOrderId, "paper-" + e.Request.ClientOrderId, e.State, e.FilledQuantity, e.AveragePrice);
}
