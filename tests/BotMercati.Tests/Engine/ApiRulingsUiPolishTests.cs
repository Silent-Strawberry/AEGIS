using System.Text.Json;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Market;
using Microsoft.Extensions.DependencyInjection;

namespace BotMercati.Tests.Engine;

/// <summary>UI polish wave (controller task UIP): the engine-side contract changes E1, E3 and E4 on the in-process engine.</summary>
public partial class ApiRulingsTests
{
    [Fact] public async Task BotStopped_OneRefresh_GivesTheHudSparkAndChange()                                  // E1 (live check V1)
    {
        var fng = new FakeHttpHandler(_ => FakeHttpHandler.Text("{\"data\":[]}"));                               // no network
        await using var c = await Start(cfg => { cfg.Crypto.ExchangeId = "kraken"; cfg.Crypto.Watchlist = ["BTC/EUR"]; cfg.Stocks.Watchlist = []; },
            b => b.Services.AddSingleton(new FearGreedClient(new HttpClient(fng))));
        Assert.False(c.S<BotState>().Running);
        var before = (await c.Read("/api/hud")).GetProperty("quotes")[0];
        Assert.Equal((0, JsonValueKind.Null), (before.GetProperty("spark").GetArrayLength(), before.GetProperty("changePct24h").ValueKind));

        await c.S<MarketRefresher>().RefreshAsync(default);

        var btc = (await c.Read("/api/hud")).GetProperty("quotes")[0];
        var closes = c.Ex.Candles["BTC/EUR"].Where(k => k.Time < new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)).Select(k => k.Close).ToList();
        Assert.Equal(closes.TakeLast(30).ToArray(), btc.GetProperty("spark").EnumerateArray().Select(x => x.GetDecimal()).ToArray());
        Assert.Equal((double)(100m / closes[^1] - 1m), btc.GetProperty("changePct24h").GetDouble(), 12);
        Assert.All(fng.Requests, r => Assert.Equal("api.alternative.me", r.RequestUri!.Host));
    }

    [Fact] public async Task HudTaxYear_IsTheServerYear()                                                         // E3
    {
        await using var c = await Start();
        Assert.Equal(2026, (await c.Read("/api/hud")).GetProperty("taxYear").GetProperty("year").GetInt32());
        c.Clock.Set(new DateTimeOffset(2026, 12, 31, 23, 30, 0, TimeSpan.Zero));                                   // 00:30 in Rome: already 2027
        Assert.Equal(2027, (await c.Read("/api/hud")).GetProperty("taxYear").GetProperty("year").GetInt32());
    }

    [Fact] public async Task Status_CarriesTheEnginePortAndDataFolder()                                         // E4 (live check V3); fix round 1 (4g)
    {
        await using var h = await EngineTestHost.StartAsync(port: 8795);                                           // not the default: proves the wiring
        var status = Parse(await (await h.Client.SendAsync(h.Req(Get, "/api/status"))).Content.ReadAsStringAsync());
        Assert.Equal(8795, status.GetProperty("port").GetInt32());
        Assert.Equal(Path.Combine(h.Home, "data"), status.GetProperty("dataFolder").GetString());
    }
}
