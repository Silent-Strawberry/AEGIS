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

    // final review F17: the real Bitvavo precision, public data only (still skipped unless BOTMERCATI_LIVE_TESTS=1)
    [LiveFact] public async Task BitvavoPublic_PriceAndAmountPrecision()
    {
        var k = new CcxtExchangeAdapter("bitvavo", null, null, new SystemClock());
        var markets = await CcxtExchangeAdapter.CreateClient("bitvavo", null).LoadMarkets();
        foreach (var symbol in new[] { "BTC/EUR", "ETH/EUR" })
        {
            var rules = await k.GetMarketRulesAsync(symbol, default);
            var tick = markets[symbol].precision?.price;
            Console.WriteLine($"{symbol}: decimali quantità {rules.AmountDecimals}, decimali prezzo {rules.PriceDecimals}, passo prezzo {tick}, minimo {rules.MinAmount}, controvalore minimo {rules.MinCostEur} €");
            Assert.InRange(rules.PriceDecimals, 0, 8);
            Assert.InRange(rules.AmountDecimals, 0, 8);
            Assert.True(tick is null or <= 1.0, $"{symbol}: passo di prezzo {tick} oltre 1, arrotondato a 0 decimali");
        }
    }
}
