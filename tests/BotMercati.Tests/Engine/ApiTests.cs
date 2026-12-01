using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Market;
using BotMercati.Tests.Core;
using Microsoft.Extensions.DependencyInjection;

namespace BotMercati.Tests.Engine;

public class ApiTests
{
    static async Task<EngineTestHost> Start()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero));               // Tue 10:30 Rome
        var ex = new FakeExchange(clock, "kraken", isPaper: true);
        ex.Candles["BTC/EUR"] = SyntheticCandles.Zigzag(400, 100m, 0.015m, -0.01m, new DateTimeOffset(2025, 10, 27, 0, 0, 0, TimeSpan.Zero));
        ex.SetQuote("BTC/EUR", 99.9m, 100.1m, 100m);
        return await EngineTestHost.StartAsync(builder: b =>
        {
            b.Services.AddSingleton<IClock>(clock); b.Services.AddSingleton<Func<BotMode, ICryptoExchange>>(_ => _ => ex);
            b.Services.AddSingleton<IStockData>(new ScriptedStockData()); b.Services.AddSingleton<IFxRates>(new FixedFxRates());
        });
    }
    static Task<HttpResponseMessage> Send(EngineTestHost h, HttpMethod m, string path, object? body = null, bool token = true)
    {
        var r = h.Req(m, path, withToken: token);
        r.Content = body as HttpContent ?? (body is null ? null : JsonContent.Create(body));
        return h.Client.SendAsync(r);
    }
    static async Task<JsonElement> J(Task<HttpResponseMessage> r) => JsonDocument.Parse(await (await r).Content.ReadAsStringAsync()).RootElement;
    static async Task SetPassword(EngineTestHost h) =>
        Assert.Equal(HttpStatusCode.OK, (await Send(h, HttpMethod.Put, "/api/settings/security", new { newPassword = "pass-1234", lanEnabled = false })).StatusCode);

    [Fact] public async Task Auth_RequiredExceptHealth()
    {
        await using var h = await Start();
        Assert.Equal(HttpStatusCode.OK, (await Send(h, HttpMethod.Get, "/api/health", token: false)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(h, HttpMethod.Get, "/api/status", token: false)).StatusCode);
        var s = await J(Send(h, HttpMethod.Get, "/api/status"));
        Assert.Equal(("paper", "continuous"), (s.GetProperty("mode").GetString(), s.GetProperty("markets").GetProperty("borsaItaliana").GetString()));
    }
    [Fact] public async Task PasswordRoute_409UntilPasswordSet_ThenVerified()
    {
        await using var h = await Start();
        var body = JsonNode.Parse((await J(Send(h, HttpMethod.Get, "/api/settings/risk"))).GetRawText())!.AsObject();
        body["maxOrderEur"] = 400; body["password"] = "pass-1234";
        var r = await Send(h, HttpMethod.Put, "/api/settings/risk", body);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("password_not_set", JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        await SetPassword(h);
        body["password"] = "sbagliata"; Assert.Equal(HttpStatusCode.Unauthorized, (await Send(h, HttpMethod.Put, "/api/settings/risk", body)).StatusCode);
        body["password"] = "pass-1234"; Assert.Equal(HttpStatusCode.OK, (await Send(h, HttpMethod.Put, "/api/settings/risk", body)).StatusCode);
        Assert.Equal(400m, (await J(Send(h, HttpMethod.Get, "/api/settings/risk"))).GetProperty("maxOrderEur").GetDecimal());
    }
    [Fact] public async Task ModeLive_Refused422_WithFailingChecks()
    {
        await using var h = await Start(); await SetPassword(h);
        var r = await Send(h, HttpMethod.Post, "/api/crypto/mode", new { mode = "live", confirm = "ATTIVA", password = "pass-1234" });
        Assert.Equal((HttpStatusCode)422, r.StatusCode);
        var checks = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("checks").EnumerateArray();
        Assert.Contains(checks, c => c.GetProperty("id").GetString() == "paper7d" && !c.GetProperty("ok").GetBoolean());
        Assert.Equal("paper", (await J(Send(h, HttpMethod.Get, "/api/status"))).GetProperty("mode").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Send(h, HttpMethod.Post, "/api/crypto/mode", new { mode = "paper" })).StatusCode);
    }
    [Fact] public async Task Suggestion_ExecutedFlow()
    {
        await using var h = await Start();
        var id = h.App.Services.GetRequiredService<Repositories>().Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 10m, 12m));
        var exec = new { price = 12.0, quantity = 10, feesEur = 2.0 };
        Assert.Equal("executed", (await J(Send(h, HttpMethod.Post, $"/api/stocks/suggestions/{id}/executed", exec))).GetProperty("state").GetString());
        var pos = (await J(Send(h, HttpMethod.Get, "/api/stocks/portfolio"))).EnumerateArray().Single();
        Assert.Equal((10m, 12.2m, true), (pos.GetProperty("quantity").GetDecimal(), pos.GetProperty("averageCostEur").GetDecimal(), pos.GetProperty("managedByBot").GetBoolean()));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(h, HttpMethod.Post, $"/api/stocks/suggestions/{id}/executed", exec)).StatusCode);
        Assert.Single((await J(Send(h, HttpMethod.Get, "/api/stocks/suggestions?state=executed"))).EnumerateArray());
    }
    [Fact] public async Task CsvImport_ReportsImportedAndErrors()
    {
        await using var h = await Start();
        var csv = new StringContent("Simbolo;Quantità;Prezzo medio\nENI.MI;10;13,5\nISP.MI;dieci;3,1\nSTLAM.MI;7;15\n", Encoding.UTF8, "text/csv");
        var j = await J(Send(h, HttpMethod.Post, "/api/stocks/portfolio/import", csv));
        Assert.Equal((2, 3), (j.GetProperty("imported").GetInt32(), j.GetProperty("errors")[0].GetProperty("row").GetInt32()));
        var rows = (await J(Send(h, HttpMethod.Get, "/api/stocks/portfolio"))).EnumerateArray().ToList();
        Assert.Equal(2, rows.Count); Assert.All(rows, p => Assert.False(p.GetProperty("managedByBot").GetBoolean()));
    }
    [Fact] public async Task Backtest_ReturnsResult_AndSatisfiesGateBacktestCheck()
    {
        await using var h = await Start();
        var r = await Send(h, HttpMethod.Post, "/api/sim/backtest", new { symbols = new[] { "BTC/EUR" }, from = "2025-10-27", to = "2026-11-30",
            strategy = new { kind = "trend", trend = (object?)null }, initialCapitalEur = 10_000, feeRate = 0.0025, slippageRate = 0.001,   // what the UI sends for an untouched preset
            applyTaxes = true, regime = "dichiarativo", inSampleFraction = 1.0 });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
        Assert.True(j.GetProperty("id").GetInt64() > 0); Assert.True(j.GetProperty("equity").GetArrayLength() > 0); Assert.True(j.GetProperty("stats").TryGetProperty("cagr", out _));
        Assert.Single((await J(Send(h, HttpMethod.Get, "/api/sim/backtests"))).EnumerateArray());
        var checks = (await J(Send(h, HttpMethod.Get, "/api/crypto/live-eligibility"))).GetProperty("checks").EnumerateArray();
        Assert.True(checks.Single(c => c.GetProperty("id").GetString() == "backtest").GetProperty("ok").GetBoolean());   // same ParamsHash as the default crypto strategy
    }
    [Fact] public async Task Secrets_NeverAppearInAnyGetResponse()
    {
        await using var h = await Start(); await SetPassword(h);
        string[] secrets = ["KEY-ABCDEFGH-7890", "SECRET-zz-0042-XYZ", "PASS-qq-77", "999:TGSECRET-abc", "SMTP-PW-31"];
        Assert.True((await Send(h, HttpMethod.Put, "/api/crypto/connection", new { exchangeId = "kraken", apiKey = secrets[0], secret = secrets[1], passphrase = secrets[2], noWithdrawAck = true, password = "pass-1234" })).IsSuccessStatusCode);
        Assert.True((await Send(h, HttpMethod.Put, "/api/notify", new { telegram = new { enabled = true, chatId = "42" }, email = new { enabled = false, host = "smtp.example.org", port = 587, user = "u", to = "t@example.org" },
            telegramToken = secrets[3], smtpPassword = secrets[4], password = "pass-1234" })).IsSuccessStatusCode);
        await Send(h, HttpMethod.Post, "/api/crypto/connection/test");
        string[] routes = ["/api/status", "/api/hud", "/api/crypto/exchanges", "/api/crypto/connection", "/api/crypto/balances", "/api/crypto/settings", "/api/crypto/orders?state=open",
            "/api/crypto/positions", "/api/crypto/live-eligibility", "/api/stocks/settings", "/api/stocks/portfolio", "/api/stocks/suggestions?state=pending", "/api/stocks/calendar",
            "/api/notify", "/api/sim/backtests", "/api/journal", "/api/journal.csv", "/api/tax/summary?year=2026", "/api/settings/risk", "/api/settings/tax", "/api/settings/security"];
        foreach (var route in routes)
        {
            var r = await Send(h, HttpMethod.Get, route); Assert.True(r.IsSuccessStatusCode, route);
            var text = await r.Content.ReadAsStringAsync();
            foreach (var s in secrets) Assert.DoesNotContain(s, text);
        }
        var c = await J(Send(h, HttpMethod.Get, "/api/crypto/connection"));
        Assert.Equal(("7890", true, true), (c.GetProperty("apiKeyLast4").GetString(), c.GetProperty("secretSet").GetBoolean(), c.GetProperty("passphraseSet").GetBoolean()));
        Assert.True((await J(Send(h, HttpMethod.Get, "/api/notify"))).GetProperty("telegram").GetProperty("tokenSet").GetBoolean());
    }
}
