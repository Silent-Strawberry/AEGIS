using System.Globalization;
using System.Net;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Market;
using Microsoft.Extensions.DependencyInjection;

namespace BotMercati.Tests.Engine;

public class MarketDataHubTests
{
    static DateTimeOffset T(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);
    [Fact] public void Retain_ForgetsUntrackedSymbolsSilently_TrackedOnesStillAlert()                       // final review F26
    {
        var clock = new FakeClock(T("2026-12-01T09:00:00Z"));
        var hub = new MarketDataHub(clock); var alerts = new List<MarketAlert>(); hub.Alert += alerts.Add;
        var changes = 0; hub.QuoteChanged += (_, _) => changes++;
        foreach (var s in new[] { "BTC/EUR", "SOL/EUR" }) hub.UpdateQuote(MarketKind.Crypto, s, new Quote(s, 99m, 101m, 100m, clock.UtcNow), null);
        hub.UpdateQuote(MarketKind.Stock, "ENI.MI", new Quote("ENI.MI", 14m, 14m, 14m, clock.UtcNow), null);
        var before = changes;
        hub.Retain(MarketKind.Crypto, ["BTC/EUR"]);                                                           // SOL/EUR left the watchlist
        Assert.Equal(before, changes);                                                                        // no event, no alert
        Assert.Equal(new[] { "BTC/EUR", "ENI.MI" }, hub.Symbols.Order());                                      // the other market is untouched
        clock.Advance(TimeSpan.FromSeconds(121)); hub.EvaluateStaleness();
        Assert.Equal("BTC/EUR", Assert.Single(alerts).Symbol);                                               // only the tracked one alerts
    }
    [Fact] public async Task Yahoo429_ReturnsStaleNotThrow()
    {
        var clock = new FakeClock(T("2026-11-27T14:00:00Z"));                                    // 15:00 in Rome: continuous trading
        var ok = Fixture.Text("yahoo_chart_eni.json");                                            // data time 13:45Z (15 min delay)
        var http = new FakeHttpHandler(_ => FakeHttpHandler.Text(ok));
        var yahoo = new YahooStockData(new HttpClient(http), clock);
        var hub = new MarketDataHub(clock); var alerts = new List<MarketAlert>(); hub.Alert += alerts.Add;
        async Task<Quote?> Cycle()
        {
            var q = await yahoo.GetQuoteAsync("ENI.MI", default);
            hub.UpdateQuote(MarketKind.Stock, "ENI.MI", q, q is null ? yahoo.LastError("ENI.MI") : null);
            hub.EvaluateStaleness();
            return q;
        }
        Assert.NotNull(await Cycle());
        Assert.False(hub.GetQuote("ENI.MI").Stale);

        http.Respond = _ => new HttpResponseMessage((HttpStatusCode)429);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(await Cycle());                                                               // no exception
        var dp = hub.GetQuote("ENI.MI");
        Assert.Equal((14.502m, T("2026-11-27T13:45:00Z"), false), (dp.Value!.Last, dp.AsOf!.Value, dp.Stale));
        Assert.Contains("429", dp.Error); Assert.Empty(alerts);

        clock.Advance(TimeSpan.FromSeconds(301));                                                 // data age 1262 s > 1200 s
        Assert.Null(await Cycle());
        Assert.True(hub.GetQuote("ENI.MI").Stale);
        var alert = Assert.Single(alerts);
        Assert.True(alert.Stale); Assert.Equal("ENI.MI", alert.Symbol); Assert.Contains("14:45", alert.Message);   // Rome time of the data
        clock.Advance(TimeSpan.FromSeconds(61));
        await Cycle(); hub.EvaluateStaleness();
        Assert.Single(alerts);                                                                    // one alert, not one per cycle

        http.Respond = _ => FakeHttpHandler.Text(ok.Replace("1795787100", "1795788600"));         // fresh data 14:10Z
        clock.Advance(TimeSpan.FromSeconds(300));                                                 // past the 5-minute pause after 429
        Assert.NotNull(await Cycle());
        Assert.False(hub.GetQuote("ENI.MI").Stale); Assert.Null(hub.GetQuote("ENI.MI").Error);
        Assert.Equal(2, alerts.Count); Assert.False(alerts[1].Stale);
        Assert.Equal(4, http.Requests.Count);                                                     // the paused cycle sent nothing
    }
    [Fact] public void CryptoQuote_StaleAfter120s_OneAlertThenRecovery()
    {
        var clock = new FakeClock(T("2026-12-01T10:00:00Z"));
        var hub = new MarketDataHub(clock); var alerts = new List<MarketAlert>(); hub.Alert += alerts.Add;
        hub.UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 50_000m, 50_010m, 50_005m, clock.UtcNow), null);
        clock.Advance(TimeSpan.FromSeconds(120)); hub.EvaluateStaleness();
        Assert.False(hub.GetQuote("BTC/EUR").Stale); Assert.Empty(alerts);
        for (var i = 0; i < 5; i++) { clock.Advance(TimeSpan.FromSeconds(20)); hub.UpdateQuote(MarketKind.Crypto, "BTC/EUR", null, "timeout"); }
        var dp = hub.GetQuote("BTC/EUR");
        Assert.Equal((true, 50_005m, "timeout"), (dp.Stale, dp.Value!.Last, dp.Error));
        Assert.True(Assert.Single(alerts).Stale);
        hub.UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 50_100m, 50_110m, 50_105m, clock.UtcNow), null);
        Assert.False(hub.GetQuote("BTC/EUR").Stale);
        Assert.Equal(2, alerts.Count); Assert.False(alerts[1].Stale);
    }
    [Fact] public void StockNotStaleWhileClosed_UnknownSymbolStale_FearGreed48h()
    {
        var clock = new FakeClock(T("2026-11-28T10:00:00Z"));                                    // Saturday
        var hub = new MarketDataHub(clock);
        hub.UpdateQuote(MarketKind.Stock, "ENI.MI", new Quote("ENI.MI", 14.5m, 14.5m, 14.5m, T("2026-11-27T16:35:00Z")), null);
        hub.UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 1m, 1m, 1m, T("2026-11-28T09:57:00Z")), null);
        Assert.False(hub.GetQuote("ENI.MI").Stale);
        Assert.True(hub.GetQuote("BTC/EUR").Stale);
        var none = hub.GetQuote("NOPE");
        Assert.Null(none.Value); Assert.Null(none.AsOf); Assert.True(none.Stale);
        hub.UpdateFearGreed(new FearGreedReading(22, "Paura estrema", T("2026-11-28T00:00:00Z")), null);
        Assert.Equal((22, false, "Paura estrema"), (hub.FearGreed.Value, hub.FearGreed.Stale, hub.FearGreedLabel));
        clock.Advance(TimeSpan.FromHours(40)); hub.UpdateFearGreed(null, "HTTP 503");
        Assert.Equal((22, true, "HTTP 503"), (hub.FearGreed.Value, hub.FearGreed.Stale, hub.FearGreed.Error));
    }
    [Fact] public void NeverReceived_FearGreedMissing_AndStockWithoutValueAlertsOnce()
    {
        var clock = new FakeClock(T("2026-11-27T14:00:00Z"));
        var hub = new MarketDataHub(clock); var alerts = new List<MarketAlert>(); hub.Alert += alerts.Add;
        Assert.Equal((0, (DateTimeOffset?)null, true), (hub.FearGreed.Value, hub.FearGreed.AsOf, hub.FearGreed.Stale));
        hub.UpdateQuote(MarketKind.Stock, "ISP.MI", null, "HTTP 429");
        hub.UpdateQuote(MarketKind.Stock, "ISP.MI", null, "HTTP 429"); hub.EvaluateStaleness();
        var a = Assert.Single(alerts);
        Assert.Equal("Dati non disponibili per ISP.MI.", a.Message);
        Assert.Contains("ISP.MI", hub.Symbols);
    }
    [Fact] public async Task EngineHost_ResolvesMarketServices_WithTheClockFromDi()
    {
        var clock = new FakeClock(T("2026-12-01T10:00:00Z"));
        await using var host = await EngineTestHost.StartAsync(config: c => c.Risk = c.Risk with { MaxDataAgeSeconds = 30 },
            builder: b => b.Services.AddSingleton<IClock>(clock));
        var hub = host.App.Services.GetRequiredService<MarketDataHub>();
        Assert.Equal(30, hub.CryptoMaxAgeSeconds);
        hub.UpdateQuote(MarketKind.Crypto, "BTC/EUR", new Quote("BTC/EUR", 1m, 1m, 1m, clock.UtcNow), null);
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(hub.GetQuote("BTC/EUR").Stale);                                               // the hub follows the FakeClock
        Assert.IsType<FallbackStockData>(host.App.Services.GetRequiredService<IStockData>());
        Assert.Same(host.App.Services.GetRequiredService<EcbFx>(), host.App.Services.GetRequiredService<IFxRates>());
        Assert.NotNull(host.App.Services.GetRequiredService<FearGreedClient>());
    }
    [Fact] public void ThrowingSubscribers_DoNotLoseAlerts_ThenRethrow()
    {
        var clock = new FakeClock(T("2026-12-01T10:00:00Z"));
        var hub = new MarketDataHub(clock); var alerts = new List<MarketAlert>();
        hub.QuoteChanged += (_, _) => throw new InvalidOperationException("ui down");
        hub.Alert += _ => throw new InvalidOperationException("telegram down");
        hub.Alert += alerts.Add;
        foreach (var s in new[] { "BTC/EUR", "ETH/EUR" })
            Assert.Throws<InvalidOperationException>(() => hub.UpdateQuote(MarketKind.Crypto, s, new Quote(s, 1m, 1m, 1m, clock.UtcNow), null));   // fresh: only QuoteChanged throws, rethrown as is
        alerts.Clear();
        clock.Advance(TimeSpan.FromSeconds(121));
        var ex = Assert.ThrowsAny<Exception>(hub.EvaluateStaleness);
        Assert.Equal(2, alerts.Count);                                                            // both symbols alerted despite the throws
        Assert.Equal(new[] { "BTC/EUR", "ETH/EUR" }, alerts.Select(a => a.Symbol).OrderBy(x => x));
        Assert.IsType<AggregateException>(ex);
        hub.EvaluateStaleness();                                                                  // already reported: no repeat, no throw from alerts
        Assert.Equal(2, alerts.Count);
    }
}
