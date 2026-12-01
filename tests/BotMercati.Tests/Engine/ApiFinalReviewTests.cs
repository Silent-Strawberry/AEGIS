using System.Globalization;
using BotMercati.Core.Model;
using BotMercati.Engine.Api;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Tests.Core;
using BotMercati.Core.Time;
using BotMercati.Engine.Security;
using System.Net;

namespace BotMercati.Tests.Engine;

/// <summary>Final whole-branch review (final-review-fixlist.md): items tested through the in-process engine.</summary>
public partial class ApiRulingsTests
{
    static string Inv(decimal v) => v.ToString(CultureInfo.InvariantCulture);
    const string Today = "2026-12-01";

    // ---- F12: removing emergency stops ----

    static async Task<string> LiveEmergencyStop(Ctx c)
    {
        c.Repo.Positions.Upsert(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true), isPaper: false);
        var req = new OrderRequest("es-live-1", "BTC/EUR", OrderSide.Sell, 1m, 81.59m, OrderPurpose.EmergencyStop, "stop di emergenza", 82m);
        await c.Ex.PlaceStopLimitOrderAsync(req, default);
        c.Repo.Orders.Upsert(new OrderRecord(req, c.Ex.ExchangeId, false, OrderState.Open, "x-es", 0m, null, null, T0, T0));
        return req.ClientOrderId;
    }

    [Fact] public async Task RemoveEmergencyStops_RunningInReale_409_NothingCancelled()
    {
        await using var c = await Start(password: true);
        var id = await LiveEmergencyStop(c);
        var state = c.S<BotState>(); state.Mode = BotMode.Live; state.Running = true; state.Save(c.Repo);
        var j = await Expect(c.Send(Post, "/api/bot/remove-emergency-stops", new { password = Pw }), 409, "bot_running");
        Assert.Equal("Ferma il bot prima di rimuovere gli stop di emergenza.", j.GetProperty("message").GetString());
        Assert.Empty(c.Ex.Cancelled);
        Assert.Equal(OrderState.Open, c.Repo.Orders.GetByClientId(id)!.State);
    }
    [Fact] public async Task RemoveEmergencyStops_AfterSwitchingToPaper_CancelsTheLiveOnes()
    {
        await using var c = await Start(password: true);
        var id = await LiveEmergencyStop(c);
        var state = c.S<BotState>(); state.Mode = BotMode.Paper; state.Running = true; state.Save(c.Repo);
        var j = await Expect(c.Send(Post, "/api/bot/remove-emergency-stops", new { password = Pw }), 200);
        Assert.Equal(1, j.GetProperty("cancelled").GetInt32());
        Assert.Equal(new[] { id }, c.Ex.Cancelled);
        Assert.Equal(OrderState.Cancelled, c.Repo.Orders.GetByClientId(id)!.State);
    }

    // ---- F13: a missing REALE emergency stop is shown and pushed ----

    [Fact] public async Task RejectedEmergencyStop_ShownAsNotPlaced_OneAlert_ThenTheOpenStopShowsItsPrice()
    {
        await using var c = await Start(cfg => cfg.Crypto.Watchlist = []);
        var state = c.S<BotState>(); state.Mode = BotMode.Live; state.Running = true; state.Save(c.Repo);
        c.Repo.Positions.Upsert(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true), isPaper: false);
        c.Ex.FailNext(nameof(ICryptoExchange.PlaceStopLimitOrderAsync), new ArgumentException("quantità non valida"));
        await c.S<CryptoBot>().RunCycleAsync(default);
        var row = (await c.Read("/api/crypto/positions")).EnumerateArray().Single();
        Assert.Equal((System.Text.Json.JsonValueKind.False, System.Text.Json.JsonValueKind.Null),
            (row.GetProperty("emergencyStopPlaced").ValueKind, row.GetProperty("emergencyStopPrice").ValueKind));
        Assert.Single(c.Repo.Journal.Query(kind: "alert"), e => e.Message.StartsWith("Stop di emergenza su BTC/EUR non piazzato"));
        c.Clock.Advance(TimeSpan.FromMinutes(16)); c.Ex.SetQuote("BTC/EUR", 99.9m, 100.1m, 100m);
        await c.S<CryptoBot>().RunCycleAsync(default);
        row = (await c.Read("/api/crypto/positions")).EnumerateArray().Single();
        Assert.Equal((true, 82m), (row.GetProperty("emergencyStopPlaced").GetBoolean(), row.GetProperty("emergencyStopPrice").GetDecimal()));
        state.Mode = BotMode.Paper; state.Save(c.Repo);
        c.Repo.Positions.Upsert(new PositionState("ETH/EUR", 1m, 100m, 100m, 9m, 0, "trend", true), isPaper: true);
        row = (await c.Read("/api/crypto/positions")).EnumerateArray().Single();
        Assert.Equal(System.Text.Json.JsonValueKind.Null, row.GetProperty("emergencyStopPlaced").ValueKind);   // SIMULAZIONE places none (P32)
    }

    // ---- F15: settings warn when positions keep another strategy ----

    [Fact] public async Task StrategySwitch_WithPositionsOfTheOldStrategy_Warns()
    {
        await using var c = await Start(password: true);
        const string warning = "Le posizioni esistenti restano della strategia precedente: escono solo con le sue regole o a mano";
        var j = await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "trend" })), 200);
        Assert.DoesNotContain(warning, j.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
        c.Repo.Positions.Upsert(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true), isPaper: true);
        j = await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "pac", pac = new { amountEur = 50, everyDays = 7 } })), 200);
        Assert.Contains(warning, j.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
        c.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true));
        j = await Expect(c.Send(Put, "/api/stocks/settings", new { budgetEur = 1000, watchlist = new[] { "ENI.MI" }, strategy = new { kind = "pac", pac = new { amountEur = 50, everyDays = 7 } }, password = Pw }), 200);
        Assert.Contains(warning, j.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
    }

    // ---- group C: stocks through the API ----

    [Fact] public async Task ExpiredSuggestion_SevenDaysLate_409Expired_DistinctFromAlreadyAnswered()             // F20
    {
        await using var c = await Start();
        c.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 10m, managed: true));
        var id = c.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 5m, 13m) with { ValidUntil = T0.AddDays(-8) });
        c.Repo.Suggestions.UpdateState(id, SuggestionState.Pending, SuggestionState.Expired);
        var j = await Expect(c.Send(Post, $"/api/stocks/suggestions/{id}/executed", new { price = 13, quantity = 5, feesEur = 1 }), 409, "expired");
        Assert.Equal("Ordine scaduto da più di 7 giorni: registra la vendita dalla posizione", j.GetProperty("message").GetString());
        Assert.Single((await c.Read("/api/stocks/suggestions?state=expired")).EnumerateArray());
        j = await Expect(c.Send(Get, "/api/stocks/suggestions?state=tutti"), 422, "invalid_request");
        Assert.Contains("expired", j.GetProperty("message").GetString());
    }
    [Fact] public async Task CorrectRoute_ExecutedValuesShown_NotExecuted409()                                           // F21
    {
        await using var c = await Start();
        var id = c.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 12m));
        await Expect(c.Send(Post, $"/api/stocks/suggestions/{id}/correct", new { price = 12, quantity = 10, feesEur = 1 }), 409, "not_executed");
        await Expect(c.Send(Post, $"/api/stocks/suggestions/{id}/executed", new { price = 12, quantity = 10, feesEur = 2.95 }), 200);
        var j = await Expect(c.Send(Post, $"/api/stocks/suggestions/{id}/correct", new { price = 11.95, quantity = 10, feesEur = 3.1 }), 200);
        Assert.Equal((11.95m, 10m, 3.1m), (j.GetProperty("executedPrice").GetDecimal(), j.GetProperty("executedQuantity").GetDecimal(), j.GetProperty("executedFeesEur").GetDecimal()));
        await Expect(c.Send(Post, $"/api/stocks/suggestions/{id}/correct", new { price = 0, quantity = 10, feesEur = 1 }), 422, "invalid_request");
    }
    [Fact] public async Task PortfolioRoutes_DeleteEditSale_SnapshotImportTwiceKeepsTheQuantities()                     // F22
    {
        await using var c = await Start();
        HttpContent Csv(string s) => new StringContent(s, System.Text.Encoding.UTF8, "text/csv");
        const string file = "Simbolo;Quantità;Prezzo medio\nENI.MI;100;13,5\nISP.MI;50;3\n";
        for (var i = 0; i < 2; i++) await Expect(c.Send(Post, "/api/stocks/portfolio/import?mode=snapshot", Csv(file)), 200);
        Assert.Equal(new[] { 100m, 50m }, c.Repo.StockPositions.All().OrderBy(p => p.Symbol).Select(p => p.Quantity));
        var add = await Expect(c.Send(Post, "/api/stocks/portfolio/import", Csv(file)), 200);
        Assert.Contains("ENI.MI era già in portafoglio: quantità sommate", add.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
        var eni = c.Repo.StockPositions.GetBySymbol("ENI.MI")!; var isp = c.Repo.StockPositions.GetBySymbol("ISP.MI")!;
        var j = await Expect(c.Send(Patch, $"/api/stocks/portfolio/{eni.Id}", new { quantity = 120, averageCostEur = 13 }), 200);
        Assert.Equal((120m, 13m), (j.GetProperty("quantity").GetDecimal(), j.GetProperty("averageCostEur").GetDecimal()));
        Assert.Equal(1_560m, Assert.Single(c.Repo.StockLots.ForSymbol("ENI.MI")).CostEur);
        await Expect(c.Send(Post, $"/api/stocks/portfolio/{eni.Id}/sale", new { quantity = 20, price = 14, feesEur = 2.95, date = "2026-11-30" }), 200);
        Assert.Equal(100m, c.Repo.StockPositions.GetBySymbol("ENI.MI")!.Quantity);
        Assert.Single(c.Repo.Tax.Realizations(MarketKind.Stock, false));
        await Expect(c.Send(HttpMethod.Delete, $"/api/stocks/portfolio/{isp.Id}"), 200);
        await Expect(c.Send(HttpMethod.Delete, $"/api/stocks/portfolio/{isp.Id}"), 404, "not_found");
        c.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 5m, 13m));
        await Expect(c.Send(Patch, $"/api/stocks/portfolio/{eni.Id}", new { quantity = 90 }), 409, "suggestion_pending");
    }
    [Fact] public async Task StockBudgetEdit_DoesNotHalt_UnhaltClearsTheStockHalt_StatusShowsIt()                       // F23
    {
        await using var c = await Start(password: true);
        object Rules(decimal budget) => new { budgetEur = budget, watchlist = new[] { "ENI.MI" }, strategy = new { kind = "trend" }, password = Pw };
        await Expect(c.Send(Put, "/api/stocks/settings", Rules(10_000m)), 200);
        c.Repo.Kv.Set("bot.peak:stocks", "10000"); c.Repo.Kv.Set($"bot.daystart:stocks:{Today}", "10000");
        await Expect(c.Send(Put, "/api/stocks/settings", Rules(5_000m)), 200);
        Assert.Equal(("5000", "5000"), (c.Repo.Kv.Get("bot.peak:stocks"), c.Repo.Kv.Get($"bot.daystart:stocks:{Today}")));
        await c.S<StockAdvisor>().RunAsync(default);
        Assert.False(c.S<StockAdvisor>().StocksHalted);
        c.Repo.Kv.Set("stocks.halted", "1"); c.Repo.Kv.Set("stocks.halt_reason", "drawdown massimo raggiunto");
        var status = await c.Read("/api/status");
        Assert.Equal((true, "drawdown massimo raggiunto"), (status.GetProperty("stocksHalted").GetBoolean(), status.GetProperty("stocksHaltReason").GetString()));
        Assert.Contains((await c.Read("/api/hud")).GetProperty("alerts").EnumerateArray(), a => a.GetProperty("id").GetString() == "stocks-halted");
        var j = await Expect(c.Send(Post, "/api/bot/unhalt", new { password = Pw }), 200);
        Assert.False(j.GetProperty("stocksHalted").GetBoolean());
    }

    // ---- F24: holes in the candle cache ----

    static object Backtest(string symbol, string from, string to) => new { symbols = new[] { symbol }, from, to, strategy = new { kind = "trend" },
        initialCapitalEur = 10_000, feeRate = 0.0025, slippageRate = 0.001, applyTaxes = false, regime = "amministrato", inSampleFraction = 1.0 };
    static List<Candle> Daily(DateTimeOffset from, DateTimeOffset to) => SyntheticCandles.FromCloses(Enumerable.Repeat(100m, (int)(to - from).TotalDays + 1), from);

    [Fact] public async Task BacktestOverACacheWithAHole_Downloads_AndWarnsWhenTheHoleStays()
    {
        await using var c = await Start();
        var y2019 = new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var full = Daily(y2019, new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
        c.Repo.Candles.Upsert("kraken", "BTC/EUR", full.Where(k => k.Time.Year <= 2021 || k.Time >= new DateTimeOffset(2025, 10, 27, 0, 0, 0, TimeSpan.Zero)));
        c.Ex.Candles["BTC/EUR"] = full;
        var calls = 0;
        c.Ex.BeforeAsync = op => { if (op == nameof(ICryptoExchange.GetDailyCandlesAsync)) calls++; return Task.CompletedTask; };
        c.Ex.FailNext(nameof(ICryptoExchange.GetDailyCandlesAsync), new ExchangeException("timeout", transient: true));
        var j = await Expect(c.Send(Post, "/api/sim/backtest", Backtest("BTC/EUR", "2019-01-01", "2026-11-30")), 200);
        Assert.Equal(1, calls);                                                                              // the hole made the loader download
        Assert.Contains("Mancano candele di BTC/EUR dal 01/01/2022 al 26/10/2025: risultati non affidabili", j.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
        c.Clock.Advance(TimeSpan.FromDays(1));                                                               // the next UTC day: downloaded again, now complete
        j = await Expect(c.Send(Post, "/api/sim/backtest", Backtest("BTC/EUR", "2019-01-01", "2026-11-30")), 200);
        Assert.Equal(2, calls);
        Assert.DoesNotContain(j.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()), w => w!.StartsWith("Mancano candele"));
    }
    [Fact] public async Task TruncatedHistory_Warned()
    {
        await using var c = await Start();
        c.Ex.TruncateCandles = true;
        var j = await Expect(c.Send(Post, "/api/sim/backtest", Backtest("BTC/EUR", "2025-10-27", "2026-11-30")), 200);
        Assert.Contains("Storico di BTC/EUR da kraken incompleto: l'exchange ha restituito troppe pagine, risultati non affidabili",
            j.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
    }
    [Fact] public async Task StockBacktest_AcrossEaster_NoFalseHole()
    {
        await using var c = await Start();
        var days = new List<DateTimeOffset>();
        for (var d = new DateTimeOffset(2025, 11, 3, 0, 0, 0, TimeSpan.Zero); d <= new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero); d = d.AddDays(1))
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && d.Month * 100 + d.Day is not (1225 or 1226 or 101 or 403 or 406)) days.Add(d);
        c.Stocks.SetDaily("ENI.MI", days.Select(d => new Candle(d, 14m, 14.2m, 13.8m, 14m, 1000m)).ToList());
        var j = await Expect(c.Send(Post, "/api/sim/backtest", Backtest("ENI.MI", "2025-11-03", "2026-11-27")), 200);
        Assert.DoesNotContain(j.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()), w => w!.StartsWith("Mancano candele"));
    }

    // ---- M10: keys replaced while REALE is active ----

    [Fact] public async Task KeysReplacedInReale_BotStopped_FullReconcileNext_StartNeedsANewTest()
    {
        await using var c = await Start(cfg => { cfg.Crypto.ExchangeId = "kraken"; cfg.Crypto.LastTestOk = true; }, password: true);
        var state = c.S<BotState>(); state.Mode = BotMode.Live; state.Running = true; state.Save(c.Repo);
        await c.S<Reconciler>().ReconcileAsync(default);
        Assert.True(c.S<Reconciler>().Reconciled);
        await Expect(c.Send(Put, "/api/crypto/connection", new { exchangeId = "kraken", apiKey = "KEY-NEW-0000-1111", secret = "SECRET-NEW-2222", noWithdrawAck = true, password = Pw }), 200);
        Assert.False(state.Running);
        Assert.False(c.S<Reconciler>().Reconciled);                                                         // the next start reconciles in full
        Assert.Contains(c.Repo.Journal.Query(kind: "stop"), e => e.Message.StartsWith("STOP da chiavi"));
        var j = await Expect(c.Send(Post, "/api/bot/start"), 409, "connection_test_required");
        Assert.Equal("Esegui il test della connessione prima di avviare in REALE", j.GetProperty("message").GetString());
        state.Mode = BotMode.Paper; state.Save(c.Repo);
        await Expect(c.Send(Post, "/api/bot/start"), 200);                                                  // SIMULAZIONE needs no test
    }

    // ---- M14, M15, M18, M19: platform and security ----

    [Fact] public void Journal_ScrubsSecretsFromMessageAndData()                                          // M14
    {
        using var f = new EngineFixture(T0);
        var journal = new Journal(f.Repo, f.Clock, () => ["SEGRETO-ABCD-1234"]);
        journal.Write("alert", "Errore: chiave SEGRETO-ABCD-1234 rifiutata", data: new { detail = "key=SEGRETO-ABCD-1234" });
        var e = Assert.Single(f.Repo.Journal.Query(kind: "alert"));
        Assert.DoesNotContain("SEGRETO-ABCD-1234", e.Message); Assert.DoesNotContain("SEGRETO-ABCD-1234", e.DataJson);
    }
    [Fact] public async Task RevokeAll_EndsTheLanStream_LoopbackStreamStays()                             // M15
    {
        var clock = new FakeClock(T0); var lan = new LanAuth(clock);
        var session = lan.TryLogin("192.168.1.20", Pw, PasswordHasher.Hash(Pw)).SessionId!;
        var hub = new SseHub(new System.Text.Json.JsonSerializerOptions(), new NeverStopping(), lan);
        Microsoft.AspNetCore.Http.DefaultHttpContext Ctx(string ip)
        {
            var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            ctx.Request.Headers.Cookie = $"bm_session={session}";
            ctx.Response.Body = new MemoryStream();
            return ctx;
        }
        using var stopLocal = new CancellationTokenSource();
        var local = Ctx("127.0.0.1"); local.RequestAborted = stopLocal.Token;
        var lanStream = hub.HandleAsync(Ctx("192.168.1.20"));
        var localStream = hub.HandleAsync(local);
        for (var i = 0; i < 200 && hub.ClientCount < 2; i++) await Task.Delay(10);
        Assert.Equal(2, hub.ClientCount);
        lan.RevokeAll();
        await lanStream.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(localStream.IsCompleted);
        stopLocal.Cancel(); await localStream.WaitAsync(TimeSpan.FromSeconds(5));
    }
    sealed class NeverStopping : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
    [Fact] public async Task Token_OnlyOnTheLoopbackListener_ForwardedHeadersIgnored()                    // M18
    {
        await using var c = await Start();
        async Task<string> TokenOf(string? remote, string? local, string? forwardedFor)
        {
            var r = c.H.Req(Get, "/", withToken: false, remoteIp: remote);
            if (local is not null) r.Headers.Add("X-Test-Local-Ip", local);
            if (forwardedFor is not null) r.Headers.Add("X-Forwarded-For", forwardedFor);
            var html = await (await c.H.Client.SendAsync(r)).Content.ReadAsStringAsync();
            return System.Text.RegularExpressions.Regex.Match(html, "bm-token\" content=\"([0-9a-f]*)\"").Groups[1].Value;
        }
        Assert.Equal(c.H.Token, await TokenOf(null, "127.0.0.1", null));
        Assert.Equal("", await TokenOf(null, "192.168.1.10", null));                                         // arrived on the LAN listener
        Assert.Equal("", await TokenOf("192.168.1.50", null, "127.0.0.1"));                                 // a forwarded header never makes it local
        Assert.Equal("false", c.H.App.Configuration["FORWARDEDHEADERS_ENABLED"]);
        var api = c.H.Req(Get, "/api/status"); api.Headers.Add("X-Test-Local-Ip", "192.168.1.10");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.H.Client.SendAsync(api)).StatusCode);              // the token branch too
    }
    [Fact] public async Task JournalCsv_LeadingTabAndCarriageReturn_AreEscaped()                          // M19
    {
        await using var c = await Start();
        c.S<Journal>().Write("manual", "\t=1+1");
        c.S<Journal>().Write("manual", "\r=2+2");
        var csv = await (await c.H.Client.SendAsync(c.H.Req(Get, $"/api/journal.csv?token={c.H.Token}", withToken: false))).Content.ReadAsStringAsync();
        Assert.Contains("'\t=1+1", csv);
        Assert.Contains("\"'\r=2+2\"", csv);
    }

    // ---- F27: the autostart view shows the task's last result ----

    [Fact] public void AutostartMapping_LastResultInHex()
    {
        var local = new DateTime(2026, 11, 30, 8, 0, 0);
        Assert.Equal("0x8007052E", AutostartMapping.ResultHex(local, unchecked((int)0x8007052E)));
        Assert.Equal("0x0", AutostartMapping.ResultHex(local, 0));
        Assert.Null(AutostartMapping.ResultHex(local, AutostartMapping.NeverRun));
        Assert.Null(AutostartMapping.ResultHex(new DateTime(1999, 11, 30), 0));
    }

    // ---- F8: budget and assigned-holding edits are deposits or withdrawals ----

    [Fact] public async Task BudgetHalved_NoPositions_NoHaltThatDayOrTheNext()
    {
        await using var c = await Start(cfg => cfg.Crypto.Watchlist = [], password: true);
        await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "trend" }, watchlist: [], budget: 1000m)), 200);
        var bot = c.S<CryptoBot>(); var state = c.S<BotState>();
        state.Running = true; state.Save(c.Repo);
        await bot.RunCycleAsync(default);
        Assert.Equal("1000", c.Repo.Kv.Get("bot.peak:paper"));
        await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "trend" }, watchlist: [], budget: 500m)), 200);
        Assert.Equal((500m, 500m), (decimal.Parse(c.Repo.Kv.Get("bot.peak:paper")!, CultureInfo.InvariantCulture),
            decimal.Parse(c.Repo.Kv.Get($"bot.daystart:paper:{Today}")!, CultureInfo.InvariantCulture)));
        Assert.Contains(c.Repo.Journal.Query(kind: "config"), e => e.Message.Contains("versamento o un prelievo"));
        await bot.RunCycleAsync(default);
        c.Clock.Advance(TimeSpan.FromDays(1)); await bot.RunCycleAsync(default);
        Assert.False(state.Halted);
        Assert.Empty(c.Repo.Journal.Query(kind: "halt"));
    }
    [Fact] public async Task Unassigning550EurOfBtc_NoHalt()
    {
        await using var c = await Start(cfg => cfg.Crypto.Watchlist = [], password: true);
        await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "trend" }, watchlist: [], budget: 1000m,
            holdings: [new { asset = "BTC", quantity = 5.5m, unitCostEur = 80m }])), 200);
        var state = c.S<BotState>();
        state.Mode = BotMode.Live; state.Running = true; state.Save(c.Repo);
        c.Repo.Kv.Set("bot.peak:live", "1550"); c.Repo.Kv.Set($"bot.daystart:live:{Today}", "1550");   // 1 000 € + 5,5 BTC at 100 €
        c.S<BotMercati.Engine.Market.MarketDataHub>().UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 99.9m, 100.1m, 100m, c.Clock.UtcNow), null);
        await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "trend" }, watchlist: [], budget: 1000m)), 200);
        Assert.Equal("1000.0", c.Repo.Kv.Get("bot.peak:live"));
        await c.S<CryptoBot>().RunCycleAsync(default);
        Assert.False(state.Halted);
    }
    [Fact] public async Task RealTradingLoss_StillHalts()
    {
        await using var c = await Start(cfg => cfg.Crypto.Watchlist = [], password: true);
        await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "trend" }, watchlist: [], budget: 1000m)), 200);
        var state = c.S<BotState>(); state.Running = true; state.Save(c.Repo);
        c.Repo.Positions.Upsert(new PositionState("BTC/EUR", 1m, 100m, 100m, 0m, 0, "manual", true), isPaper: true);
        var bot = c.S<CryptoBot>();
        await bot.RunCycleAsync(default);                                                                   // 1 000 + 100
        c.Ex.SetQuote("BTC/EUR", 59.9m, 60.1m, 60m);                                                        // −40 €: 4 % of the budget
        c.Clock.Advance(TimeSpan.FromMinutes(10)); c.Ex.SetQuote("BTC/EUR", 59.9m, 60.1m, 60m);
        await bot.RunCycleAsync(default);
        Assert.True(state.Halted);
    }

    // ---- M22: a position row says whether its price is stale ----

    [Fact] public async Task Positions_StaleAndAsOf_FromTheQuote()
    {
        await using var c = await Start(cfg => cfg.Crypto.Watchlist = []);
        c.Repo.Positions.Upsert(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true), isPaper: true);
        c.Repo.Positions.Upsert(new PositionState("ETH/EUR", 1m, 50m, 50m, 5m, 0, "trend", true), isPaper: true);
        var now = c.Clock.UtcNow;
        c.S<BotMercati.Engine.Market.MarketDataHub>().UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 129.9m, 130.1m, 130m, now), null);
        var list = (await c.Read("/api/crypto/positions")).EnumerateArray().ToDictionary(p => p.GetProperty("symbol").GetString()!);
        Assert.Equal((false, now), (list["BTC/EUR"].GetProperty("stale").GetBoolean(), list["BTC/EUR"].GetProperty("asOf").GetDateTimeOffset()));
        Assert.Equal((true, System.Text.Json.JsonValueKind.Null), (list["ETH/EUR"].GetProperty("stale").GetBoolean(), list["ETH/EUR"].GetProperty("asOf").ValueKind));
        c.Clock.Advance(TimeSpan.FromMinutes(30));
        list = (await c.Read("/api/crypto/positions")).EnumerateArray().ToDictionary(p => p.GetProperty("symbol").GetString()!);
        Assert.True(list["BTC/EUR"].GetProperty("stale").GetBoolean());                        // the same quote, now too old
    }
}
