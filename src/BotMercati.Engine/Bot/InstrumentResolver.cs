using BotMercati.Core.Model;
using BotMercati.Engine.Market;

namespace BotMercati.Engine.Bot;

/// <summary>"X/EUR" → crypto; anything else → stock (".MI" Borsa Italiana in EUR, otherwise NYSE in USD).</summary>
public static class InstrumentResolver
{
    public static Instrument For(string symbol)
    {
        var s = symbol.ToUpperInvariant();
        var slash = s.IndexOf('/');
        if (slash >= 0) return new Instrument(s, MarketKind.Crypto, Venue.Crypto, s[(slash + 1)..], TaxCategory.Crypto, s[..slash]);
        var name = s.EndsWith(".MI", StringComparison.Ordinal) ? s[..^3] : s;
        return new Instrument(s, MarketKind.Stock, StockSymbols.VenueFor(s), StockSymbols.CurrencyFor(s), TaxCategory.Financial, name);
    }
}
