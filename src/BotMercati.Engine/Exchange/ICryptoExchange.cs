using BotMercati.Core.Model;

namespace BotMercati.Engine.Exchange;

/// <summary>
/// One crypto exchange, live (<see cref="CcxtExchangeAdapter"/>) or SIMULAZIONE (<see cref="PaperExchangeAdapter"/>).
/// Read methods throw <see cref="ExchangeException"/> (<c>Transient</c> for network, timeout, rate limit).
/// Place/cancel never throw for exchange errors: a definite refusal is <c>Rejected</c> with <c>Error</c>; an unknown
/// outcome is <c>Pending</c> with <c>Error</c> starting "esito incerto" and must be reconciled before any retry.
/// </summary>
public interface ICryptoExchange
{
    string ExchangeId { get; }
    bool IsPaper { get; }
    Task<ExchangeCapabilities> GetCapabilitiesAsync(CancellationToken ct);
    Task<long> GetServerTimeMsAsync(CancellationToken ct);
    Task<Quote> GetQuoteAsync(string symbol, CancellationToken ct);
    Task<OrderBookTop> GetBookAsync(string symbol, CancellationToken ct);
    Task<IReadOnlyList<Candle>> GetDailyCandlesAsync(string symbol, DateTimeOffset since, CancellationToken ct);
    Task<IReadOnlyDictionary<string, decimal>> GetBalancesAsync(CancellationToken ct);
    Task<MarketRules> GetMarketRulesAsync(string symbol, CancellationToken ct);
    Task<OrderAck> PlaceLimitOrderAsync(OrderRequest order, CancellationToken ct);
    Task<OrderAck> PlaceStopLimitOrderAsync(OrderRequest order, CancellationToken ct);
    Task<OrderAck> CancelOrderAsync(string clientOrderId, string symbol, CancellationToken ct);
    Task<IReadOnlyList<OrderAck>> GetOpenOrdersAsync(string? symbol, CancellationToken ct);
    Task<IReadOnlyList<Fill>> GetFillsSinceAsync(string? symbol, DateTimeOffset since, CancellationToken ct);

    /// <summary>
    /// Open AND closed orders (spec 18.2: client ids are unique only among open orders). <c>null</c> = the exchange has
    /// no such order. The live adapter may throw a non-transient <see cref="ExchangeException"/> when it cannot verify (ruling P26).
    /// </summary>
    Task<OrderAck?> FindOrderAsync(string clientOrderId, string symbol, CancellationToken ct);
}

public sealed record ExchangeCapabilities(bool ClientOrderId, bool StopLimit, bool EurPairs, int MaxCandlesPerRequest, bool FetchMyTrades);

public sealed record OrderBookTop(decimal BestBid, decimal BestAsk, decimal BidDepthEurWithin2Pct, decimal AskDepthEurWithin2Pct, DateTimeOffset Time);

public sealed record ExchangeCredentials(string ApiKey, string Secret, string? Passphrase)
{
    // the generated record ToString would print the secrets into logs
    public override string ToString() => "ExchangeCredentials(****)";
}

/// <summary>
/// Final review F24: daily candles an adapter returned after hitting its page cap (the history is cut short). It passes through the
/// paper adapter unchanged, so the backtest loader can warn.
/// </summary>
public sealed class TruncatedCandles(IEnumerable<Candle> candles) : List<Candle>(candles);

public sealed class ExchangeException : Exception
{
    public ExchangeException(string message, bool transient, Exception? inner = null) : base(message, inner) { Transient = transient; }
    public bool Transient { get; }
}

static class OrderPriceGuard
{
    /// <summary>Ruling C04: a limit (or stop) price at or below 0 behaves like a market order in a flash crash; never send it.</summary>
    public static void Check(OrderRequest order)
    {
        if (order.LimitPrice <= 0)
            throw new ArgumentOutOfRangeException(nameof(order), order.LimitPrice, $"prezzo limite non positivo per l'ordine {order.ClientOrderId}");
        if (order.StopPrice is { } stop && stop <= 0)
            throw new ArgumentOutOfRangeException(nameof(order), stop, $"prezzo di stop non positivo per l'ordine {order.ClientOrderId}");
    }
}
