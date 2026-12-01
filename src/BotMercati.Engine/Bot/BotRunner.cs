using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Tax;
using BotMercati.Core.Text;
using BotMercati.Core.Time;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Market;
using BotMercati.Engine.Notify;

namespace BotMercati.Engine.Bot;

/// <summary>
/// Feeds the <see cref="MarketDataHub"/> every 20 s (spec 9.1): crypto quotes (in SIMULAZIONE the same call fills paper
/// orders), stock quotes at most once per 60 s per symbol, Fear &amp; Greed hourly, the ECB rates once per Rome day after
/// 16:30, the crypto watchlist's daily candles once per UTC day (UI polish E1), then the staleness check. Each source has its
/// own try/catch and its own alert, once per failure streak; nothing is rethrown, so one failing source never slows the loop
/// for the others (fix round 1). Called from one loop only.
/// </summary>
public sealed class MarketRefresher
{
    static readonly TimeSpan StockEvery = TimeSpan.FromSeconds(60);
    static readonly TimeSpan FearGreedEvery = TimeSpan.FromHours(1);
    static readonly TimeSpan EcbRetry = TimeSpan.FromHours(1);
    static readonly TimeOnly EcbAfter = new(16, 30);
    static readonly TimeSpan CandlesRetry = TimeSpan.FromMinutes(15);
    const string NoStockQuote = "quotazione non disponibile";
    const string NoFearGreed = "indice Fear & Greed non disponibile";

    readonly Func<BotMode, ICryptoExchange> _exchangeFor;
    readonly BotState _state;
    readonly IStockData _stocks;
    readonly Func<CancellationToken, Task<FearGreedReading?>> _fearGreed;
    readonly Func<CancellationToken, Task<bool>> _ecbRefresh;
    readonly MarketDataHub _hub;
    readonly Func<AppConfig> _config;
    readonly IClock _clock;
    readonly Repositories? _repo;
    readonly Func<string, string?>? _stockError;
    readonly Journal? _journal;
    readonly Dictionary<string, DateTimeOffset> _stockFetched = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _failingSources = new(StringComparer.Ordinal);
    readonly Dictionary<string, DateOnly> _candlesDone = new(StringComparer.Ordinal);        // "{exchangeId}|{symbol}" → UTC day fetched
    readonly Dictionary<string, DateTimeOffset> _candlesFailedAt = new(StringComparer.Ordinal);
    DateTimeOffset? _fearGreedAt, _ecbAttemptAt;
    string? _ecbDoneDay;

    /// <param name="repo">Optional (carry-over 4): crypto positions of the current account and every stock position are fed too.</param>
    /// <param name="stockError">Optional (carry-over 4): the reason a stock quote is missing (the engine passes <see cref="YahooStockData.LastError"/>).</param>
    /// <param name="journal">Optional (fix round 1): one alert per source and failure streak.</param>
    public MarketRefresher(Func<BotMode, ICryptoExchange> exchangeFor, BotState state, IStockData stocks,
        Func<CancellationToken, Task<FearGreedReading?>> fearGreed, Func<CancellationToken, Task<bool>> ecbRefresh, MarketDataHub hub, Func<AppConfig> config, IClock clock,
        Repositories? repo = null, Func<string, string?>? stockError = null, Journal? journal = null)
    {
        _exchangeFor = exchangeFor; _state = state; _stocks = stocks; _fearGreed = fearGreed; _ecbRefresh = ecbRefresh; _hub = hub; _config = config; _clock = clock;
        _repo = repo; _stockError = stockError; _journal = journal;
    }

    /// <summary>
    /// Never throws but for cancellation (fix round 1): a failing source raises its own alert, once per failure streak, and the
    /// quotes loop keeps its 20 s cadence for the healthy ones.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        var cfg = _config();
        await SourceAsync("delle quotazioni crypto", () => CryptoAsync(cfg, ct), ct).ConfigureAwait(false);
        await SourceAsync("delle quotazioni azionarie", () => StocksAsync(cfg, ct), ct).ConfigureAwait(false);
        await SourceAsync("dell'indice Fear & Greed", () => FearGreedAsync(ct), ct).ConfigureAwait(false);
        await SourceAsync("dei cambi BCE", () => EcbAsync(ct), ct).ConfigureAwait(false);
        await SourceAsync("delle candele giornaliere crypto", () => CryptoCandlesAsync(cfg, ct), ct).ConfigureAwait(false);
        await SourceAsync("dello stato dei dati", () =>
        {
            // final review F26: what is no longer refreshed is forgotten first, so it never raises a false "Dati non aggiornati"
            _hub.Retain(MarketKind.Crypto, TrackedCrypto(cfg));
            _hub.Retain(MarketKind.Stock, TrackedStocks(cfg));
            _hub.EvaluateStaleness();
            return Task.FromResult(true);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The crypto symbols refreshed and kept in the hub: the watchlist and the current account's positions, plus the REALE positions while
    /// in SIMULAZIONE (final review residual R3: refreshed with public quotes, so they never turn stale and the tax summary's value stays fresh).
    /// </summary>
    List<string> TrackedCrypto(AppConfig cfg)
    {
        var positions = _repo?.Positions.All(_state.IsPaper).Select(p => p.Symbol) ?? [];
        var live = _repo is not null && _state.IsPaper ? _repo.Positions.All(false).Select(p => p.Symbol) : [];
        return cfg.Crypto.Watchlist.Concat(positions).Concat(live).Distinct(StringComparer.Ordinal).ToList();
    }

    List<string> TrackedStocks(AppConfig cfg) => cfg.Stocks.Watchlist.Concat(_repo?.StockPositions.All().Select(p => p.Symbol) ?? [])
        .Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>A source returns whether it did any work: a source with nothing due neither ends nor extends a failure streak.</summary>
    async Task SourceAsync(string label, Func<Task<bool>> run, CancellationToken ct)
    {
        try
        {
            if (await run().ConfigureAwait(false)) _failingSources.Remove(label);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            if (!_failingSources.Add(label) || _journal is null) return;
            try { _journal.Write("alert", $"Errore nell'aggiornamento {label}: {e.Message}"); }
            catch (Exception) { /* the journal itself failing must not stop the other sources */ }
        }
    }

    // The CryptoBot's symbol spelling (watchlist, then the current account's positions), so both write the same hub entries.
    async Task<bool> CryptoAsync(AppConfig cfg, CancellationToken ct)
    {
        var symbols = TrackedCrypto(cfg);
        if (symbols.Count == 0) return false;
        ICryptoExchange ex;
        try { ex = _exchangeFor(_state.Mode); }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            foreach (var s in symbols) _hub.UpdateQuote(MarketKind.Crypto, s, null, e.Message);   // e.g. REALE without keys
            return true;
        }
        foreach (var symbol in symbols)
        {
            Quote? quote = null; string? error = null;
            try { quote = await ex.GetQuoteAsync(symbol, ct).ConfigureAwait(false); }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { error = e.Message; }
            _hub.UpdateQuote(MarketKind.Crypto, symbol, quote, error);
        }
        return true;
    }

    /// <summary>
    /// UI polish E1: the HUD's 24 h change and sparks (and the Stime cache) without the bot running. The crypto watchlist's daily
    /// candles come from the current mode's exchange into <c>Repositories.Candles</c> (source = exchange id), like the bot's own
    /// fetch (ruling P31): <c>now − 400 days</c>, stored as fetched, refreshed on the UTC date. A symbol is done for the UTC day once
    /// a fetch returns a completed, sane candle, or when the cache already holds what a fetch made today stored (fix round 1, 4a).
    /// Otherwise it is retried at most every 15 minutes and the source fails with a message naming the symbols (4b), so its alert
    /// is raised once per streak; a symbol still waiting out its 15 minutes keeps the streak open (fix round 1, item 1). An
    /// exchange that cannot be built (REALE without keys) is left to the quotes source.
    /// </summary>
    async Task<bool> CryptoCandlesAsync(AppConfig cfg, CancellationToken ct)
    {
        if (_repo is null) return false;
        var symbols = cfg.Crypto.Watchlist.Distinct(StringComparer.Ordinal).ToList();
        if (symbols.Count == 0) return false;
        ICryptoExchange ex;
        try { ex = _exchangeFor(_state.Mode); }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { return false; }
        var now = _clock.UtcNow;
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        string Key(string symbol) => $"{ex.ExchangeId}|{symbol}";
        var worked = false;
        var failures = new List<string>();
        foreach (var symbol in symbols)
        {
            var key = Key(symbol);
            if (_candlesDone.TryGetValue(key, out var done) && done == day) continue;
            if (HoldsTodaysFetch(ex.ExchangeId, symbol, now))
            {
                _candlesDone[key] = day;
                worked |= _candlesFailedAt.Remove(key);                        // a failing symbol filled by someone else has recovered
                continue;
            }
            if (_candlesFailedAt.TryGetValue(key, out var failedAt) && now - failedAt < CandlesRetry) continue;
            worked = true;
            try
            {
                var candles = await ex.GetDailyCandlesAsync(symbol, now.AddDays(-400), ct).ConfigureAwait(false);
                if (candles.Count > 0) _repo.Candles.Upsert(ex.ExchangeId, symbol, candles);
                // completed and sane, as the bot reads them (P31)
                if (!candles.Any(k => k.Time.AddDays(1) <= now && k.Open > 0 && k.High > 0 && k.Low > 0 && k.Close > 0))
                    throw new InvalidOperationException("nessuna candela giornaliera completa");
                _candlesDone[key] = day;
                _candlesFailedAt.Remove(key);
            }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
            {
                _candlesFailedAt[key] = now;
                failures.Add($"{symbol} ({e.Message})");
            }
        }
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(", ", failures));
        // a symbol skipped during its 15-minute wait has not recovered: the streak neither ends nor extends
        if (symbols.Any(s => _candlesFailedAt.ContainsKey(Key(s)))) return false;
        return worked;
    }

    /// <summary>
    /// Fix round 1 (4a): the cache holds yesterday's final candle when a fetch made today stored it. A stored candle for yesterday
    /// alone proves nothing (every fetch also stores the day in progress, so yesterday's row may date from before midnight); the
    /// same fetch's row for today does. True after the running bot's first fetch of the day, a backtest today or an engine restart.
    /// </summary>
    bool HoldsTodaysFetch(string source, string symbol, DateTimeOffset now)
    {
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var stored = _repo!.Candles.Get(source, symbol, today.AddDays(-1));
        return stored.Any(k => k.Time == today.AddDays(-1) && k.Open > 0 && k.High > 0 && k.Low > 0 && k.Close > 0) && stored.Any(k => k.Time >= today);
    }

    // The StockAdvisor's and the HUD's spelling (watchlist, then positions; trimmed, first spelling wins). Ruling P59: a symbol
    // without a value is fetched whatever the session phase; one with a value only while its venue is not closed.
    async Task<bool> StocksAsync(AppConfig cfg, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var positions = _repo?.StockPositions.All().Select(p => p.Symbol) ?? [];
        var symbols = cfg.Stocks.Watchlist.Concat(positions).Select(s => s.Trim()).Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var fetched = false;
        foreach (var symbol in symbols)
        {
            var known = _hub.GetQuote(symbol).Value is not null;
            if (known && MarketCalendar.GetPhase(StockSymbols.VenueFor(symbol), now) == SessionPhase.Closed) continue;
            if (_stockFetched.TryGetValue(symbol, out var at) && now - at < StockEvery) continue;
            _stockFetched[symbol] = now;
            fetched = true;
            Quote? quote = null; string? error = null;
            try { quote = await _stocks.GetQuoteAsync(symbol, ct).ConfigureAwait(false); }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { error = e.Message; }
            if (quote is null) error ??= _stockError?.Invoke(symbol) ?? NoStockQuote;
            _hub.UpdateQuote(MarketKind.Stock, symbol, quote, error);
        }
        return fetched;
    }

    async Task<bool> FearGreedAsync(CancellationToken ct)
    {
        var now = _clock.UtcNow;
        if (_fearGreedAt is { } at && now - at < FearGreedEvery) return false;
        _fearGreedAt = now;
        FearGreedReading? reading = null; string? error = null;
        try { reading = await _fearGreed(ct).ConfigureAwait(false); }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { error = e.Message; }
        _hub.UpdateFearGreed(reading, reading is null ? error ?? NoFearGreed : null);
        return true;
    }

    // The ECB publishes around 16:00 CET; a failed refresh is retried hourly the same evening (the client logs why).
    async Task<bool> EcbAsync(CancellationToken ct)
    {
        var now = _clock.UtcNow;
        if (!BotRunner.IsDailyDue(now, EcbAfter, _ecbDoneDay)) return false;
        if (_ecbAttemptAt is { } at && now - at < EcbRetry) return false;
        _ecbAttemptAt = now;
        if (await _ecbRefresh(ct).ConfigureAwait(false)) _ecbDoneDay = BotRunner.RomeDateText(now);
        return true;
    }
}

public sealed record BotRunnerDeps(Repositories Repo, Journal Journal, BotState State, Reconciler Reconciler, CryptoBot Crypto, StockAdvisor Stocks, LiveGate Gate,
    NotificationHub Notify, IClock Clock, Func<CancellationToken, Task> RefreshMarketData, Func<CancellationToken, Task> PollTelegram, Func<string?> BackupIfDue,
    Action<string, object> Publish, Func<object> Status, IReadOnlyList<string> StartupWarnings);

/// <summary>
/// The 24/7 engine loop (spec 9, 17): startup (restart report, reconcile inside the crypto cycle gate before anything trades),
/// once the host has started, then six guarded loops: notifications, quotes 20 s, crypto 60 s, stocks 60 s, daily jobs 30 s, Telegram 1 s.
/// A failing loop backs off (up to 5 minutes) and raises one alert per failure streak; a graceful stop marks the clean shutdown.
/// </summary>
public sealed class BotRunner : BackgroundService
{
    const string CleanShutdownKey = "clean_shutdown", SummaryKey = "job.summary.last";
    static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(5);
    static readonly TimeOnly BackupAfter = new(3, 30), SummaryAt = new(21, 0);

    readonly BotRunnerDeps _d;
    readonly ILogger<BotRunner> _log;
    readonly IHostApplicationLifetime? _lifetime;
    readonly ConcurrentDictionary<string, bool> _failing = new(StringComparer.Ordinal);
    volatile bool _claimed;                                                    // this run set clean_shutdown to "0"

    /// <param name="lifetime">Optional (fix round 1; the container passes it): the loops wait for <c>ApplicationStarted</c>.</param>
    public BotRunner(BotRunnerDeps d, ILogger<BotRunner> log, IHostApplicationLifetime? lifetime = null) { _d = d; _log = log; _lifetime = lifetime; }

    public async Task StartupAsync(CancellationToken ct)
    {
        var kv = _d.Repo.Kv;
        var prev = kv.Get(CleanShutdownKey);
        kv.Set(CleanShutdownKey, "0");                                         // a crash from here on is reported at the next start
        _claimed = true;
        bool? previousClean = prev is null ? null : prev == "1";
        Guarded("il riavvio nel diario", () => _d.Journal.Write("restart", previousClean switch
        {
            null => "Primo avvio del motore",
            true => "Motore avviato (arresto precedente regolare)",
            false => "Motore avviato dopo un arresto imprevisto",
        }, data: new { previousClean }));

        foreach (var warning in _d.StartupWarnings) Guarded("un avviso di avvio", () => _d.Journal.Write("alert", warning));

        // Review Focus 1: orders, fills and balances are brought in line before any loop runs, under the cycle gate (carry-over 1)
        try
        {
            var r = await _d.Crypto.ReconcileAsync(ct).ConfigureAwait(false);
            _log.LogInformation("Riconciliazione all'avvio: {Fills} esecuzioni applicate, {Cancelled} ordini chiusi, {Updated} aggiornati, {Unknown} sconosciuti",
                r.FillsApplied, r.OrdersCancelled, r.OrdersUpdated, r.UnknownRemoteOrders);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            _log.LogWarning(e, "Riconciliazione all'avvio non riuscita");
            _failing.TryAdd("crypto", true);                                   // fix round 1: the first failing cycle of this outage alerts no second time
            Guarded("l'avviso di riconciliazione", () =>
                _d.Journal.Write("alert", $"Riconciliazione non riuscita: {e.Message}. Nessun nuovo ordine finché non riesce.", MarketKind.Crypto));
        }

        // fix round 1: a notification or SSE fault never stops the runner
        Guarded("la notifica di avvio", () => _d.Notify.Enqueue(NotificationHub.RestartText(_d.Clock.UtcNow, previousClean)));
        Guarded("lo stato all'interfaccia", () => _d.Publish("status", _d.Status()));
    }

    void Guarded(string what, Action step)
    {
        try { step(); }
        catch (Exception e) { _log.LogError(e, "Avvio: non riuscito {What}", what); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();                                                    // StartAsync returns at once
        // fix round 1: nothing before Kestrel has bound the port. A start that fails (port busy) writes no restart row and reconciles nothing.
        if (!await HostStartedAsync(stoppingToken).ConfigureAwait(false)) return;
        try { await StartupAsync(stoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        await Task.WhenAll(
            LoopAsync("notify", TimeSpan.FromSeconds(1), _d.Notify.RunAsync, stoppingToken),   // the hub's queue, restarted if it ever faults
            LoopAsync("quotes", TimeSpan.FromSeconds(20), QuotesOnceAsync, stoppingToken),
            LoopAsync("crypto", TimeSpan.FromSeconds(60), CryptoOnceAsync, stoppingToken),
            LoopAsync("stocks", TimeSpan.FromSeconds(60), StocksOnceAsync, stoppingToken),
            LoopAsync("daily", TimeSpan.FromSeconds(30), DailyOnceAsync, stoppingToken),
            LoopAsync("telegram", TimeSpan.FromSeconds(1), _d.PollTelegram, stoppingToken)).ConfigureAwait(false);
    }

    /// <summary>True once the host has started (all hosted services, Kestrel bound); false when it stops first. No lifetime: true.</summary>
    async Task<bool> HostStartedAsync(CancellationToken stoppingToken)
    {
        if (_lifetime is null) return true;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (_lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        using (stoppingToken.Register(() => started.TrySetCanceled(stoppingToken)))
        {
            try { await started.Task.ConfigureAwait(false); return true; }
            catch (OperationCanceledException) { return false; }
        }
    }

    async Task LoopAsync(string name, TimeSpan interval, Func<CancellationToken, Task> body, CancellationToken ct)
    {
        var failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                failures = await RunGuardedAsync(name, body, ct).ConfigureAwait(false) ? 0 : failures + 1;
                await Task.Delay(NextDelay(interval, failures), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>
    /// Graceful stop (Ctrl+C, StopApplication, Task 27's /api/engine/shutdown): the loops end, then the clean shutdown is marked.
    /// Fix round 1: only when this run started and its task has completed without a fault. A stop that timed out (a cycle still
    /// running), a crashed runner or a host that never started is not marked.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        // final review F25: what is still queued (an alert, a REALE fill) goes out before the engine stops, for at most 5 s
        using (var flush = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            flush.CancelAfter(TimeSpan.FromSeconds(5));
            try { await _d.Notify.FlushAsync(flush.Token).ConfigureAwait(false); await _d.Notify.RetryDueAsync(flush.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception e) { _log.LogWarning(e, "Notifiche in coda non inviate all'arresto"); }
        }
        if (_claimed && ExecuteTask is { IsCompleted: true, IsFaulted: false }) MarkCleanShutdown();
    }

    public void MarkCleanShutdown()
    {
        _d.Repo.Kv.Set(CleanShutdownKey, "1");
        _d.Journal.Write("restart", "Motore arrestato regolarmente", data: new { clean = true });
    }

    // ---- loop bodies (internal: tests run one iteration) ----

    internal async Task QuotesOnceAsync(CancellationToken ct)
    {
        await _d.RefreshMarketData(ct).ConfigureAwait(false);
        _d.Publish("status", _d.Status());
    }

    /// <summary>Crypto only through the cycle (daily decisions on the first cycle after the candle closes, exits every cycle); a cycle that throws does not count as paper time (carry-over 2).</summary>
    internal async Task CryptoOnceAsync(CancellationToken ct)
    {
        await _d.Crypto.RunCycleAsync(ct).ConfigureAwait(false);
        _d.Gate.RecordPaperActivity();
    }

    /// <summary>Ruling P60: while the bot is stopped only the review alerts (and the candle cache) run; no suggestion and no expiry.</summary>
    internal async Task StocksOnceAsync(CancellationToken ct)
    {
        var now = _d.Clock.UtcNow;
        if (MarketCalendar.GetPhase(Venue.BorsaItaliana, now) == SessionPhase.Continuous || MarketCalendar.GetPhase(Venue.Nyse, now) == SessionPhase.Continuous)
            await _d.Stocks.RunAsync(ct, suggestionsEnabled: _d.State.Running).ConfigureAwait(false);
    }

    /// <summary>The backup (after 03:30 Rome) and the summary (21:00 Rome) run independently: one failing never holds the other back.</summary>
    internal Task DailyOnceAsync(CancellationToken ct)
    {
        var now = _d.Clock.UtcNow;
        Exception? first = null;
        try
        {
            if (IsDailyDue(now, BackupAfter, null) && _d.BackupIfDue() is { } file)
            {
                var name = Path.GetFileName(file);
                _d.Journal.Write("config", $"Backup giornaliero del database: {name}", data: new { file = name });
            }
        }
        catch (Exception e) { first = e; }
        try
        {
            if (IsDailyDue(now, SummaryAt, _d.Repo.Kv.Get(SummaryKey)))
            {
                var text = BuildDailySummary();
                _d.Repo.Kv.Set(SummaryKey, RomeDateText(now));                 // stored first: a summary is never sent twice
                _d.Notify.Enqueue(text);
            }
        }
        catch (Exception e)
        {
            // final review: the backup's failure is the one thrown (and alerted); a summary failing in the same cycle is logged, not lost
            if (first is null) first = e;
            else _log.LogWarning(e, "Riepilogo giornaliero non inviato");
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return Task.CompletedTask;
    }

    /// <summary>False on any exception but the loop's own cancellation; one alert per failure streak per loop.</summary>
    public async Task<bool> RunGuardedAsync(string loop, Func<CancellationToken, Task> body, CancellationToken ct)
    {
        try
        {
            await body(ct).ConfigureAwait(false);
            _failing.TryRemove(loop, out _);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            var first = _failing.TryAdd(loop, true);
            if (first) _log.LogWarning(e, "Errore nel ciclo {Loop}", loop);
            else _log.LogWarning("Errore nel ciclo {Loop}: {Message}", loop, e.Message);
            if (first)
            {
                try { _d.Journal.Write("alert", $"Errore nel ciclo {LoopLabel(loop)}: {e.Message}"); }
                catch (Exception je) { _log.LogError(je, "Avviso del ciclo {Loop} non registrato nel diario", loop); }   // the loop itself keeps running
            }
            return false;
        }
    }

    /// <summary>Fix round 1: the Italian name of a loop in user-facing alerts (the logs keep the loop id).</summary>
    internal static string LoopLabel(string loop) => loop switch
    {
        "quotes" => "quotazioni",
        "stocks" => "azioni",
        "daily" => "attività giornaliere",
        "telegram" => "Telegram",
        "notify" => "notifiche",
        _ => loop,                                                             // "crypto"
    };

    public static TimeSpan NextDelay(TimeSpan interval, int consecutiveFailures)
    {
        if (consecutiveFailures <= 0) return interval;
        var ms = interval.TotalMilliseconds * Math.Pow(2, Math.Min(consecutiveFailures, 30));
        return ms >= MaxDelay.TotalMilliseconds ? MaxDelay : TimeSpan.FromMilliseconds(ms);
    }

    public static bool IsDailyDue(DateTimeOffset utcNow, TimeOnly romeTime, string? lastRunRomeDate)
    {
        var local = TimeZoneInfo.ConvertTime(utcNow, MarketCalendar.TimeZoneFor(Venue.Crypto)).DateTime;
        return TimeOnly.FromDateTime(local) >= romeTime
               && !string.Equals(DateOnly.FromDateTime(local).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), lastRunRomeDate, StringComparison.Ordinal);
    }

    internal static string RomeDateText(DateTimeOffset utcNow) =>
        MarketCalendar.LocalDate(Venue.Crypto, utcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Ruling P75: the date, the three status lines shared with Telegram /stato, the year's estimated taxes.</summary>
    public string BuildDailySummary()
    {
        var now = _d.Clock.UtcNow;
        var day = MarketCalendar.LocalDate(Venue.Crypto, now);
        var eq = _d.Crypto.GetEquity();
        var pending = _d.Repo.Suggestions.List(SuggestionState.Pending, 1000).Count;
        var lines = new List<string> { $"Riepilogo del giorno {day.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}" };
        lines.AddRange(BotCommands.SummaryLines(_d.State, eq.EquityEur, eq.EquityEur - eq.DayStartEquityEur, pending));
        string tax;
        try { tax = ItalianNumber.FormatEur(TaxSummaryBuilder.Build(day.Year, [_d.Reconciler.LedgerFor(false), _d.Stocks.StocksLedger()], 0m, 0m).TaxEur); }
        catch (ArgumentException) { tax = "—"; }                               // invalid opening losses: the HUD names the problem
        lines.Add($"Tasse stimate {day.Year}: {tax} (Stima, da verificare con un commercialista.)");
        return string.Join("\n", lines);
    }
}
