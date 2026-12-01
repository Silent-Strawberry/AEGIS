using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;
using BotMercati.Core.Time;
using BotMercati.Engine;
using BotMercati.Engine.Api;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Market;
using BotMercati.Engine.Notify;
using BotMercati.Engine.Security;
using BotMercati.Tests.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BotMercati.Tests.Engine;

/// <summary>Task 21 rulings and carry-overs (P06–P72, carry-overs 1–18) on the in-process engine. No network: public data comes from FakeExchanges.</summary>
public partial class ApiRulingsTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);               // Tue 10:30 Rome
    const string Pw = "pass-1234";
    static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post, Put = HttpMethod.Put, Patch = HttpMethod.Patch;

    sealed class FakeAutostart : IAutostartProbe
    {
        public Task<AutostartDto> ReadAsync(CancellationToken ct) => Task.FromResult(new AutostartDto(true, "ready", T0, true));
    }

    sealed class Ctx : IAsyncDisposable
    {
        public required EngineTestHost H; public required FakeClock Clock; public required FakeExchange Ex; public required FixedFxRates Fx; public required ScriptedStockData Stocks;
        public required Dictionary<string, FakeExchange> Public;
        public T S<T>() where T : notnull => H.App.Services.GetRequiredService<T>();
        public Repositories Repo => S<Repositories>();
        public AppConfig Cfg => S<ConfigStore>().Current;
        public ValueTask DisposeAsync() => H.DisposeAsync();
        public Task<HttpResponseMessage> Send(HttpMethod m, string path, object? body = null)
        {
            var r = H.Req(m, path);
            r.Content = body as HttpContent ?? (body is null ? null : JsonContent.Create(body));
            return H.Client.SendAsync(r);
        }
        public async Task<JsonElement> J(HttpMethod m, string path, object? body = null) => Parse(await (await Send(m, path, body)).Content.ReadAsStringAsync());
        public Task<JsonElement> Read(string path) => J(Get, path);
    }

    static JsonElement Parse(string s) => JsonDocument.Parse(s).RootElement;
    static decimal PaperEur(Ctx c, string exchangeId) => Parse(c.Repo.Kv.Get($"paper.state.{exchangeId}")!).GetProperty("balances").GetProperty("EUR").GetDecimal();

    static async Task<JsonElement> Expect(Task<HttpResponseMessage> call, int status, string? error = null)
    {
        var r = await call;
        var text = await r.Content.ReadAsStringAsync();
        Assert.True((int)r.StatusCode == status, $"atteso {status}, ricevuto {(int)r.StatusCode}: {text}");
        var j = text.Length == 0 ? default : Parse(text);
        if (error is not null) Assert.Equal(error, j.GetProperty("error").GetString());
        return j;
    }

    // Public data (paper adapters, Coinbase history) comes from FakeExchanges, so no test can reach the network.
    static async Task<Ctx> Start(Action<AppConfig>? config = null, Action<WebApplicationBuilder>? builder = null, bool password = false)
    {
        var clock = new FakeClock(T0);
        var ex = new FakeExchange(clock, "kraken", isPaper: true);
        ex.Candles["BTC/EUR"] = SyntheticCandles.Zigzag(400, 100m, 0.015m, -0.01m, new DateTimeOffset(2025, 10, 27, 0, 0, 0, TimeSpan.Zero));
        ex.SetQuote("BTC/EUR", 99.9m, 100.1m, 100m);
        var fx = new FixedFxRates();
        var stocks = new ScriptedStockData();
        var pub = new Dictionary<string, FakeExchange>(StringComparer.OrdinalIgnoreCase);
        FakeExchange PublicFor(string id) { lock (pub) return pub.TryGetValue(id, out var f) ? f : pub[id] = new FakeExchange(clock, id, isPaper: false); }
        var h = await EngineTestHost.StartAsync(c => { if (password) c.Security.PasswordHash = PasswordHasher.Hash(Pw); config?.Invoke(c); }, b =>
        {
            b.Services.AddSingleton<IClock>(clock);
            b.Services.AddSingleton<Func<BotMode, ICryptoExchange>>(_ => _ => ex);
            b.Services.AddSingleton<IStockData>(stocks);
            b.Services.AddSingleton<IFxRates>(fx);
            b.Services.AddSingleton<IAutostartProbe>(new FakeAutostart());
            b.Services.AddSingleton(sp => new ExchangeProvider(sp.GetRequiredService<Func<AppConfig>>(), sp.GetRequiredService<SecretStore>(),
                sp.GetRequiredService<Repositories>(), sp.GetRequiredService<IClock>(), PublicFor, (id, _) => PublicFor(id)));
            builder?.Invoke(b);
        });
        return new Ctx { H = h, Clock = clock, Ex = ex, Fx = fx, Stocks = stocks, Public = pub };
    }

    static object CryptoRules(object strategy, string[]? watchlist = null, object[]? holdings = null, decimal budget = 1000m) =>
        new { budgetEur = budget, watchlist = watchlist ?? ["BTC/EUR"], strategy, assignedHoldings = holdings ?? [], password = Pw };

    // ---- validation: strategy (P06), watchlists (P17, carry-over 10), fresh collections (P58) ----

    [Fact] public async Task InvalidStrategy_Refused422_BeforeAnyWrite_OnSettingsAndBacktest()
    {
        await using var c = await Start(password: true);
        var bad = new { kind = "trend", trend = new { smaLong = 1000 } };
        var j = await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(bad, budget: 777m)), 422, "invalid_request");
        Assert.Contains("SmaLong", j.GetProperty("message").GetString());
        await Expect(c.Send(Put, "/api/stocks/settings", new { budgetEur = 777, watchlist = new[] { "ENI.MI" }, strategy = bad, password = Pw }), 422, "invalid_request");
        await Expect(c.Send(Post, "/api/sim/backtest", new { symbols = new[] { "BTC/EUR" }, from = "2025-10-27", to = "2026-11-30", strategy = bad,
            initialCapitalEur = 10_000, feeRate = 0.0025, slippageRate = 0.001, applyTaxes = true, regime = "dichiarativo", inSampleFraction = 1.0 }), 422, "invalid_request");
        Assert.Equal((0m, 0m), (c.Cfg.Crypto.BudgetEur, c.Cfg.Stocks.BudgetEur));
        Assert.Empty(c.Repo.Backtests.List());
        await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "pac" })), 422, "invalid_request");   // pac without parameters
    }

    [Fact] public async Task CryptoWatchlist_EurOnly_EvenWithAllowNonEurPairs_AndCollectionsAreReplaced()
    {
        await using var c = await Start(cfg => cfg.Crypto.AllowNonEurPairs = true, password: true);
        var j = await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "trend" }, ["BTC/EUR", "ETH/USDT"])), 422, "invalid_request");
        Assert.Equal("solo coppie in EUR", j.GetProperty("message").GetString());
        var before = c.Cfg.Crypto.Watchlist;
        j = await Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "trend" }, [" sol/eur ", "SOL/EUR", "ADA/EUR"])), 200);
        Assert.Equal(["SOL/EUR", "ADA/EUR"], j.GetProperty("watchlist").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Empty(j.GetProperty("warnings").EnumerateArray());
        Assert.Equal(["BTC/EUR", "ETH/EUR"], before);                                         // ruling P58: the old list was never mutated
        Assert.NotSame(before, c.Cfg.Crypto.Watchlist);
    }

    [Fact] public async Task StockSettings_TaxCategoriesRoundTrip_AndOnlyMiOrUsSymbols()
    {
        await using var c = await Start(password: true);
        object Rules(Dictionary<string, string>? cats, params string[] wl) =>
            new { budgetEur = 2000, watchlist = wl, strategy = new { kind = "trend" }, regime = "dichiarativo", taxCategories = cats, password = Pw };
        var j = await Expect(c.Send(Put, "/api/stocks/settings", Rules(null, "ENI.MI", "SAP.DE")), 422, "invalid_request");
        Assert.StartsWith("Sono supportati solo titoli di Borsa Italiana (.MI) e USA", j.GetProperty("message").GetString());
        await Expect(c.Send(Put, "/api/stocks/settings", Rules(new() { ["BTC/EUR"] = "fund" }, "ENI.MI")), 422, "invalid_request");
        await Expect(c.Send(Put, "/api/stocks/settings", Rules(new() { ["VWCE.MI"] = "crypto" }, "ENI.MI")), 422, "invalid_request");
        await Expect(c.Send(Put, "/api/stocks/settings", Rules(new() { ["vwce.mi"] = "fund", ["BTP.MI"] = "govBond" }, "eni.mi", "AAPL")), 200);
        j = await c.Read("/api/stocks/settings");
        Assert.Equal(("fund", "govBond", "dichiarativo"), (j.GetProperty("taxCategories").GetProperty("VWCE.MI").GetString(),
            j.GetProperty("taxCategories").GetProperty("BTP.MI").GetString(), j.GetProperty("regime").GetString()));
        Assert.Equal(["ENI.MI", "AAPL"], j.GetProperty("watchlist").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Equal(TaxCategory.Fund, c.Cfg.Stocks.TaxCategoryFor("VWCE.MI"));
    }

    // ---- assigned holdings (P50) ----

    [Fact] public async Task AssignedHoldings_ChangeLivePositionsOnlyByTheDelta()
    {
        await using var c = await Start(password: true);
        var pos = c.Repo.Positions;
        object Btc(decimal q, decimal cost) => new { asset = "btc", quantity = q, unitCostEur = cost };
        object Eth = new { asset = "ETH", quantity = 2, unitCostEur = 0 };
        Task<JsonElement> Save(params object[] holdings) => Expect(c.Send(Put, "/api/crypto/settings", CryptoRules(new { kind = "trend" }, holdings: holdings)), 200);

        var j = await Save(Btc(1m, 50_000m), Eth);
        Assert.Equal("Costo zero = tasse sull'intero incasso", j.GetProperty("warnings")[0].GetString());
        var btc = pos.Get("BTC/EUR", isPaper: false)!;
        Assert.Equal((1m, 50_000m, "trend", true), (btc.Quantity, btc.AverageEntryPrice, btc.StrategyId, btc.ManagedByBot));
        pos.Upsert(btc with { HighestPriceSinceEntry = 55_000m, InitialStopDistance = 3_000m, TakeProfitStepsDone = 1 }, isPaper: false);   // the bot's own state
        c.Repo.Kv.Set("crypto.review:live:BTC/EUR", "20");

        await Save(Btc(1m, 42_000m), Eth);                                                    // same quantity, edited cost: untouched
        btc = pos.Get("BTC/EUR", false)!;
        Assert.Equal((1m, 50_000m, 55_000m, 3_000m, 1), (btc.Quantity, btc.AverageEntryPrice, btc.HighestPriceSinceEntry, btc.InitialStopDistance, btc.TakeProfitStepsDone));

        await Save(Btc(1.5m, 60_000m), Eth);                                                  // +0,5 at 60.000
        btc = pos.Get("BTC/EUR", false)!;
        Assert.Equal((1.5m, (1m * 50_000m + 0.5m * 60_000m) / 1.5m, 55_000m, 3_000m, 1),
            (btc.Quantity, btc.AverageEntryPrice, btc.HighestPriceSinceEntry, btc.InitialStopDistance, btc.TakeProfitStepsDone));

        await Save(Btc(0.5m, 60_000m), Eth);                                                  // −1
        Assert.Equal(0.5m, pos.Get("BTC/EUR", false)!.Quantity);

        await Save(Eth);                                                                      // removed
        Assert.Null(pos.Get("BTC/EUR", false));
        Assert.Null(c.Repo.Kv.Get("crypto.review:live:BTC/EUR"));
        Assert.Equal(2m, pos.Get("ETH/EUR", false)!.Quantity);
        Assert.Equal([new AssignedHolding("ETH", 2m, 0m)], c.Cfg.Crypto.AssignedHoldings);
        Assert.Empty(pos.All(isPaper: true));
    }

    // ---- positions (P45), orders, balances ----

    [Fact] public async Task Positions_StopsOnlyWhereTheyExist_AndOrdersBalances()
    {
        await using var c = await Start();
        var pos = c.Repo.Positions;
        pos.Upsert(new PositionState("BTC/EUR", 2m, 100m, 120m, 10m, 0, "trend", true), isPaper: true);
        pos.Upsert(new PositionState("ETH/EUR", 1m, 50m, 50m, 0m, 0, "trend", true), isPaper: true);
        pos.Upsert(new PositionState("ADA/EUR", 4m, 1m, 1m, 0.2m, 0, "pac", true), isPaper: true);
        c.Repo.Orders.Upsert(new OrderRecord(new OrderRequest("es-eth", "ETH/EUR", OrderSide.Sell, 1m, 39m, OrderPurpose.EmergencyStop, "stop di emergenza", 40m),
            "kraken", true, OrderState.Open, null, 0m, null, null, T0, T0));
        c.S<MarketDataHub>().UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 129.9m, 130.1m, 130m, T0), null);

        var list = (await c.Read("/api/crypto/positions")).EnumerateArray().ToDictionary(p => p.GetProperty("symbol").GetString()!);
        var b = list["BTC/EUR"];
        Assert.Equal((110m, 100m, 130m, 260m, 60m, true), (b.GetProperty("stopPrice").GetDecimal(), b.GetProperty("emergencyStopPrice").GetDecimal(),
            b.GetProperty("last").GetDecimal(), b.GetProperty("valueEur").GetDecimal(), b.GetProperty("pnlEur").GetDecimal(), b.GetProperty("isPaper").GetBoolean()));
        Assert.Equal(JsonValueKind.Null, list["ETH/EUR"].GetProperty("stopPrice").ValueKind);
        Assert.Equal(40m, list["ETH/EUR"].GetProperty("emergencyStopPrice").GetDecimal());     // the open emergency order
        Assert.Equal(JsonValueKind.Null, list["ETH/EUR"].GetProperty("last").ValueKind);
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (list["ADA/EUR"].GetProperty("stopPrice").ValueKind, list["ADA/EUR"].GetProperty("emergencyStopPrice").ValueKind));

        var order = (await c.Read("/api/crypto/orders?state=open")).EnumerateArray().Single();
        Assert.Equal(("emergencyStop", "sell", "open", 40m), (order.GetProperty("purpose").GetString(), order.GetProperty("side").GetString(),
            order.GetProperty("state").GetString(), order.GetProperty("stopPrice").GetDecimal()));
        Assert.Empty((await c.Read("/api/crypto/orders?state=closed")).EnumerateArray());
        await Expect(c.Send(Get, "/api/crypto/orders?state=tutti"), 422, "invalid_request");

        c.Ex.Balances["EUR"] = 100m; c.Ex.Balances["BTC"] = 0.5m; c.Ex.Balances["ADA"] = 0m; c.Ex.Balances["DOT"] = 2m;   // no DOT/EUR quote
        var bal = await c.Read("/api/crypto/balances");
        var items = bal.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["EUR", "BTC", "DOT"], items.Select(i => i.GetProperty("asset").GetString()).ToArray());
        Assert.Equal((100m, 50m), (items[0].GetProperty("eurValue").GetDecimal(), items[1].GetProperty("eurValue").GetDecimal()));
        Assert.Equal(JsonValueKind.Null, items[2].GetProperty("eurValue").ValueKind);
        c.Ex.FailNext(nameof(ICryptoExchange.GetBalancesAsync), new ExchangeException("non raggiungibile", transient: true));
        bal = await Expect(c.Send(Get, "/api/crypto/balances"), 200);
        Assert.Equal((JsonValueKind.Null, 0), (bal.GetProperty("asOf").ValueKind, bal.GetProperty("items").GetArrayLength()));
        Assert.Equal("Exchange non raggiungibile: non raggiungibile", bal.GetProperty("message").GetString());   // fix round 1 (R8)
        Assert.False((await c.Read("/api/crypto/balances")).TryGetProperty("message", out _));
    }

    // ---- connection, capabilities (P54), exchange change (P55) ----

    [Fact] public async Task ConnectionTest_StoresCapabilities_ScrubsErrors_AndNewKeysClearThem()
    {
        await using var c = await Start(password: true);
        var keys = new { exchangeId = "kraken", apiKey = "KEY-ABCDEFGH-7890", secret = "SECRET-zz-0042-XYZ", passphrase = (string?)null, noWithdrawAck = true, password = Pw };
        Assert.Equal("Chiavi API non impostate", (await c.J(Post, "/api/crypto/connection/test")).GetProperty("message").GetString());
        await Expect(c.Send(Put, "/api/crypto/connection", new { exchangeId = "kraken", apiKey = "", secret = "x", password = Pw }), 422, "invalid_request");
        await Expect(c.Send(Put, "/api/crypto/connection", new { exchangeId = "ftx", apiKey = "k", secret = "x", password = Pw }), 422, "invalid_request");
        await Expect(c.Send(Put, "/api/crypto/connection", keys), 200);
        Assert.Equal(JsonValueKind.Null, (await c.Read("/api/crypto/connection")).GetProperty("capabilities").ValueKind);

        c.Ex.Capabilities = new ExchangeCapabilities(true, false, true, 720, true);
        foreach (var (asset, qty) in new[] { ("XRP", 1m), ("SOL", 1m), ("ETH", 1m), ("DOT", 1m), ("BTC", 0.5m), ("ADA", 1m), ("EUR", 100m), ("LTC", 0m) }) c.Ex.Balances[asset] = qty;
        c.Ex.ServerTimeOffsetMs = 7000;
        var t = await c.J(Post, "/api/crypto/connection/test");
        Assert.True(t.GetProperty("ok").GetBoolean());
        Assert.Equal(7000, t.GetProperty("serverTimeSkewMs").GetInt64());
        Assert.Contains("sfasato", t.GetProperty("message").GetString());
        Assert.Equal(["EUR", "ADA", "BTC", "DOT", "ETH"], t.GetProperty("balancesPreview").EnumerateArray().Select(b => b.GetProperty("asset").GetString()).ToArray());
        var conn = await c.Read("/api/crypto/connection");
        Assert.Equal((false, true, T0), (conn.GetProperty("capabilities").GetProperty("stopLimit").GetBoolean(), conn.GetProperty("lastTestOk").GetBoolean(),
            conn.GetProperty("lastTestAt").GetDateTimeOffset()));
        var alert = (await c.Read("/api/hud")).GetProperty("alerts").EnumerateArray().Single(a => a.GetProperty("id").GetString() == "no-stop-limit");
        Assert.Equal(("warn", "#/crypto"), (alert.GetProperty("level").GetString(), alert.GetProperty("link").GetString()));

        c.Ex.FailNext(nameof(ICryptoExchange.GetCapabilitiesAsync), new ExchangeException("chiave KEY-ABCDEFGH-7890 rifiutata", transient: false));
        var text = await (await c.Send(Post, "/api/crypto/connection/test")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("KEY-ABCDEFGH-7890", text);
        Assert.False(Parse(text).GetProperty("ok").GetBoolean());
        Assert.False(c.Cfg.Crypto.LastTestOk);

        await Expect(c.Send(Put, "/api/crypto/connection", keys), 200);                       // new keys: test again
        conn = await c.Read("/api/crypto/connection");
        Assert.Equal((JsonValueKind.Null, false, false), (conn.GetProperty("capabilities").ValueKind, conn.GetProperty("lastTestOk").GetBoolean(),
            conn.GetProperty("passphraseSet").GetBoolean()));
        Assert.DoesNotContain((await c.Read("/api/hud")).GetProperty("alerts").EnumerateArray(), a => a.GetProperty("id").GetString() == "no-stop-limit");
    }

    [Fact] public async Task ExchangeChange_RefusedWithLiveState_OtherwiseResetsSimulation()
    {
        await using var c = await Start(password: true);
        var keys = new { exchangeId = "kraken", apiKey = "KEY-ABCDEFGH-7890", secret = "SECRET-zz-0042-XYZ", noWithdrawAck = true, password = Pw };
        c.Repo.Positions.Upsert(new PositionState("BTC/EUR", 1m, 100m, 100m, 0m, 0, "manual", true), isPaper: false);
        var j = await Expect(c.Send(Put, "/api/crypto/connection", keys), 422, "invalid_request");
        Assert.Equal("Per cambiare exchange torna alla SIMULAZIONE, rimuovi le monete assegnate e chiudi ordini e posizioni REALI su bitvavo.", j.GetProperty("message").GetString());
        Assert.Equal("bitvavo", c.Cfg.Crypto.ExchangeId);
        Assert.False(c.S<SecretStore>().IsSet(SecretNames.ExchangeApiKey));

        c.Repo.Positions.Delete("BTC/EUR", false);
        c.Repo.Positions.Upsert(new PositionState("ETH/EUR", 1m, 50m, 50m, 0m, 0, "trend", true), isPaper: true);
        c.Repo.Orders.Upsert(new OrderRecord(new OrderRequest("buy-1", "ETH/EUR", OrderSide.Buy, 1m, 50m, OrderPurpose.Entry, "ingresso"), "bitvavo", true,
            OrderState.Open, null, 0m, null, null, T0, T0));
        c.Repo.Kv.Set("paper.fingerprint", "old");
        c.S<CryptoBot>().Start("test");
        await Expect(c.Send(Put, "/api/crypto/connection", keys), 200);
        Assert.Equal("kraken", c.Cfg.Crypto.ExchangeId);
        Assert.False(c.S<BotState>().Running);
        Assert.Empty(c.Repo.Positions.All(true));
        Assert.Empty(c.Repo.Orders.GetOpen(true));
        Assert.Equal(T0.ToString("O"), c.Repo.Kv.Get("paper.reset_at"));
        Assert.Null(c.Repo.Kv.Get("paper.fingerprint"));
        Assert.Contains(c.Repo.Journal.Query(kind: "config"), e => e.Message == "Exchange cambiato da bitvavo a kraken: SIMULAZIONE azzerata");
        Assert.Equal(10_000m, PaperEur(c, "kraken"));

        c.Repo.Kv.Set("paper.fingerprint", "kept");
        await Expect(c.Send(Put, "/api/crypto/connection", keys), 200);               // same exchange: no reset
        Assert.Equal("kept", c.Repo.Kv.Get("paper.fingerprint"));
    }

    // ---- mode (P51, carry-overs 14–15) ----

    [Fact] public async Task ModeLive_CheckOrder_ConfirmPasswordSetGateThenPassword_AndBackToPaperStopsFirst()
    {
        await using var c = await Start();
        await Expect(c.Send(Post, "/api/crypto/mode", new { mode = "live", confirm = "attiva", password = Pw }), 400, "confirm_required");
        var j = await Expect(c.Send(Post, "/api/crypto/mode", new { mode = "live", confirm = "ATTIVA", password = Pw }), 409, "password_not_set");
        Assert.Equal("Imposta prima la password dell'app in Impostazioni.", j.GetProperty("message").GetString());
        await Expect(c.Send(Put, "/api/settings/security", new { newPassword = Pw }), 200);
        await Expect(c.Send(Post, "/api/crypto/mode", new { mode = "live", confirm = "ATTIVA", password = "sbagliata" }), 422, "live_not_allowed");   // eligibility first
        await Expect(c.Send(Post, "/api/crypto/mode", new { mode = "boh" }), 422, "invalid_request");

        var store = c.S<ConfigStore>();
        var cfg = store.Current;
        cfg.Crypto.LastTestOk = true; cfg.Crypto.NoWithdrawAck = true; cfg.Crypto.BudgetEur = 1_000m;
        store.Save(cfg);
        var hash = StrategyFactory.Create(cfg.Crypto.Strategy).ParamsHash;
        c.Repo.Backtests.Add(new BacktestRecord(0, T0, ["BTC/EUR"], "trend", hash, 0.1, -0.1, "{}"));
        c.Repo.Kv.Set("paper.since", T0.AddDays(-8).ToString("O"));
        c.Repo.Kv.Set("paper.last_seen", T0.ToString("O"));
        c.Repo.Kv.Set("paper.fingerprint", $"{hash}|{LiveGate.LimitsHash(cfg.Risk)}");
        Assert.True((await c.Read("/api/crypto/live-eligibility")).GetProperty("eligible").GetBoolean());

        await Expect(c.Send(Post, "/api/crypto/mode", new { mode = "live", confirm = "ATTIVA", password = "sbagliata" }), 401, "wrong_password");
        j = await Expect(c.Send(Post, "/api/crypto/mode", new { mode = "live", confirm = "ATTIVA", password = Pw }), 200);
        Assert.Equal(("live", false), (j.GetProperty("mode").GetString(), j.GetProperty("running").GetBoolean()));

        await Expect(c.Send(Post, "/api/bot/start"), 200);
        j = await Expect(c.Send(Post, "/api/crypto/mode", new { mode = "paper" }), 200);
        Assert.Equal(("paper", false), (j.GetProperty("mode").GetString(), j.GetProperty("running").GetBoolean()));
        var kinds = c.Repo.Journal.Query(limit: 2).Select(e => (e.Kind, e.Message)).ToList();      // newest first: STOP while still live, then the switch
        Assert.Equal("mode", kinds[0].Kind);
        Assert.StartsWith("STOP da mode", kinds[1].Message);
    }

    // ---- HUD (P44, P46, P54, P56, P57) ----

    [Fact] public async Task Hud_SparkChangeAlertsFearGreed_AndStockTotalsNullWithoutAValue()
    {
        await using var c = await Start(cfg => cfg.Tax.OpeningLosses = [new CarriedLoss(Basket.Financial, 2022, 300m)]);
        var hub = c.S<MarketDataHub>();
        var closes = Enumerable.Range(0, 40).Select(i => 100m + i).ToList();                   // 22/10 … 30/11
        c.Repo.Candles.Upsert("bitvavo", "BTC/EUR", SyntheticCandles.FromCloses(closes, new DateTimeOffset(2026, 10, 22, 0, 0, 0, TimeSpan.Zero)));
        c.Repo.Candles.Upsert("bitvavo", "BTC/EUR", [new Candle(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), 139m, 999m, 139m, 999m, 1m)]);   // today: not completed
        hub.UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 139.9m, 140.1m, 140m, T0), null);
        c.Repo.StockPositions.Upsert(StockSamples.Pos("ENI.MI", 10m, 12m, false));
        c.Repo.Suggestions.Add(StockSamples.Sugg("ISP.MI", OrderSide.Buy, 10m, 3m));

        var hud = await c.Read("/api/hud");
        var p = hud.GetProperty("portfolio");
        Assert.All(new[] { "stocksEur", "totalEur", "pnlTotalEur" }, k => Assert.Equal(JsonValueKind.Null, p.GetProperty(k).ValueKind));
        Assert.Equal((0m, 0m, 0m), (p.GetProperty("cryptoEur").GetDecimal(), p.GetProperty("cashEur").GetDecimal(), p.GetProperty("pnlTodayEur").GetDecimal()));

        var quotes = hud.GetProperty("quotes").EnumerateArray().ToList();
        Assert.Equal(["BTC/EUR", "ETH/EUR", "ENI.MI", "ISP.MI"], quotes.Select(q => q.GetProperty("symbol").GetString()).ToArray());
        var btc = quotes[0];
        Assert.Equal(Enumerable.Range(110, 30).Select(i => (decimal)i).ToArray(), btc.GetProperty("spark").EnumerateArray().Select(x => x.GetDecimal()).ToArray());
        Assert.Equal((double)(140m / 139m - 1m), btc.GetProperty("changePct24h").GetDouble(), 12);
        Assert.Equal(("BTC", "crypto", 140m, false), (btc.GetProperty("displayName").GetString(), btc.GetProperty("market").GetString(),
            btc.GetProperty("last").GetDecimal(), btc.GetProperty("stale").GetBoolean()));
        Assert.Equal((0, JsonValueKind.Null, JsonValueKind.Null), (quotes[1].GetProperty("spark").GetArrayLength(), quotes[1].GetProperty("changePct24h").ValueKind,
            quotes[1].GetProperty("last").ValueKind));

        var fg = hud.GetProperty("fearGreed");
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, true), (fg.GetProperty("value").ValueKind, fg.GetProperty("label").ValueKind, fg.GetProperty("stale").GetBoolean()));

        var alerts = hud.GetProperty("alerts").EnumerateArray().ToDictionary(a => a.GetProperty("id").GetString()!);
        Assert.Equal("1 ordini azioni da confermare", alerts["pending-suggestions"].GetProperty("text").GetString());
        Assert.Equal(("warn", "minusvalenze 2022 scadono il 31/12"), (alerts["losses-expiring"].GetProperty("level").GetString(), alerts["losses-expiring"].GetProperty("text").GetString()));
        Assert.Equal("info", alerts["year-end"].GetProperty("level").GetString());
        Assert.Contains("crypto 31/12 entro le 23:00 UTC (mezzanotte a Roma)", alerts["year-end"].GetProperty("text").GetString());
        Assert.False(alerts.ContainsKey("halted"));
        Assert.DoesNotContain(alerts.Keys, k => k.StartsWith("stale:"));
        Assert.Equal((0m, 0m), (hud.GetProperty("taxYear").GetProperty("taxEur").GetDecimal(), hud.GetProperty("taxYear").GetProperty("setAsideEur").GetDecimal()));

        hub.UpdateQuote(MarketKind.Stock, "ENI.MI", new Quote("ENI.MI", 12.9m, 13.1m, 13m, T0), null);
        hub.UpdateFearGreed(new FearGreedReading(22, "Paura estrema", T0), null);
        hub.UpdateQuote(MarketKind.Crypto, "SOL/EUR", new Quote("SOL/EUR", 9m, 11m, 10m, T0), null);   // not in any watchlist or position
        c.Clock.Advance(TimeSpan.FromMinutes(10));                                              // crypto quote now older than 120 s
        hud = await c.Read("/api/hud");
        p = hud.GetProperty("portfolio");
        Assert.Equal((130m, 130m, 10m), (p.GetProperty("stocksEur").GetDecimal(), p.GetProperty("totalEur").GetDecimal(), p.GetProperty("pnlTotalEur").GetDecimal()));
        Assert.Equal((22, "Paura estrema"), (hud.GetProperty("fearGreed").GetProperty("value").GetInt32(), hud.GetProperty("fearGreed").GetProperty("label").GetString()));
        Assert.Contains(hud.GetProperty("alerts").EnumerateArray(), a => a.GetProperty("id").GetString() == "stale:BTC/EUR" && a.GetProperty("level").GetString() == "warn");
        Assert.DoesNotContain(hud.GetProperty("alerts").EnumerateArray(), a => a.GetProperty("id").GetString() == "stale:SOL/EUR");
    }

    // ---- stocks: portfolio, fx (P22), CSV (carry-over 16), suggestions (carry-over 17), calendar ----

    [Fact] public async Task Portfolio_FxMissingDegrades_ManagedFlagMismatch422_CsvRowErrors()
    {
        await using var c = await Start();
        c.Fx.Missing = true;
        var holding = new { symbol = "aapl", quantity = 5, unitCostEur = 150, date = "2026-11-02", feesEur = 0 };
        var j = await Expect(c.Send(Post, "/api/stocks/portfolio", holding), 422, "invalid_request");
        Assert.Contains("Cambio BCE non disponibile", j.GetProperty("message").GetString());
        await Expect(c.Send(Post, "/api/stocks/portfolio", holding with { symbol = "SAP.DE" }), 422, "invalid_request");
        c.Fx.Missing = false;
        j = await Expect(c.Send(Post, "/api/stocks/portfolio", holding), 200);
        Assert.Equal(("AAPL", false), (j.GetProperty("symbol").GetString(), j.GetProperty("managedByBot").GetBoolean()));
        await Expect(c.Send(Post, "/api/stocks/portfolio", new { symbol = "ENI.MI", quantity = 10, unitCostEur = 12, feesEur = 0 }), 200);
        var hub = c.S<MarketDataHub>();
        hub.UpdateQuote(MarketKind.Stock, "AAPL", new Quote("AAPL", 199m, 201m, 200m, T0), null);
        hub.UpdateQuote(MarketKind.Stock, "ENI.MI", new Quote("ENI.MI", 12.9m, 13.1m, 13m, T0), null);

        c.Fx.Missing = true;                                                                    // ruling P22: per row, the other rows are unaffected
        var rows = (await c.Read("/api/stocks/portfolio")).EnumerateArray().ToDictionary(r => r.GetProperty("symbol").GetString()!);
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, 200m), (rows["AAPL"].GetProperty("valueEur").ValueKind, rows["AAPL"].GetProperty("pnlEur").ValueKind,
            rows["AAPL"].GetProperty("last").GetDecimal()));
        Assert.Equal((130m, 10m), (rows["ENI.MI"].GetProperty("valueEur").GetDecimal(), rows["ENI.MI"].GetProperty("pnlEur").GetDecimal()));
        Assert.Equal(JsonValueKind.Null, (await c.Read("/api/hud")).GetProperty("portfolio").GetProperty("totalEur").ValueKind);
        c.Fx.Missing = false;
        Assert.Equal(5m * 200m * 0.92m, (await c.Read("/api/stocks/portfolio")).EnumerateArray().Single(r => r.GetProperty("symbol").GetString() == "AAPL")
            .GetProperty("valueEur").GetDecimal());

        var eni = rows["ENI.MI"].GetProperty("id").GetInt64();
        j = await Expect(c.Send(Patch, $"/api/stocks/portfolio/{eni}", new { managedByBot = true }), 200);
        Assert.True(j.GetProperty("managedByBot").GetBoolean());
        Assert.Contains(c.Repo.Journal.Query(kind: "manual"), e => e.Message == "ENI.MI: gestita dal bot");
        await Expect(c.Send(Patch, "/api/stocks/portfolio/999", new { managedByBot = true }), 404, "not_found");
        j = await Expect(c.Send(Post, "/api/stocks/portfolio", new { symbol = "ENI.MI", quantity = 1, unitCostEur = 12, feesEur = 0 }), 422, "invalid_request");
        Assert.Contains("gestita dal bot", j.GetProperty("message").GetString());

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding(1252).GetBytes("Simbolo;Quantità;Prezzo medio\nENI.MI;5;14\nISP.MI;100;3,1\nSAP.DE;1;100\n");   // an Italian broker's ANSI export
        var csv = new ByteArrayContent(bytes);
        csv.Headers.ContentType = new("text/csv");
        j = await Expect(c.Send(Post, "/api/stocks/portfolio/import", csv), 200);
        Assert.Equal(1, j.GetProperty("imported").GetInt32());
        var errors = j.GetProperty("errors").EnumerateArray().ToList();
        Assert.Equal([2, 4], errors.Select(e => e.GetProperty("row").GetInt32()).ToArray());
        Assert.StartsWith("Riga 2: ", errors[0].GetProperty("message").GetString());
        Assert.Contains(c.Repo.Journal.Query(kind: "manual"), e => e.Message == "Importati 1 titoli da CSV");
        Assert.Equal("csv", c.Repo.StockPositions.GetBySymbol("ISP.MI")!.Source);
        Assert.Equal("manual", c.Repo.StockPositions.GetBySymbol("AAPL")!.Source);
    }

    [Fact] public async Task Suggestions_ErrorMapping_AndCalendar()
    {
        await using var c = await Start();
        var exec = new { price = 12.0, quantity = 10, feesEur = 2.0 };
        await Expect(c.Send(Post, "/api/stocks/suggestions/999/executed", exec), 404, "not_found");
        var sell = c.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Sell, 10m, 12m));    // no position to sell
        await Expect(c.Send(Post, $"/api/stocks/suggestions/{sell}/executed", exec), 422, "invalid_request");
        var buy = c.Repo.Suggestions.Add(StockSamples.Sugg("ISP.MI", OrderSide.Buy, 10m, 3m));
        await Expect(c.Send(Post, $"/api/stocks/suggestions/{buy}/executed", new { price = 0, quantity = 10, feesEur = 0 }), 422, "invalid_request");
        var j = await Expect(c.Send(Post, $"/api/stocks/suggestions/{buy}/ignore"), 200);
        Assert.Equal("ignored", j.GetProperty("state").GetString());
        await Expect(c.Send(Post, $"/api/stocks/suggestions/{buy}/ignore"), 409, "not_pending");
        await Expect(c.Send(Post, "/api/stocks/suggestions/999/ignore"), 404, "not_found");
        await Expect(c.Send(Get, "/api/stocks/suggestions?state=boh"), 422, "invalid_request");
        Assert.Equal(2, (await c.Read("/api/stocks/suggestions")).GetArrayLength());

        var cal = await c.Read("/api/stocks/calendar");
        Assert.Equal(("continuous", "preMarket"), (cal.GetProperty("borsaItaliana").GetProperty("phase").GetString(), cal.GetProperty("nyse").GetProperty("phase").GetString()));   // 04:30 in New York
        Assert.Equal(MarketCalendar.LastTradeDateSettlingInYear(Venue.BorsaItaliana, 2026).ToString("yyyy-MM-dd"), cal.GetProperty("lastMilanTradeDateThisYear").GetString());
        var holidays = cal.GetProperty("borsaItaliana").GetProperty("holidays").EnumerateArray().Select(d => d.GetString()).ToList();
        Assert.Contains("2026-12-25", holidays);
        Assert.Contains(holidays, d => d!.StartsWith("2027-"));
    }

    // ---- backtests (P48, spec 18.5–18.6), estimates, paper reset ----

    [Fact] public async Task Backtest_StoredFlatShape_CoinbaseHistory_NoData_AndValidation()
    {
        await using var c = await Start();
        object Req(string[] symbols, string from = "2025-10-27", double inSample = 0.7) => new { symbols, from, to = "2026-11-30", strategy = new { kind = "trend" },
            initialCapitalEur = 10_000, feeRate = 0.0025, slippageRate = 0.001, applyTaxes = true, regime = "dichiarativo", inSampleFraction = inSample };

        var post = await Expect(c.Send(Post, "/api/sim/backtest", Req(["BTC/EUR"])), 200);
        var id = post.GetProperty("id").GetInt64();
        var got = await c.Read($"/api/sim/backtests/{id}");
        Assert.Equal((id, 0.7, post.GetProperty("equity").GetArrayLength()), (got.GetProperty("id").GetInt64(), got.GetProperty("inSampleFraction").GetDouble(),
            got.GetProperty("equity").GetArrayLength()));
        Assert.Equal(JsonValueKind.Object, got.GetProperty("outOfSample").ValueKind);
        await Expect(c.Send(Get, "/api/sim/backtests/999"), 404, "not_found");
        var item = (await c.Read("/api/sim/backtests")).EnumerateArray().Single();
        Assert.Equal(("BTC/EUR", "trend"), (item.GetProperty("symbols")[0].GetString(), item.GetProperty("strategyKind").GetString()));

        // the connected exchange starts on 1/6/2026: the earlier span comes from Coinbase public candles
        c.Ex.Candles["ETH/EUR"] = SyntheticCandles.Zigzag(400, 100m, 0.015m, -0.01m, new DateTimeOffset(2025, 10, 27, 0, 0, 0, TimeSpan.Zero))
            .Where(k => k.Time >= new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)).ToList();
        var coinbase = c.S<ExchangeProvider>().PublicFor("coinbase") as FakeExchange;
        coinbase!.Candles["ETH/EUR"] = SyntheticCandles.Zigzag(400, 100m, 0.015m, -0.01m, new DateTimeOffset(2025, 10, 27, 0, 0, 0, TimeSpan.Zero));
        var r = await Expect(c.Send(Post, "/api/sim/backtest", Req(["ETH/EUR"], inSample: 1.0)), 200);
        Assert.Contains("Storico prima del 01/06/2026 preso dalle candele pubbliche di Coinbase.", r.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
        Assert.True(r.GetProperty("equity").GetArrayLength() > 300);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("outOfSample").ValueKind);
        Assert.Equal(183, c.Repo.Candles.Get("kraken", "ETH/EUR", DateTimeOffset.MinValue).Count);
        Assert.Equal(217, c.Repo.Candles.Get("coinbase", "ETH/EUR", DateTimeOffset.MinValue, new DateTimeOffset(2026, 5, 31, 0, 0, 0, TimeSpan.Zero)).Count);

        await Expect(c.Send(Post, "/api/sim/backtest", Req(["XRP/EUR"])), 422, "no_data");
        await Expect(c.Send(Post, "/api/sim/backtest", Req(Enumerable.Range(0, 11).Select(i => $"C{i}X/EUR").ToArray())), 422, "invalid_request");
        await Expect(c.Send(Post, "/api/sim/backtest", Req(["BTC/EUR"], from: "2026-12-30")), 422, "invalid_request");
        await Expect(c.Send(Post, "/api/sim/backtest", Req(["BTC/EUR", "btc/eur"])), 422, "invalid_request");   // carry-over 3: duplicate symbols
    }

    [Fact] public async Task Estimates_NanAsNull_SymbolsWithoutDataLeftOut_FundingRateNull()
    {
        await using var c = await Start();
        c.Ex.Candles["ETH/EUR"] = SyntheticCandles.FromCloses(Enumerable.Range(0, 30).Select(i => 100m + i), new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var j = await c.Read("/api/estimates?symbols=BTC/EUR,eth/eur,XRP/EUR,SAP.DE");
        var est = j.GetProperty("estimates").EnumerateArray().ToDictionary(e => e.GetProperty("symbol").GetString()!);
        Assert.Equal(["BTC/EUR", "ETH/EUR"], est.Keys.ToArray());
        Assert.Equal(JsonValueKind.Null, est["ETH/EUR"].GetProperty("mom12m").ValueKind);        // NaN (too short) → null
        Assert.Equal(JsonValueKind.Number, est["BTC/EUR"].GetProperty("annualVol").ValueKind);
        Assert.Contains(est["BTC/EUR"].GetProperty("light").GetString(), new[] { "green", "yellow", "red" });
        var crypto = j.GetProperty("crypto");
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, 31), (crypto.GetProperty("fundingRate").ValueKind, crypto.GetProperty("fearGreed").ValueKind,
            crypto.GetProperty("monthsSinceHalving").GetInt32()));
    }

    [Fact] public async Task PaperReset_PasswordAndAmount_ThenNewPortfolio()
    {
        await using var c = await Start(password: true);
        c.Repo.Positions.Upsert(new PositionState("ETH/EUR", 1m, 50m, 50m, 0m, 0, "trend", true), isPaper: true);
        c.Repo.Positions.Upsert(new PositionState("BTC/EUR", 1m, 50m, 50m, 0m, 0, "manual", true), isPaper: false);
        c.Repo.Orders.Upsert(new OrderRecord(new OrderRequest("buy-1", "ETH/EUR", OrderSide.Buy, 1m, 50m, OrderPurpose.Entry, "ingresso"), "kraken", true,
            OrderState.Open, null, 0m, null, null, T0, T0));
        c.Repo.Kv.Set("paper.fingerprint", "old"); c.Repo.Kv.Set("bot.peak:paper", "20000");
        c.S<CryptoBot>().Start("test");

        await Expect(c.Send(Post, "/api/sim/paper/reset", new { initialEur = 0, password = Pw }), 422, "invalid_request");
        await Expect(c.Send(Post, "/api/sim/paper/reset", new { initialEur = 5000, password = "x" }), 401, "wrong_password");
        var j = await Expect(c.Send(Post, "/api/sim/paper/reset", new { initialEur = 5000, password = Pw }), 200);
        Assert.Equal(("paper", false), (j.GetProperty("mode").GetString(), j.GetProperty("running").GetBoolean()));
        Assert.Empty(c.Repo.Positions.All(true));
        Assert.Single(c.Repo.Positions.All(false));                                            // REALE untouched
        Assert.Empty(c.Repo.Orders.GetOpen(true));
        Assert.Equal((T0.ToString("O"), null, null), (c.Repo.Kv.Get("paper.reset_at"), c.Repo.Kv.Get("paper.fingerprint"), c.Repo.Kv.Get("bot.peak:paper")));
        Assert.Equal(5000m, c.Cfg.Paper.InitialEur);
        Assert.Equal(5_000m, PaperEur(c, "bitvavo"));
    }

    // ---- notifications (P52) ----

    [Fact] public async Task Notify_SecretsNeedPassword_TestSkipsDisabledChannels()
    {
        var handler = new RecordingHttpHandler();
        await using var c = await Start(password: true, builder: b => b.Services.AddSingleton(sp =>
        {
            var secrets = sp.GetRequiredService<SecretStore>();
            return new TelegramNotifier(new HttpClient(handler), () => secrets.Get(SecretNames.TelegramToken),
                ServiceSetup.TelegramChatId(sp.GetRequiredService<Func<AppConfig>>()), sp.GetRequiredService<BotCommands>());
        }));
        var t = await c.J(Post, "/api/notify/test");
        Assert.Equal(("Non configurato", "Non configurato"), (t.GetProperty("telegram").GetProperty("message").GetString(), t.GetProperty("email").GetProperty("message").GetString()));

        await Expect(c.Send(Put, "/api/notify", new { telegram = new { enabled = true, chatId = "42" } }), 200);   // no secret: no password needed
        Assert.False((await c.J(Post, "/api/notify/test")).GetProperty("telegram").GetProperty("ok").GetBoolean());   // no token yet
        Assert.Empty(handler.Requests);

        await Expect(c.Send(Put, "/api/notify", new { telegramToken = "123:abc-token-xyz", password = "x" }), 401, "wrong_password");
        Assert.False(c.S<SecretStore>().IsSet(SecretNames.TelegramToken));
        var n = await Expect(c.Send(Put, "/api/notify", new { telegramToken = "123:abc-token-xyz", password = Pw }), 200);
        Assert.Equal((true, true, "42"), (n.GetProperty("telegram").GetProperty("tokenSet").GetBoolean(), n.GetProperty("telegram").GetProperty("enabled").GetBoolean(),
            n.GetProperty("telegram").GetProperty("chatId").GetString()));
        t = await c.J(Post, "/api/notify/test");
        Assert.True(t.GetProperty("telegram").GetProperty("ok").GetBoolean());
        Assert.Equal("Non configurato", t.GetProperty("email").GetProperty("message").GetString());
        Assert.Single(handler.Requests, r => r.Url.EndsWith("/sendMessage"));

        await Expect(c.Send(Put, "/api/notify", new { telegram = new { enabled = false, chatId = "42" } }), 200);
        Assert.Equal("Non configurato", (await c.J(Post, "/api/notify/test")).GetProperty("telegram").GetProperty("message").GetString());
        Assert.Single(handler.Requests);
        Assert.Null(ServiceSetup.TelegramChatId(() => c.Cfg)());                               // disabled → not configured

        await Expect(c.Send(Put, "/api/notify", new { telegramToken = "", password = Pw }), 200);
        Assert.False((await c.Read("/api/notify")).GetProperty("telegram").GetProperty("tokenSet").GetBoolean());
        Assert.DoesNotContain("abc-token-xyz", await (await c.Send(Get, "/api/journal")).Content.ReadAsStringAsync());
    }

    // ---- security (carry-overs 6–7), risk (carry-over 9), tax (P72) ----

    [Fact] public async Task Security_EmptyHashIsNotSet_ChangeNeedsCurrent_LanRevokesSessions()
    {
        await using var c = await Start(cfg => cfg.Security.PasswordHash = "");
        await Expect(c.Send(Post, "/api/bot/unhalt", new { password = "x" }), 409, "password_not_set");
        Assert.False((await c.Read("/api/settings/security")).GetProperty("passwordSet").GetBoolean());
        Assert.False((await c.Read("/api/crypto/live-eligibility")).GetProperty("checks").EnumerateArray()
            .Single(x => x.GetProperty("id").GetString() == "password").GetProperty("ok").GetBoolean());   // fix round 1 (R4): "" is not set
        await Expect(c.Send(Put, "/api/settings/security", new { newPassword = "corta" }), 422, "password_too_short");
        await Expect(c.Send(Put, "/api/settings/security", new { lanEnabled = true }), 409, "password_not_set");
        var j = await Expect(c.Send(Put, "/api/settings/security", new { newPassword = Pw }), 200);
        Assert.Equal((true, false, 8791), (j.GetProperty("passwordSet").GetBoolean(), j.GetProperty("lanEnabled").GetBoolean(), j.GetProperty("lanPort").GetInt32()));

        var lan = c.S<LanAuth>();
        var s1 = lan.TryLogin("192.168.1.5", Pw, c.Cfg.Security.PasswordHash).SessionId;
        await Expect(c.Send(Put, "/api/settings/security", new { newPassword = "nuova-pass-1", currentPassword = "sbagliata" }), 401, "wrong_password");
        Assert.True(lan.IsValidSession(s1));
        await Expect(c.Send(Put, "/api/settings/security", new { newPassword = "nuova-pass-1", currentPassword = Pw }), 200);
        Assert.False(lan.IsValidSession(s1));                                                   // password changed
        await Expect(c.Send(Put, "/api/settings/security", new { lanEnabled = true }), 401, "wrong_password");          // fix round 1 (R5): needs the current password
        await Expect(c.Send(Put, "/api/settings/security", new { lanEnabled = true, currentPassword = Pw }), 401, "wrong_password");
        Assert.False(c.Cfg.Security.LanEnabled);
        j = await Expect(c.Send(Put, "/api/settings/security", new { lanEnabled = true, currentPassword = "nuova-pass-1" }), 200);
        Assert.Equal((true, "Riavvia il motore per applicare"), (j.GetProperty("lanEnabled").GetBoolean(), j.GetProperty("message").GetString()));
        var s2 = lan.TryLogin("192.168.1.6", "nuova-pass-1", c.Cfg.Security.PasswordHash).SessionId;
        Assert.True(lan.IsValidSession(s2));
        await Expect(c.Send(Put, "/api/settings/security", new { lanEnabled = false }), 200);
        Assert.False(lan.IsValidSession(s2));                                                   // LAN turned off
        j = await Expect(c.Send(Put, "/api/settings/security", new { lanEnabled = false }), 200);
        Assert.False(j.TryGetProperty("message", out _));
        Assert.DoesNotContain(c.Repo.Journal.Query(), e => e.Message.Contains("nuova-pass-1") || (e.DataJson ?? "").Contains("nuova-pass-1"));
    }

    [Fact] public async Task Risk_UpdatesHubAgeLimitLive_AndRejectsNonsense_TaxYearRange_TaxSettings()
    {
        await using var c = await Start(password: true);
        var risk = System.Text.Json.Nodes.JsonNode.Parse((await c.Read("/api/settings/risk")).GetRawText())!.AsObject();
        risk["maxDataAgeSeconds"] = 300; risk["password"] = Pw;
        await Expect(c.Send(Put, "/api/settings/risk", risk), 200);
        Assert.Equal(300, c.S<MarketDataHub>().CryptoMaxAgeSeconds);
        risk["maxOrdersPerDay"] = 0;
        await Expect(c.Send(Put, "/api/settings/risk", risk), 422, "invalid_request");
        risk["maxOrdersPerDay"] = "dieci";
        await Expect(c.Send(Put, "/api/settings/risk", risk), 422, "invalid_request");

        foreach (var y in new[] { "2019", "2028", "abc" }) await Expect(c.Send(Get, $"/api/tax/summary?year={y}"), 422, "invalid_request");
        await Expect(c.Send(Get, "/api/tax/summary?year=2027"), 200);
        var s = await c.Read("/api/tax/summary");
        Assert.Equal((2026, 3, "Stima, da verificare con un commercialista."), (s.GetProperty("year").GetInt32(), s.GetProperty("notes").GetArrayLength(),
            s.GetProperty("notes")[0].GetString()));

        await Expect(c.Send(Put, "/api/settings/tax", new { cryptoRegime = "dichiarativo", stocksRegime = "amministrato",
            openingLosses = new[] { new { basket = "crypto", yearRealized = 2022, remainingEur = 100 } }, declaredWealthEur = 50_000, password = Pw }), 422, "invalid_request");
        var tax = await Expect(c.Send(Put, "/api/settings/tax", new { cryptoRegime = "amministrato", stocksRegime = "dichiarativo",
            openingLosses = new[] { new { basket = "financial", yearRealized = 2022, remainingEur = 1234.5 } }, declaredWealthEur = 50_000, password = Pw }), 200);
        Assert.Equal(("amministrato", "dichiarativo", 2026, 50_000m), (tax.GetProperty("cryptoRegime").GetString(), tax.GetProperty("stocksRegime").GetString(),
            tax.GetProperty("openingLosses")[0].GetProperty("lastUsableYear").GetInt32(), tax.GetProperty("declaredWealthEur").GetDecimal()));
        Assert.Equal(TaxRegime.Dichiarativo, c.Cfg.Stocks.Regime);
        var summary = await c.Read("/api/tax/summary?year=2026");
        Assert.Equal(2022, summary.GetProperty("expiringThisYear")[0].GetProperty("yearRealized").GetInt32());
    }

    // ---- bot routes, journal, CSV, autostart, backup ----

    [Fact] public async Task BotRoutes_UnhaltRemoveStops_JournalDataObject_CsvExport_AutostartBackup()
    {
        await using var c = await Start(password: true);
        var state = c.S<BotState>();
        state.Halted = true; state.HaltReason = "drawdown oltre il 15%"; state.Save(c.Repo);
        Assert.Contains((await c.Read("/api/hud")).GetProperty("alerts").EnumerateArray(), a => a.GetProperty("id").GetString() == "halted" && a.GetProperty("level").GetString() == "danger");
        await Expect(c.Send(Post, "/api/bot/unhalt"), 401, "wrong_password");                 // no body = no password
        var j = await Expect(c.Send(Post, "/api/bot/unhalt", new { password = Pw }), 200);
        Assert.False(j.GetProperty("halted").GetBoolean());
        Assert.True((await c.J(Post, "/api/bot/start")).GetProperty("running").GetBoolean());
        Assert.False((await c.J(Post, "/api/bot/stop")).GetProperty("running").GetBoolean());

        var stop = new OrderRequest("es-btc", "BTC/EUR", OrderSide.Sell, 1m, 89m, OrderPurpose.EmergencyStop, "stop di emergenza", 90m);
        await c.Ex.PlaceStopLimitOrderAsync(stop, default);
        c.Repo.Orders.Upsert(new OrderRecord(stop, "kraken", true, OrderState.Open, "fake-es-btc", 0m, null, null, T0, T0));
        await Expect(c.Send(Post, "/api/bot/remove-emergency-stops", new { password = "x" }), 401, "wrong_password");
        Assert.Equal(1, (await c.J(Post, "/api/bot/remove-emergency-stops", new { password = Pw })).GetProperty("cancelled").GetInt32());

        c.S<MarketDataHub>().UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 99m, 101m, 100m, T0.AddSeconds(-5)), null);
        var status = await c.Read("/api/status");
        Assert.Equal((T0.AddSeconds(-5), EngineHost.Version, "open24h"), (status.GetProperty("lastDataAt").GetDateTimeOffset(), status.GetProperty("version").GetString(),
            status.GetProperty("markets").GetProperty("crypto").GetString()));

        c.S<Journal>().Write("alert", "=SOMMA(A1)", MarketKind.Crypto, "-1");                // formula injection attempt (fix round 1, R17)
        c.S<Journal>().Write("manual", "Nota; con \"virgolette\"", MarketKind.Stock, "ENI.MI", new { a = 1 });
        var entry = (await c.Read("/api/journal?kind=manual&limit=1")).EnumerateArray().Single();
        Assert.Equal((JsonValueKind.Object, 1, "stock"), (entry.GetProperty("data").ValueKind, entry.GetProperty("data").GetProperty("a").GetInt32(), entry.GetProperty("market").GetString()));
        await Expect(c.Send(Get, "/api/journal?from=ieri"), 422, "invalid_request");
        Assert.Empty((await c.Read($"/api/journal?from={Uri.EscapeDataString(T0.AddMinutes(1).ToString("O"))}")).EnumerateArray());

        var csvReq = c.H.Req(Get, $"/api/journal.csv?token={c.H.Token}", withToken: false);     // download links pass the token in the query
        var csv = await c.H.Client.SendAsync(csvReq);
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        var bytes = await csv.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var lines = Encoding.UTF8.GetString(bytes[3..]).Split("\r\n");
        Assert.Equal("Data;Tipo;Mercato;Simbolo;Messaggio;Dati", lines[0]);
        Assert.Equal("01/12/2026 10:30:00;Azione manuale;Azioni;ENI.MI;\"Nota; con \"\"virgolette\"\"\";\"{\"\"a\"\":1}\"", lines[1]);
        Assert.Equal("01/12/2026 10:30:00;Avviso;Crypto;'-1;'=SOMMA(A1);", lines[2]);

        var auto = await c.Read("/api/settings/autostart");
        Assert.Equal((true, "ready", true), (auto.GetProperty("taskRegistered").GetBoolean(), auto.GetProperty("taskState").GetString(), auto.GetProperty("desktopAtLogon").GetBoolean()));
        var file = (await c.J(Post, "/api/settings/backup")).GetProperty("file").GetString();
        Assert.Equal("botmercati-20261201.db", file);
        Assert.True(File.Exists(Path.Combine(c.H.Home, "data", "backups", file!)));
    }

    // ---- SSE (P46, P49, P53) ----

    [Fact] public async Task Stream_FramesUseHttpJson_PingsAndEndsOnShutdown()
    {
        await using var c = await Start();
        var sse = c.S<SseHub>();
        sse.PingInterval = TimeSpan.FromMilliseconds(200);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var res = await c.H.Client.SendAsync(c.H.Req(Get, "/api/stream"), HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType!.MediaType);
        Assert.True(res.Headers.CacheControl is { NoCache: true } or { NoStore: true });
        Assert.Equal(1, sse.ClientCount);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));

        await Expect(c.Send(Post, "/api/bot/start"), 200);
        c.S<Journal>().Write("alert", "Prova di avviso");
        c.S<MarketDataHub>().UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 99m, 101m, 100m, T0), null);
        sse.Publish("quote", c.S<ApiViews>().BuildQuoteDto("BTC/EUR", c.S<MarketDataHub>().GetQuote("BTC/EUR"), withSpark: false));

        var frames = new List<(string Event, string Data)>();
        var pinged = false;
        string? ev = null;
        while (!(pinged && frames.Any(f => f.Event == "quote")))
        {
            var line = await reader.ReadLineAsync(cts.Token) ?? throw new Xunit.Sdk.XunitException("stream ended early");
            if (line == ": ping") pinged = true;
            else if (line.StartsWith("event: ")) ev = line["event: ".Length..];
            else if (line.StartsWith("data: ")) frames.Add((ev!, line["data: ".Length..]));
        }
        var journal = Parse(frames.First(f => f.Event == "journal").Data);
        Assert.Equal(("manual", JsonValueKind.Object), (journal.GetProperty("kind").GetString(), journal.GetProperty("data").ValueKind));
        var status = Parse(frames.First(f => f.Event == "status").Data);
        Assert.Equal(("paper", true), (status.GetProperty("mode").GetString(), status.GetProperty("running").GetBoolean()));
        var alert = Parse(frames.Single(f => f.Event == "alert").Data);
        Assert.Matches("^j[0-9]+$", alert.GetProperty("id").GetString());
        Assert.Equal(("warn", "Prova di avviso", JsonValueKind.Null), (alert.GetProperty("level").GetString(), alert.GetProperty("text").GetString(), alert.GetProperty("link").ValueKind));
        var quote = Parse(frames.Single(f => f.Event == "quote").Data);
        Assert.Equal(("BTC/EUR", 100m), (quote.GetProperty("symbol").GetString(), quote.GetProperty("last").GetDecimal()));
        Assert.False(quote.TryGetProperty("spark", out _));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        c.S<IHostApplicationLifetime>().StopApplication();                                      // ruling P49: the stream ends with the app
        await reader.ReadToEndAsync(cts.Token);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(0, sse.ClientCount);
    }

    // ---- autostart mapping (P47) ----

    [Fact] public void AutostartMapping_TokensAndLastRun()
    {
        var local = new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Unspecified);
        Assert.Equal((true, "ready", new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local)).ToUniversalTime()), AutostartMapping.Map(true, 3, local, 0));
        Assert.Equal("disabled", AutostartMapping.Map(false, 3, local, 0).State);
        Assert.Equal("running", AutostartMapping.Map(true, 4, local, 0).State);
        Assert.Equal("running", AutostartMapping.Map(true, 2, local, 0).State);
        Assert.Equal("disabled", AutostartMapping.Map(true, 1, local, 0).State);
        Assert.Equal("unknown", AutostartMapping.Map(true, 0, local, 0).State);
        Assert.Null(AutostartMapping.Map(true, 3, new DateTime(1999, 11, 30), 0).LastRunAt);
        Assert.Null(AutostartMapping.Map(true, 3, local, 0x41303).LastRunAt);
        Assert.Equal((false, "notRegistered", (DateTimeOffset?)null), AutostartMapping.FromError(new FileNotFoundException()));
        Assert.Equal((false, "notRegistered", (DateTimeOffset?)null), AutostartMapping.FromError(new COMException("x", unchecked((int)0x80070002))));
        Assert.Equal((false, "unknown", (DateTimeOffset?)null), AutostartMapping.FromError(new COMException("x", unchecked((int)0x80070005))));
        Assert.Equal((false, "unknown", (DateTimeOffset?)null), AutostartMapping.FromError(new InvalidOperationException()));
    }
}
