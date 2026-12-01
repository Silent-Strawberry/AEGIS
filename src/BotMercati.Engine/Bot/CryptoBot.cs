using System.Globalization;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using BotMercati.Core.Strategies;
using BotMercati.Core.Text;
using BotMercati.Core.Time;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Market;
using Ind = BotMercati.Core.Indicators.Indicators;

namespace BotMercati.Engine.Bot;

public sealed record CryptoEquity(decimal CashEur, decimal PositionsEur, decimal EquityEur, decimal DayStartEquityEur, decimal PeakEquityEur, DateTimeOffset? AsOf);

/// <summary>
/// The crypto loop: sync (or reconcile after a start), then quotes, equity and halt checks, then per symbol the daily decision,
/// live exits and, in REALE, the emergency stop. Orders are idempotent (deterministic client ids, ruling P07) and every
/// one is a marketable limit.
/// </summary>
public sealed class CryptoBot
{
    static readonly TimeSpan EmergencyRetryEvery = TimeSpan.FromMinutes(15);
    /// <summary>Final review F9: the fee reserved on top of a buy's notional (Bitvavo's base taker fee; no crypto fee is configured).</summary>
    const decimal BuyFeeReserve = 0.0025m;
    /// <summary>Final review F10: StopExit client ids per symbol and day (an unfilled exit is re-placed every cycle).</summary>
    const int MaxStopExitIds = 50;

    readonly Func<BotMode, ICryptoExchange> _exchangeFor;
    readonly Reconciler _reconciler;
    readonly Repositories _repo;
    readonly Journal _journal;
    readonly MarketDataHub _hub;
    readonly BotState _state;
    readonly Func<AppConfig> _config;
    readonly IClock _clock;
    readonly Func<string, IStrategy>? _strategyFor;
    readonly SemaphoreSlim _gate = new(1, 1);

    // state that spans cycles (ruling P36)
    readonly Dictionary<string, List<(DateTimeOffset Time, decimal Price)>> _prices = new(StringComparer.Ordinal);
    readonly Dictionary<string, (DateTimeOffset FetchedAt, List<Candle> Candles)> _daily = new(StringComparer.Ordinal);
    readonly Dictionary<string, DateTimeOffset> _dailyRetryAt = new(StringComparer.Ordinal);       // final review F4
    static readonly TimeSpan DailyRetryEvery = TimeSpan.FromMinutes(5);
    ICryptoExchange? _capsFor;
    ExchangeCapabilities? _caps;
    long? _skewMs;

    sealed record EmergencyAttempt(decimal Quantity, decimal Stop, DateTimeOffset At);

    /// <summary>One cycle: config-derived objects built once (P36), the account, the exchange and per-cycle caches.</summary>
    sealed class Cycle
    {
        public required AppConfig Cfg;
        public required RiskManager Rm;
        public required TrendAtrParams Trend;
        public required Func<string, IStrategy> StrategyFor;
        public required ICryptoExchange Ex;
        public required bool IsPaper;
        public required DateTimeOffset Now;
        public string Acct => CryptoAccount.Tag(IsPaper);
        /// <summary>Final review F14: the fill sync failed: stop exits and emergency stops only.</summary>
        public bool ProtectiveOnly;
        public long SkewMs;
        public bool SkewUnknown;                                           // REALE before the first server-time read (fix round 1, A3)
        public decimal Cash, Equity, Peak, DayStart;
        public IReadOnlyDictionary<string, decimal> PositionValues = new Dictionary<string, decimal>();
        /// <summary>Final review F1: position values without the assigned coins (what the strategies' weight rules see).</summary>
        public IReadOnlyDictionary<string, decimal> StrategyValues = new Dictionary<string, decimal>();
        /// <summary>Final review F1: per live symbol, min(position, Σ assigned holdings of the asset); empty in SIMULAZIONE.</summary>
        public readonly Dictionary<string, decimal> Assigned = new(StringComparer.Ordinal);
        public decimal AssignedQty(string symbol) => Assigned.GetValueOrDefault(symbol);
        public readonly Dictionary<string, MarketRules> Rules = new(StringComparer.Ordinal);
    }

    public CryptoBot(Func<BotMode, ICryptoExchange> exchangeFor, Reconciler reconciler, Repositories repo, Journal journal, MarketDataHub hub, BotState state,
        Func<AppConfig> config, IClock clock, Func<string, IStrategy>? strategyFor = null)
    {
        _exchangeFor = exchangeFor; _reconciler = reconciler; _repo = repo; _journal = journal; _hub = hub; _state = state;
        _config = config; _clock = clock; _strategyFor = strategyFor;
    }

    public async Task RunCycleAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await CycleAsync(ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    async Task CycleAsync(CancellationToken ct)
    {
        var cfg = _config();
        // 1. never place anything before the exchange's orders and fills are applied (Review Focus 1)
        var protectiveOnly = false;
        if (!_reconciler.Reconciled) await _reconciler.ReconcileAsync(ct).ConfigureAwait(false);
        else protectiveOnly = !await SyncOrProtectAsync(ct).ConfigureAwait(false);
        if (!_reconciler.Reconciled) return;                                  // the mode changed during the sync: reconcile first, next cycle
        var mode = _state.Mode;
        var isPaper = mode == BotMode.Paper;
        var ex = _exchangeFor(mode);
        // final review F12: after leaving REALE the live account still has orders or positions; its fills keep being imported
        if (isPaper && (_repo.Orders.GetOpen(false).Count > 0 || _repo.Positions.All(false).Count > 0)) await SyncLiveWhilePaperAsync(ct).ConfigureAwait(false);
        if (!_state.Running)
        {
            // STOP retries what it could not cancel (e.g. an "esito incerto" order the reconciler found open), journaling each one
            await CancelOpenAsync(ex, isPaper, o => StopCancels(o.Request.Purpose), ct, o => _journal.Write("stop",
                $"STOP: annullato l'ordine {o.Request.ClientOrderId} ({o.Request.Purpose}) confermato in ritardo", MarketKind.Crypto, o.Request.Symbol,
                new { clientOrderId = o.Request.ClientOrderId, purpose = o.Request.Purpose })).ConfigureAwait(false);
            // final review F11: spec 17.4 keeps an emergency stop on every real position while stopped (coverage only, no ratchet)
            if (!isPaper) await CoverWhileStoppedAsync(cfg, ex, ct).ConfigureAwait(false);
            return;
        }

        var c = NewCycle(cfg, ex, isPaper);
        c.ProtectiveOnly = protectiveOnly;

        // 2. clock skew: the last measurement is kept when the call fails; in REALE it is unknown until the first read
        await MeasureSkewAsync(c, ct).ConfigureAwait(false);

        // 3. quotes: the hub raises the single stale-data alert; stale or missing → no order and no eval marker
        var positions = _repo.Positions.All(isPaper);
        var symbols = cfg.Crypto.Watchlist.Concat(positions.Select(p => p.Symbol)).Distinct(StringComparer.Ordinal).ToList();
        var fresh = await FreshQuotesAsync(c, symbols, watchAnomaly: true, ct).ConfigureAwait(false);

        // 4. equity, peak, day start, halt
        await EquityAndHaltAsync(c, positions, fresh, ct).ConfigureAwait(false);

        // 5. per fresh symbol, watchlist first
        foreach (var symbol in symbols)
            if (fresh.TryGetValue(symbol, out var quote))
                await HandleSymbolAsync(c, symbol, quote, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Final review F14: a persistent (non-transient) sync failure of an account that is already reconciled no longer aborts every
    /// cycle: it runs protective-only (quotes, stop exits, emergency stops), journaled once per streak. False = protective only.
    /// </summary>
    async Task<bool> SyncOrProtectAsync(CancellationToken ct)
    {
        const string streakKey = "alert.syncfail";
        try
        {
            await _reconciler.SyncAsync(ct).ConfigureAwait(false);
            if (_repo.Kv.Get(streakKey) is not null) _repo.Kv.Delete(streakKey);
            return true;
        }
        catch (ExchangeException e) when (!e.Transient)                           // a network outage fails the cycle as before (the runner alerts once)
        {
            if (_repo.Kv.Get(streakKey) is null)
            {
                _repo.Kv.Set(streakKey, _clock.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                _journal.Write("alert", $"Sincronizzazione delle esecuzioni non riuscita: solo uscite protettive finché non torna ({e.Message})", MarketKind.Crypto, null);
            }
            return false;
        }
    }

    /// <summary>Final review F12: the live fills and orders sync while in SIMULAZIONE; a failure is journaled once per streak and never blocks the paper cycle.</summary>
    async Task SyncLiveWhilePaperAsync(CancellationToken ct)
    {
        const string streakKey = "alert.livesync";
        try
        {
            await _reconciler.SyncAccountAsync(isPaper: false, ct).ConfigureAwait(false);
            if (_repo.Kv.Get(streakKey) is not null) _repo.Kv.Delete(streakKey);
        }
        catch (ExchangeException e) when (e.Message == ExchangeProvider.NoKeysMessage) { }        // no keys: nothing to read
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (_repo.Kv.Get(streakKey) is not null) return;
            _repo.Kv.Set(streakKey, _clock.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            _journal.Write("alert", $"Sincronizzazione del conto REALE non riuscita: {e.Message}. Gli ordini e gli stop di emergenza REALI restano sull'exchange; nuovo tentativo a ogni ciclo.",
                MarketKind.Crypto, null);
        }
    }

    Cycle NewCycle(AppConfig cfg, ICryptoExchange ex, bool isPaper) => new()
    {
        Cfg = cfg, Rm = new RiskManager(cfg.Risk), Trend = cfg.Crypto.Strategy.Trend ?? new TrendAtrParams(),
        StrategyFor = _strategyFor ?? (_ => StrategyFactory.Create(cfg.Crypto.Strategy, symbol => LastPacFill(symbol, isPaper))),
        Ex = ex, IsPaper = isPaper, Now = _clock.UtcNow,
    };

    /// <summary>Final review F11: while stopped in REALE, every live position with a stop keeps an emergency stop for all its coins.</summary>
    async Task CoverWhileStoppedAsync(AppConfig cfg, ICryptoExchange ex, CancellationToken ct)
    {
        if (_repo.Kv.Get(EmergencyStopsRemovedKey) is not null) return;       // final review F12: the user removed them; back at the next start
        var held = _repo.Positions.All(false).Where(p => p is { Quantity: > 0, InitialStopDistance: > 0 }).Select(p => p.Symbol).ToList();
        if (held.Count == 0) return;
        var c = NewCycle(cfg, ex, isPaper: false);
        await MeasureSkewAsync(c, ct).ConfigureAwait(false);
        foreach (var (symbol, quote) in await FreshQuotesAsync(c, held, watchAnomaly: false, ct).ConfigureAwait(false))
            if (IsValid(quote)) await RefreshEmergencyStopAsync(c, symbol, quote, ct, coverageOnly: true).ConfigureAwait(false);
    }

    async Task<Dictionary<string, Quote>> FreshQuotesAsync(Cycle c, IEnumerable<string> symbols, bool watchAnomaly, CancellationToken ct)
    {
        var fresh = new Dictionary<string, Quote>(StringComparer.Ordinal);
        foreach (var symbol in symbols)
        {
            Quote? quote = null; string? error = null;
            try { quote = await c.Ex.GetQuoteAsync(symbol, ct).ConfigureAwait(false); }
            catch (ExchangeException e) { error = e.Message; }
            _hub.UpdateQuote(MarketKind.Crypto, symbol, quote, error);
            var point = _hub.GetQuote(symbol);
            if (point.Stale || point.Value is null) continue;
            fresh[symbol] = point.Value;
            if (watchAnomaly && IsValid(point.Value)) WatchAnomaly(c, symbol, point.Value);
        }
        return fresh;
    }

    async Task MeasureSkewAsync(Cycle c, CancellationToken ct)
    {
        var cfg = c.Cfg; var ex = c.Ex; var isPaper = c.IsPaper;
        try { _skewMs = await ex.GetServerTimeMsAsync(ct).ConfigureAwait(false) - c.Now.ToUnixTimeMilliseconds(); }
        catch (ExchangeException) { }
        c.SkewMs = _skewMs ?? 0;
        c.SkewUnknown = !isPaper && _skewMs is null;
        if (_skewMs is { } skew)
        {
            var skewKey = $"alert.skew:{c.Acct}";
            if (Math.Abs(skew) > cfg.Risk.MaxClockSkewMs)
            {
                if (_repo.Kv.Get(skewKey) is null)
                {
                    _repo.Kv.Set(skewKey, Inv(skew));
                    _journal.Write("alert", $"Orologio sfasato di {skew} ms rispetto all'exchange (massimo {cfg.Risk.MaxClockSkewMs} ms): nessun ordine finché non torna in linea",
                        MarketKind.Crypto, null, new { skewMs = skew });
                }
            }
            else if (_repo.Kv.Get(skewKey) is not null) _repo.Kv.Delete(skewKey);
        }
    }

    // ---- step 3: anomaly guard ----

    void WatchAnomaly(Cycle c, string symbol, Quote q)
    {
        if (!_prices.TryGetValue(symbol, out var window)) _prices[symbol] = window = new();
        window.Add((c.Now, q.Last));
        window.RemoveAll(p => p.Time < c.Now.AddMinutes(-c.Cfg.Risk.AnomalyWindowMinutes));
        if (!c.Rm.IsAnomalous(window, c.Now) || _state.AnomalyPauseUntil > c.Now) return;
        _state.AnomalyPauseUntil = c.Now.AddMinutes(c.Cfg.Risk.AnomalyPauseMinutes);
        _state.Save(_repo);
        _journal.Write("alert", $"Prezzi anomali su {symbol}: nuove decisioni sospese fino alle {BotText.RomeHhMm(_state.AnomalyPauseUntil.Value)}",
            MarketKind.Crypto, symbol, new { prices = window.Select(p => p.Price).ToList() });
    }

    // ---- step 4: equity and halt ----

    async Task EquityAndHaltAsync(Cycle c, IReadOnlyList<PositionState> positions, IReadOnlyDictionary<string, Quote> fresh, CancellationToken ct)
    {
        var cfg = c.Cfg;
        var values = positions.ToDictionary(p => p.Symbol, p => p.Quantity * PriceOf(p, fresh), StringComparer.Ordinal);
        var positionsEur = values.Values.Sum();
        c.PositionValues = values;
        // final review F1: assigned coins are capital handed over for protection; weight rules never see them, the halts count them
        if (!c.IsPaper)
            foreach (var p in positions)
                if (AssignedQuantity(cfg, p) is > 0m and var a) c.Assigned[p.Symbol] = a;
        c.StrategyValues = positions.ToDictionary(p => p.Symbol, p => (p.Quantity - c.AssignedQty(p.Symbol)) * PriceOf(p, fresh), StringComparer.Ordinal);
        var haltBase = cfg.Crypto.BudgetEur + positions.Sum(p => c.AssignedQty(p.Symbol) * (p.ExitReference ?? PriceOf(p, fresh)));
        c.Cash = Cash(cfg, c.IsPaper);
        c.Equity = c.Cash + positionsEur;
        // final review F9: what open buys will still spend is not available (the equity keeps it: it is still the account's cash)
        c.Cash -= _repo.Orders.GetOpen(c.IsPaper).Where(o => o.Request.Side == OrderSide.Buy)
            .Sum(o => Math.Max(0m, o.Request.Quantity - o.FilledQuantity) * o.Request.LimitPrice * (1 + BuyFeeReserve));

        var peakKey = $"bot.peak:{c.Acct}";
        var dayKey = $"bot.daystart:{c.Acct}:{RomeDate(c.Now):yyyy-MM-dd}";
        var peak = KvDecimal(peakKey);
        var dayStart = KvDecimal(dayKey);
        c.Peak = peak ?? c.Equity;
        c.DayStart = dayStart ?? c.Equity;
        if (!positions.All(p => fresh.TryGetValue(p.Symbol, out var q) && IsValid(q)))           // only on fresh, valid prices
        {
            // final review M8: said once per account and Rome day (an invalid quote already has its own per-episode alert)
            var missing = positions.Where(p => !fresh.ContainsKey(p.Symbol)).Select(p => p.Symbol).ToList();
            var onceKey = $"alert.haltsuspended:{c.Acct}:{RomeDate(c.Now):yyyy-MM-dd}";
            if (missing.Count > 0 && _repo.Kv.Get(onceKey) is null)
            {
                _repo.Kv.Set(onceKey, string.Join(",", missing));
                _journal.Write("alert", $"Limiti di perdita giornaliera e drawdown sospesi: manca un prezzo aggiornato per {string.Join(", ", missing)}", MarketKind.Crypto, null,
                    new { symbols = missing });
            }
            return;
        }

        if (peak is null || c.Equity > peak) { _repo.Kv.Set(peakKey, Inv(c.Equity)); c.Peak = c.Equity; }
        if (dayStart is null) _repo.Kv.Set(dayKey, Inv(c.Equity));
        var d = c.Rm.CheckHaltConditions(new RiskContext(haltBase, c.Equity, c.Peak, c.DayStart, 0, 0m,
            new Quote("", 0m, 0m, 0m, c.Now), c.Now, c.SkewMs, _state.Halted, false));
        if (d.TriggerHalt && !_state.Halted)
        {
            _state.Halted = true;
            _state.HaltReason = d.Reason;
            _state.Save(_repo);
            // final review M7: every open buy that is not protective goes (Entry, Pac, Rebalance); unconfirmed ones are retried each cycle
            var (n, unconfirmed) = await CancelOpenAsync(c.Ex, c.IsPaper, HaltCancels, ct).ConfigureAwait(false);
            var tail = unconfirmed > 0 ? $"; annullamenti non confermati: {unconfirmed}, ritentati a ogni ciclo" : "";
            _journal.Write("halt", $"Bot bloccato: {d.Reason}. Nuovi ingressi rifiutati; uscite protettive e stop di emergenza restano attivi. Annullati {n} ordini di ingresso{tail}.",
                MarketKind.Crypto, null, new { equityEur = c.Equity, dayStartEquityEur = c.DayStart, peakEquityEur = c.Peak, budgetEur = cfg.Crypto.BudgetEur, unconfirmed });
        }
        else if (_state.Halted)
            await CancelOpenAsync(c.Ex, c.IsPaper, HaltCancels, ct, o => _journal.Write("halt", $"Blocco: annullato l'ordine {o.Request.ClientOrderId} confermato in ritardo",
                MarketKind.Crypto, o.Request.Symbol, new { clientOrderId = o.Request.ClientOrderId, purpose = o.Request.Purpose })).ConfigureAwait(false);

        if (cfg.Tax.DeclaredWealthEur > 0 && positionsEur / cfg.Tax.DeclaredWealthEur > cfg.Risk.MaxCryptoShareOfWealth)
        {
            var key = $"alert.cryptoshare:{c.Acct}:{RomeDate(c.Now):yyyy-MM-dd}";
            if (_repo.Kv.Get(key) is null)
            {
                _repo.Kv.Set(key, Inv(positionsEur));
                var share = (double)(positionsEur / cfg.Tax.DeclaredWealthEur);
                // UIP fix round 1 (4i): the article follows the spoken number ("l'11,0%", "il 20,0%")
                _journal.Write("alert", $"Le crypto valgono {ItalianNumber.FormatEur(positionsEur)}, {ItalianNumber.WithIl(ItalianNumber.FormatPercent(share))} del patrimonio dichiarato: oltre {ItalianNumber.WithIl(ItalianNumber.FormatPercent((double)cfg.Risk.MaxCryptoShareOfWealth))} (solo un avviso)",
                    MarketKind.Crypto, null, new { positionsEur, declaredWealthEur = cfg.Tax.DeclaredWealthEur });
            }
        }
    }

    // ---- step 5: one symbol ----

    async Task HandleSymbolAsync(Cycle c, string symbol, Quote quote, CancellationToken ct)
    {
        // rulings P73 + C04: an invalid quote sends nothing at all; an emergency stop already on the exchange stays in place
        var badKey = $"alert.badquote:{c.Acct}:{symbol}";
        if (!IsValid(quote))
        {
            if (_repo.Kv.Get(badKey) is not null) return;
            _repo.Kv.Set(badKey, c.Now.ToString("O", CultureInfo.InvariantCulture));
            var shown = $"denaro {BotText.Num(quote.Bid)}, lettera {BotText.Num(quote.Ask)}, ultimo {BotText.Num(quote.Last)}";
            _journal.Write("decision", $"{symbol} saltato: quotazione non valida ({shown})", MarketKind.Crypto, symbol);
            _journal.Write("alert", c.IsPaper
                    ? $"Quotazione non valida per {symbol} ({shown}): nessun ordine finché non torna valida"
                    : $"Quotazione non valida per {symbol} ({shown}): nessun ordine finché non torna valida; gli stop di emergenza già sull'exchange restano attivi",
                MarketKind.Crypto, symbol);
            return;
        }
        if (_repo.Kv.Get(badKey) is not null) _repo.Kv.Delete(badKey);
        await RepriceExitsAsync(c, symbol, quote, ct).ConfigureAwait(false);

        var pos = _repo.Positions.Get(symbol, c.IsPaper);
        // during an anomaly pause a bad tick must not drag the trailing and emergency stops up (fix round 1, A6d)
        if (pos is not null && quote.Last > pos.HighestPriceSinceEntry && !(_state.AnomalyPauseUntil > c.Now))
        {
            pos = pos with { HighestPriceSinceEntry = quote.Last };
            _repo.Positions.Upsert(pos, c.IsPaper);
        }
        if (pos is { Quantity: > 0 } && await IsDustAsync(c, symbol, pos, quote, ct).ConfigureAwait(false))
        {
            // final review F16: what a full exit leaves behind (a fee paid in coins) can never be sold and would block new entries
            _repo.Positions.Delete(symbol, c.IsPaper);
            _repo.Kv.Delete($"crypto.review:{c.Acct}:{symbol}");
            _journal.Write("decision", $"Residuo trascurabile di {BotText.Num(pos.Quantity)} {symbol} rimosso dalla posizione del bot (sotto il minimo dell'exchange)",
                MarketKind.Crypto, symbol, new { quantity = pos.Quantity });
            pos = null;
        }
        if (pos is { Quantity: > 0, AverageEntryPrice: > 0 }) ReviewAlert(c, pos, quote);

        var completed = await CompletedCandlesAsync(c, symbol, ct).ConfigureAwait(false);
        var candlesKey = $"alert.candles:{c.Acct}:{symbol}";
        if (completed.Count == 0)
        {
            if (_repo.Kv.Get(candlesKey) is null)
            {
                _repo.Kv.Set(candlesKey, c.Now.ToString("O", CultureInfo.InvariantCulture));
                _journal.Write("alert", $"candele giornaliere mancanti per {symbol}", MarketKind.Crypto, symbol);
            }
        }
        else if (_repo.Kv.Get(candlesKey) is not null) _repo.Kv.Delete(candlesKey);

        if (pos is { StrategyId: "trend", InitialStopDistance: 0, Quantity: > 0 }) pos = GiveStop(c, symbol, pos, completed, quote);

        // the daily decision runs once per completed candle (eval marker)
        Signal? daily = null;
        IStrategy? strategy = null;
        var markerKey = $"eval:{c.Acct}:{symbol}";
        DateOnly? evaluated = null;
        // final review F15 (spec 17.3): a position belongs to the strategy that opened it; another strategy never trades it
        var configured = c.Cfg.Crypto.Strategy.Kind.ToLowerInvariant();
        var foreign = pos is { Quantity: > 0 } && !string.Equals(pos.StrategyId, configured, StringComparison.OrdinalIgnoreCase);
        if (foreign)
            JournalOncePerDay(c, symbol, "proprietario", "decision", $"{symbol}: posizione della strategia {pos!.StrategyId}, la strategia {configured} non la gestisce");
        if (completed.Count > 0 && !c.ProtectiveOnly && !foreign)             // F14: no daily decision (and no marker) without the fills
        {
            var newest = DateOnly.FromDateTime(completed[^1].Time.UtcDateTime);
            var known = DateOnly.TryParseExact(_repo.Kv.Get(markerKey), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var marker);
            if (!known || newest > marker)
            {
                evaluated = newest;
                try
                {
                    strategy = c.StrategyFor(symbol);
                    var portfolio = new PortfolioContext(c.Cfg.Crypto.BudgetEur, Math.Max(0m, c.Cash), c.StrategyValues, c.Now);
                    daily = strategy.Evaluate(new MarketSnapshot(InstrumentResolver.For(symbol), completed, quote, c.Now), pos, portfolio);
                    var loggedKey = $"eval.logged:{c.Acct}:{symbol}";                // a postponed decision is re-run, journaled once per candle
                    var candle = newest.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (_repo.Kv.Get(loggedKey) != candle)
                    {
                        _repo.Kv.Set(loggedKey, candle);
                        _journal.Write("decision", $"Decisione giornaliera su {symbol}: {daily.Reason}", MarketKind.Crypto, symbol,
                            new { action = daily.Action, purpose = daily.Purpose, candle = newest, strategy = strategy.Id });
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    daily = null;
                    _journal.Write("decision", $"Valutazione di {symbol} non riuscita: {e.Message}", MarketKind.Crypto, symbol);
                }
            }
        }

        var live = pos is { StrategyId: "trend", Quantity: > 0 } ? ExitRules.Evaluate(pos, quote, double.NaN, c.Trend, symbol) : null;
        if (c.ProtectiveOnly && live is { Purpose: not OrderPurpose.StopExit }) live = null;
        var signal = daily is { Action: not SignalAction.None } ? daily : live;
        var postponed = signal is { Action: SignalAction.Buy or SignalAction.Sell }
            && await TryPlaceAsync(c, symbol, signal, pos, quote, strategy?.Id, ct).ConfigureAwait(false);
        // a technical failure postpones the signal like stale data: no marker, the decision runs again next cycle (fix round 1, A4)
        if (evaluated is { } day && !(postponed && ReferenceEquals(signal, daily))) _repo.Kv.Set(markerKey, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        // ruling P32; this cycle passed the Running gate, and replacing a stop is part of keeping it (fix round 1, A1)
        if (!c.IsPaper) await RefreshEmergencyStopAsync(c, symbol, quote, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Final review F16: a remainder of the bot's own sale (the symbol's latest fill is a sell) that the exchange would refuse to sell
    /// (below the minimum, or nothing left after rounding), with no order open on the symbol. Seeded or assigned positions never count.
    /// </summary>
    async Task<bool> IsDustAsync(Cycle c, string symbol, PositionState pos, Quote quote, CancellationToken ct)
    {
        if (_repo.Orders.GetOpen(c.IsPaper).Any(o => o.Request.Symbol == symbol)) return false;
        var lastFill = _repo.Fills.Since(CryptoAccount.FillsFrom(_repo.Kv, c.IsPaper), c.IsPaper, symbol).LastOrDefault();
        if (lastFill is not { Side: OrderSide.Sell }) return false;
        if (await RulesAsync(c, symbol, ct).ConfigureAwait(false) is not { } rules) return false;
        var qty = rules.RoundAmount(pos.Quantity);
        return qty == 0m || rules.Validate(qty, quote.Bid) is not null;
    }

    void ReviewAlert(Cycle c, PositionState pos, Quote quote)
    {
        var key = $"crypto.review:{c.Acct}:{pos.Symbol}";
        var level = ReviewAlerts.NextLevel(quote.Last / pos.AverageEntryPrice - 1m, _repo.Kv.Get(key));
        if (level is null) return;
        _repo.Kv.Set(key, level);
        _journal.Write("alert", ReviewAlerts.Message(pos.Symbol, level, ItalianNumber.FormatEur(quote.Last), quote.Time), MarketKind.Crypto, pos.Symbol,
            new { level, last = quote.Last, averageEntryPrice = pos.AverageEntryPrice });
    }

    // Ruling P31: refetched on the first cycle of each UTC day (crypto daily candles close at 00:00 UTC); stored for /api/hud and /api/estimates.
    // Final review F4: a fetch becomes the day's set only when it holds UTC yesterday's candle; otherwise (an error, or an exchange
    // that has not published it yet) the previous set and its fetch time stay, and the fetch is retried at most every 5 minutes.
    // A candle counts as completed only if it had closed when its set was fetched, so a kept set never offers its in-progress candle.
    async Task<List<Candle>> CompletedCandlesAsync(Cycle c, string symbol, CancellationToken ct)
    {
        var key = $"{c.Ex.ExchangeId}|{symbol}";
        var have = _daily.TryGetValue(key, out var cached);
        var today = c.Now.UtcDateTime.Date;
        if ((!have || cached.FetchedAt.UtcDateTime.Date < today) && !(_dailyRetryAt.TryGetValue(key, out var retryAt) && c.Now < retryAt))
        {
            try
            {
                var days = StrategyFactory.HistoryDays(c.Cfg.Crypto.Strategy, MarketKind.Crypto);   // final review M3
                var candles = await c.Ex.GetDailyCandlesAsync(symbol, c.Now.AddDays(-days), ct).ConfigureAwait(false);
                _repo.Candles.Upsert(c.Ex.ExchangeId, symbol, candles);
                if (candles.Any(k => k.Time.UtcDateTime.Date == today.AddDays(-1)))
                {
                    _daily[key] = cached = (c.Now, candles.ToList());
                    have = true;
                    _dailyRetryAt.Remove(key);
                }
                else _dailyRetryAt[key] = c.Now + DailyRetryEvery;
            }
            catch (ExchangeException) { _dailyRetryAt[key] = c.Now + DailyRetryEvery; }
        }
        if (!have) return [];
        // completed and sane only: Indicators are NaN-sticky
        return cached.Candles.Where(k => k.Time.AddDays(1) <= cached.FetchedAt && k.Time.AddDays(1) <= c.Now && k.Open > 0 && k.High > 0 && k.Low > 0 && k.Close > 0)
            .OrderBy(k => k.Time).ToList();
    }

    // Ruling P30: an assigned "trend" holding gets a k × ATR stop; with too little history it keeps 0 (no stop, no emergency stop).
    // Final review F1: a position without an exit reference is anchored at the current price (the hand-over price), in the same write.
    PositionState GiveStop(Cycle c, string symbol, PositionState pos, List<Candle> completed, Quote quote)
    {
        double[] atr = completed.Count > 0 ? Ind.Atr(completed, c.Trend.AtrPeriod) : [];
        var last = atr.Length > 0 ? atr[^1] : double.NaN;
        if (double.IsFinite(last) && last > 0)
        {
            pos = pos with { InitialStopDistance = ExitRules.InitialStopDistance(last, c.Trend.AtrStopMultiplier) };
            if (pos.ExitReference is null) pos = pos with { ExitReference = quote.Last, HighestPriceSinceEntry = quote.Last };
            _repo.Positions.Upsert(pos, c.IsPaper);
            return pos;
        }
        var key = $"stopdata:{c.Acct}:{symbol}:{RomeDate(c.Now):yyyy-MM-dd}";
        if (_repo.Kv.Get(key) is null)
        {
            _repo.Kv.Set(key, "1");
            _journal.Write("decision", $"dati insufficienti per lo stop di {symbol}", MarketKind.Crypto, symbol);
        }
        return pos;
    }

    // ---- orders ----

    /// <summary>Returns true when a technical failure postponed the order: like stale data, the daily signal is not used up (fix round 1, A4).</summary>
    async Task<bool> TryPlaceAsync(Cycle c, string symbol, Signal signal, PositionState? pos, Quote quote, string? strategyId, CancellationToken ct)
    {
        var purpose = signal.Purpose;
        var side = signal.Action == SignalAction.Buy ? OrderSide.Buy : OrderSide.Sell;
        var protective = RiskManager.IsProtective(purpose);
        var maxOrder = c.Cfg.Risk.MaxOrderEur;

        // 1. price and quantity: every order is a marketable limit; buys capped at MaxOrderEur (P29), other sells too (C01)
        if (await RulesAsync(c, symbol, ct).ConfigureAwait(false) is not { } rules)
            return Postpone(c, symbol, "regole", $"Ordine {purpose} su {symbol} rinviato: regole del mercato non disponibili");
        var price = rules.RoundPrice(c.Rm.MarketableLimitPrice(side, quote), side);
        if (price <= 0) return false;
        decimal qty;
        string? capNote = null;
        if (side == OrderSide.Buy)
        {
            if (signal.BuyAmountEur <= 0) return false;
            var wanted = Math.Min(signal.BuyAmountEur, maxOrder);
            if (purpose == OrderPurpose.Entry)                                // final review M2: the risk weight sizes the entry instead of refusing it
            {
                var room = c.Cfg.Crypto.BudgetEur * c.Cfg.Risk.MaxPositionWeight - (pos?.Quantity ?? 0m) * quote.Last;
                if (room <= 0) return false;
                wanted = Math.Min(wanted, room);
            }
            var amount = Math.Min(wanted, Math.Max(0m, c.Cash) / (1 + BuyFeeReserve));       // final review F9: never beyond the cash left
            qty = rules.RoundAmount(amount / price);
            if (amount < wanted && rules.Validate(qty, price) is not null)
            {
                JournalOncePerDay(c, symbol, "liquidita", "decision", $"Ordine {purpose} su {symbol} non inviato: liquidità disponibile insufficiente (ordini di acquisto già aperti o appena inviati)");
                return false;
            }
        }
        else
        {
            if (pos is not { Quantity: > 0 }) return false;
            var raw = Math.Min(pos.Quantity * signal.SellFraction, pos.Quantity - OpenSellQuantity(c, symbol));
            if (purpose == OrderPurpose.Rebalance)                            // final review F1: a weight sell never sells assigned coins
            {
                var free = pos.Quantity - c.AssignedQty(symbol);
                if (free <= 0) return false;
                raw = Math.Min(raw, free);
            }
            if (raw <= 0) return false;                                       // already on its way out
            if (!protective && raw > maxOrder / price)
            {
                raw = maxOrder / price;
                capNote = $"ridotto al massimo per ordine ({BotText.Num(maxOrder)} €)";
            }
            qty = rules.RoundAmount(raw);
        }

        // 2. client id (rulings P07 + P33): never reuse an id, never place twice
        var open = _repo.Orders.GetOpen(c.IsPaper);
        if (open.Any(o => o.Request.Symbol == symbol && o.Request.Purpose == purpose)) return false;
        var day = RomeDate(c.Now);
        var first = purpose == OrderPurpose.TakeProfit ? (pos?.TakeProfitStepsDone ?? 0) * 5 : 0;
        var last = purpose == OrderPurpose.StopExit ? first + MaxStopExitIds - 1 : first + 4;   // final review F10: re-priced stop exits
        string? id = null;
        for (var k = first; k <= last && id is null; k++)
        {
            var candidate = ClientOrderIds.For(c.Ex.ExchangeId, symbol, purpose, day, k);
            var rec = _repo.Orders.GetByClientId(candidate);
            if (rec is null)
            {
                if (_repo.Kv.Get($"skip:{c.Acct}:{candidate}") is not null) return false;
                id = candidate;
            }
            else if (rec.IsPaper != c.IsPaper || rec.State is OrderState.Cancelled or OrderState.Rejected) continue;
            else return false;                                                // Pending ("esito incerto" too), Open, PartiallyFilled, Filled
        }
        if (id is null) return false;

        // 3. exchange minimums: skipped for good, not retried
        if (rules.Validate(qty, price) is { } why)
        {
            _repo.Kv.Set($"skip:{c.Acct}:{id}", why);
            _journal.Write("decision", $"Ordine {purpose} su {symbol} saltato: {why}", MarketKind.Crypto, symbol, new { clientOrderId = id, quantity = qty, price });
            return false;
        }

        // 4. book depth (non-protective)
        if (!protective)
        {
            decimal? depth = null;
            try
            {
                var book = await c.Ex.GetBookAsync(symbol, ct).ConfigureAwait(false);
                depth = side == OrderSide.Buy ? book.AskDepthEurWithin2Pct : book.BidDepthEurWithin2Pct;
            }
            catch (ExchangeException) { }
            if (depth is null) return Postpone(c, symbol, "book", $"Ordine {purpose} su {symbol} rinviato: profondità del book non disponibile");
            if (qty * price > depth) { RefuseOnce(c, id, symbol, $"Ordine {purpose} su {symbol} non inviato: mercato troppo sottile"); return false; }
        }

        // 5. risk manager. In REALE an unverified clock refuses non-protective orders (fix round 1, A3); protective ones go
        // through, the exchange itself rejects bad timestamps. Protective rows never use up MaxOrdersPerDay (A2).
        if (c.SkewUnknown && !protective)
            return Postpone(c, symbol, "orologio-non-verificato", $"Ordine {purpose} su {symbol} non inviato: orologio non verificato (ora dell'exchange non ancora letta)");
        var reason = capNote is null ? signal.Reason : $"{signal.Reason} ({capNote})";
        var request = new OrderRequest(id, symbol, side, qty, price, purpose, reason);   // ruling P27: a limit order never carries a StopPrice
        var valueNow = (pos?.Quantity ?? 0m) * quote.Last;
        var valueAfter = side == OrderSide.Buy ? valueNow + qty * price : Math.Max(0m, valueNow - qty * quote.Last);
        var decision = c.Rm.Check(request, new RiskContext(c.Cfg.Crypto.BudgetEur, c.Equity, c.Peak, c.DayStart,
            _repo.Orders.CountCreatedSince(RomeMidnightUtc(day), c.IsPaper, nonProtectiveOnly: true), valueAfter, quote, c.Now, c.SkewMs,
            _state.Halted, _state.AnomalyPauseUntil > c.Now,
            SymbolAnomalous: _prices.TryGetValue(symbol, out var window) && c.Rm.IsAnomalous(window, c.Now)));   // final review F7: this symbol only
        if (!decision.Allowed)
        {
            var message = $"Ordine rifiutato dal gestore del rischio: {decision.Reason}";
            // stale data and clock skew postpone like a stale quote, deduped per symbol, category and day (A6c)
            if (DataCategory(decision.Reason) is { } category) return Postpone(c, symbol, category, message);
            RefuseOnce(c, id, symbol, message);
            return false;
        }

        // 6. place: a sell first frees the coins the emergency stop holds
        if (!_state.Running) return false;
        if (side == OrderSide.Sell && !await CancelEmergencyStopsAsync(c, symbol, ct).ConfigureAwait(false))
            return Postpone(c, symbol, "annullamento-stop", $"Ordine {purpose} su {symbol} rinviato: annullamento dello stop di emergenza non confermato");
        if (!_state.Running) return false;                                     // final review M6: STOP arrived during the cancel; the refresh re-covers
        if (side == OrderSide.Buy)
            _repo.Kv.SetJson($"order.meta:{id}", new OrderMeta(strategyId ?? "manual", signal.StopPrice is { } stop ? Math.Max(0m, quote.Last - stop) : 0m));
        var ack = await PlaceAsync(c, request, stopLimit: false, journalRejection: true, ct).ConfigureAwait(false);
        if (side == OrderSide.Buy && ack.State != OrderState.Rejected) c.Cash -= qty * price * (1 + BuyFeeReserve);   // final review F9
        // final review F5: the below-SMA half sale is used up for its episode once it is on its way
        if (ack.State != OrderState.Rejected && signal.Reason == TrendAtrStrategy.BelowSmaReason && signal.EpisodeStart is { } episode
            && _repo.Positions.Get(symbol, c.IsPaper) is { } held)
            _repo.Positions.Upsert(held with { BelowSmaSoldOn = episode }, c.IsPaper);
        return false;
    }

    /// <summary>
    /// Final review F10, before the decisions. An open StopExit that is no longer marketable (limit above the bid) or survived a cycle
    /// is cancelled and re-placed at the current marketable limit: the exit stays committed even if the price bounced. Open
    /// TakeProfit and Rebalance sells that are no longer marketable are cancelled (the live rules or the next daily decision re-fire
    /// them); the emergency-stop refresh later in the cycle re-covers what they held.
    /// </summary>
    async Task RepriceExitsAsync(Cycle c, string symbol, Quote quote, CancellationToken ct)
    {
        var sells = _repo.Orders.GetOpen(c.IsPaper).Where(o => o.Request.Symbol == symbol && o.Request.Side == OrderSide.Sell
            && o.State is OrderState.Open or OrderState.PartiallyFilled).ToList();
        foreach (var o in sells.Where(o => o.Request.Purpose is OrderPurpose.TakeProfit or OrderPurpose.Rebalance && quote.Bid < o.Request.LimitPrice))
        {
            if ((await CancelAsync(c.Ex, o, ct).ConfigureAwait(false))?.State != OrderState.Cancelled) continue;
            _journal.Write("decision", $"Ordine {o.Request.Purpose} {o.Request.ClientOrderId} su {symbol} annullato: non più eseguibile (denaro {BotText.Num(quote.Bid)} sotto il limite {BotText.Num(o.Request.LimitPrice)})",
                MarketKind.Crypto, symbol, new { clientOrderId = o.Request.ClientOrderId, purpose = o.Request.Purpose });
            // an unfilled below-SMA half sale is not used up: the next daily decision may place it again
            if (o.Request.Reason.StartsWith(TrendAtrStrategy.BelowSmaReason, StringComparison.Ordinal) && o.FilledQuantity == 0m
                && _repo.Positions.Get(symbol, c.IsPaper) is { BelowSmaSoldOn: not null } held)
                _repo.Positions.Upsert(held with { BelowSmaSoldOn = null }, c.IsPaper);
        }
        foreach (var o in sells.Where(o => o.Request.Purpose == OrderPurpose.StopExit && (o.Request.LimitPrice > quote.Bid || o.CreatedAt < c.Now)))
        {
            if (_repo.Positions.Get(symbol, c.IsPaper) is not { Quantity: > 0 } pos) continue;
            // the replacement must be allowed before the old exit goes (stale data, clock, an anomalous wick)
            var probe = new OrderRequest(o.Request.ClientOrderId, symbol, OrderSide.Sell, o.Request.Quantity, c.Rm.MarketableLimitPrice(OrderSide.Sell, quote), OrderPurpose.StopExit, o.Request.Reason);
            var check = c.Rm.Check(probe, new RiskContext(c.Cfg.Crypto.BudgetEur, c.Equity, c.Peak, c.DayStart, 0, 0m, quote, c.Now, c.SkewMs, _state.Halted, false,
                SymbolAnomalous: _prices.TryGetValue(symbol, out var window) && c.Rm.IsAnomalous(window, c.Now)));
            if (!check.Allowed) { Postpone(c, symbol, "riprezzo-" + (DataCategory(check.Reason) ?? "rischio"), $"Uscita su {symbol} non riprezzata: {check.Reason}; resta l'ordine aperto"); continue; }
            if ((await CancelAsync(c.Ex, o, ct).ConfigureAwait(false))?.State != OrderState.Cancelled) continue;
            _journal.Write("decision", $"Uscita {o.Request.ClientOrderId} su {symbol} non eseguita a {BotText.Num(o.Request.LimitPrice)}: riprezzata al denaro attuale",
                MarketKind.Crypto, symbol, new { clientOrderId = o.Request.ClientOrderId, bid = quote.Bid });
            await TryPlaceAsync(c, symbol, new Signal(SignalAction.Sell, symbol, 1m, 0m, OrderPurpose.StopExit, o.Request.Reason), pos, quote, null, ct).ConfigureAwait(false);
        }
    }

    /// <summary>A refusal for this client id, journaled once per (id, message).</summary>
    void RefuseOnce(Cycle c, string id, string symbol, string message)
    {
        var key = $"refused:{c.Acct}:{id}";
        if (_repo.Kv.Get(key) == message) return;
        _repo.Kv.Set(key, message);
        _journal.Write("decision", message, MarketKind.Crypto, symbol, new { clientOrderId = id });
    }

    /// <summary>A postponed order, journaled once per (symbol, category, Rome day); returns true (the signal is kept).</summary>
    bool Postpone(Cycle c, string symbol, string category, string message)
    {
        JournalOncePerDay(c, symbol, category, "decision", message);
        return true;
    }

    void JournalOncePerDay(Cycle c, string symbol, string category, string kind, string message)
    {
        var key = $"once:{c.Acct}:{symbol}:{category}:{RomeDate(c.Now):yyyy-MM-dd}";
        if (_repo.Kv.Get(key) is not null) return;
        _repo.Kv.Set(key, message);
        _journal.Write(kind, message, MarketKind.Crypto, symbol, new { category });
    }

    /// <summary>
    /// Risk reasons that are about the data or the moment, not the order: the signal is postponed (no eval marker) and they dedupe by
    /// category. Final review F5/F7: an anomaly pause, a wide spread and anomalous prices on the symbol postpone too.
    /// </summary>
    static string? DataCategory(string? reason) =>
        reason is null ? null
        : reason.StartsWith("orologio", StringComparison.Ordinal) ? "orologio"
        : reason.StartsWith("dati vecchi", StringComparison.Ordinal) ? "dati-vecchi"
        : reason.StartsWith("quotazione non valida", StringComparison.Ordinal) ? "quotazione-non-valida"
        : reason.StartsWith("pausa per prezzi anomali", StringComparison.Ordinal) ? "pausa-anomalia"
        : reason.StartsWith("spread troppo ampio", StringComparison.Ordinal) ? "spread"
        : reason.StartsWith("prezzi anomali su questo simbolo", StringComparison.Ordinal) ? "prezzi-anomali"
        : null;

    /// <summary>Stores the order as Pending before sending it, then the ack (FilledQuantity comes from fills only, ruling P35).</summary>
    async Task<OrderAck> PlaceAsync(Cycle c, OrderRequest req, bool stopLimit, bool journalRejection, CancellationToken ct)
    {
        var rec = new OrderRecord(req, c.Ex.ExchangeId, c.IsPaper, OrderState.Pending, null, 0m, null, null, c.Now, c.Now);
        _repo.Orders.Upsert(rec);
        OrderAck ack;
        try
        {
            ack = stopLimit ? await c.Ex.PlaceStopLimitOrderAsync(req, ct).ConfigureAwait(false)
                            : await c.Ex.PlaceLimitOrderAsync(req, ct).ConfigureAwait(false);
        }
        catch (ArgumentException e) { ack = new OrderAck(req.ClientOrderId, null, OrderState.Rejected, 0m, null, e.Message); }      // refused before sending
        catch (Exception e) when (e is not OperationCanceledException)
        { ack = new OrderAck(req.ClientOrderId, null, OrderState.Pending, 0m, null, "esito incerto: " + e.Message); }               // the reconciler resolves it
        if (ack.Error is { } raw) ack = ack with { Error = _journal.Scrub(raw) };   // final review M14: an exchange error may echo a key
        _repo.Orders.Upsert(rec with { State = ack.State, ExchangeOrderId = ack.ExchangeOrderId, Error = ack.Error, UpdatedAt = _clock.UtcNow });
        _journal.Write("order", $"Ordine {BotText.Side(req.Side)} {BotText.Num(req.Quantity)} {req.Symbol} a {BotText.Num(req.LimitPrice)} € ({req.Purpose}): {req.Reason}",
            MarketKind.Crypto, req.Symbol, new { clientOrderId = req.ClientOrderId, isPaper = c.IsPaper, stopPrice = req.StopPrice, state = ack.State });
        if (ack.State == OrderState.Rejected && journalRejection)
        {
            var text = $"Ordine {req.Purpose} su {req.Symbol} rifiutato dall'exchange: {ack.Error}";
            if (req.Purpose != OrderPurpose.StopExit) _journal.Write("decision", text, MarketKind.Crypto, req.Symbol, new { clientOrderId = req.ClientOrderId });
            else                                                                 // final review F13: a protective exit that failed is pushed
            {
                var key = $"alert.stopexit:{c.Acct}:{req.Symbol}:{RomeDate(c.Now):yyyy-MM-dd}";
                if (_repo.Kv.Get(key) != (ack.Error ?? ""))
                {
                    _repo.Kv.Set(key, ack.Error ?? "");
                    _journal.Write("alert", text, MarketKind.Crypto, req.Symbol, new { clientOrderId = req.ClientOrderId });
                }
            }
        }
        return ack;
    }

    // ---- emergency stop (REALE, spec 17.4, ruling P32) ----

    /// <param name="coverageOnly">Final review F11 (stopped): only when the open stops hold less than the free coins; the existing stop price is kept (no ratchet).</param>
    async Task RefreshEmergencyStopAsync(Cycle c, string symbol, Quote quote, CancellationToken ct, bool coverageOnly = false)
    {
        var pos = _repo.Positions.Get(symbol, isPaper: false);
        if (pos is not { Quantity: > 0, InitialStopDistance: > 0 }) return;
        if (await CapabilitiesAsync(c, ct).ConfigureAwait(false) is not { } caps) return;
        if (!caps.StopLimit)
        {
            if (_repo.Kv.Get($"alert.nostoplimit:{symbol}") is not null) return;
            _repo.Kv.Set($"alert.nostoplimit:{symbol}", c.Now.ToString("O", CultureInfo.InvariantCulture));
            _journal.Write("alert", $"L'exchange non supporta ordini stop-limit: nessuno stop di emergenza per {symbol}", MarketKind.Crypto, symbol);
            return;
        }
        if (await RulesAsync(c, symbol, ct).ConfigureAwait(false) is not { } rules) return;

        var existing = _repo.Orders.GetOpen(false).Where(o => o.Request.Symbol == symbol && o.Request.Purpose == OrderPurpose.EmergencyStop).ToList();
        if (existing.Any(o => o.State == OrderState.Pending)) return;          // wait for the reconciler to resolve it
        var qty = rules.RoundAmount(pos.Quantity - OpenSellQuantity(c, symbol));
        var stop = rules.RoundPrice(ExitRules.EmergencyStopPrice(pos, c.Trend), OrderSide.Sell);
        if (coverageOnly)
        {
            if (existing.Sum(o => o.Request.Quantity - o.FilledQuantity) >= qty) return;                    // covered
            if (existing.Select(o => o.Request.StopPrice).FirstOrDefault(s => s is > 0) is { } kept) stop = kept;
        }
        var limit = rules.RoundPrice(stop * (1 - c.Cfg.Risk.MaxLimitOffset), OrderSide.Sell);
        var belowMinimum = rules.Validate(qty, limit) is not null;
        if (stop <= 0 || limit <= 0 || belowMinimum)
        {
            if (coverageOnly)                                                   // stopped: what is on the exchange stays
            {
                if (belowMinimum && qty > 0) JournalOncePerDay(c, symbol, "es-minimo", "alert", $"Stop di emergenza su {symbol} non piazzabile: quantità sotto il minimo dell'exchange");
                return;
            }
            foreach (var o in existing) await CancelAsync(c.Ex, o, ct).ConfigureAwait(false);
            if (belowMinimum && qty > 0)                                       // fix round 1 (A6b); qty 0 = the position is already being sold; F13: an alert
                JournalOncePerDay(c, symbol, "es-minimo", "alert", $"Stop di emergenza su {symbol} non piazzabile: quantità sotto il minimo dell'exchange");
            return;
        }
        if (existing.Count == 1 && existing[0].Request.Quantity - existing[0].FilledQuantity == qty
            && existing[0].Request.StopPrice is { } current && stop < current * 1.01m) return;   // keep it

        // a rejected stop is retried only when the keep rule would replace it, or every 15 minutes (fix round 1, A2)
        var retryKey = $"es.retry:{c.Acct}:{symbol}";
        if (existing.Count == 0 && _repo.Kv.GetJson<EmergencyAttempt>(retryKey) is { } last
            && last.Quantity == qty && stop < last.Stop * 1.01m && c.Now - last.At < EmergencyRetryEvery) return;

        var day = RomeDate(c.Now);
        var k = 0;
        string id;
        while (_repo.Orders.GetByClientId(id = ClientOrderIds.For(c.Ex.ExchangeId, symbol, OrderPurpose.EmergencyStop, day, k)) is not null) k++;   // picked before cancelling
        var request = new OrderRequest(id, symbol, OrderSide.Sell, qty, limit, OrderPurpose.EmergencyStop, "stop di emergenza", stop);

        // protective orders still obey stale data, clock skew and an invalid quote (fix round 1, A3): checked before the old stop goes
        var decision = c.Rm.Check(request, new RiskContext(c.Cfg.Crypto.BudgetEur, c.Equity, c.Peak, c.DayStart, 0, 0m, quote, c.Now, c.SkewMs, _state.Halted, false));
        if (!decision.Allowed)
        {
            // final review F13: a refusal that leaves the position without any stop is an alert
            JournalOncePerDay(c, symbol, "es-" + (DataCategory(decision.Reason) ?? decision.Reason), existing.Count > 0 ? "decision" : "alert", existing.Count > 0
                ? $"Stop di emergenza su {symbol} non aggiornato: {decision.Reason}; resta quello già sull'exchange"
                : $"Stop di emergenza su {symbol} non piazzato: {decision.Reason}");
            return;
        }
        foreach (var o in existing)
            if ((await CancelAsync(c.Ex, o, ct).ConfigureAwait(false))?.State != OrderState.Cancelled) return;
        // no Running check here: placing the replacement is part of keeping the stop, even if STOP arrived meanwhile (A1)

        var ack = await PlaceAsync(c, request, stopLimit: true, journalRejection: false, ct).ConfigureAwait(false);
        if (ack.State != OrderState.Rejected) { _repo.Kv.Delete(retryKey); return; }
        _repo.Kv.SetJson(retryKey, new EmergencyAttempt(qty, stop, c.Now));
        var errorKey = $"alert.es:{c.Acct}:{symbol}:{day:yyyy-MM-dd}";
        if (_repo.Kv.Get(errorKey) == (ack.Error ?? "")) return;
        _repo.Kv.Set(errorKey, ack.Error ?? "");
        _journal.Write("decision", $"Stop di emergenza su {symbol} rifiutato dall'exchange: {ack.Error}", MarketKind.Crypto, symbol, new { clientOrderId = id });
        // final review F13: pushed to Telegram and the HUD (anti-goal 4: no silent failure)
        _journal.Write("alert", $"Stop di emergenza su {symbol} non piazzato: rifiutato dall'exchange ({ack.Error}). La posizione non ha uno stop sull'exchange.",
            MarketKind.Crypto, symbol, new { clientOrderId = id });
    }

    async Task<bool> CancelEmergencyStopsAsync(Cycle c, string symbol, CancellationToken ct)
    {
        foreach (var o in _repo.Orders.GetOpen(c.IsPaper).Where(o => o.Request.Symbol == symbol && o.Request.Purpose == OrderPurpose.EmergencyStop).ToList())
            if ((await CancelAsync(c.Ex, o, ct).ConfigureAwait(false))?.State != OrderState.Cancelled) return false;
        return true;
    }

    // ---- STOP, halt and manual actions ----

    /// <summary>STOP (spec 17.4): cancels open Entry, TakeProfit, Rebalance and Pac orders; emergency stops and StopExit orders stay.</summary>
    public async Task<int> StopAsync(string source, CancellationToken ct)
    {
        _state.Running = false;                                                // at once: a running cycle places nothing more
        _state.Save(_repo);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (n, unconfirmed) = await CancelOpenAsync(_exchangeFor(_state.Mode), _state.IsPaper, o => StopCancels(o.Request.Purpose), ct).ConfigureAwait(false);
            var tail = unconfirmed > 0 ? $"; annullamenti non confermati: {unconfirmed}, ritentati a ogni ciclo" : "";
            _journal.Write("stop", $"STOP da {source}: annullati {n} ordini, stop di emergenza mantenuti{tail}", MarketKind.Crypto, null,
                new { source, cancelled = n, unconfirmed });
            return n;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Final review F12: set by <see cref="RemoveEmergencyStopsAsync"/>; the stopped coverage pass places nothing until the next <see cref="Start"/>.</summary>
    public const string EmergencyStopsRemovedKey = "es.removed";

    /// <summary>
    /// Final review F12: cancels the REAL emergency stops whatever the mode (after "Torna alla SIMULAZIONE" they are still on the exchange)
    /// and records it, so a stopped cycle does not place them again. The endpoint refuses while running in REALE.
    /// </summary>
    public async Task<int> RemoveEmergencyStopsAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _repo.Kv.Set(EmergencyStopsRemovedKey, _clock.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            static bool Es(OrderRecord o) => o.Request.Purpose == OrderPurpose.EmergencyStop;
            var (n, unconfirmed) = _repo.Orders.GetOpen(false).Any(Es)
                ? await CancelOpenAsync(_exchangeFor(BotMode.Live), false, Es, ct).ConfigureAwait(false)
                : (0, 0);
            if (_repo.Orders.GetOpen(true).Any(Es))                              // SIMULAZIONE places none (P32); a leftover row goes too
            {
                var (pn, pu) = await CancelOpenAsync(_exchangeFor(BotMode.Paper), true, Es, ct).ConfigureAwait(false);
                n += pn; unconfirmed += pu;
            }
            var tail = unconfirmed > 0 ? $"; annullamenti non confermati: {unconfirmed}" : "";
            _journal.Write("stop", $"Stop di emergenza REALI rimossi: annullati {n} ordini{tail}. Non vengono ripiazzati finché il bot resta fermo.", MarketKind.Crypto, null,
                new { cancelled = n, unconfirmed });
            return n;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Runs <paramref name="edit"/> between two cycles, under the cycle gate (Task 21 fix round 1): API writes to positions,
    /// orders or the paper account never interleave with a cycle or the reconciler (which only runs inside a cycle).
    /// </summary>
    public async Task<T> EditBetweenCyclesAsync<T>(Func<T> edit, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return edit(); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// The startup reconcile (Task 22, carry-over 1) under the cycle gate: it never interleaves with a cycle or an API edit.
    /// A failure propagates; the next cycle reconciles again before it places anything.
    /// </summary>
    public async Task<ReconcileReport> ReconcileAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await _reconciler.ReconcileAsync(ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public void Start(string source)
    {
        _repo.Kv.Delete(EmergencyStopsRemovedKey);                             // final review F12: a start re-arms the emergency stops
        _state.Running = true;
        _state.Save(_repo);
        _journal.Write("manual", $"Bot avviato da {source}", MarketKind.Crypto, null, new { source });
    }

    /// <summary>Final review M9: <see cref="Unhalt"/> between two cycles (under the cycle gate).</summary>
    public async Task UnhaltAsync(string source, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { Unhalt(source); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Final review M11: STOP that never throws (the API, Telegram). Running is false before any exchange call; an exchange that cannot
    /// be reached (REALE without keys) is journaled and returned as the error. Returns the confirmed cancels and the error, if any.
    /// </summary>
    public async Task<(int Cancelled, string? Error)> StopSafelyAsync(string source)
    {
        try { return (await StopAsync(source, CancellationToken.None).ConfigureAwait(false), null); }
        catch (ExchangeException e)
        {
            _journal.Write("stop", $"STOP da {source}: bot fermato, ordini aperti non verificati ({e.Message})", MarketKind.Crypto, null, new { source });
            return (0, e.Message);
        }
    }

    /// <summary>Clears the halt; peak and day start restart from the current equity.</summary>
    public void Unhalt(string source)
    {
        var equity = GetEquity().EquityEur;
        var acct = CryptoAccount.Tag(_state.IsPaper);
        _state.Halted = false;
        _state.HaltReason = null;
        _state.Save(_repo);
        _repo.Kv.Set($"bot.peak:{acct}", Inv(equity));
        _repo.Kv.Set($"bot.daystart:{acct}:{RomeDate(_clock.UtcNow):yyyy-MM-dd}", Inv(equity));
        _journal.Write("manual", $"Blocco di rischio rimosso da {source}: nuovo riferimento {ItalianNumber.FormatEur(equity)}", MarketKind.Crypto, null, new { source, equityEur = equity });
    }

    /// <summary>Equity of the current account from the last quotes (falling back to the average entry price).</summary>
    public CryptoEquity GetEquity()
    {
        var cfg = _config();
        var isPaper = _state.IsPaper;
        var acct = CryptoAccount.Tag(isPaper);
        var now = _clock.UtcNow;
        DateTimeOffset? asOf = now;
        var positionsEur = 0m;
        foreach (var p in _repo.Positions.All(isPaper))
        {
            if (_hub.GetQuote(p.Symbol).Value is { Last: > 0 } q)
            {
                positionsEur += p.Quantity * q.Last;
                if (asOf is { } a && q.Time < a) asOf = q.Time;
            }
            else { positionsEur += p.Quantity * p.AverageEntryPrice; asOf = null; }
        }
        var cash = Cash(cfg, isPaper);
        var equity = cash + positionsEur;
        return new CryptoEquity(cash, positionsEur, equity, KvDecimal($"bot.daystart:{acct}:{RomeDate(now):yyyy-MM-dd}") ?? equity, KvDecimal($"bot.peak:{acct}") ?? equity, asOf);
    }

    // ---- helpers ----

    static bool StopCancels(OrderPurpose p) => p is OrderPurpose.Entry or OrderPurpose.TakeProfit or OrderPurpose.Rebalance or OrderPurpose.Pac;

    /// <summary>Final review M7: a halt cancels every open buy that is not protective.</summary>
    static bool HaltCancels(OrderRecord o) => o.Request.Side == OrderSide.Buy && o.Request.Purpose is OrderPurpose.Entry or OrderPurpose.Pac or OrderPurpose.Rebalance;

    static bool IsValid(Quote q) => q.Bid > 0 && q.Ask > 0 && q.Ask >= q.Bid && q.Last > 0;

    /// <summary>Cancels on the exchange; the row becomes Cancelled only when the exchange confirms it.</summary>
    async Task<OrderAck?> CancelAsync(ICryptoExchange ex, OrderRecord o, CancellationToken ct)
    {
        OrderAck ack;
        try { ack = await ex.CancelOrderAsync(o.Request.ClientOrderId, o.Request.Symbol, ct).ConfigureAwait(false); }
        catch (ExchangeException) { return null; }
        if (ack.State == OrderState.Cancelled) _repo.Orders.Upsert(o with { State = OrderState.Cancelled, UpdatedAt = _clock.UtcNow });
        return ack;
    }

    /// <summary>Cancels the matching open rows; returns how many the exchange confirmed and how many it did not.</summary>
    async Task<(int Confirmed, int Unconfirmed)> CancelOpenAsync(ICryptoExchange ex, bool isPaper, Func<OrderRecord, bool> which, CancellationToken ct,
        Action<OrderRecord>? onConfirmed = null)
    {
        int confirmed = 0, unconfirmed = 0;
        foreach (var o in _repo.Orders.GetOpen(isPaper).Where(which).ToList())
        {
            if ((await CancelAsync(ex, o, ct).ConfigureAwait(false))?.State != OrderState.Cancelled) { unconfirmed++; continue; }
            confirmed++;
            onConfirmed?.Invoke(o);
        }
        return (confirmed, unconfirmed);
    }

    decimal OpenSellQuantity(Cycle c, string symbol) => _repo.Orders.GetOpen(c.IsPaper)
        .Where(o => o.Request.Symbol == symbol && o.Request.Side == OrderSide.Sell && o.Request.Purpose != OrderPurpose.EmergencyStop)
        .Sum(o => o.Request.Quantity - o.FilledQuantity);

    async Task<MarketRules?> RulesAsync(Cycle c, string symbol, CancellationToken ct)
    {
        if (c.Rules.TryGetValue(symbol, out var rules)) return rules;
        try { rules = await c.Ex.GetMarketRulesAsync(symbol, ct).ConfigureAwait(false); }
        catch (ExchangeException) { return null; }
        return c.Rules[symbol] = rules;
    }

    async Task<ExchangeCapabilities?> CapabilitiesAsync(Cycle c, CancellationToken ct)
    {
        if (_caps is not null && ReferenceEquals(_capsFor, c.Ex)) return _caps;
        try { _caps = await c.Ex.GetCapabilitiesAsync(ct).ConfigureAwait(false); _capsFor = c.Ex; return _caps; }
        catch (ExchangeException) { return null; }
    }

    // cash = budget + sells − buys (fees in EUR) over the account's fills since paper.reset_at; a buy fee paid in coins is not cash (B2)
    decimal Cash(AppConfig cfg, bool isPaper)
    {
        var cash = cfg.Crypto.BudgetEur;
        foreach (var f in _repo.Fills.Since(CryptoAccount.FillsFrom(_repo.Kv, isPaper), isPaper)) cash += CryptoAccount.CashDelta(f);
        return cash;
    }

    /// <summary>Final review F1: min(position, Σ assigned holdings of the symbol's asset).</summary>
    static decimal AssignedQuantity(AppConfig cfg, PositionState p) => Math.Min(p.Quantity,
        cfg.Crypto.AssignedHoldings.Where(h => string.Equals(h.Asset, CryptoAccount.BaseOf(p.Symbol), StringComparison.OrdinalIgnoreCase)).Sum(h => h.Quantity));

    decimal PriceOf(PositionState p, IReadOnlyDictionary<string, Quote> fresh)
    {
        if (fresh.TryGetValue(p.Symbol, out var q) && q.Last > 0) return q.Last;
        return _hub.GetQuote(p.Symbol).Value is { Last: > 0 } last ? last.Last : p.AverageEntryPrice;
    }

    DateTimeOffset? LastPacFill(string symbol, bool isPaper) => _repo.Fills.Since(CryptoAccount.FillsFrom(_repo.Kv, isPaper), isPaper, symbol)
        .Where(f => f.Side == OrderSide.Buy).Reverse()
        .FirstOrDefault(f => _repo.Orders.GetByClientId(f.ClientOrderId)?.Request.Purpose == OrderPurpose.Pac)?.Time;

    decimal? KvDecimal(string key) =>
        decimal.TryParse(_repo.Kv.Get(key), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;

    static string Inv(decimal v) => v.ToString(CultureInfo.InvariantCulture);

    static DateOnly RomeDate(DateTimeOffset t) => MarketCalendar.LocalDate(Venue.Crypto, t);

    static DateTimeOffset RomeMidnightUtc(DateOnly day) =>
        new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), MarketCalendar.TimeZoneFor(Venue.Crypto)), TimeSpan.Zero);
}
