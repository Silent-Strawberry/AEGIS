using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BotMercati.Core.Model;
using BotMercati.Core.Tax;
using BotMercati.Core.Time;
using BotMercati.Engine;
using BotMercati.Engine.Api;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Market;
using BotMercati.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BotMercati.Tests.Engine;

/// <summary>Task 21 fix round 1: I1–I4 and the minor rulings R2–R18.</summary>
public partial class ApiRulingsTests
{
    static (TaskCompletionSource Entered, TaskCompletionSource Release) Gate() =>
        (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    // ---- I1 / I2: assigned holdings vs the crypto cycle and REALE orders ----

    [Fact] public async Task AssignedHoldingEdit_WaitsForTheRunningCycle_SoItsQuantityIsFinal()
    {
        await using var c = await Start(password: true);
        object Btc(decimal q) => CryptoRules(new { kind = "trend" }, holdings: [new { asset = "BTC", quantity = q, unitCostEur = 100 }]);
        await Expect(c.Send(Put, "/api/crypto/settings", Btc(1m)), 200);
        var state = c.S<BotState>();
        state.Mode = BotMode.Live; state.Running = true; state.Save(c.Repo);
        var (entered, release) = Gate();
        c.Ex.BeforeAsync = async op => { if (op == nameof(ICryptoExchange.GetDailyCandlesAsync)) { entered.TrySetResult(); await release.Task; } };

        var cycle = c.S<CryptoBot>().RunCycleAsync(CancellationToken.None);                 // reads BTC/EUR (quantity 1), then waits for candles
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var put = c.Send(Put, "/api/crypto/settings", Btc(1.5m));
        await Task.Delay(300);
        Assert.False(put.IsCompleted);                                                        // the edit waits for the cycle
        release.SetResult();
        await cycle.WaitAsync(TimeSpan.FromSeconds(10));
        await Expect(put, 200);
        var btc = c.Repo.Positions.Get("BTC/EUR", isPaper: false)!;
        Assert.Equal(1.5m, btc.Quantity);                                                     // the edit is final
        Assert.True(btc.InitialStopDistance > 0);                                             // and the cycle's own stop survived it
    }

    [Fact] public async Task AssignedHoldingDecrease_RefusedWhileRealOrdersAreOpen_IncreaseAllowed()
    {
        await using var c = await Start(password: true);
        object Btc(params object[] h) => CryptoRules(new { kind = "trend" }, holdings: h);
        await Expect(c.Send(Put, "/api/crypto/settings", Btc(new { asset = "BTC", quantity = 2, unitCostEur = 100 })), 200);
        c.Repo.Orders.Upsert(new OrderRecord(new OrderRequest("es-live", "BTC/EUR", OrderSide.Sell, 2m, 80m, OrderPurpose.EmergencyStop, "stop di emergenza", 81m),
            "bitvavo", false, OrderState.Open, "x-1", 0m, null, null, T0, T0));
        var j = await Expect(c.Send(Put, "/api/crypto/settings", Btc(new { asset = "BTC", quantity = 1, unitCostEur = 100 })), 422, "invalid_request");
        Assert.Equal("Prima rimuovi gli stop di emergenza e attendi la chiusura degli ordini REALI su BTC/EUR", j.GetProperty("message").GetString());
        await Expect(c.Send(Put, "/api/crypto/settings", Btc()), 422, "invalid_request");                       // removal
        Assert.Equal((2m, 2m), (c.Repo.Positions.Get("BTC/EUR", false)!.Quantity, c.Cfg.Crypto.AssignedHoldings.Single().Quantity));
        await Expect(c.Send(Put, "/api/crypto/settings", Btc(new { asset = "BTC", quantity = 3, unitCostEur = 100 })), 200);   // increase
        Assert.Equal(3m, c.Repo.Positions.Get("BTC/EUR", false)!.Quantity);
    }

    // ---- I3: the managed flag vs the stock cycle ----

    [Fact] public async Task ManagedFlagPatch_WaitsForTheStockCycle_AndIsNotReverted()
    {
        await using var c = await Start();
        c.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 12m, true));
        var id = c.Repo.StockPositions.GetBySymbol("ENI.MI")!.Id;
        c.S<MarketDataHub>().UpdateQuote(MarketKind.Stock, "ENI.MI", new Quote("ENI.MI", 12.9m, 13.1m, 13m, T0), null);
        c.Stocks.SetDaily("ENI.MI", SyntheticCandles.FromCloses(Enumerable.Repeat(12m, 30), new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero)));
        var (entered, release) = Gate();
        c.Stocks.BeforeDaily = async () => { entered.TrySetResult(); await release.Task; };

        var run = c.S<StockAdvisor>().RunAsync(CancellationToken.None);                      // reads ENI.MI (managed), then waits for candles
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var patch = c.Send(Patch, $"/api/stocks/portfolio/{id}", new { managedByBot = false });
        await Task.Delay(300);
        Assert.False(patch.IsCompleted);
        release.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False((await Expect(patch, 200)).GetProperty("managedByBot").GetBoolean());
        var pos = c.Repo.StockPositions.Get(id)!;
        Assert.Equal((false, 13m), (pos.ManagedByBot, pos.HighestPriceSinceEntry));           // not reverted; the cycle's own write kept
        Assert.Contains(c.Repo.Journal.Query(kind: "manual"), e => e.Message == "ENI.MI: solo monitorata");
    }

    // ---- I4: unexpected exceptions ----

    sealed class ThrowingAutostart : IAutostartProbe
    {
        public Task<AutostartDto> ReadAsync(CancellationToken ct) => throw new ArgumentOutOfRangeException("state", "stato SEGRETO-0042 fuori intervallo");
    }

    sealed class CaptureLogs : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Category, Exception? Error)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }
        sealed class Logger(CaptureLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Entries.Enqueue((logLevel, category, exception));
        }
    }

    [Fact] public async Task UnexpectedArgumentException_Is500Internal_AndLogged()
    {
        var logs = new CaptureLogs();
        await using var c = await Start(builder: b =>
        {
            b.Services.AddSingleton<IAutostartProbe>(new ThrowingAutostart());
            b.Services.AddSingleton<ILoggerProvider>(logs);
        });
        var r = await c.Send(Get, "/api/settings/autostart");
        Assert.Equal(500, (int)r.StatusCode);
        var text = await r.Content.ReadAsStringAsync();
        Assert.Equal(("internal", "Errore interno"), (Parse(text).GetProperty("error").GetString(), Parse(text).GetProperty("message").GetString()));
        Assert.DoesNotContain("SEGRETO", text);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Error is ArgumentOutOfRangeException);
    }

    // ---- R2, R6, R12: connection and provider ----

    [Fact] public async Task ConnectionTest_SettingsChangedDuringTheTest_NothingRecorded()
    {
        await using var c = await Start(password: true);
        await Expect(c.Send(Put, "/api/crypto/connection", new { exchangeId = "kraken", apiKey = "KEY-ABCDEFGH-7890", secret = "SECRET-zz-0042-XYZ", noWithdrawAck = true, password = Pw }), 200);
        c.Ex.BeforeAsync = op =>
        {
            if (op == nameof(ICryptoExchange.GetBalancesAsync)) c.S<SecretStore>().Set(SecretNames.ExchangeApiKey, "KEY-OTHER-12345678");
            return Task.CompletedTask;
        };
        var t = await c.J(Post, "/api/crypto/connection/test");
        Assert.Equal((false, "Le impostazioni dell'exchange sono cambiate durante il test: ripeti il test."), (t.GetProperty("ok").GetBoolean(), t.GetProperty("message").GetString()));
        var conn = await c.Read("/api/crypto/connection");
        Assert.Equal((false, JsonValueKind.Null, JsonValueKind.Null), (conn.GetProperty("lastTestOk").GetBoolean(), conn.GetProperty("lastTestAt").ValueKind,
            conn.GetProperty("capabilities").ValueKind));
    }

    [Fact] public async Task Connection_PassphraseRequiredForOkx_NullKeeps_EmptyClears()
    {
        await using var c = await Start(password: true);
        object Keys(string exchange, string? passphrase) => new { exchangeId = exchange, apiKey = "KEY-ABCDEFGH-7890", secret = "SECRET-zz-0042-XYZ", passphrase, noWithdrawAck = true, password = Pw };
        var j = await Expect(c.Send(Put, "/api/crypto/connection", Keys("myokx", null)), 422, "invalid_request");
        Assert.Equal("OKX UE richiede la passphrase della chiave API.", j.GetProperty("message").GetString());
        Assert.True((await Expect(c.Send(Put, "/api/crypto/connection", Keys("myokx", "PASS-okx-77")), 200)).GetProperty("passphraseSet").GetBoolean());
        Assert.True((await Expect(c.Send(Put, "/api/crypto/connection", Keys("myokx", null)), 200)).GetProperty("passphraseSet").GetBoolean());   // kept
        Assert.Equal("PASS-okx-77", c.S<SecretStore>().Get(SecretNames.ExchangePassphrase));
        await Expect(c.Send(Put, "/api/crypto/connection", Keys("myokx", "")), 422, "invalid_request");          // cleared, but OKX needs it
        Assert.False((await Expect(c.Send(Put, "/api/crypto/connection", Keys("kraken", "")), 200)).GetProperty("passphraseSet").GetBoolean());
    }

    [Fact] public void ExchangeProvider_LiveNeedsKeys_ResetDropsOnlyTheLiveAdapter()
    {
        using var dir = new TempDir();
        var db = new Db(dir.File("bm.db")); db.Migrate();
        var repo = new Repositories(db);
        var secrets = new SecretStore(dir.File("secrets.bin"));
        var cfg = new AppConfig();
        var clock = new FakeClock(T0);
        var built = new List<ExchangeCredentials>();
        var provider = new ExchangeProvider(() => cfg, secrets, repo, clock, id => new FakeExchange(clock, id),
            (id, creds) => { built.Add(creds); return new FakeExchange(clock, id); });

        Assert.Equal("Chiavi API non impostate", Assert.Throws<ExchangeException>(() => provider.For(BotMode.Live)).Message);   // R12
        Assert.Empty(built);
        secrets.Set(SecretNames.ExchangeApiKey, "KEY-12345678"); secrets.Set(SecretNames.ExchangeSecret, "SEC-12345678");
        var live = provider.For(BotMode.Live);
        Assert.Same(live, provider.For(BotMode.Live));
        Assert.Equal(("KEY-12345678", (string?)null), (built.Single().ApiKey, built.Single().Passphrase));
        var paper = provider.For(BotMode.Paper);
        provider.Reset();                                                                      // R9: new keys rebuild REALE only
        Assert.Same(paper, provider.For(BotMode.Paper));
        Assert.NotSame(live, provider.For(BotMode.Live));
        cfg.Crypto.ExchangeId = "kraken";
        Assert.NotSame(paper, provider.For(BotMode.Paper));                                   // a new exchange gets its own paper adapter
        Assert.Equal("kraken", provider.For(BotMode.Paper).ExchangeId);
        secrets.Remove(SecretNames.ExchangeApiKey);
        Assert.Throws<ExchangeException>(() => provider.For(BotMode.Live));
    }

    // ---- R5, R7: notification target and tax losses ----

    [Fact] public async Task Notify_RetargetingAStoredSmtpPassword_NeedsTheAppPassword()
    {
        await using var c = await Start(password: true);
        object Email(string host, string user, string to, string? password = null, string? currentPassword = null) =>
            new { email = new { enabled = true, host, port = 587, user, to }, password, currentPassword };
        await Expect(c.Send(Put, "/api/notify", new { email = new { enabled = true, host = "smtp.example.org", port = 587, user = "u", to = "t@example.org" },
            smtpPassword = "SMTP-PW-31", password = Pw }), 200);
        await Expect(c.Send(Put, "/api/notify", Email("smtp.evil.example", "u", "t@example.org")), 401, "wrong_password");
        await Expect(c.Send(Put, "/api/notify", Email("smtp.example.org", "altro", "t@example.org", password: "x")), 401, "wrong_password");
        Assert.Equal(("smtp.example.org", "u"), (c.Cfg.Notify.Email.Host, c.Cfg.Notify.Email.User));
        await Expect(c.Send(Put, "/api/notify", Email("smtp.example.org", "u", "altro@example.org")), 200);   // same server and user: no password
        await Expect(c.Send(Put, "/api/notify", Email("smtp.nuovo.example", "u", "altro@example.org", currentPassword: Pw)), 200);
        Assert.Equal("smtp.nuovo.example", c.Cfg.Notify.Email.Host);
    }

    [Fact] public async Task TaxSettings_OmittedOpeningLossesAreKept()
    {
        await using var c = await Start(password: true);
        await Expect(c.Send(Put, "/api/settings/tax", new { openingLosses = new[] { new { basket = "financial", yearRealized = 2024, remainingEur = 500 } }, password = Pw }), 200);
        var j = await Expect(c.Send(Put, "/api/settings/tax", new { cryptoRegime = "amministrato", declaredWealthEur = 1000, password = Pw }), 200);
        Assert.Equal(1, j.GetProperty("openingLosses").GetArrayLength());
        Assert.Equal([new CarriedLoss(Basket.Financial, 2024, 500m)], c.Cfg.Tax.OpeningLosses);
        Assert.Equal(TaxRegime.Amministrato, c.Cfg.Tax.CryptoRegime);
    }

    // ---- R14: CSV import limits and row failures ----

    sealed class UsdTimesOut : IFxRates
    {
        public Task<decimal> EurPerUnitAsync(string currency, DateOnly date, CancellationToken ct) =>
            currency == "EUR" ? Task.FromResult(1m) : throw new TimeoutException("BCE lenta");
    }

    [Fact] public async Task CsvImport_OversizedBodyRefused_AnyRowFailureIsThatRowsError()
    {
        await using var c = await Start(builder: b => b.Services.AddSingleton<IFxRates>(new UsdTimesOut()));
        var big = new ByteArrayContent(new byte[5 * 1024 * 1024 + 1]);
        big.Headers.ContentType = new("text/csv");
        var j = await Expect(c.Send(Post, "/api/stocks/portfolio/import", big), 422, "invalid_request");
        Assert.Contains("troppo grande", j.GetProperty("message").GetString());
        Assert.Empty(c.Repo.StockPositions.All());

        var csv = new StringContent("Simbolo;Quantità;Prezzo medio\nAAPL;5;150\nENI.MI;10;12\n", Encoding.UTF8, "text/csv");
        j = await Expect(c.Send(Post, "/api/stocks/portfolio/import", csv), 200);
        Assert.Equal(1, j.GetProperty("imported").GetInt32());
        var error = j.GetProperty("errors").EnumerateArray().Single();
        Assert.Equal((2, "Riga 2: errore imprevisto (BCE lenta)"), (error.GetProperty("row").GetInt32(), error.GetProperty("message").GetString()));
        Assert.NotNull(c.Repo.StockPositions.GetBySymbol("ENI.MI"));
        Assert.Contains(c.Repo.Journal.Query(kind: "manual"), e => e.Message == "Importati 1 titoli da CSV");
    }

    // ---- R13, R15, R16: backtest input, candle memo, integer enums ----

    [Fact] public async Task Backtest_FutureEndLongSpanDuplicatesRefusedBeforeFetching_DownloadsMemoizedPerDay()
    {
        await using var c = await Start(password: true);
        var fetches = 0;
        c.Ex.BeforeAsync = op => { if (op == nameof(ICryptoExchange.GetDailyCandlesAsync)) Interlocked.Increment(ref fetches); return Task.CompletedTask; };
        object Req(string[] symbols, string from = "2025-10-27", string to = "2026-11-30", object? regime = null) => new { symbols, from, to,
            strategy = new { kind = "trend" }, initialCapitalEur = 10_000, feeRate = 0.0025, slippageRate = 0.001, applyTaxes = true, regime = regime ?? "dichiarativo", inSampleFraction = 1.0 };

        await Expect(c.Send(Post, "/api/sim/backtest", Req(["BTC/EUR", "btc/eur"])), 422, "invalid_request");
        await Expect(c.Send(Post, "/api/sim/backtest", Req(["BTC/EUR"], to: "2026-12-02")), 422, "invalid_request");
        await Expect(c.Send(Post, "/api/sim/backtest", Req(["BTC/EUR"], from: "2010-01-01")), 422, "invalid_request");
        await Expect(c.Send(Post, "/api/sim/backtest", Req(["BTC/EUR"], regime: 1)), 422, "invalid_request");
        await Expect(c.Send(Post, "/api/sim/backtest", Req(["BTC/EUR"], regime: "7")), 422, "invalid_request");
        Assert.Equal(0, fetches);

        // ETH on the exchange only from 1/6/2026: the second run the same day downloads nothing again
        c.Ex.Candles["ETH/EUR"] = SyntheticCandles.Zigzag(183, 100m, 0.015m, -0.01m, new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        await Expect(c.Send(Post, "/api/sim/backtest", Req(["ETH/EUR"])), 200);
        Assert.Equal(1, fetches);
        await Expect(c.Send(Post, "/api/sim/backtest", Req(["ETH/EUR"])), 200);
        Assert.Equal(1, fetches);
        Assert.Equal("2026-12-01|2025-10-27", c.Repo.Kv.Get("candles.fetched:kraken:ETH/EUR"));

        c.Ex.FailNext(nameof(ICryptoExchange.GetDailyCandlesAsync), new ExchangeException("timeout del server", transient: true));
        var j = await Expect(c.Send(Post, "/api/sim/backtest", Req(["XRP/EUR"])), 422, "no_data");
        Assert.EndsWith("Download non riuscito: timeout del server", j.GetProperty("message").GetString());
        Assert.Null(c.Repo.Kv.Get("candles.fetched:kraken:XRP/EUR"));                         // a failed download is retried

        await Expect(c.Send(Put, "/api/stocks/settings", new { budgetEur = 0, watchlist = new[] { "ENI.MI" }, strategy = new { kind = "trend" }, regime = 1, password = Pw }),
            422, "invalid_request");
        await Expect(c.Send(Put, "/api/settings/tax", new { cryptoRegime = 0, password = Pw }), 422, "invalid_request");
        await Expect(c.Send(Put, "/api/settings/tax", new { openingLosses = new[] { new { basket = 9, yearRealized = 2024, remainingEur = 1 } }, password = Pw }),
            422, "invalid_request");
    }

    // ---- R18: NaN/null conventions ----

    [Fact] public void JsonConventions_NullIntoADoubleIsRefused_NaNIsWrittenAsNull()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        ServiceSetup.ConfigureJson(o);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<double>("null", o));
        Assert.Null(JsonSerializer.Deserialize<double?>("null", o));
        Assert.Equal(0.25, JsonSerializer.Deserialize<double>("0.25", o));
        Assert.Equal("[null,null,1.5]", JsonSerializer.Serialize(new[] { double.NaN, double.PositiveInfinity, 1.5 }, o));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<TaxRegime>("1", o));
        Assert.Equal("\"dichiarativo\"", JsonSerializer.Serialize(TaxRegime.Dichiarativo, o));
    }
}
