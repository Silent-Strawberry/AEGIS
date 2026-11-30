using System.Net;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Data;
using BotMercati.Engine.Market;

namespace BotMercati.Tests.Engine;

public class MarketDataClientsTests
{
    static readonly DateTimeOffset T0 = new(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
    static FakeHttpHandler Serve(string fixture) => new(_ => FakeHttpHandler.Text(Fixture.Text(fixture)));
    static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");

    [Fact] public async Task Yahoo_QuoteAndCandles_MinInterval_ErrorsNeverThrow()
    {
        var clock = new FakeClock(T0); var http = Serve("yahoo_chart_eni.json");
        var y = new YahooStockData(new HttpClient(http), clock);
        var q = await y.GetQuoteAsync("ENI.MI", default);
        Assert.Equal(new Quote("ENI.MI", 14.502m, 14.502m, 14.502m, new DateTimeOffset(2026, 11, 27, 13, 45, 0, TimeSpan.Zero)), q);
        Assert.Equal("https://query1.finance.yahoo.com/v8/finance/chart/ENI.MI?range=5d&interval=1d", http.Requests[0].RequestUri!.ToString());
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(q, await y.GetQuoteAsync("ENI.MI", default));
        Assert.Single(http.Requests);                                                            // cached inside 60 s
        var candles = await y.GetDailyAsync("ENI.MI", new DateOnly(2026, 11, 1), default);
        Assert.Equal("https://query1.finance.yahoo.com/v8/finance/chart/ENI.MI?range=1mo&interval=1d", http.Requests[1].RequestUri!.ToString());
        Assert.Equal(2, candles.Count);                                                          // all-null row skipped
        Assert.Equal(new Candle(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero), 14.1m, 14.4m, 14.0m, 14.3m, 1000m), candles[0]);
        http.Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(await y.GetQuoteAsync("ENI.MI", default));
        Assert.Contains("500", y.LastError("ENI.MI"));
        http.Respond = _ => throw new HttpRequestException("rete assente");
        Assert.Null(await y.GetQuoteAsync("ISP.MI", default));
        Assert.Contains("rete assente", y.LastError("ISP.MI"));
    }

    [Fact] public async Task Yahoo_BadRows_DroppedAndGarbageNeverThrows()
    {
        var bad = Fixture.Text("yahoo_chart_eni.json").Replace("\"open\":[14.1,14.3,null]", "\"open\":[14.1,0,null]");   // second row: non-positive open
        var clock = new FakeClock(T0); var http = new FakeHttpHandler(_ => FakeHttpHandler.Text(bad));
        var y = new YahooStockData(new HttpClient(http), clock);
        var c = await y.GetDailyAsync("ENI.MI", new DateOnly(2026, 11, 1), default);
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero), Assert.Single(c).Time);
        http.Respond = _ => FakeHttpHandler.Text("<html>not json</html>");
        Assert.Null(await y.GetQuoteAsync("AAA", default)); Assert.NotNull(y.LastError("AAA"));
        http.Respond = _ => FakeHttpHandler.Text("{\"chart\":{\"result\":null,\"error\":null}}");
        Assert.Empty(await y.GetDailyAsync("BBB", new DateOnly(2026, 11, 1), default)); Assert.Equal("nessun dato", y.LastError("BBB"));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        http.Respond = _ => throw new OperationCanceledException(cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => y.GetQuoteAsync("CCC", cts.Token));
    }

    [Fact] public async Task MissingOrNegativeVolume_KeepsTheRowWithVolumeZero()
    {
        var json = Fixture.Text("yahoo_chart_eni.json").Replace("\"volume\":[1000,2000,null]", "\"volume\":[null,-5,null]");
        var y = new YahooStockData(new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Text(json))), new FakeClock(T0));
        var c = await y.GetDailyAsync("ENI.MI", new DateOnly(2026, 11, 1), default);
        Assert.Equal(new[] { 0m, 0m }, c.Select(x => x.Volume));
        var csv = "Date,Open,High,Low,Close\n2026-11-26,233.0,235.0,232.1,234.4\n2026-11-27,1,2,1,2,-7\n";   // 5 columns, then negative volume
        var s = new StooqData(new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Text(csv))));
        var d = await s.GetDailyAsync("AAPL", new DateOnly(2026, 11, 1), default);
        Assert.Equal(new[] { 0m, 0m }, d.Select(x => x.Volume));
    }

    [Fact] public async Task Stooq_CsvWithSymbolMap_HistoryOnly_FallbackWhenYahooEmpty()
    {
        var http = Serve("stooq_aapl.csv");
        var s = new StooqData(new HttpClient(http), new Dictionary<string, string> { ["ENI.MI"] = "eni.it" });
        var c = await s.GetDailyAsync("AAPL", new DateOnly(2026, 11, 26), default);
        Assert.Equal("https://stooq.com/q/d/l/?s=aapl.us&i=d", http.Requests[0].RequestUri!.ToString());
        Assert.Equal(new Candle(new DateTimeOffset(2026, 11, 26, 0, 0, 0, TimeSpan.Zero), 233.0m, 235.0m, 232.1m, 234.4m, 38_000_000m), Assert.Single(c));
        await s.GetDailyAsync("ENI.MI", new DateOnly(2026, 11, 1), default);
        Assert.Equal("https://stooq.com/q/d/l/?s=eni.it&i=d", http.Requests[1].RequestUri!.ToString());
        Assert.Empty(await s.GetDailyAsync("ISP.MI", new DateOnly(2026, 11, 1), default));        // unmapped non-US: no guess
        Assert.Null(await s.GetQuoteAsync("AAPL", default));
        Assert.Equal(2, http.Requests.Count);
        var yahooDown = new YahooStockData(new HttpClient(new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))), new FakeClock(T0));
        Assert.Equal(2, (await new FallbackStockData(yahooDown, s).GetDailyAsync("AAPL", new DateOnly(2026, 11, 1), default)).Count);
    }

    [Theory] [InlineData("\r\n")] [InlineData("\n")] [InlineData("\r")]
    public async Task Stooq_ParserIgnoresLineEndings_SkipsMalformedAndNoData(string eol)
    {
        var csv = string.Join(eol, "Date,Open,High,Low,Close,Volume", "", "2026-11-25,231.1,233.5,230.2,232.9,41000000", "garbage,1,2",
            "2026-11-24,0,1,1,1,5", "2026-11-26, 233.0 ,235.0,232.1,234.4,38000000") + eol;
        var s = new StooqData(new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Text(csv))));
        var c = await s.GetDailyAsync("AAPL", new DateOnly(2026, 11, 1), default);
        Assert.Equal(2, c.Count); Assert.Equal(234.4m, c[1].Close);
        var none = new StooqData(new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Text("No data" + eol))));
        Assert.Empty(await none.GetDailyAsync("AAPL", new DateOnly(2026, 11, 1), default));
        var crlf = new StooqData(new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Text(Crlf(Fixture.Text("stooq_aapl.csv"))))));
        Assert.Equal(2, (await crlf.GetDailyAsync("AAPL", new DateOnly(2026, 11, 1), default)).Count);
    }

    [Fact] public async Task Ecb_PreviousBusinessDay_CachedInDb_DailyRefresh()
    {
        using var dir = new TempDir(); var db = new Db(dir.File("bm.db")); db.Migrate();
        var http = Serve("ecb_hist_90d.xml");
        var fx = new EcbFx(new HttpClient(http), new FxRepository(db), new FakeClock(new DateTimeOffset(2026, 11, 30, 16, 30, 0, TimeSpan.Zero)));
        Assert.Equal(1m, await fx.EurPerUnitAsync("EUR", new DateOnly(2026, 11, 29), default));
        Assert.Equal(0.9523809524m, await fx.EurPerUnitAsync("USD", new DateOnly(2026, 11, 29), default));   // Sunday → Friday 1,0500
        Assert.Equal(0.9604302728m, await fx.EurPerUnitAsync("usd", new DateOnly(2026, 11, 26), default));
        Assert.Equal("https://www.ecb.europa.eu/stats/eurofxref/eurofxref-hist-90d.xml", Assert.Single(http.Requests).RequestUri!.ToString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => fx.EurPerUnitAsync("JPY", new DateOnly(2026, 11, 27), default));
        Assert.Single(http.Requests);                                                            // no second download within the hour
        http.Respond = _ => FakeHttpHandler.Text(Fixture.Text("ecb_daily.xml"));
        Assert.True(await fx.RefreshAsync(default));
        Assert.Equal("https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml", http.Requests[1].RequestUri!.ToString());
        Assert.Equal(0.9433962264m, await fx.EurPerUnitAsync("USD", new DateOnly(2026, 11, 30), default));
        http.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Assert.False(await fx.RefreshAsync(default));
    }

    [Fact] public async Task Ecb_CrlfXml_AndDownloadFailure_StillThrowsInvalidOperation()
    {
        using var dir = new TempDir(); var db = new Db(dir.File("bm.db")); db.Migrate();
        var http = new FakeHttpHandler(_ => FakeHttpHandler.Text(Crlf(Fixture.Text("ecb_hist_90d.xml"))));
        var fx = new EcbFx(new HttpClient(http), new FxRepository(db), new FakeClock(new DateTimeOffset(2026, 11, 30, 16, 30, 0, TimeSpan.Zero)));
        Assert.Equal(0.9523809524m, await fx.EurPerUnitAsync("USD", new DateOnly(2026, 11, 27), default));
        using var dir2 = new TempDir(); var db2 = new Db(dir2.File("bm.db")); db2.Migrate();
        var down = new EcbFx(new HttpClient(new FakeHttpHandler(_ => throw new HttpRequestException("rete assente"))), new FxRepository(db2), new FakeClock(T0));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => down.EurPerUnitAsync("USD", new DateOnly(2026, 11, 27), default));
        Assert.Contains("Cambio BCE non disponibile per USD", ex.Message);
    }

    [Fact] public async Task FearGreed_ItalianLabel_NullOnError()
    {
        var http = Serve("fng.json");
        Assert.Equal(new FearGreedReading(22, "Paura estrema", new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero)), await new FearGreedClient(new HttpClient(http)).GetAsync(default));
        Assert.Equal("https://api.alternative.me/fng/?limit=1", http.Requests[0].RequestUri!.ToString());
        http.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Assert.Null(await new FearGreedClient(new HttpClient(http)).GetAsync(default));
        http.Respond = _ => throw new HttpRequestException("rete assente");
        Assert.Null(await new FearGreedClient(new HttpClient(http)).GetAsync(default));
        http.Respond = _ => FakeHttpHandler.Text("{}");
        Assert.Null(await new FearGreedClient(new HttpClient(http)).GetAsync(default));
    }
}
