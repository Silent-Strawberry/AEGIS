using System.Globalization;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Tax;
using BotMercati.Core.Text;
using BotMercati.Core.Time;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;

namespace BotMercati.Engine.Bot;

public sealed record ReconcileReport(int FillsApplied, int OrdersCancelled, int OrdersUpdated, int UnknownRemoteOrders);

/// <summary>What the bot knew when it sent a buy (kv <c>order.meta:{id}</c>); a new position takes it when the buy fills.</summary>
internal sealed record OrderMeta(string StrategyId, decimal StopDistance);

/// <summary>Account rules shared by the reconciler and the bot loop.</summary>
internal static class CryptoAccount
{
    /// <summary>The kv account tag: paper and live never mix.</summary>
    public static string Tag(bool isPaper) => isPaper ? "paper" : "live";

    public static string BaseOf(string symbol) { var i = symbol.IndexOf('/'); return i < 0 ? symbol : symbol[..i]; }

    /// <summary>Fee in EUR: as is when charged in EUR, × price when charged in the base asset, otherwise 0.</summary>
    public static decimal FeeEur(Fill f) =>
        string.Equals(f.FeeCurrency, "EUR", StringComparison.OrdinalIgnoreCase) ? f.Fee
        : string.Equals(f.FeeCurrency, BaseOf(f.Symbol), StringComparison.OrdinalIgnoreCase) ? f.Fee * f.Price
        : 0m;

    static bool FeeInBase(Fill f) => string.Equals(f.FeeCurrency, BaseOf(f.Symbol), StringComparison.OrdinalIgnoreCase);

    /// <summary>Coins a fill adds: a buy whose fee is charged in the base asset credits quantity − fee (fix round 1, B2).</summary>
    public static decimal BoughtQuantity(Fill f) => f.Side == OrderSide.Buy && FeeInBase(f) ? f.Quantity - f.Fee : f.Quantity;

    /// <summary>Cash a fill moves: a buy fee paid in coins is not paid in cash (it is already out of <see cref="BoughtQuantity"/>).</summary>
    public static decimal CashDelta(Fill f) => f.Side == OrderSide.Sell
        ? f.Quantity * f.Price - FeeEur(f)
        : -(f.Quantity * f.Price + (FeeInBase(f) ? 0m : FeeEur(f)));

    public static DateTimeOffset? PaperResetAt(KvRepository kv) =>
        DateTimeOffset.TryParse(kv.Get("paper.reset_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    /// <summary>Where the account's fills start: paper from kv <c>paper.reset_at</c>, live from the beginning.</summary>
    public static DateTimeOffset FillsFrom(KvRepository kv, bool isPaper) => isPaper ? PaperResetAt(kv) ?? DateTimeOffset.MinValue : DateTimeOffset.MinValue;
}

/// <summary>
/// Brings orders, fills and positions in line with the exchange (Review Focus 1): <see cref="ReconcileAsync"/> after a
/// start or a mode switch, <see cref="SyncAsync"/> every cycle. It never cancels an order it could not verify (ruling P26).
/// </summary>
public sealed class Reconciler
{
    static readonly TimeSpan Grace = TimeSpan.FromSeconds(60);       // lets the exchange list an order that was just placed
    const int MaxFillPages = 20;
    const int IncompleteLookupRows = 50;
    static readonly TimeSpan IncompleteLookback = TimeSpan.FromDays(7);
    const string FillTimeRejection = "saldo insufficiente al momento dell'esecuzione";

    readonly Func<BotMode, ICryptoExchange> _exchangeFor;
    readonly Repositories _repo;
    readonly Journal _journal;
    readonly BotState _state;
    readonly Func<AppConfig> _config;
    readonly IClock _clock;
    readonly SemaphoreSlim _sync = new(1, 1);
    readonly object _applyGate = new();
    BotMode? _reconciledMode;

    public Reconciler(Func<BotMode, ICryptoExchange> exchangeFor, Repositories repo, Journal journal, BotState state, Func<AppConfig> config, IClock clock)
    {
        _exchangeFor = exchangeFor; _repo = repo; _journal = journal; _state = state; _config = config; _clock = clock;
    }

    /// <summary>True only while the current mode is the one that was reconciled.</summary>
    public bool Reconciled => _reconciledMode == _state.Mode;

    /// <summary>Final review M10: the next cycle runs a full reconcile (new API keys may belong to another account).</summary>
    public void Invalidate() => _reconciledMode = null;

    public async Task<ReconcileReport> ReconcileAsync(CancellationToken ct)
    {
        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var mode = _state.Mode;
            var isPaper = mode == BotMode.Paper;
            var ex = _exchangeFor(mode);
            var (fills, cancelled, updated) = await SyncCoreAsync(ex, isPaper, ct).ConfigureAwait(false);

            var unknown = 0;
            foreach (var ack in await ex.GetOpenOrdersAsync(null, ct).ConfigureAwait(false))
            {
                if (!ack.ClientOrderId.StartsWith("ext-", StringComparison.Ordinal) && _repo.Orders.GetByClientId(ack.ClientOrderId) is not null) continue;
                unknown++;
                var remoteId = ack.ExchangeOrderId ?? ack.ClientOrderId;
                var key = $"alert.unknown:{remoteId}";
                if (_repo.Kv.Get(key) is not null) continue;
                _repo.Kv.Set(key, _clock.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                _journal.Write("alert", $"Ordine aperto sull'exchange non registrato dal bot ({remoteId}): piazzato a mano o prima di un ripristino del database, il bot non lo gestisce",
                    MarketKind.Crypto, null, new { exchangeOrderId = remoteId, state = ack.State });
            }

            if (!isPaper)
            {
                var balances = await ex.GetBalancesAsync(ct).ConfigureAwait(false);
                foreach (var p in _repo.Positions.All(false))
                {
                    var asset = CryptoAccount.BaseOf(p.Symbol);
                    var have = balances.TryGetValue(asset, out var b) ? b : 0m;
                    if (have < p.Quantity)
                        _journal.Write("alert", $"Saldo {asset} sull'exchange ({BotText.Num(have)}) inferiore alla posizione registrata su {p.Symbol} ({BotText.Num(p.Quantity)}): controlla il conto",
                            MarketKind.Crypto, p.Symbol, new { balance = have, position = p.Quantity });
                }
            }

            _reconciledMode = mode;
            return new ReconcileReport(fills, cancelled, updated, unknown);
        }
        finally { _sync.Release(); }
    }

    /// <summary>Applies new fills and checks open orders; returns the number of fills applied.</summary>
    public async Task<int> SyncAsync(CancellationToken ct)
    {
        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var mode = _state.Mode;
            return (await SyncCoreAsync(_exchangeFor(mode), mode == BotMode.Paper, ct).ConfigureAwait(false)).Fills;
        }
        finally { _sync.Release(); }
    }

    /// <summary>Final review F12: fills and open orders of one account, whatever the current mode (the live account while in SIMULAZIONE).</summary>
    public async Task<int> SyncAccountAsync(bool isPaper, CancellationToken ct)
    {
        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try { return (await SyncCoreAsync(_exchangeFor(isPaper ? BotMode.Paper : BotMode.Live), isPaper, ct).ConfigureAwait(false)).Fills; }
        finally { _sync.Release(); }
    }

    async Task<(int Fills, int Cancelled, int Updated)> SyncCoreAsync(ICryptoExchange ex, bool isPaper, CancellationToken ct)
    {
        var now = _clock.UtcNow;

        // 1. fills, oldest first; pages while a page brings fills not stored yet (the ccxt adapter does not paginate)
        var open = _repo.Orders.GetOpen(isPaper);
        var frontier = _repo.Fills.LatestTime(isPaper);
        var since = (frontier ?? (open.Count > 0 ? open.Min(o => o.CreatedAt) : now)) - TimeSpan.FromMinutes(1);
        // fix round 1 (B1): an order that was already terminal when placed (instant fill) may have fills older than that
        var incomplete = _repo.Orders.GetClosed(isPaper, IncompleteLookupRows)
            .Where(o => o.State is OrderState.Filled or OrderState.PartiallyFilled or OrderState.Cancelled
                        && o.FilledQuantity < o.Request.Quantity && o.CreatedAt >= now - IncompleteLookback)
            .Select(o => o.CreatedAt - TimeSpan.FromMinutes(1)).DefaultIfEmpty(since).Min();
        if (incomplete < since) since = incomplete;
        if (isPaper && CryptoAccount.PaperResetAt(_repo.Kv) is { } reset && reset > since) since = reset;
        var applied = 0;
        var foreign = new List<Fill>();                                    // final review F17: trades the exchange did not tie to a bot order
        for (var page = 0; page < MaxFillPages; page++)
        {
            var fills = (await ex.GetFillsSinceAsync(null, since, ct).ConfigureAwait(false)).OrderBy(f => f.Time).ToList();
            if (fills.Count == 0) break;
            foreign.AddRange(fills.Where(f => f.ClientOrderId.StartsWith("ext-", StringComparison.Ordinal)));
            var unseen = fills.Any(f => !_repo.Fills.Exists(f, isPaper));
            foreach (var f in fills) if (ApplyFill(f, isPaper)) applied++;
            var next = fills[^1].Time.AddMilliseconds(1);
            // a page of known fills ends the sync only once it reaches the newest stored fill (since may start further back)
            var reachedFrontier = frontier is null || fills[^1].Time >= frontier;
            if ((!unseen && reachedFrontier) || next <= since) break;
            since = next;
        }

        // 2. local open orders older than the grace period: the exchange's state, or FindOrderAsync (open and closed, spec 18.2)
        int cancelled = 0, updated = 0;
        var candidates = _repo.Orders.GetOpen(isPaper).Where(o => o.UpdatedAt < now - Grace).ToList();
        if (candidates.Count == 0) return (applied, cancelled, updated);
        var listed = (await ex.GetOpenOrdersAsync(null, ct).ConfigureAwait(false))
            .GroupBy(a => a.ClientOrderId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var o in candidates)
        {
            var id = o.Request.ClientOrderId;
            if (listed.TryGetValue(id, out var ack)) { FillGapAlert(o, ack); if (CopyState(o, ack, now)) updated++; continue; }
            OrderAck? found;
            try { found = await ex.FindOrderAsync(id, o.Request.Symbol, ct).ConfigureAwait(false); }
            catch (ExchangeException e)
            {
                // ruling P26: an order that could not be verified is never marked cancelled
                if (!e.Transient && _repo.Kv.Get($"alert.find:{id}") is null)
                {
                    _repo.Kv.Set($"alert.find:{id}", now.ToString("O", CultureInfo.InvariantCulture));
                    _journal.Write("alert", $"Impossibile verificare l'ordine {id} su {ex.ExchangeId}: {e.Message}. Resta in sospeso finché l'exchange non risponde.",
                        MarketKind.Crypto, o.Request.Symbol, new { clientOrderId = id });
                }
                continue;
            }
            if (found is null)
            {
                // final review F17: an "esito incerto" order (no exchange id) that filled at once may be listed under the exchange's
                // own id only; with unknown trades of its symbol and side since it was sent it stays pending
                if (o.ExchangeOrderId is null && foreign.Any(f => f.Symbol == o.Request.Symbol && f.Side == o.Request.Side && f.Time >= o.CreatedAt))
                {
                    if (_repo.Kv.Get($"alert.extmatch:{id}") is null)
                    {
                        _repo.Kv.Set($"alert.extmatch:{id}", now.ToString("O", CultureInfo.InvariantCulture));
                        _journal.Write("alert", $"L'ordine {id} su {o.Request.Symbol} non risulta sull'exchange, ma dopo il suo invio ci sono esecuzioni non riconosciute dello stesso lato: resta in sospeso, controlla il conto sull'exchange",
                            MarketKind.Crypto, o.Request.Symbol, new { clientOrderId = id });
                    }
                    continue;
                }
                _repo.Orders.Upsert(o with { State = OrderState.Cancelled, UpdatedAt = now });
                _journal.Write("order", $"Ordine {id} non più presente sull'exchange: segnato come annullato", MarketKind.Crypto, o.Request.Symbol, new { clientOrderId = id, isPaper });
                cancelled++;
                continue;
            }
            if (found.State == OrderState.Rejected && found.Error == FillTimeRejection)
                _journal.Write("decision", $"Ordine {o.Request.Purpose} su {o.Request.Symbol} non eseguito dalla simulazione: {FillTimeRejection}",
                    MarketKind.Crypto, o.Request.Symbol, new { clientOrderId = id, isPaper });
            FillGapAlert(o, found);
            if (CopyState(o, found, now)) updated++;
        }
        return (applied, cancelled, updated);
    }

    // fix round 1 (B1): the exchange reports more executed quantity than the fills applied; once per order
    void FillGapAlert(OrderRecord o, OrderAck ack)
    {
        var id = o.Request.ClientOrderId;
        if (ack.FilledQuantity <= o.FilledQuantity || _repo.Kv.Get($"alert.fillgap:{id}") is not null) return;
        _repo.Kv.Set($"alert.fillgap:{id}", _clock.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        _journal.Write("alert", $"L'exchange riporta {BotText.Num(ack.FilledQuantity)} eseguiti per l'ordine {id} su {o.Request.Symbol}, il bot ne ha registrati {BotText.Num(o.FilledQuantity)}: le esecuzioni mancanti verranno importate appena disponibili",
            MarketKind.Crypto, o.Request.Symbol, new { clientOrderId = id, exchangeFilled = ack.FilledQuantity, applied = o.FilledQuantity });
    }

    // Ruling P35: only the exchange's state is copied; FilledQuantity comes from fills alone.
    bool CopyState(OrderRecord o, OrderAck ack, DateTimeOffset now)
    {
        var exchangeOrderId = ack.ExchangeOrderId ?? o.ExchangeOrderId;
        if (ack.State == o.State && exchangeOrderId == o.ExchangeOrderId) return false;
        _repo.Orders.Upsert(o with { State = ack.State, ExchangeOrderId = exchangeOrderId, Error = ack.Error is { } e ? _journal.Scrub(e) : null, UpdatedAt = now });
        return true;
    }

    /// <summary>Applies one fill to the current account (<c>state.IsPaper</c>).</summary>
    public void ApplyFill(Fill fill) => ApplyFill(fill, _state.IsPaper);

    // Ruling P28: cost and tax are computed from the stored state before the fill is persisted; tax by difference of TaxForYear.
    bool ApplyFill(Fill f, bool isPaper)
    {
        lock (_applyGate)
        {
            if (f.ClientOrderId.StartsWith("ext-", StringComparison.Ordinal)) return false;
            var order = _repo.Orders.GetByClientId(f.ClientOrderId);
            if (order is null || order.IsPaper != isPaper || _repo.Fills.Exists(f, isPaper)) return false;
            var cfg = _config();
            var feeEur = CryptoAccount.FeeEur(f);

            Realization? r = null;
            var before = 0m;
            var uncovered = 0m;
            if (f.Side == OrderSide.Sell)
            {
                var ledger = CostLedger(f.Symbol, isPaper, cfg);
                var covered = Math.Min(f.Quantity, ledger.Quantity);
                var cost = covered > 0 ? ledger.Sell(f.Time, covered) : 0m;
                uncovered = f.Quantity - covered;
                r = new Realization(f.Symbol, TaxCategory.Crypto, MarketCalendar.LocalDate(Venue.Crypto, f.Time), f.Quantity * f.Price, cost, feeEur);
                before = LedgerFor(isPaper, cfg).TaxForYear(r.Date.Year);
            }

            // final review F2: the fill row (the idempotency key), the realization, the order and the position in ONE transaction;
            // the journal lines follow the commit
            var added = false;
            _repo.Db.InTransaction(() =>
            {
                if (!_repo.Fills.Add(f, isPaper)) return;
                added = true;
                if (r is not null) _repo.Tax.AddRealization(MarketKind.Crypto, isPaper, r);

                var filledBefore = order.FilledQuantity;
                var filledAfter = filledBefore + f.Quantity;
                var average = filledBefore > 0 && order.AveragePrice is { } avg ? (avg * filledBefore + f.Price * f.Quantity) / filledAfter : f.Price;
                var state = filledAfter >= order.Request.Quantity ? OrderState.Filled : order.State == OrderState.Cancelled ? OrderState.Cancelled : OrderState.PartiallyFilled;
                _repo.Orders.Upsert(order with { State = state, FilledQuantity = filledAfter, AveragePrice = average, UpdatedAt = _clock.UtcNow });

                var tpDone = order.Request.Purpose == OrderPurpose.TakeProfit && filledBefore < order.Request.Quantity && order.Request.Quantity <= filledAfter;
                UpdatePosition(order, f, isPaper, tpDone);
            });
            if (!added) return false;

            var taxEur = r is null ? 0m : LedgerFor(isPaper, cfg).TaxForYear(r.Date.Year) - before;
            if (uncovered > 0)
                _journal.Write("alert", $"Vendita di {BotText.Num(uncovered)} {f.Symbol} senza costo d'acquisto registrato: costo non documentato = zero, tasse sull'intero incasso",
                    MarketKind.Crypto, f.Symbol, new { clientOrderId = f.ClientOrderId, quantity = uncovered });
            _journal.Write("fill", $"Eseguito: {BotText.Side(f.Side)} {BotText.Num(f.Quantity)} {f.Symbol} a {ItalianNumber.FormatEur(f.Price)}", MarketKind.Crypto, f.Symbol,
                new { clientOrderId = f.ClientOrderId, purpose = order.Request.Purpose, feeEur, taxEur, isPaper });
            return true;
        }
    }

    void UpdatePosition(OrderRecord order, Fill f, bool isPaper, bool takeProfitDone)
    {
        var pos = _repo.Positions.Get(f.Symbol, isPaper);
        if (f.Side == OrderSide.Buy)
        {
            var bought = CryptoAccount.BoughtQuantity(f);                     // a fee charged in coins is not held (B2)
            if (bought <= 0) return;
            if (pos is null)
            {
                var meta = _repo.Kv.GetJson<OrderMeta>($"order.meta:{f.ClientOrderId}");
                pos = new PositionState(f.Symbol, bought, f.Price, f.Price, meta?.StopDistance ?? 0m, 0, meta?.StrategyId ?? DefaultStrategy(order.Request.Purpose), true);
            }
            else
            {
                var q = pos.Quantity + bought;
                pos = pos with
                {
                    Quantity = q,
                    AverageEntryPrice = (pos.Quantity * pos.AverageEntryPrice + bought * f.Price) / q,
                    HighestPriceSinceEntry = Math.Max(pos.HighestPriceSinceEntry, f.Price),
                };
            }
            _repo.Positions.Upsert(pos, isPaper);
            return;
        }
        if (pos is null) return;
        var left = pos.Quantity - f.Quantity;
        if (left <= 0)
        {
            _repo.Positions.Delete(f.Symbol, isPaper);
            _repo.Kv.Delete($"crypto.review:{CryptoAccount.Tag(isPaper)}:{f.Symbol}");
            return;
        }
        _repo.Positions.Upsert(pos with { Quantity = left, TakeProfitStepsDone = pos.TakeProfitStepsDone + (takeProfitDone ? 1 : 0) }, isPaper);
    }

    // a buy the bot did not describe (no order.meta): the purpose tells which strategy owns it
    static string DefaultStrategy(OrderPurpose purpose) => purpose switch
    {
        OrderPurpose.Pac => "pac",
        OrderPurpose.Rebalance => "rebalance",
        _ => "manual",
    };

    // Per-symbol cost ledger replaying the stored fills (never cached: settings changes apply at once). Buys enter with the
    // coins received at received × price, plus the fee only where fees are deductible (never for crypto); live ledgers
    // start with the assigned holdings.
    ICostLedger CostLedger(string symbol, bool isPaper, AppConfig cfg)
    {
        var ledger = CostLedgerFactory.Create(CostLedgerFactory.MethodFor(cfg.Tax.CryptoRegime, TaxCategory.Crypto));
        if (!isPaper)
            foreach (var h in cfg.Crypto.AssignedHoldings)
                if (h.Quantity > 0 && string.Equals(h.Asset, CryptoAccount.BaseOf(symbol), StringComparison.OrdinalIgnoreCase))
                    ledger.Buy(DateTimeOffset.MinValue, h.Quantity, h.Quantity * Math.Max(0m, h.UnitCostEur));
        foreach (var sf in _repo.Fills.Since(CryptoAccount.FillsFrom(_repo.Kv, isPaper), isPaper, symbol))
        {
            if (sf.Side == OrderSide.Buy)
            {
                var bought = CryptoAccount.BoughtQuantity(sf);
                if (bought > 0)
                    ledger.Buy(sf.Time, bought, bought * sf.Price + (TaxRates.FeesDeductible(TaxCategory.Crypto) ? CryptoAccount.FeeEur(sf) : 0m));
                continue;
            }
            var sold = Math.Min(sf.Quantity, ledger.Quantity);
            if (sold > 0) ledger.Sell(sf.Time, sold);
        }
        return ledger;
    }

    /// <summary>The account's crypto tax ledger, rebuilt from the stored realizations (paper: from <c>paper.reset_at</c>).</summary>
    public TaxLedger LedgerFor(bool isPaper) => LedgerFor(isPaper, _config());

    TaxLedger LedgerFor(bool isPaper, AppConfig cfg)
    {
        var losses = isPaper ? null
            : cfg.Tax.OpeningLosses.Where(l => l.Basket == Basket.Crypto && l.YearRealized >= TaxRates.FirstCryptoLossYear && l.RemainingEur >= 0m).ToList();
        var ledger = new TaxLedger(cfg.Tax.CryptoRegime, losses);
        IEnumerable<Realization> rs = _repo.Tax.Realizations(MarketKind.Crypto, isPaper).OrderBy(r => r.Date);
        if (isPaper && CryptoAccount.PaperResetAt(_repo.Kv) is { } reset)
        {
            var from = MarketCalendar.LocalDate(Venue.Crypto, reset);
            rs = rs.Where(r => r.Date >= from);
        }
        foreach (var r in rs) ledger.Record(r);
        return ledger;
    }
}
