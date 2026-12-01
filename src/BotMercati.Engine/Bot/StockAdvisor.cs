using System.Globalization;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;
using BotMercati.Core.Time;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Market;
using Ind = BotMercati.Core.Indicators.Indicators;

namespace BotMercati.Engine.Bot;

/// <summary>
/// Stocks are traded by hand at an Italian broker (spec 17): the advisor never places an order. It produces suggestions
/// (limit price, shares, EUR amount, reason) that the user marks Eseguito or Ignora, and it only monitors imported holdings.
/// </summary>
public sealed partial class StockAdvisor
{
    public const int MaxDataAgeSeconds = 1200;
    const string CandleSource = "stocks";
    static readonly TimeSpan CandleRetry = TimeSpan.FromMinutes(15);

    readonly IStockData _data;
    readonly IFxRates _fx;
    readonly MarketDataHub _hub;
    readonly Repositories _repo;
    readonly Journal _journal;
    readonly Func<AppConfig> _config;
    readonly IClock _clock;
    readonly Func<string, IStrategy>? _strategyFor;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Dictionary<string, (DateOnly Day, List<Candle> Candles)> _daily = new(StringComparer.Ordinal);
    readonly Dictionary<string, DateTimeOffset> _attempt = new(StringComparer.Ordinal);

    public StockAdvisor(IStockData data, IFxRates fx, MarketDataHub hub, Repositories repo, Journal journal, Func<AppConfig> config, IClock clock,
        Func<string, IStrategy>? strategyFor = null)
    {
        _data = data; _fx = fx; _hub = hub; _repo = repo; _journal = journal; _config = config; _clock = clock; _strategyFor = strategyFor;
    }

    public event Action<StockSuggestion>? SuggestionCreated;
    /// <summary>Final review F20/F21: a suggestion changed state (expired, executed, ignored or corrected); the UI hears it on SSE.</summary>
    public event Action<StockSuggestion>? SuggestionChanged;

    void Changed(StockSuggestion s)
    {
        try { SuggestionChanged?.Invoke(s); } catch (Exception) { /* a failing subscriber never breaks the advisor */ }
    }

    // ---- the cycle ----

    public async Task<IReadOnlyList<StockSuggestion>> RunAsync(CancellationToken ct, bool suggestionsEnabled = true)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await RunCoreAsync(suggestionsEnabled, ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    async Task<IReadOnlyList<StockSuggestion>> RunCoreAsync(bool suggestionsEnabled, CancellationToken ct)
    {
        var cfg = _config(); var now = _clock.UtcNow; var created = new List<StockSuggestion>();
        if (suggestionsEnabled) ExpirePending(now);
        await CheckStockHaltAsync(cfg, now, ct).ConfigureAwait(false);                              // final review F23

        var symbols = cfg.Stocks.Watchlist.Concat(_repo.StockPositions.All().Select(p => p.Symbol))
            .Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Dictionary<string, decimal>? values = null;       // managed position values in EUR, built once per run when a strategy needs them

        foreach (var symbol in symbols)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
            var inst = InstrumentResolver.For(symbol);
            var venue = inst.Venue;
            if (MarketCalendar.GetPhase(venue, now) != SessionPhase.Continuous) continue;
            var local = TimeZoneInfo.ConvertTime(now, MarketCalendar.TimeZoneFor(venue)).DateTime;
            if (TimeOnly.FromDateTime(local) < (venue == Venue.BorsaItaliana ? new TimeOnly(9, 15) : new TimeOnly(9, 45))) continue;   // open + 15 min
            var today = DateOnly.FromDateTime(local);
            var romeDay = RomeDate(now);

            var point = _hub.GetQuote(symbol);
            if (point.Value is null || point.Stale) continue;                                      // the hub raises the single alert
            var quote = point.Value;

            decimal fx;
            try { fx = await _fx.EurPerUnitAsync(inst.Currency, today, ct).ConfigureAwait(false); }
            catch (InvalidOperationException e)                                                    // ruling P22: degrade, never abort
            {
                var fxKey = $"alert.fx:{inst.Currency}:{romeDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
                if (_repo.Kv.Get(fxKey) is null) { _repo.Kv.Set(fxKey, "1"); _journal.Write("alert", e.Message, MarketKind.Stock, symbol); }
                continue;
            }

            var pos = _repo.StockPositions.GetBySymbol(symbol.ToUpperInvariant());
            if (pos is not null) ReviewAlert(pos, quote, fx);

            // the candle cache feeds the HUD sparklines and /api/estimates, so it is refreshed even while suggestions are paused
            var (completed, staleSet) = await CompletedCandlesAsync(symbol, today, romeDay, ct).ConfigureAwait(false);
            if (!suggestionsEnabled) continue;
            if (pos is { ManagedByBot: false }) continue;                                         // ruling P40: monitored only

            PositionState? state = null;
            if (pos is not null)
            {
                pos = ManageOnQuote(cfg, pos, quote, completed, symbol, romeDay);
                state = pos.ToPositionState();
            }
            // final review F4: a set kept from an earlier day ends with that day's partial bar: no decision on it.
            // Residual R4: only the candle-based decision waits; a held trend position's stop and take-profit need only the quote.
            var heldTrend = pos is { Quantity: > 0 } && string.Equals(pos.StrategyId, "trend", StringComparison.OrdinalIgnoreCase);
            if (staleSet)
            {
                OncePerDay(symbol, "nohistory-today", romeDay, "decision", $"storico di oggi non disponibile per {symbol}: decisione rinviata");
                if (!heldTrend) continue;
            }

            values ??= await ManagedValuesAsync(today, ct).ConfigureAwait(false);
            var budget = cfg.Stocks.BudgetEur;
            var cash = Math.Max(0m, budget - _repo.StockPositions.All().Where(p => p.ManagedByBot).Sum(p => p.Quantity * p.AverageCostEur));
            // final review F15 (spec 17.3): a position belongs to the strategy that opened it; only its own exits apply
            var configured = cfg.Stocks.Strategy.Kind.ToLowerInvariant();
            Signal signal;
            if (staleSet)
                signal = ExitRules.Evaluate(state!, quote, double.NaN, cfg.Stocks.Strategy.Trend ?? new TrendAtrParams(), symbol);
            else if (pos is { Quantity: > 0 } && !string.Equals(pos.StrategyId, configured, StringComparison.OrdinalIgnoreCase))
            {
                OncePerDay(symbol, "proprietario", romeDay, "decision", $"{symbol}: posizione della strategia {pos.StrategyId}, la strategia {configured} non la gestisce");
                if (!string.Equals(pos.StrategyId, "trend", StringComparison.OrdinalIgnoreCase)) continue;
                signal = ExitRules.Evaluate(state!, quote, double.NaN, cfg.Stocks.Strategy.Trend ?? new TrendAtrParams(), symbol);
            }
            else
            {
                var strategy = _strategyFor?.Invoke(symbol) ?? StrategyFactory.Create(cfg.Stocks.Strategy, LastPacBuy);
                signal = strategy.Evaluate(new MarketSnapshot(inst, completed, quote, now), state, new PortfolioContext(budget, cash, values, now));
            }
            if (signal.Action == SignalAction.None) continue;
            var side = signal.Action == SignalAction.Buy ? OrderSide.Buy : OrderSide.Sell;
            if (side == OrderSide.Sell && pos is null) continue;

            var key = $"{symbol}|{side}|{romeDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
            if (_repo.Suggestions.GetByKey(key) is not null) continue;                             // ruling P21

            var suggestion = BuildSuggestion(cfg, inst, symbol, side, key, signal, pos, quote, fx, today, romeDay, now, values);
            if (suggestion is null) continue;
            var id = _repo.Suggestions.Add(suggestion);
            var saved = _repo.Suggestions.Get(id)!;
            // final review F5: the below-SMA half sale is used up for its episode once it is suggested
            if (signal.Reason == TrendAtrStrategy.BelowSmaReason && signal.EpisodeStart is { } episode && pos is not null
                && _repo.StockPositions.Get(pos.Id) is { } held)
                _repo.StockPositions.Upsert(held with { BelowSmaSoldOn = episode });
            _journal.Write("suggestion",
                $"Ordine suggerito: {(side == OrderSide.Buy ? "Acquista" : "Vendi")} {BotText.Num(saved.Quantity)} {symbol} a limite {BotText.Num(saved.LimitPrice)}",
                MarketKind.Stock, symbol, new { id, side, quantity = saved.Quantity, limit = saved.LimitPrice, reason = saved.Reason });
            created.Add(saved);
            try { SuggestionCreated?.Invoke(saved); } catch (Exception) { /* a failing subscriber never breaks the cycle */ }
            }
            catch (Exception e) when (e is not OperationCanceledException)                          // one symbol never aborts the cycle
            {
                OncePerDay(symbol, "error", RomeDate(now), "decision", $"errore nel ciclo per {symbol}: {e.Message}");
            }
        }
        return created;
    }

    StockSuggestion? BuildSuggestion(AppConfig cfg, Instrument inst, string symbol, OrderSide side, string key, Signal signal, StockPositionRecord? pos,
        Quote quote, decimal fx, DateOnly today, DateOnly romeDay, DateTimeOffset now, Dictionary<string, decimal> values)
    {
        var rm = new RiskManager(cfg.Risk with { MaxDataAgeSeconds = MaxDataAgeSeconds });
        var decimals = inst.Venue == Venue.BorsaItaliana ? 3 : 2;
        var scale = (decimal)Math.Pow(10, decimals);
        var raw = rm.MarketableLimitPrice(side, quote);
        var limit = (side == OrderSide.Buy ? Math.Ceiling(raw * scale) : Math.Floor(raw * scale)) / scale;
        if (limit <= 0) return null;
        var unitEur = limit * fx;
        var protective = RiskManager.IsProtective(signal.Purpose);
        var capped = false;
        decimal qty;
        if (side == OrderSide.Buy)
        {
            var amount = Math.Min(signal.BuyAmountEur, cfg.Risk.MaxOrderEur);                                       // ruling P29
            if (signal.Purpose == OrderPurpose.Entry)                                                              // final review M2
                amount = Math.Min(amount, cfg.Stocks.BudgetEur * cfg.Risk.MaxPositionWeight - values.GetValueOrDefault(symbol));
            qty = Math.Floor(Math.Max(0m, amount) / unitEur);
        }
        else
        {
            qty = Math.Floor(signal.SellFraction >= 1m ? pos!.Quantity : pos!.Quantity * signal.SellFraction);   // whole shares only
            if (qty <= 0 && pos.Quantity < 1m)
            {
                OncePerDay(symbol, "fraction", romeDay, "decision", $"quantità frazionaria: vendi manualmente {symbol}");
                return null;
            }
            if (!protective)                                                                                            // ruling C01
            {
                var cap = Math.Floor(cfg.Risk.MaxOrderEur / unitEur);
                if (cap < qty) { qty = cap; capped = true; }
            }
        }
        if (qty <= 0) { OncePerDay(symbol, "amount", romeDay, "decision", $"importo insufficiente per 1 azione di {symbol}"); return null; }

        var after = values.GetValueOrDefault(symbol) + (side == OrderSide.Buy ? qty * unitEur : 0m);
        var ordersToday = _repo.Suggestions.List(limit: 1000).Count(s => RomeDate(s.CreatedAt) == romeDay);
        var decision = rm.Check(new OrderRequest(key, symbol, side, qty, unitEur, signal.Purpose, signal.Reason, signal.StopPrice),
            // final review F23: the stock halt refuses new buys only ("le vendite restano")
            new RiskContext(cfg.Stocks.BudgetEur, _risk.Equity ?? cfg.Stocks.BudgetEur, _risk.Peak ?? cfg.Stocks.BudgetEur, _risk.DayStart ?? cfg.Stocks.BudgetEur,
                ordersToday, after, quote, now, 0, Halted: side == OrderSide.Buy && StocksHalted, AnomalyPause: false));
        if (!decision.Allowed)
        {
            OncePerDay(symbol, $"risk:{side}", romeDay, "decision", $"Ordine non suggerito per {symbol}: {decision.Reason}");
            return null;
        }

        decimal? brokerStop = null;
        if (side == OrderSide.Buy && signal.StopPrice is { } sp)
        {
            var stop = Math.Floor((limit - (quote.Last - sp)) * scale) / scale;
            if (stop > 0) brokerStop = stop;
        }

        var closeUtc = CloseUtc(inst.Venue, today);
        var fee = Math.Round(Math.Max(cfg.Stocks.StockFeeRate * qty * unitEur, cfg.Stocks.StockFeeMinEur), 2, MidpointRounding.AwayFromZero);
        var tax = 0m;
        if (side == OrderSide.Sell)
        {
            var preview = new TaxLedger(cfg.Stocks.Regime, StocksLedger().Losses);
            var category = CategoryFor(cfg, symbol, romeDay);
            var (cost, _, _) = SellLots(LotsOf(pos!), qty, CostLedgerFactory.MethodFor(cfg.Stocks.Regime, category), today);   // final review F19: the regime's method
            tax = preview.Record(new Realization(symbol, category, today, qty * unitEur, cost, fee)).TaxEur;
        }

        var reason = signal.Reason;
        if (capped) reason += $" — ridotto al massimo per ordine ({BotText.Num(cfg.Risk.MaxOrderEur)} €)";
        if (closeUtc - now < TimeSpan.FromMinutes(30)) reason += " — attenzione: mancano meno di 30 minuti alla chiusura";
        return new StockSuggestion(0, key, now, symbol, side, qty, limit, brokerStop, closeUtc, signal.Purpose, reason, tax, fee, quote.Time);
    }

    void ExpirePending(DateTimeOffset now)
    {
        foreach (var s in _repo.Suggestions.List(SuggestionState.Pending, 1000).Where(s => s.ValidUntil < now))
            if (_repo.Suggestions.UpdateState(s.Id, SuggestionState.Pending, SuggestionState.Expired))
            {
                _journal.Write("suggestion", $"Ordine suggerito scaduto: {s.Symbol}", MarketKind.Stock, s.Symbol, new { id = s.Id });
                Changed(_repo.Suggestions.Get(s.Id)!);                                               // final review F20: the UI moves it to Scaduti
            }
    }

    void ReviewAlert(StockPositionRecord pos, Quote quote, decimal fx)
    {
        if (pos.AverageCostEur <= 0) return;
        var key = $"stock.review:{pos.Id}";
        var level = ReviewAlerts.NextLevel(quote.Last * fx / pos.AverageCostEur - 1m, _repo.Kv.Get(key));
        if (level is null) return;
        _repo.Kv.Set(key, level);
        _journal.Write("alert", ReviewAlerts.Message(pos.Symbol, level, BotText.Num(quote.Last), quote.Time), MarketKind.Stock, pos.Symbol,
            new { level, last = quote.Last, averageCostEur = pos.AverageCostEur });
    }

    /// <summary>Raises the highest price and gives a trend position without a stop 3 × ATR (ruling P30: short history keeps 0 and never throws).</summary>
    StockPositionRecord ManageOnQuote(AppConfig cfg, StockPositionRecord pos, Quote quote, List<Candle> completed, string symbol, DateOnly romeDay)
    {
        var updated = pos;
        if (quote.Last > pos.HighestPriceSinceEntry) updated = updated with { HighestPriceSinceEntry = quote.Last };
        if (updated.InitialStopDistance <= 0 && string.Equals(cfg.Stocks.Strategy.Kind, "trend", StringComparison.OrdinalIgnoreCase))
        {
            var p = cfg.Stocks.Strategy.Trend ?? new TrendAtrParams();
            var atr = completed.Count > 0 ? Ind.Atr(completed, p.AtrPeriod) : [];
            var last = atr.Length > 0 ? atr[^1] : double.NaN;
            if (double.IsFinite(last) && last > 0)
            {
                updated = updated with { InitialStopDistance = ExitRules.InitialStopDistance(last, p.AtrStopMultiplier) };
                // final review F1: a holding the user handed to the bot ("Gestita dal bot") is measured from the hand-over price
                if (updated.ExitReference is null && updated.Source is "manual" or "csv")
                    updated = updated with { ExitReference = quote.Last, HighestPriceSinceEntry = quote.Last };
            }
            else OncePerDay(symbol, "stopdata", romeDay, "decision", $"dati insufficienti per lo stop di {symbol}");
        }
        if (updated != pos) _repo.StockPositions.Upsert(updated);
        return updated;
    }

    async Task<Dictionary<string, decimal>> ManagedValuesAsync(DateOnly day, CancellationToken ct)
    {
        var values = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _repo.StockPositions.All().Where(p => p.ManagedByBot))
        {
            var last = _hub.GetQuote(p.Symbol).Value?.Last;
            decimal value = p.Quantity * p.AverageCostEur;                                          // no price or rate: carrying cost
            if (last is { } l)
            {
                try { value = p.Quantity * l * await _fx.EurPerUnitAsync(p.Currency, day, ct).ConfigureAwait(false); }
                catch (InvalidOperationException) { }
            }
            values[p.Symbol] = value;
        }
        return values;
    }

    // Fetched at most once per Rome day per symbol (retry after 15 min when nothing came back); stored for the HUD and /api/estimates.
    // Final review F4: completed = before the day of the fetch; Stale is true when the set in memory was fetched on an earlier day.
    async Task<(List<Candle> Candles, bool Stale)> CompletedCandlesAsync(string symbol, DateOnly today, DateOnly romeDay, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var days = StrategyFactory.HistoryDays(_config().Stocks.Strategy, MarketKind.Stock);   // final review M3
        var dayKey = $"stock.candles:{symbol}";
        var romeText = romeDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        _daily.TryGetValue(symbol, out var cached);
        if (cached.Candles is null || cached.Day != romeDay)
        {
            if (_repo.Kv.Get(dayKey) == romeText)                                                   // fetched today before a restart
            {
                var stored = _repo.Candles.Get(CandleSource, symbol, now.AddDays(-days)).ToList();
                if (stored.Count > 0) _daily[symbol] = cached = (romeDay, stored);
            }
        }
        if (cached.Candles is null || cached.Day != romeDay)
        {
            var retry = _attempt.TryGetValue(symbol, out var last) && now - last < CandleRetry;
            if (!retry)
            {
                _attempt[symbol] = now;
                var fetched = await _data.GetDailyAsync(symbol, today.AddDays(-days), ct).ConfigureAwait(false);
                if (fetched.Count > 0)
                {
                    _repo.Candles.Upsert(CandleSource, symbol, fetched);
                    _repo.Kv.Set(dayKey, romeText);
                    _daily[symbol] = cached = (romeDay, fetched.ToList());
                }
                else if (cached.Candles is null)
                    OncePerDay(symbol, "nohistory", romeDay, "alert", $"storico non disponibile per {symbol}");
            }
        }
        if (cached.Candles is null) return ([], false);                                             // yesterday's set (if any) beats none for the HUD
        var day = cached.Day;
        return (cached.Candles.Where(k => DateOnly.FromDateTime(k.Time.UtcDateTime) < day && k.Open > 0 && k.High > 0 && k.Low > 0 && k.Close > 0)
            .OrderBy(k => k.Time).ToList(), day != romeDay);
    }

    DateTimeOffset? LastPacBuy(string symbol)
    {
        DateTimeOffset? best = null;
        foreach (var s in _repo.Suggestions.ListBySymbol(symbol, 1000).Where(s => s.Side == OrderSide.Buy && s.Purpose == OrderPurpose.Pac))
        {
            DateTimeOffset? t = s.State switch { SuggestionState.Executed => s.ExecutedAt ?? s.CreatedAt, SuggestionState.Pending => s.CreatedAt, _ => null };
            if (t is { } v && (best is null || v > best)) best = v;
        }
        return best;
    }

    // ---- the user's answers ----

    public async Task<StockSuggestion> MarkExecutedAsync(long id, decimal price, decimal quantity, decimal feesEur, DateTimeOffset at, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await MarkExecutedCoreAsync(id, price, quantity, feesEur, at, ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    async Task<StockSuggestion> MarkExecutedCoreAsync(long id, decimal price, decimal quantity, decimal feesEur, DateTimeOffset at, CancellationToken ct)
    {
        var s = _repo.Suggestions.Get(id) ?? throw new KeyNotFoundException($"ordine suggerito {id} non trovato");
        if (price <= 0 || quantity <= 0 || feesEur < 0) throw new ArgumentException("prezzo e quantità devono essere positivi e le commissioni non negative");
        var inst = InstrumentResolver.For(s.Symbol);
        var symbol = s.Symbol.ToUpperInvariant();
        var pos = _repo.StockPositions.GetBySymbol(symbol);
        CheckConfirmable(s, at);
        if (s.Side == OrderSide.Sell && (pos is null || quantity > pos.Quantity))
            throw new ArgumentException("la quantità venduta supera la posizione");

        var date = MarketCalendar.LocalDate(inst.Venue, at);
        decimal fx;
        try { fx = await _fx.EurPerUnitAsync(inst.Currency, date, ct).ConfigureAwait(false); }       // ruling P22: before any write
        catch (InvalidOperationException e) { throw new ArgumentException(e.Message, e); }

        // final review F2: the state, the position, the lots and the realization in ONE transaction; the journal follows the commit
        var cfg = _config();
        _repo.Db.InTransaction(() =>
        {
            if (!_repo.Suggestions.UpdateState(id, s.State, SuggestionState.Executed, price, quantity, feesEur, at))
                throw new InvalidOperationException("ordine suggerito non in attesa");
            if (s.Side == OrderSide.Buy) ApplyBuy(cfg, inst, symbol, pos, quantity, price, fx, feesEur, date, s);
            else ApplySale(cfg, pos!, quantity, quantity * price * fx, feesEur, date, s.Id, s.Purpose == OrderPurpose.TakeProfit);
        });

        _journal.Write("suggestion",
            $"Ordine eseguito: {BotText.Side(s.Side)} {BotText.Num(quantity)} {s.Symbol} a {BotText.Num(price)} (commissioni {BotText.Num(feesEur)} €)",
            MarketKind.Stock, s.Symbol, new { id, price, quantity, feesEur });
        var saved = _repo.Suggestions.Get(id)!;
        Changed(saved);
        return saved;
    }

    /// <summary>
    /// Final review F20: Pending, or Expired when it was executed before its validity ended and is confirmed within 7 days of it
    /// (a sale made at the broker before the close and confirmed in the evening). Anything else is not confirmable.
    /// </summary>
    void CheckConfirmable(StockSuggestion s, DateTimeOffset at)
    {
        if (s.State == SuggestionState.Pending) return;
        if (s.State != SuggestionState.Expired) throw new InvalidOperationException("ordine suggerito non in attesa");
        if (_clock.UtcNow > s.ValidUntil + ExpiredConfirmWindow) throw new SuggestionExpiredException(ExpiredTooLongMessage);
        if (at > s.ValidUntil) throw new ArgumentException("data di esecuzione successiva alla scadenza dell'ordine: registra la vendita dalla posizione");
    }

    public StockSuggestion Ignore(long id)
    {
        var s = _repo.Suggestions.Get(id) ?? throw new KeyNotFoundException($"ordine suggerito {id} non trovato");
        if (!_repo.Suggestions.UpdateState(id, SuggestionState.Pending, SuggestionState.Ignored))
            throw new InvalidOperationException("ordine suggerito non in attesa");
        _journal.Write("suggestion", $"Ordine suggerito ignorato: {s.Symbol}", MarketKind.Stock, s.Symbol, new { id });
        var saved = _repo.Suggestions.Get(id)!;
        Changed(saved);
        return saved;
    }

    /// <summary>
    /// Sets "Gestita dal bot" under the advisor gate (Task 21 fix round 1), so a running cycle, an execution or an added
    /// holding never writes back the old flag. Null when the position does not exist (any more).
    /// </summary>
    public async Task<StockPositionRecord?> SetManagedByBotAsync(long id, bool managed, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_repo.StockPositions.Get(id) is not { } pos) return null;
            var updated = pos with { ManagedByBot = managed };
            _repo.StockPositions.Upsert(updated);
            _journal.Write("manual", $"{pos.Symbol}: {(managed ? "gestita dal bot" : "solo monitorata")}", MarketKind.Stock, pos.Symbol, new { id, managedByBot = managed });
            if (pos.ManagedByBot != managed) await ShiftHaltReferencesAsync(pos, updated, ct).ConfigureAwait(false);   // final review residual R6
            return updated;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The stock tax ledger rebuilt from the stored realizations in date order (ruling P28).</summary>
    public TaxLedger StocksLedger()
    {
        var cfg = _config();
        var ledger = new TaxLedger(cfg.Stocks.Regime, cfg.Tax.OpeningLosses.Where(l => l.Basket == Basket.Financial));
        foreach (var r in _repo.Tax.Realizations(MarketKind.Stock, false).OrderBy(r => r.Date)) ledger.Record(r);
        return ledger;
    }

    /// <param name="replace">Final review F22 (CSV snapshot): an existing csv-source holding is set to these values instead of added to.</param>
    public async Task<StockPositionRecord> AddHoldingAsync(string symbol, decimal quantity, decimal unitCostEur, DateOnly? date, decimal feesEur, bool managedByBot,
        string source, CancellationToken ct, bool replace = false)
    {
        symbol = (symbol ?? "").Trim().ToUpperInvariant();
        if (symbol.Length == 0) throw new ArgumentException("simbolo mancante");
        if (quantity <= 0 || unitCostEur < 0 || feesEur < 0) throw new ArgumentException("quantità positiva, costo e commissioni non negativi");
        if (source is not ("manual" or "csv")) throw new ArgumentException("origine non valida: manual o csv");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var inst = InstrumentResolver.For(symbol);
            if (inst.Market != MarketKind.Stock) throw new ArgumentException("simbolo non azionario");
            var today = MarketCalendar.LocalDate(inst.Venue, _clock.UtcNow);
            decimal fx;
            try { fx = await _fx.EurPerUnitAsync(inst.Currency, date ?? today, ct).ConfigureAwait(false); }
            catch (InvalidOperationException)
            {
                try { fx = await _fx.EurPerUnitAsync(inst.Currency, today, ct).ConfigureAwait(false); }   // ruling P22: only AverageEntryPrice needs the rate
                catch (InvalidOperationException e) { throw new ArgumentException(e.Message, e); }
            }
            var entry = unitCostEur / fx;
            var pos = _repo.StockPositions.GetBySymbol(symbol);
            StockPositionRecord saved;
            var replaced = replace && pos is { Source: "csv" };
            if (replaced)
            {
                if (pos!.ManagedByBot != managedByBot) throw new ArgumentException($"{symbol} è gestita dal bot: disattiva «Gestita dal bot» prima di reimportarla");
                saved = pos with
                {
                    Quantity = quantity, AverageCostEur = (quantity * unitCostEur + feesEur) / quantity, AverageEntryPrice = entry, OpenedOn = date ?? pos.OpenedOn,
                };
                _repo.Kv.Delete($"stock.review:{pos.Id}");
            }
            else if (pos is null)
                saved = new StockPositionRecord(0, symbol, inst.Currency, quantity, entry, (quantity * unitCostEur + feesEur) / quantity, managedByBot, source, date ?? today,
                    entry, 0m, 0, _config().Stocks.Strategy.Kind.ToLowerInvariant());
            else
            {
                if (pos.ManagedByBot != managedByBot)                                               // spec 17.1: the user's shares never become bot-managed (or the reverse)
                    throw new ArgumentException(pos.ManagedByBot
                        ? $"{symbol} è gestita dal bot: disattiva «Gestita dal bot» prima di aggiungere azioni tue"
                        : $"{symbol} è solo monitorata: attiva «Gestita dal bot» sulla posizione prima di aggiungere azioni gestite dal bot");
                var total = pos.Quantity + quantity;
                saved = pos with
                {
                    Quantity = total,
                    AverageCostEur = (pos.Quantity * pos.AverageCostEur + quantity * unitCostEur + feesEur) / total,
                    AverageEntryPrice = (pos.Quantity * pos.AverageEntryPrice + quantity * entry) / total,
                    OpenedOn = date is { } d && d < pos.OpenedOn ? d : pos.OpenedOn,
                };
                _repo.Kv.Delete($"stock.review:{pos.Id}");
            }
            long id = 0;
            _repo.Db.InTransaction(() =>                                                               // final review F2/F19: position and lot together
            {
                if (replaced) _repo.StockLots.DeleteForSymbol(symbol);
                else if (pos is not null) _repo.StockLots.ReplaceForSymbol(symbol, LotsOf(pos));       // a holding older than its lots gets them first
                id = _repo.StockPositions.Upsert(saved);
                _repo.StockLots.Add(new StockLot(0, symbol, date ?? (replaced ? saved.OpenedOn : today), quantity, quantity * unitCostEur + feesEur, source, null));
            });
            _journal.Write("manual", replaced ? $"Posizione aggiornata dal CSV: {BotText.Num(quantity)} {symbol} a {BotText.Num(unitCostEur)} €"
                : $"Posizione aggiunta: {BotText.Num(quantity)} {symbol} a {BotText.Num(unitCostEur)} € ({source})", MarketKind.Stock, symbol,
                new { quantity, unitCostEur, feesEur, managedByBot, source });
            await ShiftHaltReferencesAsync(pos, saved with { Id = id }, ct).ConfigureAwait(false);   // final review residual R6: a managed add is a deposit
            return saved with { Id = id };
        }
        finally { _gate.Release(); }
    }

    // ---- helpers ----

    static DateOnly RomeDate(DateTimeOffset t) => MarketCalendar.LocalDate(Venue.BorsaItaliana, t);

    static DateTimeOffset CloseUtc(Venue venue, DateOnly day)
    {
        var close = venue == Venue.BorsaItaliana ? new TimeOnly(17, 30) : HolidayTables.EarlyClose(venue, day) ?? new TimeOnly(16, 0);
        var local = DateTime.SpecifyKind(day.ToDateTime(close), DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, MarketCalendar.TimeZoneFor(venue)), TimeSpan.Zero);
    }

    // Only Financial, GovBond and Fund are valid for stocks; an invalid configured value falls back to Financial (one decision per symbol and day).
    TaxCategory CategoryFor(AppConfig cfg, string symbol, DateOnly romeDay)
    {
        if (cfg.Stocks.ConfiguredTaxCategory(symbol) is { } c && c is not (TaxCategory.Financial or TaxCategory.GovBond or TaxCategory.Fund))
            OncePerDay(symbol, "taxcat", romeDay, "decision", $"categoria fiscale non valida per {symbol} ({c}): uso Financial");
        return cfg.Stocks.TaxCategoryFor(symbol);
    }

    void OncePerDay(string symbol, string category, DateOnly romeDay, string kind, string message)
    {
        var key = $"once:stock:{symbol}:{category}:{romeDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        if (_repo.Kv.Get(key) is not null) return;
        _repo.Kv.Set(key, "1");
        _journal.Write(kind, message, MarketKind.Stock, symbol);
    }
}
