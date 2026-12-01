using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Time;
using BotMercati.Engine;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Market;
using BotMercati.Engine.Notify;
using BotMercati.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BotMercati.Tests.Engine;

public class BotRunnerTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);                       // 10:00 Rome
    static (BotRunner Runner, ListNotifier Sent, NotificationHub Hub) Build(EngineFixture f)
    {
        var bot = f.NewBot(_ => new ScriptedStrategy((s, p) => new Signal(SignalAction.None, s.Instrument.Symbol, 0m, 0m, OrderPurpose.Entry, "x")));
        var sent = new ListNotifier(); var hub = new NotificationHub([sent], f.Clock);
        var deps = new BotRunnerDeps(f.Repo, f.Journal, f.State, f.Reconciler!, bot, f.Advisor(), new LiveGate(f.Repo, f.Journal, f.State, () => f.Config, f.Clock),
            hub, f.Clock, _ => Task.CompletedTask, _ => Task.CompletedTask, () => null, (_, _) => { }, () => new { }, []);
        return (new BotRunner(deps, NullLogger<BotRunner>.Instance), sent, hub);
    }
    [Fact] public async Task Startup_AfterUncleanShutdown_ReconcilesJournalsAndNotifies()
    {
        using var f = new EngineFixture(T0);
        f.Repo.Kv.Set("clean_shutdown", "0");                                                            // previous run crashed
        var (runner, sent, hub) = Build(f);
        await runner.StartupAsync(default);
        Assert.True(f.Reconciler!.Reconciled);
        var e = Assert.Single(f.Repo.Journal.Query(kind: "restart"));
        Assert.Contains("arresto imprevisto", e.Message); Assert.Contains("\"previousClean\":false", e.DataJson);
        Assert.Equal("0", f.Repo.Kv.Get("clean_shutdown"));
        await hub.FlushAsync(default);
        Assert.StartsWith("Bot riavviato alle 10:00", Assert.Single(sent.Texts));
        Assert.Contains("Riepilogo del giorno 01/12/2026", runner.BuildDailySummary());
    }
    [Fact] public async Task CleanShutdown_ReportedAtNextStartup()
    {
        using var f = new EngineFixture(T0);
        var (r1, _, _) = Build(f); await r1.StartupAsync(default); r1.MarkCleanShutdown();
        Assert.Equal("1", f.Repo.Kv.Get("clean_shutdown"));
        var (r2, _, _) = Build(f); await r2.StartupAsync(default);
        Assert.Contains("\"previousClean\":true", f.Repo.Journal.Query(kind: "restart")[0].DataJson);   // newest first
    }
    [Fact] public async Task FailingCycle_OneAlertPerStreak_LoopContinues()
    {
        using var f = new EngineFixture(T0); var (runner, _, _) = Build(f);
        Task Boom(CancellationToken _) => throw new HttpRequestException("timeout");
        for (var i = 0; i < 3; i++) Assert.False(await runner.RunGuardedAsync("crypto", Boom, default));
        Assert.True(await runner.RunGuardedAsync("crypto", _ => Task.CompletedTask, default));
        Assert.False(await runner.RunGuardedAsync("crypto", Boom, default));
        var alerts = f.Repo.Journal.Query(kind: "alert");
        Assert.Equal(2, alerts.Count); Assert.All(alerts, a => Assert.Contains("Errore nel ciclo crypto: timeout", a.Message));
        Assert.Equal(TimeSpan.FromSeconds(20), BotRunner.NextDelay(TimeSpan.FromSeconds(20), 0));
        Assert.Equal(TimeSpan.FromSeconds(80), BotRunner.NextDelay(TimeSpan.FromSeconds(20), 2));
        Assert.Equal(TimeSpan.FromMinutes(5), BotRunner.NextDelay(TimeSpan.FromSeconds(20), 10));
    }
    [Fact] public void DailyJobs_DueOncePerRomeDay()
    {
        var at = new TimeOnly(21, 0);
        Assert.False(BotRunner.IsDailyDue(new DateTimeOffset(2026, 12, 1, 19, 59, 0, TimeSpan.Zero), at, null));          // 20:59 Rome (CET)
        Assert.True(BotRunner.IsDailyDue(new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero), at, null));
        Assert.False(BotRunner.IsDailyDue(new DateTimeOffset(2026, 12, 1, 22, 0, 0, TimeSpan.Zero), at, "2026-12-01"));
        Assert.True(BotRunner.IsDailyDue(new DateTimeOffset(2026, 7, 1, 19, 0, 0, TimeSpan.Zero), at, "2026-06-30"));    // 21:00 CEST
    }
    [Fact] public async Task MarketRefresher_FeedsHub_StocksOnlyInSessionEvery60s_FearGreedHourly()
    {
        using var f = new EngineFixture(T0);                                                             // Tue 10:00 Rome: Milan open
        f.Quote("BTC/EUR", 100m); f.StockData.SetQuote(new Quote("ENI.MI", 14m, 14.02m, 14.01m, T0));
        var fng = 0;
        var r = new MarketRefresher(_ => f.Ex, f.State, f.StockData, _ => { fng++; return Task.FromResult<FearGreedReading?>(new FearGreedReading(30, "Paura", T0)); },
            _ => Task.FromResult(true), f.Hub, () => f.Config, f.Clock);
        await r.RefreshAsync(default); f.Clock.Advance(TimeSpan.FromSeconds(20)); await r.RefreshAsync(default);
        Assert.Equal(100m, f.Hub.GetQuote("BTC/EUR").Value!.Last); Assert.Equal(14.01m, f.Hub.GetQuote("ENI.MI").Value!.Last);
        Assert.Equal(1, fng); Assert.Equal(30, f.Hub.FearGreed.Value);
        f.Clock.Set(new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero)); f.StockData.SetQuote(new Quote("ENI.MI", 1m, 1m, 1m, f.Clock.UtcNow));
        await r.RefreshAsync(default);                                                                   // 21:00 Rome: Milan closed → no stock fetch
        Assert.Equal(14.01m, f.Hub.GetQuote("ENI.MI").Value!.Last); Assert.Equal(2, fng);
    }

    // ---- Task 22 rulings and carry-overs ----

    static Signal NoSignal(MarketSnapshot s) => new(SignalAction.None, s.Instrument.Symbol, 0m, 0m, OrderPurpose.Entry, "nessun segnale");
    static IStrategy EntryOnce(string _) => new ScriptedStrategy((s, p) => p is null
        ? new Signal(SignalAction.Buy, s.Instrument.Symbol, 0m, 200m, OrderPurpose.Entry, "ingresso", s.Quote.Last - 9m)
        : NoSignal(s));

    sealed record Rig(BotRunner Runner, CryptoBot Bot, ListNotifier Sent, NotificationHub Hub, List<(string Event, object Data)> Published);

    /// <summary>Like <see cref="Build"/>, with the pieces a test needs to replace. Each call is an engine restart on the same database.</summary>
    static Rig Make(EngineFixture f, Func<string, IStrategy>? crypto = null, StockAdvisor? advisor = null, Func<string?>? backup = null,
        Func<CancellationToken, Task>? refresh = null, Func<CancellationToken, Task>? poll = null, IReadOnlyList<string>? warnings = null,
        Action<string, object>? publish = null, IHostApplicationLifetime? lifetime = null, ILogger<BotRunner>? log = null)
    {
        var bot = f.NewBot(crypto ?? (_ => new ScriptedStrategy((s, p) => NoSignal(s))));
        var sent = new ListNotifier(); var hub = new NotificationHub([sent], f.Clock);
        var published = new List<(string Event, object Data)>();
        var deps = new BotRunnerDeps(f.Repo, f.Journal, f.State, f.Reconciler!, bot, advisor ?? f.Advisor(), new LiveGate(f.Repo, f.Journal, f.State, () => f.Config, f.Clock),
            hub, f.Clock, refresh ?? (_ => Task.CompletedTask), poll ?? (_ => Task.CompletedTask), backup ?? (() => null),
            publish ?? ((e, d) => { lock (published) published.Add((e, d)); }), () => "stato", warnings ?? []);
        return new Rig(new BotRunner(deps, log ?? NullLogger<BotRunner>.Instance, lifetime), bot, sent, hub, published);
    }

    /// <summary>The runner's log lines, "Level: message (ExceptionType: message)": the failures its catch blocks keep running past.</summary>
    sealed class ListLogger : ILogger<BotRunner>
    {
        readonly List<string> _lines = new();
        public IReadOnlyList<string> Lines { get { lock (_lines) return _lines.ToList(); } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = $"{logLevel}: {formatter(state, exception)}" + (exception is null ? "" : $" ({exception.GetType().Name}: {exception.Message})");
            lock (_lines) _lines.Add(line);
        }
    }

    /// <summary>A host lifetime the test drives: <c>ApplicationStarted</c> fires only on <see cref="SignalStarted"/>.</summary>
    sealed class FakeLifetime : IHostApplicationLifetime
    {
        readonly CancellationTokenSource _started = new(), _stopping = new(), _stopped = new();
        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;
        public void StopApplication() => _stopping.Cancel();
        public void SignalStarted() => _started.Cancel();
    }

    static async Task Until(Func<bool> condition)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact] public async Task Startup_ReconcilesInsideTheCycleGate()                                       // carry-over 1
    {
        using var f = new EngineFixture(T0);
        var rig = Make(f);
        using var entered = new SemaphoreSlim(0); using var release = new ManualResetEventSlim();
        var edit = Task.Run(() => rig.Bot.EditBetweenCyclesAsync(() => { entered.Release(); release.Wait(); return 0; }, default));
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(10)));
        var startup = rig.Runner.StartupAsync(default);
        await Task.Delay(200);
        Assert.False(startup.IsCompleted); Assert.False(f.Reconciler!.Reconciled);                      // waits for the API edit: never interleaved
        release.Set();
        await startup.WaitAsync(TimeSpan.FromSeconds(10)); await edit;
        Assert.True(f.Reconciler.Reconciled);
    }
    [Fact] public async Task Startup_ReconcileFails_AlertsAndWarnings_NextCycleRetriesBeforeTrading()
    {
        using var f = new EngineFixture(T0);
        var rig = Make(f, warnings: ["Configurazione danneggiata: caricata la copia di riserva (config.json.bak)."]);
        f.Ex.FailAlways = new ExchangeException("exchange non raggiungibile", transient: true);
        await rig.Runner.StartupAsync(default);
        Assert.False(f.Reconciler!.Reconciled);
        var alerts = f.Repo.Journal.Query(kind: "alert").Select(a => a.Message).ToList();
        Assert.Contains("Configurazione danneggiata: caricata la copia di riserva (config.json.bak).", alerts);
        Assert.Contains("Riconciliazione non riuscita: exchange non raggiungibile. Nessun nuovo ordine finché non riesce.", alerts);
        var restart = Assert.Single(f.Repo.Journal.Query(kind: "restart"));
        Assert.Equal(("Primo avvio del motore", "{\"previousClean\":null}"), (restart.Message, restart.DataJson));
        await rig.Hub.FlushAsync(default);
        Assert.Equal("Bot avviato alle 10:00", Assert.Single(rig.Sent.Texts));
        Assert.Equal(("status", (object)"stato"), Assert.Single(rig.Published));
        Assert.False(await rig.Runner.RunGuardedAsync("crypto", rig.Runner.CryptoOnceAsync, default));  // still failing: no order, no paper clock
        Assert.Null(f.Repo.Kv.Get("paper.since"));
        Assert.Equal(2, f.Repo.Journal.Query(kind: "alert").Count);                                        // fix round 1 (2e): the same outage alerts once
        f.Ex.FailAlways = null; f.Quote("BTC/EUR", 100m);
        Assert.True(await rig.Runner.RunGuardedAsync("crypto", rig.Runner.CryptoOnceAsync, default));
        Assert.True(f.Reconciler.Reconciled);
        Assert.NotNull(f.Repo.Kv.Get("paper.since"));                                                     // carry-over 2: a successful paper cycle counts
        f.Ex.FailAlways = new ExchangeException("exchange non raggiungibile", transient: true);
        Assert.False(await rig.Runner.RunGuardedAsync("crypto", rig.Runner.CryptoOnceAsync, default));  // a new outage: a new alert
        Assert.Equal("Errore nel ciclo crypto: exchange non raggiungibile", f.Repo.Journal.Query(kind: "alert")[0].Message);
        Assert.Equal(3, f.Repo.Journal.Query(kind: "alert").Count);
    }
    [Fact] public async Task StartupNotificationOrPublishFault_DoesNotStopTheRunner()                     // fix round 1 (2e)
    {
        using var f = new EngineFixture(T0);
        var rig = Make(f, publish: (_, _) => throw new InvalidOperationException("SSE non disponibile"));
        await rig.Runner.StartupAsync(default);
        Assert.True(f.Reconciler!.Reconciled);
        await rig.Hub.FlushAsync(default);
        Assert.Equal("Bot avviato alle 10:00", Assert.Single(rig.Sent.Texts));
        Assert.Equal("0", f.Repo.Kv.Get("clean_shutdown"));
    }
    [Fact] public async Task HostNeverStarted_NoRestartRow_NoReconcile_NoCleanMark()                       // fix round 1 (2c): e.g. port 8790 busy
    {
        using var f = new EngineFixture(T0);
        var rig = Make(f, lifetime: new FakeLifetime());
        await rig.Runner.StartAsync(default);
        await Task.Delay(300);
        Assert.Empty(f.Repo.Journal.Query(kind: "restart")); Assert.False(f.Reconciler!.Reconciled); Assert.Null(f.Repo.Kv.Get("clean_shutdown"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await rig.Runner.StopAsync(timeout.Token);
        Assert.True(rig.Runner.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(f.Repo.Journal.Query()); Assert.Null(f.Repo.Kv.Get("clean_shutdown"));                 // nothing at all was written
        Assert.Empty(rig.Sent.Texts);
    }
    [Fact] public async Task HostStarted_ThenStartupRuns()                                                  // fix round 1 (2c)
    {
        using var f = new EngineFixture(T0);
        var lifetime = new FakeLifetime();
        var rig = Make(f, lifetime: lifetime);
        await rig.Runner.StartAsync(default);
        await Task.Delay(200);
        Assert.Empty(f.Repo.Journal.Query(kind: "restart"));
        lifetime.SignalStarted();
        await Until(() => f.Reconciler!.Reconciled && f.Repo.Journal.Query(kind: "restart").Count == 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await rig.Runner.StopAsync(timeout.Token);
        Assert.Equal(("1", "Motore arrestato regolarmente"), (f.Repo.Kv.Get("clean_shutdown"), f.Repo.Journal.Query(kind: "restart")[0].Message));
    }
    [Fact] public async Task StopTimedOut_NotMarkedClean()                                                  // fix round 1 (2b), fix round 2
    {
        using var f = new EngineFixture(T0);
        var stuck = new TaskCompletionSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = Make(f, poll: _ => { entered.TrySetResult(); return stuck.Task; });                      // a Telegram poll that ignores cancellation
        await rig.Runner.StartAsync(default);
        // fix round 2: stop only once the loop is inside the stuck poll. The restart row is written before the reconcile and the
        // loops, so waiting for it let a cold run stop before any loop body ran, and then the run legitimately finished in time.
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using (var shortStop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
            await rig.Runner.StopAsync(shortStop.Token);                                                    // the host's shutdown timeout expires
        Assert.False(rig.Runner.ExecuteTask!.IsCompleted);                                                   // premise: still running past the timeout
        Assert.Equal("0", f.Repo.Kv.Get("clean_shutdown"));                                                 // the next start reports "arresto imprevisto"
        Assert.Single(f.Repo.Journal.Query(kind: "restart"));
        stuck.SetResult();
        await rig.Runner.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(10));
    }
    [Fact] public async Task LoopAlerts_UseItalianNames()                                                   // fix round 1 (2a)
    {
        using var f = new EngineFixture(T0);
        var rig = Make(f);
        foreach (var loop in new[] { "quotes", "crypto", "stocks", "daily", "telegram", "notify" })
            Assert.False(await rig.Runner.RunGuardedAsync(loop, _ => throw new InvalidOperationException("x"), default));
        Assert.Equal(new[] { "quotazioni", "crypto", "azioni", "attività giornaliere", "Telegram", "notifiche" }.Select(n => $"Errore nel ciclo {n}: x").Order(),
            f.Repo.Journal.Query(kind: "alert").Select(a => a.Message).Order());
    }
    [Fact] public async Task MarketRefresher_SymbolDroppedFromTheWatchlist_NoFalseStaleAlert()             // final review F26
    {
        using var f = new EngineFixture(T0);
        f.Config.Crypto.Watchlist = ["BTC/EUR", "ETH/EUR"]; f.Config.Stocks.Watchlist = [];
        f.Quote("BTC/EUR", 100m); f.Quote("ETH/EUR", 50m);
        var r = new MarketRefresher(_ => f.Ex, f.State, f.StockData, _ => Task.FromResult<FearGreedReading?>(null), _ => Task.FromResult(true),
            f.Hub, () => f.Config, f.Clock, f.Repo, null, f.Journal);
        await r.RefreshAsync(default);
        f.Config.Crypto.Watchlist = ["BTC/EUR"];                                                              // ETH/EUR removed
        for (var i = 0; i < 8; i++) { f.Clock.Advance(TimeSpan.FromSeconds(20)); f.Quote("BTC/EUR", 100m); await r.RefreshAsync(default); }
        Assert.DoesNotContain(f.Repo.Journal.Query(kind: "alert"), a => a.Message.Contains("ETH/EUR"));
        Assert.DoesNotContain("ETH/EUR", f.Hub.Symbols);
    }
    [Fact] public async Task MarketRefresher_LiveOnlySymbol_AfterSwitchToPaper_StillRefreshed_NoFalseStaleAlert()   // final review residual R3
    {
        using var f = new EngineFixture(T0, live: true);
        f.Config.Crypto.Watchlist = ["BTC/EUR"]; f.Config.Stocks.Watchlist = [];
        f.Repo.Positions.Upsert(new PositionState("SOL/EUR", 2m, 20m, 20m, 0m, 0, "trend", true), isPaper: false);   // a REALE position off the watchlist
        f.Quote("BTC/EUR", 100m); f.Quote("SOL/EUR", 20m);
        var r = new MarketRefresher(_ => f.Ex, f.State, f.StockData, _ => Task.FromResult<FearGreedReading?>(null), _ => Task.FromResult(true),
            f.Hub, () => f.Config, f.Clock, f.Repo, null, f.Journal);
        await r.RefreshAsync(default);
        f.State.Mode = BotMode.Paper; f.State.Save(f.Repo);                                                     // Torna alla SIMULAZIONE
        for (var i = 0; i < 8; i++) { f.Clock.Advance(TimeSpan.FromSeconds(20)); f.Quote("BTC/EUR", 100m); f.Quote("SOL/EUR", 20m); await r.RefreshAsync(default); }
        Assert.DoesNotContain(f.Repo.Journal.Query(kind: "alert"), a => a.Message.Contains("SOL/EUR"));
        Assert.False(f.Hub.GetQuote("SOL/EUR").Stale);                                                          // the tax summary's REALE value stays fresh
    }
    [Fact] public async Task MarketRefresher_FailingSource_OneAlertPerStreak_QuotesLoopKeepsCadence()      // fix round 1 (2d)
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 1, 15, 40, 0, TimeSpan.Zero));        // 16:40 Rome: the ECB refresh is due
        f.Config.Stocks.Watchlist = [];
        var ecbFails = true; var ecbCalls = 0;
        var r = new MarketRefresher(_ => f.Ex, f.State, f.StockData, _ => Task.FromResult<FearGreedReading?>(null),
            _ => { ecbCalls++; return ecbFails ? throw new InvalidOperationException("BCE non raggiungibile") : Task.FromResult(true); },
            f.Hub, () => f.Config, f.Clock, f.Repo, null, f.Journal);
        var rig = Make(f, refresh: r.RefreshAsync);
        foreach (var (advance, last) in new[] { (TimeSpan.Zero, 100m), (TimeSpan.FromSeconds(20), 101m), (TimeSpan.FromHours(1), 102m) })
        {
            f.Clock.Advance(advance); f.Quote("BTC/EUR", last);
            Assert.True(await rig.Runner.RunGuardedAsync("quotes", rig.Runner.QuotesOnceAsync, default));  // no backoff for the whole loop
            Assert.Equal(last, f.Hub.GetQuote("BTC/EUR").Value!.Last);                                    // the healthy source keeps its cadence
        }
        Assert.Equal(2, ecbCalls);                                                                         // retried an hour later, still failing
        Assert.Equal("Errore nell'aggiornamento dei cambi BCE: BCE non raggiungibile", Assert.Single(f.Repo.Journal.Query(kind: "alert")).Message);
        Assert.Equal(3, rig.Published.Count);
        ecbFails = false; f.Clock.Advance(TimeSpan.FromHours(1)); await r.RefreshAsync(default);            // recovered: the streak ends
        ecbFails = true; f.Clock.Set(new DateTimeOffset(2026, 12, 2, 15, 40, 0, TimeSpan.Zero)); f.Quote("BTC/EUR", 103m);
        await r.RefreshAsync(default);                                                                     // a new streak the next day
        Assert.Equal(2, f.Repo.Journal.Query(kind: "alert").Count(a => a.Message.StartsWith("Errore nell'aggiornamento dei cambi BCE")));
    }
    [Fact] public async Task MarketRefresher_CryptoCandles_OncePerUtcDay_RetriedEvery15Min_OneAlertPerStreak()   // UI polish E1
    {
        using var f = new EngineFixture(T0);
        f.Config.Stocks.Watchlist = [];
        f.State.Running = false; f.State.Save(f.Repo);                                                     // the bot's own cycle never runs here
        f.Quote("BTC/EUR", 100m);
        var calls = 0;
        f.Ex.BeforeAsync = name => { if (name == nameof(ICryptoExchange.GetDailyCandlesAsync)) calls++; return Task.CompletedTask; };
        var r = new MarketRefresher(_ => f.Ex, f.State, f.StockData, _ => Task.FromResult<FearGreedReading?>(null), _ => Task.FromResult(true),
            f.Hub, () => f.Config, f.Clock, f.Repo, null, f.Journal);
        string[] Alerts() => f.Repo.Journal.Query(kind: "alert").Select(a => a.Message)
            .Where(m => m.StartsWith("Errore nell'aggiornamento delle candele giornaliere crypto", StringComparison.Ordinal)).ToArray();
        void FailOnce() => f.Ex.FailNext(nameof(ICryptoExchange.GetDailyCandlesAsync), new ExchangeException("timeout", transient: true));

        await r.RefreshAsync(default);
        Assert.Equal(1, calls);
        Assert.Equal(f.Ex.Candles["BTC/EUR"].Select(k => k.Close), f.Repo.Candles.Get("fake", "BTC/EUR", DateTimeOffset.MinValue).Select(k => k.Close));   // source = exchange id
        f.Clock.Advance(TimeSpan.FromHours(10)); await r.RefreshAsync(default);
        Assert.Equal(1, calls);                                                                            // once per UTC day

        f.Clock.Set(new DateTimeOffset(2026, 12, 2, 0, 0, 20, TimeSpan.Zero)); FailOnce();               // the next UTC day: fails
        await r.RefreshAsync(default);
        Assert.Equal(2, calls);
        Assert.Equal(["Errore nell'aggiornamento delle candele giornaliere crypto: BTC/EUR (timeout)"], Alerts());   // fix round 1 (4b): names the symbol
        f.Clock.Advance(TimeSpan.FromMinutes(14)); await r.RefreshAsync(default);
        Assert.Equal(2, calls);                                                                            // a failed symbol waits 15 minutes
        f.Clock.Advance(TimeSpan.FromMinutes(1)); FailOnce(); await r.RefreshAsync(default);
        Assert.Equal((3, 1), (calls, Alerts().Length));                                                    // the same streak: no second alert
        f.Clock.Advance(TimeSpan.FromMinutes(15)); await r.RefreshAsync(default);
        f.Clock.Advance(TimeSpan.FromMinutes(15)); await r.RefreshAsync(default);
        Assert.Equal((4, 1), (calls, Alerts().Length));                                                    // recovered: done for the day, the streak ends

        f.Clock.Set(new DateTimeOffset(2026, 12, 3, 0, 1, 0, TimeSpan.Zero));
        f.Ex.Candles["BTC/EUR"] = [];                                                                      // no completed candle: a failure (a new streak)
        await r.RefreshAsync(default);
        Assert.Equal((5, 2), (calls, Alerts().Length));
        Assert.Equal("Errore nell'aggiornamento delle candele giornaliere crypto: BTC/EUR (nessuna candela giornaliera completa)", Alerts()[0]);
    }
    static MarketRefresher CandleRefresher(EngineFixture f) => new(_ => f.Ex, f.State, f.StockData, _ => Task.FromResult<FearGreedReading?>(null),
        _ => Task.FromResult(true), f.Hub, () => f.Config, f.Clock, f.Repo, null, f.Journal);
    static string[] CandleAlerts(EngineFixture f) => f.Repo.Journal.Query(kind: "alert").Select(a => a.Message)
        .Where(m => m.StartsWith("Errore nell'aggiornamento delle candele giornaliere crypto", StringComparison.Ordinal)).ToArray();
    static Func<int> CandleCalls(EngineFixture f)
    {
        var calls = 0;
        f.Ex.BeforeAsync = name => { if (name == nameof(ICryptoExchange.GetDailyCandlesAsync)) calls++; return Task.CompletedTask; };
        return () => calls;
    }
    static void CandlesFailOnce(EngineFixture f) => f.Ex.FailNext(nameof(ICryptoExchange.GetDailyCandlesAsync), new ExchangeException("timeout", transient: true));

    [Fact] public async Task MarketRefresher_CryptoCandles_SymbolInBackoff_KeepsTheStreakOpen()                // UIP fix round 1 (1)
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 1, 23, 50, 0, TimeSpan.Zero));
        f.Config.Stocks.Watchlist = []; f.Config.Crypto.Watchlist = ["BTC/EUR", "ETH/EUR"];
        f.State.Running = false; f.State.Save(f.Repo);
        f.Quote("BTC/EUR", 100m); f.Quote("ETH/EUR", 50m);
        var r = CandleRefresher(f);
        CandlesFailOnce(f); await r.RefreshAsync(default);                                                // 23:50: BTC/EUR (fetched first) fails, ETH/EUR succeeds
        f.Clock.Set(new DateTimeOffset(2026, 12, 2, 0, 0, 20, TimeSpan.Zero)); await r.RefreshAsync(default);   // BTC/EUR waits, ETH/EUR is due and succeeds
        f.Clock.Set(new DateTimeOffset(2026, 12, 2, 0, 5, 0, TimeSpan.Zero)); CandlesFailOnce(f); await r.RefreshAsync(default);   // BTC/EUR fails again
        Assert.Equal(["Errore nell'aggiornamento delle candele giornaliere crypto: BTC/EUR (timeout)"], CandleAlerts(f));   // one streak, one alert
        f.Clock.Advance(TimeSpan.FromMinutes(15)); await r.RefreshAsync(default);                         // BTC/EUR recovers: the streak ends
        f.Clock.Set(new DateTimeOffset(2026, 12, 3, 0, 0, 20, TimeSpan.Zero)); CandlesFailOnce(f); await r.RefreshAsync(default);
        Assert.Equal(2, CandleAlerts(f).Length);                                                          // a new streak alerts again
    }
    [Fact] public async Task MarketRefresher_CryptoCandles_SkippedWhenAFetchMadeTodayIsStored()                // UIP fix round 1 (4a)
    {
        using var f = new EngineFixture(T0);                                                              // the fixture's candles run to 1 Dec (today)
        f.Config.Stocks.Watchlist = [];
        var calls = CandleCalls(f);
        await CandleRefresher(f).RefreshAsync(default);
        Assert.Equal(1, calls());
        await CandleRefresher(f).RefreshAsync(default);                                                   // a restart the same day: no refetch
        Assert.Equal(1, calls());
        f.Repo.Candles.Upsert("fake", "ETH/EUR", f.Ex.Candles["ETH/EUR"]);                                // the running bot fetched ETH/EUR today
        f.Config.Crypto.Watchlist = ["BTC/EUR", "ETH/EUR"];
        var r = CandleRefresher(f);
        await r.RefreshAsync(default);
        Assert.Equal(1, calls());                                                                         // no duplicate of the bot's fetch
        f.Clock.Set(new DateTimeOffset(2026, 12, 2, 0, 0, 20, TimeSpan.Zero));                           // yesterday's candle was stored before it closed
        await r.RefreshAsync(default);
        Assert.Equal(3, calls());
    }
    [Fact] public async Task RestartMidTrading_StartupAppliesFillsBeforeAnyOrder_NoDuplicate()            // Review Focus 1, end to end
    {
        using var f = new EngineFixture(T0);
        f.Quote("BTC/EUR", 100m);
        var r1 = Make(f, EntryOnce);
        await r1.Runner.StartupAsync(default);
        Assert.True(await r1.Runner.RunGuardedAsync("crypto", r1.Runner.CryptoOnceAsync, default));
        var entry = Assert.Single(f.Ex.Placed);
        // crash (no clean shutdown); while the engine is down the exchange fills the entry
        f.Clock.Set(T0.AddMinutes(5)); f.Ex.Fill(entry.ClientOrderId, price: 100.1m);
        f.Clock.Set(T0.AddDays(1)); f.Quote("BTC/EUR", 101m);                                             // the next daily candle: the strategy runs again
        var r2 = Make(f, EntryOnce);
        await r2.Runner.StartupAsync(default);
        Assert.Equal(entry.Quantity, f.Repo.Positions.Get("BTC/EUR", isPaper: true)!.Quantity);          // applied at startup, before any cycle
        Assert.Single(f.Repo.Journal.Query(kind: "fill"));
        Assert.Contains("\"previousClean\":false", f.Repo.Journal.Query(kind: "restart")[0].DataJson);
        await r2.Hub.FlushAsync(default);
        Assert.Equal("Bot riavviato alle 10:00, causa: arresto imprevisto (crash, blackout o riavvio forzato)", Assert.Single(r2.Sent.Texts));
        Assert.True(await r2.Runner.RunGuardedAsync("crypto", r2.Runner.CryptoOnceAsync, default));
        Assert.Single(f.Ex.Placed);                                                                       // no second entry
    }
    [Fact] public async Task StocksLoop_WhileStopped_ReviewAlertStillRaised_NoSuggestion()                // ruling P60
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero));        // Tue 09:30 Rome: Milan open
        f.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 100m, 10m, managed: true));
        f.StockQuote("ENI.MI", 8.00m, 8.00m, 8.00m);                                                      // −20 %
        var advisor = f.Advisor(_ => new ScriptedStrategy((s, p) => new Signal(SignalAction.Sell, "ENI.MI", 1m, 0m, OrderPurpose.StopExit, "uscita")));
        var rig = Make(f, advisor: advisor);
        f.State.Running = false; f.State.Save(f.Repo);                                                    // STOP
        await rig.Runner.StocksOnceAsync(default);
        f.Clock.Advance(TimeSpan.FromMinutes(1)); f.StockQuote("ENI.MI", 7.90m, 7.90m, 7.90m);
        await rig.Runner.StocksOnceAsync(default);
        Assert.Single(f.Repo.Journal.Query(kind: "alert"), a => a.Message.Contains("-20%"));
        Assert.Empty(f.Repo.Suggestions.List());
        f.State.Running = true; f.State.Save(f.Repo);                                                     // Avvia: suggestions again
        await rig.Runner.StocksOnceAsync(default);
        Assert.Equal(OrderSide.Sell, Assert.Single(f.Repo.Suggestions.List()).Side);
    }
    [Fact] public async Task StocksLoop_OnlyWhileAVenueIsInContinuousTrading()
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));        // Saturday
        f.StockQuote("ENI.MI", 14m, 14m, 14m);
        var rig = Make(f, advisor: f.Advisor(_ => new ScriptedStrategy((s, p) => new Signal(SignalAction.Buy, "ENI.MI", 0m, 300m, OrderPurpose.Entry, "x"))));
        await rig.Runner.StocksOnceAsync(default);
        Assert.Equal(0, f.StockData.DailyCalls);
        Assert.Empty(f.Repo.Suggestions.List());
    }
    [Fact] public async Task DailyLoop_BackupAfter0330_SummaryOnceAt2100Rome()
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 1, 2, 0, 0, TimeSpan.Zero));         // 03:00 Rome
        var calls = 0;
        var rig = Make(f, backup: () => ++calls == 1 ? @"C:\bm\data\backups\botmercati-20261201.db" : null);
        await rig.Runner.DailyOnceAsync(default);
        Assert.Equal(0, calls);                                                                           // before 03:30
        f.Clock.Set(new DateTimeOffset(2026, 12, 1, 2, 31, 0, TimeSpan.Zero));
        await rig.Runner.DailyOnceAsync(default); await rig.Runner.DailyOnceAsync(default);
        Assert.Equal(2, calls);                                                                           // RunIfDue decides; null = already done
        var config = Assert.Single(f.Repo.Journal.Query(kind: "config"));
        Assert.Contains("botmercati-20261201.db", config.Message); Assert.DoesNotContain(@"C:\bm", config.Message);
        f.Clock.Set(new DateTimeOffset(2026, 12, 1, 19, 59, 0, TimeSpan.Zero));
        await rig.Runner.DailyOnceAsync(default); await rig.Hub.FlushAsync(default);
        Assert.Empty(rig.Sent.Texts);
        f.Clock.Set(new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero));
        await rig.Runner.DailyOnceAsync(default); await rig.Hub.FlushAsync(default);
        f.Clock.Advance(TimeSpan.FromMinutes(11));                                                        // past the hub's 10-minute dedupe
        await rig.Runner.DailyOnceAsync(default); await rig.Hub.FlushAsync(default);
        var summary = Assert.Single(rig.Sent.Texts);
        Assert.Equal("2026-12-01", f.Repo.Kv.Get("job.summary.last"));
        Assert.Equal(
            "Riepilogo del giorno 01/12/2026\nModalità: SIMULAZIONE · Bot: attivo · Blocco: no\nCrypto: patrimonio 10.000,00 € (oggi +0,00 €)\n" +
            "Ordini azioni in attesa: 0\nTasse stimate 2026: 0,00 € (Stima, da verificare con un commercialista.)", summary);
    }
    [Fact] public async Task DailyLoop_FailingBackup_DoesNotBlockTheSummary()
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero));        // 21:00 Rome
        var log = new ListLogger();
        var rig = Make(f, backup: () => throw new IOException("disco pieno"), log: log);
        Assert.False(await rig.Runner.RunGuardedAsync("daily", rig.Runner.DailyOnceAsync, default));
        // final review: this test failed once in a full run with no message kept. The runner keeps running past a failed alert write
        // and past a summary failure behind the failing backup; those are logged, so a recurrence names its cause here.
        Assert.Equal(["Warning: Errore nel ciclo daily (IOException: disco pieno)"], log.Lines);
        Assert.Contains("Errore nel ciclo attività giornaliere: disco pieno", Assert.Single(f.Repo.Journal.Query(kind: "alert")).Message);
        await rig.Hub.FlushAsync(default);
        Assert.StartsWith("Riepilogo del giorno 01/12/2026", Assert.Single(rig.Sent.Texts));
    }
    [Fact] public async Task DailyLoop_BackupAndSummaryBothFail_SummaryFailureLogged()                  // final review: no silent second failure
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero));        // 21:00 Rome
        var log = new ListLogger();
        var rig = Make(f, backup: () => throw new IOException("disco pieno"), log: log);
        using (f.FailWrites("kv"))
            Assert.False(await rig.Runner.RunGuardedAsync("daily", rig.Runner.DailyOnceAsync, default));
        Assert.Contains("Errore nel ciclo attività giornaliere: disco pieno", Assert.Single(f.Repo.Journal.Query(kind: "alert")).Message);   // the backup is the alert
        Assert.Contains(log.Lines, l => l.StartsWith("Warning: Riepilogo giornaliero non inviato (SqliteException:", StringComparison.Ordinal));
        await rig.Hub.FlushAsync(default);
        Assert.Empty(rig.Sent.Texts);                                                                     // not marked as sent: the next cycle tries again
        Assert.Null(f.Repo.Kv.Get("job.summary.last"));
    }
    [Fact] public async Task QuotesLoop_RefreshesThenPublishesStatus()
    {
        using var f = new EngineFixture(T0);
        var refreshed = 0;
        var rig = Make(f, refresh: _ => { refreshed++; return Task.CompletedTask; });
        await rig.Runner.QuotesOnceAsync(default);
        Assert.Equal(1, refreshed);
        Assert.Equal(("status", (object)"stato"), Assert.Single(rig.Published));
    }
    [Fact] public async Task HostedRunner_LoopsEndOnShutdown_MarksCleanShutdown()                         // carry-over 7
    {
        using var f = new EngineFixture(T0);
        var polls = 0;
        var rig = Make(f, poll: async ct => { Interlocked.Increment(ref polls); await Task.Delay(Timeout.Infinite, ct); });   // a long poll ended only by the host
        await rig.Runner.StartAsync(default);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref polls) == 0 && sw.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
        Assert.Equal(1, Volatile.Read(ref polls));                                                        // one Telegram poll loop
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await rig.Runner.StopAsync(timeout.Token);
        Assert.True(rig.Runner.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal("1", f.Repo.Kv.Get("clean_shutdown"));
        var last = f.Repo.Journal.Query(kind: "restart")[0];
        Assert.Equal(("Motore arrestato regolarmente", "{\"clean\":true}"), (last.Message, last.DataJson));
        Assert.Contains("Bot avviato alle 10:00", rig.Sent.Texts);                                         // the hub ran inside the runner
    }
    [Fact] public async Task GracefulStop_FlushesTheQueuedNotifications()                              // final review F25
    {
        using var f = new EngineFixture(T0);
        var rig = Make(f);
        await rig.Runner.StartAsync(default);
        await Until(() => rig.Sent.Texts.Contains("Bot avviato alle 10:00"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stop = rig.Runner.StopAsync(timeout.Token);
        rig.Hub.Enqueue("Blocco di rischio: drawdown");                                                    // queued while the loops end
        await stop;
        Assert.Contains("Blocco di rischio: drawdown", rig.Sent.Texts);
        Assert.Equal("1", f.Repo.Kv.Get("clean_shutdown"));
    }
    [Fact] public async Task MarketRefresher_MissingStockFetchedOutsideSession_PositionsFed_ErrorText()   // ruling P59, carry-over 4
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));        // Saturday: every stock venue closed
        f.Quote("BTC/EUR", 100m); f.Quote("ETH/EUR", 50m);
        f.SeedPosition(new PositionState("ETH/EUR", 1m, 40m, 50m, 0m, 0, "manual", true));
        f.Repo.StockPositions.Upsert(StockSamples.Pos("AAPL", 3m, 150m, managed: false));
        f.StockData.SetQuote(new Quote("ENI.MI", 14m, 14.02m, 14.01m, f.Clock.UtcNow));
        var r = new MarketRefresher(_ => f.Ex, f.State, f.StockData, _ => Task.FromResult<FearGreedReading?>(null), _ => Task.FromResult(true), f.Hub, () => f.Config, f.Clock,
            f.Repo, s => s == "AAPL" ? "HTTP 429" : null);
        await r.RefreshAsync(default);
        Assert.Equal(14.01m, f.Hub.GetQuote("ENI.MI").Value!.Last);                                       // no "—" until Monday
        Assert.Equal(50m, f.Hub.GetQuote("ETH/EUR").Value!.Last);                                         // crypto positions too
        var aapl = f.Hub.GetQuote("AAPL");
        Assert.Null(aapl.Value); Assert.Equal("HTTP 429", aapl.Error);                                    // the monitored holding is fed, with a real reason
        f.StockData.SetQuote(new Quote("ENI.MI", 1m, 1m, 1m, f.Clock.UtcNow)); f.StockData.SetQuote(new Quote("AAPL", 151m, 151m, 151m, f.Clock.UtcNow));
        f.Clock.Advance(TimeSpan.FromSeconds(20)); await r.RefreshAsync(default);
        Assert.Null(f.Hub.GetQuote("AAPL").Value);                                                        // at most once per 60 s
        f.Clock.Advance(TimeSpan.FromSeconds(40)); await r.RefreshAsync(default);
        Assert.Equal(151m, f.Hub.GetQuote("AAPL").Value!.Last);
        Assert.Equal(14.01m, f.Hub.GetQuote("ENI.MI").Value!.Last);                                       // has a value and the market is closed
    }
    [Fact] public async Task ServiceSetup_BuildsRunnerFromContainer_WithoutHostingIt()
    {
        await using var h = await EngineTestHost.StartAsync();
        var sp = h.App.Services;
        Assert.DoesNotContain(sp.GetServices<IHostedService>(), s => s is BotRunner);                    // only Program.Main hosts the loops
        var deps = sp.GetRequiredService<BotRunnerDeps>();
        Assert.Same(sp.GetRequiredService<CryptoBot>(), deps.Crypto);
        Assert.Same(sp.GetRequiredService<NotificationHub>(), deps.Notify);
        Assert.Same(sp.GetRequiredService<LiveGate>(), deps.Gate);
        Assert.Empty(deps.StartupWarnings);
        Assert.NotNull(sp.GetRequiredService<MarketRefresher>());
        Assert.NotNull(ActivatorUtilities.CreateInstance<BotRunner>(sp));
    }
    [Fact] public async Task EngineHost_HostsTheRunnerLikeProgram_StartupLoopsAndGracefulStop()            // carry-overs 6 and 7; every source faked
    {
        var clock = new FakeClock(T0);
        var ex = new FakeExchange(clock, isPaper: true); ex.SetQuote("BTC/EUR", 99.9m, 100.1m, 100m);
        var fng = new FakeHttpHandler(_ => FakeHttpHandler.Text("{\"data\":[{\"value\":\"30\",\"value_classification\":\"Fear\",\"timestamp\":\"1764579600\"}]}"));
        await using var h = await EngineTestHost.StartAsync(c => { c.Crypto.Watchlist = ["BTC/EUR"]; c.Stocks.Watchlist = []; }, b =>
        {
            b.Services.AddSingleton<IClock>(clock);
            b.Services.AddSingleton<Func<BotMode, ICryptoExchange>>(_ => _ => ex);
            b.Services.AddSingleton<IStockData>(new ScriptedStockData());
            b.Services.AddSingleton<IFxRates>(new FixedFxRates());
            b.Services.AddSingleton(new FearGreedClient(new HttpClient(fng)));
            b.Services.AddBotRunner();                                                                     // the same helper Program.Main calls
        });
        var sp = h.App.Services;
        var repo = sp.GetRequiredService<Repositories>(); var hub = sp.GetRequiredService<MarketDataHub>();
        Assert.Single(sp.GetServices<IHostedService>(), s => s is BotRunner);
        Assert.Equal(TimeSpan.FromSeconds(15), sp.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while ((hub.GetQuote("BTC/EUR").Value is null || hub.FearGreed.AsOf is null) && sw.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
        Assert.Equal(100m, hub.GetQuote("BTC/EUR").Value!.Last);                                         // the quotes loop runs
        Assert.Equal(30, hub.FearGreed.Value);
        Assert.True(sp.GetRequiredService<Reconciler>().Reconciled);                                     // startup reconciled before the loops
        Assert.Equal(("Primo avvio del motore", "0"), (repo.Journal.Query(kind: "restart")[0].Message, repo.Kv.Get("clean_shutdown")));
        Assert.All(fng.Requests, r => Assert.Equal("api.alternative.me", r.RequestUri!.Host));

        await h.App.StopAsync();                                                                           // graceful: Ctrl+C, StopApplication
        Assert.Equal("1", repo.Kv.Get("clean_shutdown"));
        Assert.Equal("Motore arrestato regolarmente", repo.Journal.Query(kind: "restart")[0].Message);
    }
}
