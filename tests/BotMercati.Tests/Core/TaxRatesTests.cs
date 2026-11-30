using BotMercati.Core.Model;
using BotMercati.Core.Tax;

namespace BotMercati.Tests.Core;

public class TaxRatesTests
{
    [Fact]
    public void Rates_Shares_Baskets_Fees_Duties()
    {
        var d = new DateOnly(2026, 6, 1);
        Assert.Equal(0.26m, TaxRates.RateFor(TaxCategory.Financial, d));
        Assert.Equal(0.26m, TaxRates.RateFor(TaxCategory.Fund, d));
        Assert.Equal(0.26m, TaxRates.RateFor(TaxCategory.EmtEuro, d));
        Assert.Equal(0.125m, TaxRates.RateFor(TaxCategory.GovBond, d));
        Assert.Equal(0.26m, TaxRates.RateFor(TaxCategory.Crypto, new DateOnly(2025, 12, 31)));
        Assert.Equal(0.33m, TaxRates.RateFor(TaxCategory.Crypto, new DateOnly(2026, 1, 1)));
        Assert.Equal(0.4808m, TaxRates.TaxableShare(TaxCategory.GovBond));
        Assert.Equal(1m, TaxRates.TaxableShare(TaxCategory.Financial));
        Assert.Equal(Basket.Financial, TaxRates.BasketFor(TaxCategory.GovBond));
        Assert.Null(TaxRates.BasketFor(TaxCategory.Fund));
        Assert.Equal(Basket.Crypto, TaxRates.BasketFor(TaxCategory.EmtEuro));
        Assert.True(TaxRates.FeesDeductible(TaxCategory.Fund));
        Assert.False(TaxRates.FeesDeductible(TaxCategory.Crypto));
        Assert.Equal(0.002m, TaxRates.AnnualStampDuty(MarketKind.Stock));
        Assert.Equal(0.002m, TaxRates.AnnualStampDuty(MarketKind.Crypto));
    }
}
