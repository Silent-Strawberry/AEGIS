using System.Globalization;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using BotMercati.Core.Text;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;

namespace BotMercati.Engine.Bot;

/// <summary>
/// Final review F23 (spec 17.1): the daily-loss and drawdown halts for the stock budget. Equity = budget + realized results of the
/// bot's sales + unrealized results of the managed positions; peak and day start in kv <c>bot.peak:stocks</c> and
/// <c>bot.daystart:stocks:{Rome date}</c>. A halt stops new buy suggestions; sales keep being suggested.
/// </summary>
public sealed partial class StockAdvisor
{
    const string StocksAcct = "stocks", HaltedKey = "stocks.halted", HaltReasonKey = "stocks.halt_reason";

    (decimal? Equity, decimal? Peak, decimal? DayStart) _risk;

    public bool StocksHalted => _repo.Kv.Get(HaltedKey) == "1";
    public string? StocksHaltReason => StocksHalted ? _repo.Kv.Get(HaltReasonKey) : null;

    /// <summary>The stock equity; Complete is false when a managed position has no fresh quote or no FX rate (it is then valued at cost).</summary>
    async Task<(decimal Equity, bool Complete)> StockEquityAsync(AppConfig cfg, DateTimeOffset now, CancellationToken ct)
    {
        var equity = cfg.Stocks.BudgetEur + _repo.Tax.ManagedStockRealizedEur();
        var complete = true;
        foreach (var p in _repo.StockPositions.All().Where(p => p.ManagedByBot))
        {
            if (await ContributionAsync(p, now, ct).ConfigureAwait(false) is { } c) equity += c;
            else complete = false;
        }
        return (equity, complete);
    }

    /// <summary>A managed position's unrealized result in EUR at the fresh quote and FX (0 when not managed); null when not known.</summary>
    async Task<decimal?> ContributionAsync(StockPositionRecord? p, DateTimeOffset now, CancellationToken ct)
    {
        if (p is not { ManagedByBot: true } || p.Quantity <= 0m) return 0m;
        var point = _hub.GetQuote(p.Symbol);
        if (point.Stale || point.Value is not { Last: > 0 } q) return null;
        decimal fx;
        try { fx = await _fx.EurPerUnitAsync(p.Currency, MarketCalendar.LocalDate(InstrumentResolver.For(p.Symbol).Venue, now), ct).ConfigureAwait(false); }
        catch (InvalidOperationException) { return null; }
        return p.Quantity * q.Last * fx - p.Quantity * p.AverageCostEur;
    }

    /// <summary>
    /// Final review residual R6 (the F8 rule): a managed holding handed over, edited or removed by hand is a deposit or a withdrawal, not
    /// a trading result. The halt references move by the change of its contribution at the current fresh quote and FX. Residual 2: a
    /// holding that cannot be valued counts at its unit cost (contribution 0, as crypto's HandOverPrice fallback), said in one journal
    /// line; and the shift ignores the request's cancellation, since the portfolio change is already committed. Caller holds the gate.
    /// </summary>
    async Task ShiftHaltReferencesAsync(StockPositionRecord? before, StockPositionRecord? after)
    {
        var now = _clock.UtcNow;
        var day = RomeDate(now);
        var b = await ContributionAsync(before, now, CancellationToken.None).ConfigureAwait(false);
        var a = await ContributionAsync(after, now, CancellationToken.None).ConfigureAwait(false);
        if (b is null || a is null)
        {
            var symbol = after?.Symbol ?? before?.Symbol;
            _journal.Write("config", $"Azioni: {symbol} senza prezzo aggiornato o cambio: valutata al costo per i limiti di perdita", MarketKind.Stock, symbol);
        }
        var delta = (a ?? 0m) - (b ?? 0m);
        if (HaltReferences.Shift(_repo.Kv, StocksAcct, day, delta))
            _journal.Write("config", $"Azioni: riferimenti dei limiti di perdita spostati come un versamento o un prelievo: {ItalianNumber.FormatEur(delta)}",
                MarketKind.Stock, after?.Symbol ?? before?.Symbol, new { deltaEur = delta });
    }

    /// <summary>Once per stock cycle, only on fresh prices for every managed position.</summary>
    async Task CheckStockHaltAsync(AppConfig cfg, DateTimeOffset now, CancellationToken ct)
    {
        _risk = (null, null, null);
        if (cfg.Stocks.BudgetEur <= 0) return;
        var (equity, complete) = await StockEquityAsync(cfg, now, ct).ConfigureAwait(false);
        if (!complete) return;
        var day = RomeDate(now);
        var peakKey = HaltReferences.PeakKey(StocksAcct);
        var dayKey = HaltReferences.DayStartKey(StocksAcct, day);
        var peak = KvDecimal(peakKey);
        var dayStart = KvDecimal(dayKey);
        if (peak is null || equity > peak) { _repo.Kv.Set(peakKey, Inv(equity)); peak = equity; }
        if (dayStart is null) { _repo.Kv.Set(dayKey, Inv(equity)); dayStart = equity; }
        _risk = (equity, peak, dayStart);
        var d = new RiskManager(cfg.Risk).CheckHaltConditions(new RiskContext(cfg.Stocks.BudgetEur, equity, peak.Value, dayStart.Value, 0, 0m,
            new Quote("", 0m, 0m, 0m, now), now, 0, StocksHalted, false));
        if (!d.TriggerHalt || StocksHalted) return;
        _repo.Kv.Set(HaltedKey, "1");
        _repo.Kv.Set(HaltReasonKey, d.Reason ?? "limite di rischio raggiunto");
        _journal.Write("halt", $"Azioni: blocco di rischio: {d.Reason}. Nuovi acquisti non suggeriti; le vendite restano.", MarketKind.Stock, null,
            new { equityEur = equity, dayStartEquityEur = dayStart, peakEquityEur = peak, budgetEur = cfg.Stocks.BudgetEur });
    }

    /// <summary>Clears the stock halt; peak and day start restart from the current equity (or from the next reading when it is not known).</summary>
    public async Task UnhaltAsync(string source, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cfg = _config(); var now = _clock.UtcNow;
            var wasHalted = StocksHalted;
            _repo.Kv.Delete(HaltedKey);
            _repo.Kv.Delete(HaltReasonKey);
            var (equity, complete) = await StockEquityAsync(cfg, now, ct).ConfigureAwait(false);
            if (complete)
            {
                _repo.Kv.Set(HaltReferences.PeakKey(StocksAcct), Inv(equity));
                _repo.Kv.Set(HaltReferences.DayStartKey(StocksAcct, RomeDate(now)), Inv(equity));
            }
            else HaltReferences.Forget(_repo.Kv, StocksAcct, RomeDate(now));
            if (wasHalted)
                _journal.Write("manual", $"Azioni: blocco di rischio rimosso da {source}" + (complete ? $": nuovo riferimento {ItalianNumber.FormatEur(equity)}" : ""),
                    MarketKind.Stock, null, new { source });
        }
        finally { _gate.Release(); }
    }

    decimal? KvDecimal(string key) =>
        decimal.TryParse(_repo.Kv.Get(key), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;

    static string Inv(decimal v) => v.ToString(CultureInfo.InvariantCulture);
}
