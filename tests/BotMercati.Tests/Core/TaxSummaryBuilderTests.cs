using BotMercati.Core.Model;
using BotMercati.Core.Tax;

namespace BotMercati.Tests.Core;

public class TaxSummaryBuilderTests
{
    [Fact]
    public void Build_SumsLedgers_SetAsideDichiarativo_DutiesAndYearEndDates()
    {
        var amm = new TaxLedger(TaxRegime.Amministrato);
        amm.Record(new Realization("ENI.MI", TaxCategory.Financial, new DateOnly(2026, 3, 10), 2000m, 1000m, 0m));
        var dich = new TaxLedger(TaxRegime.Dichiarativo, new[] { new CarriedLoss(Basket.Financial, 2022, 200m) });
        dich.Record(new Realization("BTC/EUR", TaxCategory.Crypto, new DateOnly(2026, 4, 10), 2000m, 1000m, 0m));

        var s = TaxSummaryBuilder.Build(2026, new[] { amm, dich }, stockValueEur: 20000m, cryptoValueEur: 10000m);

        Assert.Equal(2026, s.Year);
        Assert.Equal(590m, s.TaxEur);
        Assert.Equal(330m, s.SetAsideEur);
        Assert.Equal(40.00m, s.StampDutyEstimateEur);
        Assert.Equal(20.00m, s.CryptoIcEstimateEur);
        Assert.Equal(new CarriedLoss(Basket.Financial, 2022, 200m), Assert.Single(s.ExpiringThisYear));
        Assert.Contains(new CarriedLoss(Basket.Financial, 2022, 200m), s.Losses);
        Assert.Equal(new DateOnly(2026, 12, 29), s.LastMilanTradeDate);
        Assert.Equal(new DateOnly(2026, 12, 30), s.LastNyseTradeDate);
    }
    [Fact]
    public void Build_ExcludesExpiredLosses()
    {
        var l = new TaxLedger(TaxRegime.Amministrato, new[] { new CarriedLoss(Basket.Financial, 2021, 100m) });
        Assert.Empty(TaxSummaryBuilder.Build(2026, new[] { l }, 0m, 0m).Losses);
    }
}
