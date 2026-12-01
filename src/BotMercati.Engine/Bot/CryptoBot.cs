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
        public long SkewMs;
        public bool SkewUnknown;                                           // REALE before the first server-time read (fix round 1, A3)
        public decimal Cash, Equity, Peak, DayStart;
        public IReadOnlyDictionary<string, decimal> PositionValues = new Dictionary<string, decimal>();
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
        if (!_reconciler.Reconciled) await _reconciler.ReconcileAsync(ct).ConfigureAwait(false);
        else await _reconciler.SyncAsync(ct).ConfigureAwait(false);
        if (!_reconciler.Reconciled) return;                                  // the mode changed during the sync: reconcile first, next cycle
        var mode = _state.Mode;
        var isPaper = mode == BotMode.Paper;
        var ex = _exchangeFor(mode);
        if (!_state.Running)
        {
            // STOP retries what it could not cancel (e.g. an "esito incerto" order the reconciler found open), journaling each one
            await CancelOpenAsync(ex, isPaper, o => StopCancels(o.Request.Purpose), ct, o => _journal.Write("stop",
                $"STOP: annullato l'ordine {o.Request.ClientOrderId} ({o.Request.Purpose}) confermato in ritardo", MarketKind.Crypto, o.Request.Symbol,
                new { clientOrderId = o.Request.ClientOrderId, purpose = o.Request.Purpose })).ConfigureAwait(false);
            return;
        }

        var c = new Cycle
        {
            Cfg = cfg, Rm = new RiskManager(cfg.Risk), Trend = cfg.Crypto.Strategy.Trend ?? new TrendAtrParams(),
            StrategyFor = _strategyFor ?? (_ => StrategyFactory.Create(cfg.Crypto.Strategy, symbol => LastPacFill(symbol, isPaper))),
            Ex = ex, IsPaper = isPaper, Now = _clock.UtcNow,
        };

        // 2. clock skew: the last measurement is kept when the call fails; in REALE it is unknown until the first read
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

        // 3. quotes: the hub raises the single stale-data alert; stale or missing → no order and no eval marker
        var positions = _repo.Positions.All(isPaper);
        var symbols = cfg.Crypto.Watchlist.Concat(positions.Select(p => p.Symbol)).Distinct(StringComparer.Ordinal).ToList();
        var fresh = new Dictionary<string, Quote>(StringComparer.Ordinal);
        foreach (var symbol in symbols)
        {
            Quote? quote = null; string? error = null;
            try { quote = await ex.GetQuoteAsync(symbol, ct).ConfigureAwait(false); }
            catch (ExchangeException e) { error = e.Message; }
            _hub.UpdateQuote(MarketKind.Crypto, symbol, quote, error);
            var point = _hub.GetQuote(symbol);
            if (point.Stale || point.Value is null) continue;
            fresh[symbol] = point.Value;
            if (IsValid(point.Value)) WatchAnomaly(c, symbol, point.Value);
        }

        // 4. equity, peak, day start, halt
        await EquityAndHaltAsync(c, positions, fresh, ct).ConfigureAwait(false);

        // 5. per fresh symbol, watchlist first
        foreach (var symbol in symbols)
            if (fresh.TryGetValue(symbol, out var quote))
                await HandleSymbolAsync(c, symbol, quote, ct).ConfigureAwait(false);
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
        c.Cash = Cash(cfg, c.IsPaper);
        c.Equity = c.Cash + positionsEur;

        var peakKey = $"bot.peak:{c.Acct}";
        var dayKey = $"bot.daystart:{c.Acct}:{RomeDate(c.Now):yyyy-MM-dd}";
        var peak = KvDecimal(peakKey);
        var dayStart = KvDecimal(dayKey);
        c.Peak = peak ?? c.Equity;
        c.DayStart = dayStart ?? c.Equity;
        if (!positions.All(p => fresh.TryGetValue(p.Symbol, out var q) && IsValid(q))) return;   // only on fresh, valid prices

        if (peak is null || c.Equity > peak) { _repo.Kv.Set(peakKey, Inv(c.Equity)); c.Peak = c.Equity; }
        if (dayStart is null) _repo.Kv.Set(dayKey, Inv(c.Equity));
        var d = c.Rm.CheckHaltConditions(new RiskContext(cfg.Crypto.BudgetEur, c.Equity, c.Peak, c.DayStart, 0, 0m,
            new Quote("", 0m, 0m, 0m, c.Now), c.Now, c.SkewMs, _state.Halted, false));
        if (d.TriggerHalt && !_state.Halted)
        {
            _state.Halted = true;
            _state.HaltReason = d.Reason;
            _state.Save(_repo);
            var (n, _) = await CancelOpenAsync(c.Ex, c.IsPaper, o => o.Request.Purpose is OrderPurpose.Entry or OrderPurpose.Pac, ct).ConfigureAwait(false);
            _journal.Write("halt", $"Bot bloccato: {d.Reason}. Nuovi ingressi rifiutati; uscite protettive e stop di emergenza restano attivi. Annullati {n} ordini di ingresso.",
                MarketKind.Crypto, null, new { equityEur = c.Equity, dayStartEquityEur = c.DayStart, peakEquityEur = c.Peak, budgetEur = cfg.Crypto.BudgetEur });
        }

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

        var pos = _repo.Positions.Get(symbol, c.IsPaper);
        // during an anomaly pause a bad tick must not drag the trailing and emergency stops up (fix round 1, A6d)
        if (pos is not null && quote.Last > pos.HighestPriceSinceEntry && !(_state.AnomalyPauseUntil > c.Now))
        {
            pos = pos with { HighestPriceSinceEntry = quote.Last };
            _repo.Positions.Upsert(pos, c.IsPaper);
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

        if (pos is { StrategyId: "trend", InitialStopDistance: 0, Quantity: > 0 }) pos = GiveStop(c, symbol, pos, completed);

        // the daily decision runs once per completed candle (eval marker)
        Signal? daily = null;
        IStrategy? strategy = null;
        var markerKey = $"eval:{c.Acct}:{symbol}";
        DateOnly? evaluated = null;
        if (completed.Count > 0)
        {
            var newest = DateOnly.FromDateTime(completed[^1].Time.UtcDateTime);
            var known = DateOnly.TryParseExact(_repo.Kv.Get(markerKey), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var marker);
            if (!known || newest > marker)
            {
                evaluated = newest;
                try
                {
                    strategy = c.StrategyFor(symbol);
                    var portfolio = new PortfolioContext(c.Cfg.Crypto.BudgetEur, Math.Max(0m, c.Cash), c.PositionValues, c.Now);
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
        var signal = daily is { Action: not SignalAction.None } ? daily : live;
        var postponed = signal is { Action: SignalAction.Buy or SignalAction.Sell }
            && await TryPlaceAsync(c, symbol, signal, pos, quote, strategy?.Id, ct).ConfigureAwait(false);
        // a technical failure postpones the signal like stale data: no marker, the decision runs again next cycle (fix round 1, A4)
        if (evaluated is { } day && !(postponed && ReferenceEquals(signal, daily))) _repo.Kv.Set(markerKey, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        // ruling P32; this cycle passed the Running gate, and replacing a stop is part of keeping it (fix round 1, A1)
        if (!c.IsPaper) await RefreshEmergencyStopAsync(c, symbol, quote, ct).ConfigureAwait(false);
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
    async Task<List<Candle>> CompletedCandlesAsync(Cycle c, string symbol, CancellationToken ct)
    {
        var key = $"{c.Ex.ExchangeId}|{symbol}";
        if (!_daily.TryGetValue(key, out var cached) || cached.FetchedAt.UtcDateTime.Date < c.Now.UtcDateTime.Date)
        {
            try
            {
                var candles = await c.Ex.GetDailyCandlesAsync(symbol, c.Now.AddDays(-400), ct).ConfigureAwait(false);
                _repo.Candles.Upsert(c.Ex.ExchangeId, symbol, candles);
                _daily[key] = cached = (c.Now, candles.ToList());
            }
            catch (ExchangeException) when (_daily.ContainsKey(key)) { }      // keep yesterday's set; retried next cycle
            catch (ExchangeException) { return []; }
        }
        // completed and sane only: Indicators are NaN-sticky
        return cached.Candles.Where(k => k.Time.AddDays(1) <= c.Now && k.Open > 0 && k.High > 0 && k.Low > 0 && k.Close > 0).OrderBy(k => k.Time).ToList();
    }

    // Ruling P30: an assigned "trend" holding gets a k × ATR stop; with too little history it keeps 0 (no stop, no emergency stop).
    PositionState GiveStop(Cycle c, string symbol, PositionState pos, List<Candle> completed)
    {
        double[] atr = completed.Count > 0 ? Ind.Atr(completed, c.Trend.AtrPeriod) : [];
        var last = atr.Length > 0 ? atr[^1] : double.NaN;
        if (double.IsFinite(last) && last > 0)
        {
            pos = pos with { InitialStopDistance = ExitRules.InitialStopDistance(last, c.Trend.AtrStopMultiplier) };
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
            qty = rules.RoundAmount(Math.Min(signal.BuyAmountEur, maxOrder) / price);
        }
        else
        {
            if (pos is not { Quantity: > 0 }) return false;
            var raw = Math.Min(pos.Quantity * signal.SellFraction, pos.Quantity - OpenSellQuantity(c, symbol));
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
        string? id = null;
        for (var k = first; k <= first + 4 && id is null; k++)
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
            _state.Halted, _state.AnomalyPauseUntil > c.Now));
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
        if (side == OrderSide.Buy)
            _repo.Kv.SetJson($"order.meta:{id}", new OrderMeta(strategyId ?? "manual", signal.StopPrice is { } stop ? Math.Max(0m, quote.Last - stop) : 0m));
        await PlaceAsync(c, request, stopLimit: false, journalRejection: true, ct).ConfigureAwait(false);
        return false;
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

    /// <summary>Risk reasons that are about the data, not the order: their text carries measured numbers, so they dedupe by category.</summary>
    static string? DataCategory(string? reason) =>
        reason is null ? null
        : reason.StartsWith("orologio", StringComparison.Ordinal) ? "orologio"
        : reason.StartsWith("dati vecchi", StringComparison.Ordinal) ? "dati-vecchi"
        : reason.StartsWith("quotazione non valida", StringComparison.Ordinal) ? "quotazione-non-valida"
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
        _repo.Orders.Upsert(rec with { State = ack.State, ExchangeOrderId = ack.ExchangeOrderId, Error = ack.Error, UpdatedAt = _clock.UtcNow });
        _journal.Write("order", $"Ordine {BotText.Side(req.Side)} {BotText.Num(req.Quantity)} {req.Symbol} a {BotText.Num(req.LimitPrice)} € ({req.Purpose}): {req.Reason}",
            MarketKind.Crypto, req.Symbol, new { clientOrderId = req.ClientOrderId, isPaper = c.IsPaper, stopPrice = req.StopPrice, state = ack.State });
        if (ack.State == OrderState.Rejected && journalRejection)
            _journal.Write("decision", $"Ordine {req.Purpose} su {req.Symbol} rifiutato dall'exchange: {ack.Error}", MarketKind.Crypto, req.Symbol, new { clientOrderId = req.ClientOrderId });
        return ack;
    }

    // ---- emergency stop (REALE, spec 17.4, ruling P32) ----

    async Task RefreshEmergencyStopAsync(Cycle c, string symbol, Quote quote, CancellationToken ct)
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
        var limit = rules.RoundPrice(stop * (1 - c.Cfg.Risk.MaxLimitOffset), OrderSide.Sell);
        var belowMinimum = rules.Validate(qty, limit) is not null;
        if (stop <= 0 || limit <= 0 || belowMinimum)
        {
            foreach (var o in existing) await CancelAsync(c.Ex, o, ct).ConfigureAwait(false);
            if (belowMinimum && qty > 0)                                       // fix round 1 (A6b); qty 0 = the position is already being sold
                JournalOncePerDay(c, symbol, "es-minimo", "decision", "Stop di emergenza non piazzabile: quantità sotto il minimo dell'exchange");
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
            JournalOncePerDay(c, symbol, "es-" + (DataCategory(decision.Reason) ?? decision.Reason), "decision", existing.Count > 0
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

    public async Task<int> RemoveEmergencyStopsAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (n, _) = await CancelOpenAsync(_exchangeFor(_state.Mode), _state.IsPaper, o => o.Request.Purpose == OrderPurpose.EmergencyStop, ct).ConfigureAwait(false);
            _journal.Write("stop", $"Stop di emergenza rimossi: annullati {n} ordini", MarketKind.Crypto, null, new { cancelled = n });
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
        _state.Running = true;
        _state.Save(_repo);
        _journal.Write("manual", $"Bot avviato da {source}", MarketKind.Crypto, null, new { source });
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
