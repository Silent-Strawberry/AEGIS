using BotMercati.Core.Calendar;
using BotMercati.Core.Model;

namespace BotMercati.Core.Tax;

public sealed record TaxSummary(int Year, decimal TaxEur, decimal SetAsideEur, IReadOnlyList<CarriedLoss> Losses,
    IReadOnlyList<CarriedLoss> ExpiringThisYear, decimal StampDutyEstimateEur, decimal CryptoIcEstimateEur,
    DateOnly LastMilanTradeDate, DateOnly LastNyseTradeDate);

public static class TaxSummaryBuilder
{
    static decimal Round(decimal x) => Math.Round(x, 2, MidpointRounding.AwayFromZero);

    public static TaxSummary Build(int year, IEnumerable<TaxLedger> ledgers, decimal stockValueEur, decimal cryptoValueEur)
    {
        var list = ledgers.ToList();
        return new TaxSummary(
            year,
            list.Sum(l => l.TaxForYear(year)),
            list.Where(l => l.Regime == TaxRegime.Dichiarativo).Sum(l => l.TaxForYear(year)),
            list.SelectMany(l => l.Losses).Where(l => l.LastUsableYear >= year).ToList(),
            list.SelectMany(l => l.ExpiringAtEndOf(year)).ToList(),
            Round(stockValueEur * TaxRates.AnnualStampDuty(MarketKind.Stock)),
            Round(cryptoValueEur * TaxRates.AnnualStampDuty(MarketKind.Crypto)),
            MarketCalendar.LastTradeDateSettlingInYear(Venue.BorsaItaliana, year),
            MarketCalendar.LastTradeDateSettlingInYear(Venue.Nyse, year));
    }
}
