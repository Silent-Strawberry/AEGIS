using BotMercati.Core.Model;

namespace BotMercati.Core.Tax;

public enum TaxRegime { Amministrato, Dichiarativo }
public enum CostMethod { WeightedAverage, Lifo }
public enum Basket { Financial, Crypto }

public static class TaxRates
{
    /// <summary>Older Crypto-basket losses are rejected / not carried.</summary>
    public const int FirstCryptoLossYear = 2023;

    static readonly DateOnly CryptoRateChange = new(2026, 1, 1);

    // tabella aliquote: aggiornare con le leggi di bilancio
    public static decimal RateFor(TaxCategory category, DateOnly realizationDate) => category switch
    {
        TaxCategory.Financial => 0.26m,
        TaxCategory.Fund => 0.26m,
        TaxCategory.EmtEuro => 0.26m,
        TaxCategory.GovBond => 0.125m, // effective rate on the gross gain: 26% on 48.08%
        TaxCategory.Crypto => realizationDate < CryptoRateChange ? 0.26m : 0.33m,
        _ => throw new ArgumentOutOfRangeException(nameof(category)),
    };

    // tabella aliquote: aggiornare con le leggi di bilancio
    public static decimal TaxableShare(TaxCategory category) => category switch
    {
        TaxCategory.GovBond => 0.4808m,
        _ => 1m,
    };

    // tabella aliquote: aggiornare con le leggi di bilancio
    public static Basket? BasketFor(TaxCategory category) => category switch
    {
        TaxCategory.Financial => Basket.Financial,
        TaxCategory.GovBond => Basket.Financial,
        TaxCategory.Crypto => Basket.Crypto,
        TaxCategory.EmtEuro => Basket.Crypto, // EMT basket uncertain, verify
        TaxCategory.Fund => null,             // fund gains are capital income, no offset
        _ => throw new ArgumentOutOfRangeException(nameof(category)),
    };

    // tabella aliquote: aggiornare con le leggi di bilancio
    public static bool FeesDeductible(TaxCategory category) => category switch
    {
        TaxCategory.Crypto => false,
        TaxCategory.EmtEuro => false,
        _ => true,
    };

    // tabella aliquote: aggiornare con le leggi di bilancio
    public static decimal AnnualStampDuty(MarketKind market) => market switch
    {
        MarketKind.Stock => 0.002m,
        MarketKind.Crypto => 0.002m,
        _ => throw new ArgumentOutOfRangeException(nameof(market)),
    };
}
