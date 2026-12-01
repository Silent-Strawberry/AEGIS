using BotMercati.Core.Model;
using BotMercati.Engine.Data;
using BotMercati.Engine.Market;

namespace BotMercati.Tests.Engine;

public sealed class ScriptedStockData : IStockData
{
    readonly Dictionary<string, Quote> _q = new(); readonly Dictionary<string, IReadOnlyList<Candle>> _d = new();
    public int DailyCalls;
    /// <summary>The <c>from</c> of the last daily request (final review M3); the candles before it are not returned.</summary>
    public DateOnly? LastFrom;
    /// <summary>Awaited at the start of <see cref="GetDailyAsync"/> (tests of API edits racing a cycle).</summary>
    public Func<Task>? BeforeDaily;
    public void SetQuote(Quote q) => _q[q.Symbol] = q;
    public void SetDaily(string symbol, IReadOnlyList<Candle> daily) => _d[symbol] = daily;
    public Task<Quote?> GetQuoteAsync(string symbol, CancellationToken ct) => Task.FromResult(_q.TryGetValue(symbol, out var q) ? q : null);
    public async Task<IReadOnlyList<Candle>> GetDailyAsync(string symbol, DateOnly from, CancellationToken ct)
    {
        if (BeforeDaily is { } before) await before();
        DailyCalls++;
        LastFrom = from;
        return _d.TryGetValue(symbol, out var d) ? d.Where(c => DateOnly.FromDateTime(c.Time.UtcDateTime) >= from).ToList() : Array.Empty<Candle>();
    }
}
public sealed class FixedFxRates : IFxRates
{
    public bool Missing;
    public Task<decimal> EurPerUnitAsync(string currency, DateOnly date, CancellationToken ct) =>
        Missing && currency != "EUR" ? throw new InvalidOperationException($"Cambio BCE non disponibile per {currency}") : Task.FromResult(currency == "EUR" ? 1m : 0.92m);
}
public static class StockSamples
{
    public static readonly DateTimeOffset Created = new(2026, 12, 1, 8, 20, 0, TimeSpan.Zero);                      // 09:20 Rome
    public static StockPositionRecord Pos(string symbol, decimal qty, decimal avgEur, bool managed) =>
        new(0, symbol, "EUR", qty, avgEur, avgEur, managed, "manual", new DateOnly(2026, 11, 2), avgEur, 0m, 0, "trend");
    public static StockSuggestion Sugg(string symbol, OrderSide side, decimal qty, decimal limit) =>
        new(0, "test-" + Guid.NewGuid().ToString("N"), Created, symbol, side, qty, limit, null, new DateTimeOffset(2026, 12, 1, 16, 30, 0, TimeSpan.Zero),
            side == OrderSide.Buy ? OrderPurpose.Entry : OrderPurpose.Rebalance, "test", 0m, 2.95m, Created);
}
