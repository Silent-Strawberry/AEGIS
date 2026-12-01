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
/// 16:30, then the staleness check. Each source has its own try/catch; an unexpected exception is rethrown after the
/// others ran, so the runner raises its single alert. Called from one loop only.
/// </summary>
public sealed class MarketRefresher
{
    static readonly TimeSpan StockEvery = TimeSpan.FromSeconds(60);
    static readonly TimeSpan FearGreedEvery = TimeSpan.FromHours(1);
    static readonly TimeSpan EcbRetry = TimeSpan.FromHours(1);
    static readonly TimeOnly EcbAfter = new(16, 30);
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
    readonly Dictionary<string, DateTimeOffset> _stockFetched = new(StringComparer.OrdinalIgnoreCase);
    DateTimeOffset? _fearGreedAt, _ecbAttemptAt;
    string? _ecbDoneDay;

    /// <param name="repo">Optional (carry-over 4): crypto positions of the current account and every stock position are fed too.</param>
    /// <param name="stockError">Optional (carry-over 4): the reason a stock quote is missing (the engine passes <see cref="YahooStockData.LastError"/>).</param>
    public MarketRefresher(Func<BotMode, ICryptoExchange> exchangeFor, BotState state, IStockData stocks,
        Func<CancellationToken, Task<FearGreedReading?>> fearGreed, Func<CancellationToken, Task<bool>> ecbRefresh, MarketDataHub hub, Func<AppConfig> config, IClock clock,
        Repositories? repo = null, Func<string, string?>? stockError = null)
    {
        _exchangeFor = exchangeFor; _state = state; _stocks = stocks; _fearGreed = fearGreed; _ecbRefresh = ecbRefresh; _hub = hub; _config = config; _clock = clock;
        _repo = repo; _stockError = stockError;
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        var cfg = _config();
        Exception? first = null;
        async Task Source(Func<Task> run)
        {
            try { await run().ConfigureAwait(false); }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { first ??= e; }
        }
        await Source(() => CryptoAsync(cfg, ct)).ConfigureAwait(false);
        await Source(() => StocksAsync(cfg, ct)).ConfigureAwait(false);
        await Source(() => FearGreedAsync(ct)).ConfigureAwait(false);
        await Source(() => EcbAsync(ct)).ConfigureAwait(false);
        await Source(() => { _hub.EvaluateStaleness(); return Task.CompletedTask; }).ConfigureAwait(false);
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    // The CryptoBot's symbol spelling (watchlist, then the current account's positions), so both write the same hub entries.
    async Task CryptoAsync(AppConfig cfg, CancellationToken ct)
    {
        var positions = _repo?.Positions.All(_state.IsPaper).Select(p => p.Symbol) ?? [];
        var symbols = cfg.Crypto.Watchlist.Concat(positions).Distinct(StringComparer.Ordinal).ToList();
        if (symbols.Count == 0) return;
        ICryptoExchange ex;
        try { ex = _exchangeFor(_state.Mode); }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            foreach (var s in symbols) _hub.UpdateQuote(MarketKind.Crypto, s, null, e.Message);   // e.g. REALE without keys
            return;
        }
        foreach (var symbol in symbols)
        {
            Quote? quote = null; string? error = null;
            try { quote = await ex.GetQuoteAsync(symbol, ct).ConfigureAwait(false); }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { error = e.Message; }
            _hub.UpdateQuote(MarketKind.Crypto, symbol, quote, error);
        }
    }

    // The StockAdvisor's and the HUD's spelling (watchlist, then positions; trimmed, first spelling wins). Ruling P59: a symbol
    // without a value is fetched whatever the session phase; one with a value only while its venue is not closed.
    async Task StocksAsync(AppConfig cfg, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var positions = _repo?.StockPositions.All().Select(p => p.Symbol) ?? [];
        var symbols = cfg.Stocks.Watchlist.Concat(positions).Select(s => s.Trim()).Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var symbol in symbols)
        {
            var known = _hub.GetQuote(symbol).Value is not null;
            if (known && MarketCalendar.GetPhase(StockSymbols.VenueFor(symbol), now) == SessionPhase.Closed) continue;
            if (_stockFetched.TryGetValue(symbol, out var at) && now - at < StockEvery) continue;
            _stockFetched[symbol] = now;
            Quote? quote = null; string? error = null;
            try { quote = await _stocks.GetQuoteAsync(symbol, ct).ConfigureAwait(false); }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { error = e.Message; }
            if (quote is null) error ??= _stockError?.Invoke(symbol) ?? NoStockQuote;
            _hub.UpdateQuote(MarketKind.Stock, symbol, quote, error);
        }
    }

    async Task FearGreedAsync(CancellationToken ct)
    {
        var now = _clock.UtcNow;
        if (_fearGreedAt is { } at && now - at < FearGreedEvery) return;
        _fearGreedAt = now;
        FearGreedReading? reading = null; string? error = null;
        try { reading = await _fearGreed(ct).ConfigureAwait(false); }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { error = e.Message; }
        _hub.UpdateFearGreed(reading, reading is null ? error ?? NoFearGreed : null);
    }

    // The ECB publishes around 16:00 CET; a failed refresh is retried hourly the same evening (the client logs why).
    async Task EcbAsync(CancellationToken ct)
    {
        var now = _clock.UtcNow;
        if (!BotRunner.IsDailyDue(now, EcbAfter, _ecbDoneDay)) return;
        if (_ecbAttemptAt is { } at && now - at < EcbRetry) return;
        _ecbAttemptAt = now;
        if (await _ecbRefresh(ct).ConfigureAwait(false)) _ecbDoneDay = BotRunner.RomeDateText(now);
    }
}

public sealed record BotRunnerDeps(Repositories Repo, Journal Journal, BotState State, Reconciler Reconciler, CryptoBot Crypto, StockAdvisor Stocks, LiveGate Gate,
    NotificationHub Notify, IClock Clock, Func<CancellationToken, Task> RefreshMarketData, Func<CancellationToken, Task> PollTelegram, Func<string?> BackupIfDue,
    Action<string, object> Publish, Func<object> Status, IReadOnlyList<string> StartupWarnings);

/// <summary>
/// The 24/7 engine loop (spec 9, 17): startup (restart report, reconcile inside the crypto cycle gate before anything trades),
/// then the notification hub and five guarded loops: quotes 20 s, crypto 60 s, stocks 60 s, daily jobs 30 s, Telegram 1 s.
/// A failing loop backs off (up to 5 minutes) and raises one alert per failure streak; a graceful stop marks the clean shutdown.
/// </summary>
public sealed class BotRunner : BackgroundService
{
    const string CleanShutdownKey = "clean_shutdown", SummaryKey = "job.summary.last";
    static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(5);
    static readonly TimeOnly BackupAfter = new(3, 30), SummaryAt = new(21, 0);

    readonly BotRunnerDeps _d;
    readonly ILogger<BotRunner> _log;
    readonly ConcurrentDictionary<string, bool> _failing = new(StringComparer.Ordinal);

    public BotRunner(BotRunnerDeps d, ILogger<BotRunner> log) { _d = d; _log = log; }

    public async Task StartupAsync(CancellationToken ct)
    {
        var kv = _d.Repo.Kv;
        var prev = kv.Get(CleanShutdownKey);
        kv.Set(CleanShutdownKey, "0");                                         // a crash from here on is reported at the next start
        bool? previousClean = prev is null ? null : prev == "1";
        _d.Journal.Write("restart", previousClean switch
        {
            null => "Primo avvio del motore",
            true => "Motore avviato (arresto precedente regolare)",
            false => "Motore avviato dopo un arresto imprevisto",
        }, data: new { previousClean });

        foreach (var warning in _d.StartupWarnings) _d.Journal.Write("alert", warning);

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
            _d.Journal.Write("alert", $"Riconciliazione non riuscita: {e.Message}. Nessun nuovo ordine finché non riesce.", MarketKind.Crypto);
        }

        _d.Notify.Enqueue(NotificationHub.RestartText(_d.Clock.UtcNow, previousClean));
        _d.Publish("status", _d.Status());
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();                                                    // the host (and Kestrel) start without waiting for the reconcile
        await StartupAsync(stoppingToken).ConfigureAwait(false);
        await Task.WhenAll(
            _d.Notify.RunAsync(stoppingToken),
            LoopAsync("quotes", TimeSpan.FromSeconds(20), QuotesOnceAsync, stoppingToken),
            LoopAsync("crypto", TimeSpan.FromSeconds(60), CryptoOnceAsync, stoppingToken),
            LoopAsync("stocks", TimeSpan.FromSeconds(60), StocksOnceAsync, stoppingToken),
            LoopAsync("daily", TimeSpan.FromSeconds(30), DailyOnceAsync, stoppingToken),
            LoopAsync("telegram", TimeSpan.FromSeconds(1), _d.PollTelegram, stoppingToken)).ConfigureAwait(false);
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

    /// <summary>Graceful stop (Ctrl+C, StopApplication, Task 27's /api/engine/shutdown): the loops end, then the clean shutdown is marked.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (ExecuteTask is { IsFaulted: true }) return;                       // a runner that crashed did not stop cleanly
        MarkCleanShutdown();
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
        catch (Exception e) { first ??= e; }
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
                try { _d.Journal.Write("alert", $"Errore nel ciclo {loop}: {e.Message}"); }
                catch (Exception je) { _log.LogError(je, "Avviso del ciclo {Loop} non registrato nel diario", loop); }   // the loop itself keeps running
            }
            return false;
        }
    }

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
