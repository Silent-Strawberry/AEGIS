using BotMercati.Core.Time;
using BotMercati.Engine.Exchange;
using Cx = ccxt;

namespace BotMercati.Tests.Engine;

// ruling P24: without BOTMERCATI_LIVE_TESTS=1 the test is reported as skipped and never touches the network
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute() { if (Environment.GetEnvironmentVariable("BOTMERCATI_LIVE_TESTS") != "1") Skip = "Test manuale su dati pubblici Bitvavo: imposta BOTMERCATI_LIVE_TESTS=1"; }
}

public class BitvavoPublicSmokeTests
{
    [LiveFact] public async Task BitvavoPublic_BtcEur()
    {
        var k = new CcxtExchangeAdapter("bitvavo", null, null, new SystemClock());
        var q = await k.GetQuoteAsync("BTC/EUR", default);
        Assert.True(q.Bid > 0 && q.Ask >= q.Bid);
        var rules = await k.GetMarketRulesAsync("BTC/EUR", default);
        Assert.InRange(rules.AmountDecimals, 4, 10); Assert.True(rules.MinAmount > 0);
        Assert.True((await k.GetDailyCandlesAsync("BTC/EUR", DateTimeOffset.UtcNow.AddDays(-400), default)).Count >= 300);
        Assert.InRange(await k.GetServerTimeMsAsync(default) - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), -5000, 5000);
        Assert.Equal(new ExchangeCapabilities(true, true, true, 1440, true), await k.GetCapabilitiesAsync(default));
    }
}
