using BotMercati.Core.Model;

namespace BotMercati.Core.Strategies;

public sealed class PacStrategy : IStrategy
{
    private readonly PacParams _p;
    private readonly Func<string, DateTimeOffset?> _lastBuyTime;

    public PacStrategy(PacParams p, Func<string, DateTimeOffset?> lastBuyTime)
    {
        if (p.AmountEur <= 0) throw new ArgumentOutOfRangeException(nameof(p), "AmountEur deve essere > 0");
        if (p.EveryDays < 1) throw new ArgumentOutOfRangeException(nameof(p), "EveryDays deve essere >= 1");
        _p = p;
        _lastBuyTime = lastBuyTime;
        ParamsHash = ParamsHasher.Sha256Hex(p);
    }

    public string Id => "pac";
    public string ParamsHash { get; }

    public Signal Evaluate(MarketSnapshot snapshot, PositionState? position, PortfolioContext portfolio)
    {
        var sym = snapshot.Instrument.Symbol;
        var last = _lastBuyTime(sym);
        // final review F6: calendar UTC dates; the fill always lands a few seconds after the evaluation that placed it
        var due = last is null
            || DateOnly.FromDateTime(snapshot.Now.UtcDateTime).DayNumber - DateOnly.FromDateTime(last.Value.UtcDateTime).DayNumber >= _p.EveryDays;
        if (!due) return new Signal(SignalAction.None, sym, 0m, 0m, OrderPurpose.Pac, "PAC non ancora dovuto");
        if (portfolio.CashEur < _p.AmountEur)
            return new Signal(SignalAction.None, sym, 0m, 0m, OrderPurpose.Pac, "liquidità insufficiente per il PAC");
        return new Signal(SignalAction.Buy, sym, 0m, _p.AmountEur, OrderPurpose.Pac, $"PAC: acquisto periodico di {_p.AmountEur} €");
    }
}
