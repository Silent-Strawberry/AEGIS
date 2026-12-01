using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Tax;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;

namespace BotMercati.Engine.Bot;

/// <summary>Final review F20: an expired suggestion confirmed too late (more than 7 days after its validity).</summary>
public sealed class SuggestionExpiredException(string message) : InvalidOperationException(message);

/// <summary>
/// Final review F19–F22: the stock portfolio as purchase lots. A sale costs what the regime's method says (LIFO for a
/// non-fund in Dichiarativo, weighted average otherwise), executed suggestions can be corrected, and a holding can be
/// edited, removed or sold by hand. Every write runs in one transaction (F2) under the advisor gate.
/// </summary>
public sealed partial class StockAdvisor
{
    static readonly TimeSpan ExpiredConfirmWindow = TimeSpan.FromDays(7);
    internal const string ExpiredTooLongMessage = "Ordine scaduto da più di 7 giorni: registra la vendita dalla posizione";

    /// <summary>
    /// What a suggestion's sale took (kv <c>stock.sale:{id}</c>), so a correction can put it back. Final review residual R5: the lots
    /// before and after the sale, in order, so the correction restores exactly the lots the sale found.
    /// </summary>
    internal sealed record SaleRecord(List<StockLot> Consumed, StockPositionRecord Before, List<StockLot>? LotsBefore = null, List<StockLot>? LotsAfter = null);

    /// <summary>The same lots in the same order (the ids are renumbered at every write, so they are not compared).</summary>
    static bool SameLots(IReadOnlyList<StockLot> a, IReadOnlyList<StockLot> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Date == p.Second.Date && p.First.Quantity == p.Second.Quantity && p.First.CostEur == p.Second.CostEur
            && p.First.Source == p.Second.Source && p.First.SuggestionId == p.Second.SuggestionId);

    static DateTimeOffset At(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    static decimal AverageOf(IReadOnlyCollection<StockLot> lots, decimal fallback)
    {
        var q = lots.Sum(l => l.Quantity);
        return q > 0 ? lots.Sum(l => l.CostEur) / q : fallback;
    }

    /// <summary>
    /// The position's lots in (date, id) order. A holding older than its lots (seeded before migration 2, or edited by hand) gets
    /// the missing quantity as one lot at <c>OpenedOn</c>; lots that hold more than the position are replaced by one lot.
    /// </summary>
    internal List<StockLot> LotsOf(StockPositionRecord pos)
    {
        var lots = _repo.StockLots.ForSymbol(pos.Symbol).Where(l => l.Quantity > 0).ToList();
        var held = lots.Sum(l => l.Quantity);
        if (held == pos.Quantity) return lots;
        var totalCost = pos.Quantity * pos.AverageCostEur;
        if (held > pos.Quantity) return [new StockLot(0, pos.Symbol, pos.OpenedOn, pos.Quantity, totalCost, pos.Source, null)];
        var missing = pos.Quantity - held;
        var cost = totalCost - lots.Sum(l => l.CostEur);
        if (cost < 0m) cost = missing * pos.AverageCostEur;
        lots.Add(new StockLot(0, pos.Symbol, pos.OpenedOn, missing, cost, pos.Source, null));
        return lots.OrderBy(l => l.Date).ThenBy(l => l.Id).ToList();
    }

    /// <summary>
    /// Sells <paramref name="quantity"/> from <paramref name="lots"/> by <paramref name="method"/> (the ledger replays them in (date, id)
    /// order, ruling P28). LIFO takes the newest lots first; the weighted average takes the same fraction of every lot, so the average
    /// of what is left does not move. Returns the cost, what is left and what was taken.
    /// </summary>
    internal static (decimal Cost, List<StockLot> Remaining, List<StockLot> Consumed) SellLots(IReadOnlyList<StockLot> lots, decimal quantity, CostMethod method, DateOnly date)
    {
        var ordered = lots.Where(l => l.Quantity > 0).OrderBy(l => l.Date).ThenBy(l => l.Id).ToList();
        var ledger = CostLedgerFactory.Create(method);
        foreach (var l in ordered) ledger.Buy(At(l.Date), l.Quantity, l.CostEur);
        var cost = ledger.Sell(At(date), quantity);
        var remaining = new List<StockLot>();
        var consumed = new List<StockLot>();
        if (method == CostMethod.Lifo)
        {
            var left = quantity;
            for (var i = ordered.Count - 1; i >= 0; i--)
            {
                var l = ordered[i];
                if (left <= 0m) { remaining.Insert(0, l); continue; }
                if (l.Quantity <= left) { consumed.Insert(0, l); left -= l.Quantity; continue; }
                var part = l.CostEur * left / l.Quantity;
                consumed.Insert(0, l with { Quantity = left, CostEur = part });
                remaining.Insert(0, l with { Quantity = l.Quantity - left, CostEur = l.CostEur - part });
                left = 0m;
            }
            return (cost, remaining, consumed);
        }
        var total = ordered.Sum(l => l.Quantity);
        var keepQty = total - quantity;
        var keepCost = ordered.Sum(l => l.CostEur) - cost;
        var factor = keepQty / total;
        foreach (var l in ordered) remaining.Add(l with { Quantity = l.Quantity * factor, CostEur = l.CostEur * factor });
        if (remaining.Count > 0)                                                   // decimal division: the last lot takes the rounding
            remaining[^1] = remaining[^1] with
            {
                Quantity = remaining[^1].Quantity + keepQty - remaining.Sum(l => l.Quantity),
                CostEur = remaining[^1].CostEur + keepCost - remaining.Sum(l => l.CostEur),
            };
        for (var i = 0; i < ordered.Count; i++)
            consumed.Add(ordered[i] with { Quantity = ordered[i].Quantity - remaining[i].Quantity, CostEur = ordered[i].CostEur - remaining[i].CostEur });
        return (cost, remaining.Where(l => l.Quantity > 0).ToList(), consumed.Where(l => l.Quantity > 0).ToList());
    }

    /// <summary>A buy (suggestion executed): the position and its lot. Caller holds the transaction.</summary>
    void ApplyBuy(AppConfig cfg, Instrument inst, string symbol, StockPositionRecord? pos, decimal quantity, decimal price, decimal fx, decimal feesEur, DateOnly date, StockSuggestion s)
    {
        var lotCost = quantity * price * fx + feesEur;
        if (pos is null)
            _repo.StockPositions.Upsert(new StockPositionRecord(0, symbol, inst.Currency, quantity, price, lotCost / quantity, true, "suggestion", date,
                price, s.BrokerStopPrice is { } bs ? price - bs : 0m, 0, cfg.Stocks.Strategy.Kind.ToLowerInvariant()));
        else
        {
            _repo.StockLots.ReplaceForSymbol(symbol, LotsOf(pos));
            var total = pos.Quantity + quantity;
            _repo.StockPositions.Upsert(pos with
            {
                Quantity = total,
                AverageCostEur = (pos.Quantity * pos.AverageCostEur + lotCost) / total,
                AverageEntryPrice = (pos.Quantity * pos.AverageEntryPrice + quantity * price) / total,
                HighestPriceSinceEntry = Math.Max(pos.HighestPriceSinceEntry, price),
            });
            _repo.Kv.Delete($"stock.review:{pos.Id}");                                              // the −20 %/−35 % levels apply to the new average
        }
        _repo.StockLots.Add(new StockLot(0, symbol, date, quantity, lotCost, "suggestion", s.Id));
    }

    /// <summary>A sale (suggestion, manual sale, correction): the realization, the lots and the position. Caller holds the transaction.</summary>
    void ApplySale(AppConfig cfg, StockPositionRecord pos, decimal quantity, decimal proceedsEur, decimal feesEur, DateOnly date, long? suggestionId, bool takeProfit)
    {
        var symbol = pos.Symbol;
        var category = CategoryFor(cfg, symbol, RomeDate(_clock.UtcNow));
        var lotsBefore = LotsOf(pos);
        var (cost, remaining, consumed) = SellLots(lotsBefore, quantity, CostLedgerFactory.MethodFor(cfg.Stocks.Regime, category), date);
        _repo.Tax.AddRealization(MarketKind.Stock, false, new Realization(symbol, category, date, proceedsEur, cost, feesEur), suggestionId,
            managed: suggestionId is not null || pos.ManagedByBot);
        if (pos.Quantity - quantity <= 0m)                                                           // ruling P42
        {
            _repo.StockPositions.Delete(pos.Id);
            _repo.StockLots.DeleteForSymbol(symbol);
            _repo.Kv.Delete($"stock.review:{pos.Id}");
        }
        else
        {
            _repo.StockLots.ReplaceForSymbol(symbol, remaining);
            _repo.StockPositions.Upsert(pos with
            {
                Quantity = pos.Quantity - quantity,
                AverageCostEur = AverageOf(remaining, pos.AverageCostEur),
                TakeProfitStepsDone = takeProfit ? pos.TakeProfitStepsDone + 1 : pos.TakeProfitStepsDone,
            });
        }
        if (suggestionId is { } sid)
            _repo.Kv.SetJson($"stock.sale:{sid}", new SaleRecord(consumed, pos, lotsBefore, pos.Quantity - quantity <= 0m ? [] : remaining));
    }

    async Task<decimal> FxForAsync(Instrument inst, DateOnly date, CancellationToken ct)
    {
        try { return await _fx.EurPerUnitAsync(inst.Currency, date, ct).ConfigureAwait(false); }   // ruling P22: before any write
        catch (InvalidOperationException e) { throw new ArgumentException(e.Message, e); }
    }

    // ---- F21: correcting an executed suggestion ----

    /// <summary>
    /// Final review F21 (spec 17.6 "correggibile poi in UI"): undoes what the execution wrote and applies the corrected values, in one
    /// transaction. A buy: its lot (refused once a later sale took part of it), the position's quantity and averages. A sell: its
    /// realization and the lots it took (then the corrected sale is applied to today's lots).
    /// </summary>
    public async Task<StockSuggestion> CorrectAsync(long id, decimal price, decimal quantity, decimal feesEur, DateTimeOffset at, CancellationToken ct)
    {
        if (price <= 0 || quantity <= 0 || feesEur < 0) throw new ArgumentException("prezzo e quantità devono essere positivi e le commissioni non negative");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var s = _repo.Suggestions.Get(id) ?? throw new KeyNotFoundException($"ordine suggerito {id} non trovato");
            if (s.State != SuggestionState.Executed || s.ExecutedQuantity is not { } oldQty || s.ExecutedPrice is not { } oldPrice)
                throw new InvalidOperationException("ordine suggerito non eseguito");
            var inst = InstrumentResolver.For(s.Symbol);
            var symbol = s.Symbol.ToUpperInvariant();
            var date = MarketCalendar.LocalDate(inst.Venue, at);
            var fx = await FxForAsync(inst, date, ct).ConfigureAwait(false);
            var cfg = _config();
            _repo.Db.InTransaction(() =>
            {
                var pos = _repo.StockPositions.GetBySymbol(symbol);
                if (s.Side == OrderSide.Buy) CorrectBuy(pos, s, oldQty, oldPrice, quantity, price, fx, feesEur, date);
                else CorrectSale(cfg, pos, s, oldQty, quantity, price, fx, feesEur, date);
                if (!_repo.Suggestions.UpdateState(id, SuggestionState.Executed, SuggestionState.Executed, price, quantity, feesEur, at))
                    throw new InvalidOperationException("ordine suggerito non eseguito");
            });
            _journal.Write("manual",
                $"Ordine {id} corretto: {BotText.Side(s.Side)} {BotText.Num(quantity)} {s.Symbol} a {BotText.Num(price)} (commissioni {BotText.Num(feesEur)} €), prima {BotText.Num(oldQty)} a {BotText.Num(oldPrice)}",
                MarketKind.Stock, s.Symbol, new { id, price, quantity, feesEur, previousPrice = oldPrice, previousQuantity = oldQty });
            var saved = _repo.Suggestions.Get(id)!;
            Changed(saved);
            return saved;
        }
        finally { _gate.Release(); }
    }

    void CorrectBuy(StockPositionRecord? pos, StockSuggestion s, decimal oldQty, decimal oldPrice, decimal quantity, decimal price, decimal fx, decimal feesEur, DateOnly date)
    {
        var lots = pos is null ? [] : LotsOf(pos);
        var lot = lots.FirstOrDefault(l => l.SuggestionId == s.Id);
        if (pos is null || lot is null || lot.Quantity != oldQty)
            throw new ArgumentException("dopo questo acquisto ci sono state vendite: correggi la posizione con Modifica");
        var total = pos.Quantity - oldQty + quantity;
        if (total <= 0m) throw new ArgumentException("la correzione renderebbe una vendita successiva superiore alla posizione");
        var fixedLots = lots.Select(l => l.SuggestionId == s.Id ? l with { Date = date, Quantity = quantity, CostEur = quantity * price * fx + feesEur } : l)
            .OrderBy(l => l.Date).ThenBy(l => l.Id).ToList();
        _repo.StockLots.ReplaceForSymbol(pos.Symbol, fixedLots);
        _repo.StockPositions.Upsert(pos with
        {
            Quantity = total,
            AverageCostEur = AverageOf(fixedLots, pos.AverageCostEur),
            AverageEntryPrice = (pos.Quantity * pos.AverageEntryPrice - oldQty * oldPrice + quantity * price) / total,
        });
        _repo.Kv.Delete($"stock.review:{pos.Id}");
    }

    void CorrectSale(AppConfig cfg, StockPositionRecord? pos, StockSuggestion s, decimal oldQty, decimal quantity, decimal price, decimal fx, decimal feesEur, DateOnly date)
    {
        var record = _repo.Kv.GetJson<SaleRecord>($"stock.sale:{s.Id}")
            ?? throw new ArgumentException("dati della vendita non disponibili: correggi la posizione con Modifica e Registra vendita");
        // undo (final review residual R5): the lots exactly as the sale found them, in their order, so the corrected sale takes the same
        // lots; refused once the lots changed after the sale (a later buy or sale)
        var current = pos is null ? new List<StockLot>() : LotsOf(pos);
        if (record.LotsBefore is not { } lotsBefore || record.LotsAfter is not { } lotsAfter || !SameLots(current, lotsAfter))
            throw new ArgumentException("dopo questa vendita la posizione è cambiata: correggi la posizione con Modifica e Registra vendita");
        var lots = lotsBefore.ToList();
        var restoredQty = (pos?.Quantity ?? 0m) + oldQty;
        if (quantity > restoredQty) throw new ArgumentException("la quantità venduta supera la posizione");
        if (_repo.Tax.RealizationIdForSuggestion(s.Id) is { } rid) _repo.Tax.DeleteRealization(rid);
        var basis = pos ?? record.Before;
        var restored = basis with
        {
            Quantity = restoredQty,
            AverageCostEur = AverageOf(lots, basis.AverageCostEur),
            TakeProfitStepsDone = pos is not null && s.Purpose == OrderPurpose.TakeProfit ? Math.Max(0, pos.TakeProfitStepsDone - 1) : basis.TakeProfitStepsDone,
        };
        var restoredId = _repo.StockPositions.Upsert(restored);
        _repo.StockLots.ReplaceForSymbol(restored.Symbol, lots);
        ApplySale(cfg, restored with { Id = restoredId }, quantity, quantity * price * fx, feesEur, date, s.Id, s.Purpose == OrderPurpose.TakeProfit);
    }

    // ---- F22: editing the portfolio ----

    /// <summary>Removes a holding, its lots and its review state. False when it does not exist.</summary>
    public async Task<bool> DeleteHoldingAsync(long id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_repo.StockPositions.Get(id) is not { } pos) return false;
            _repo.Db.InTransaction(() =>
            {
                _repo.StockPositions.Delete(pos.Id);
                _repo.StockLots.DeleteForSymbol(pos.Symbol);
                _repo.Kv.Delete($"stock.review:{pos.Id}");
            });
            _journal.Write("manual", $"Posizione rimossa: {BotText.Num(pos.Quantity)} {pos.Symbol}", MarketKind.Stock, pos.Symbol, new { id, quantity = pos.Quantity });
            await ShiftHaltReferencesAsync(pos, null, ct).ConfigureAwait(false);                       // final review residual R6
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Sets quantity, average cost (EUR) and opening date; the lots become one lot at the new values. Refused while a suggestion for the
    /// symbol waits for an answer. Null when the holding does not exist.
    /// </summary>
    public async Task<StockPositionRecord?> EditHoldingAsync(long id, decimal? quantity, decimal? averageCostEur, DateOnly? openedOn, CancellationToken ct)
    {
        if (quantity is <= 0m || averageCostEur is < 0m) throw new ArgumentException("quantità positiva e costo medio non negativo");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_repo.StockPositions.Get(id) is not { } pos) return null;
            if (_repo.Suggestions.List(SuggestionState.Pending, 1000).Any(s => string.Equals(s.Symbol, pos.Symbol, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"C'è un ordine suggerito in attesa su {pos.Symbol}: confermalo o ignoralo prima di modificare la posizione.");
            var inst = InstrumentResolver.For(pos.Symbol);
            var q = quantity ?? pos.Quantity;
            var c = averageCostEur ?? pos.AverageCostEur;
            var d = openedOn ?? pos.OpenedOn;
            var entry = pos.AverageEntryPrice;
            if (averageCostEur is { } cost && cost != pos.AverageCostEur)
                entry = cost / await FxForAsync(inst, MarketCalendar.LocalDate(inst.Venue, _clock.UtcNow), ct).ConfigureAwait(false);
            var updated = pos with { Quantity = q, AverageCostEur = c, OpenedOn = d, AverageEntryPrice = entry };
            _repo.Db.InTransaction(() =>
            {
                _repo.StockPositions.Upsert(updated);
                _repo.StockLots.ReplaceForSymbol(pos.Symbol, [new StockLot(0, pos.Symbol, d, q, q * c, pos.Source, null)]);
                _repo.Kv.Delete($"stock.review:{pos.Id}");
            });
            _journal.Write("manual", $"Posizione modificata: {pos.Symbol} {BotText.Num(q)} a {BotText.Num(c)} € (prima {BotText.Num(pos.Quantity)} a {BotText.Num(pos.AverageCostEur)} €)",
                MarketKind.Stock, pos.Symbol, new { id, quantity = q, averageCostEur = c, openedOn = d });
            await ShiftHaltReferencesAsync(pos, updated, ct).ConfigureAwait(false);                    // final review residual R6
            return updated;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// A sale made at the broker outside the suggestions (a monitored holding, an expired suggestion): books the realization with the FX
    /// of its date (P22), reduces the lots and the position, deletes it at 0. Returns the position left, or null when sold out.
    /// </summary>
    public async Task<StockPositionRecord?> RecordSaleAsync(long id, decimal quantity, decimal price, decimal feesEur, DateOnly date, CancellationToken ct)
    {
        if (price <= 0 || quantity <= 0 || feesEur < 0) throw new ArgumentException("prezzo e quantità devono essere positivi e le commissioni non negative");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pos = _repo.StockPositions.Get(id) ?? throw new KeyNotFoundException($"posizione {id} non trovata");
            if (quantity > pos.Quantity) throw new ArgumentException("la quantità venduta supera la posizione");
            var inst = InstrumentResolver.For(pos.Symbol);
            if (date > MarketCalendar.LocalDate(inst.Venue, _clock.UtcNow)) throw new ArgumentException("la data della vendita è nel futuro");
            var fx = await FxForAsync(inst, date, ct).ConfigureAwait(false);
            var cfg = _config();
            _repo.Db.InTransaction(() => ApplySale(cfg, pos, quantity, quantity * price * fx, feesEur, date, null, false));
            _journal.Write("manual", $"Vendita registrata: {BotText.Num(quantity)} {pos.Symbol} a {BotText.Num(price)} (commissioni {BotText.Num(feesEur)} €)",
                MarketKind.Stock, pos.Symbol, new { id, quantity, price, feesEur, date });
            return _repo.StockPositions.Get(id);
        }
        finally { _gate.Release(); }
    }
}
