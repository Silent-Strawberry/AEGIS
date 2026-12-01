using System.Globalization;
using BotMercati.Core.Model;
using BotMercati.Core.Tax;

namespace BotMercati.Tests.Core;

public class TaxLedgerTests
{
    static Realization R(TaxCategory c, string date, decimal proceeds, decimal cost, decimal fees = 0m) =>
        new("X", c, DateOnly.Parse(date, CultureInfo.InvariantCulture), proceeds, cost, fees);
    static TaxLedger Amm(params CarriedLoss[] l) => new(TaxRegime.Amministrato, l);
    static TaxLedger Dich(params CarriedLoss[] l) => new(TaxRegime.Dichiarativo, l);
    [Fact]
    public void Fund_GainTaxed26WithoutLosses_LossGoesToFinancialBasket()
    {
        var l = Amm(new CarriedLoss(Basket.Financial, 2025, 1000m));
        var g = l.Record(R(TaxCategory.Fund, "2026-03-10", 2000m, 1000m));
        Assert.Equal(1000m, g.GainEur); Assert.Equal(1000m, g.TaxableEur); Assert.Equal(260m, g.TaxEur); Assert.Equal(0m, g.LossUsedEur);
        Assert.Equal(1000m, Assert.Single(l.Losses).RemainingEur);
        Assert.Equal(500m, l.Record(R(TaxCategory.Fund, "2026-03-11", 1000m, 1500m)).LossAddedEur);
        Assert.Contains(new CarriedLoss(Basket.Financial, 2026, 500m), l.Losses);
    }
    [Fact]
    public void GovBond_Gain1000_Taxable480_80_Tax125_Loss1000_Adds480_80()
    {
        var l = Amm();
        var g = l.Record(R(TaxCategory.GovBond, "2026-03-10", 11000m, 10000m));
        Assert.Equal(1000m, g.GainEur); Assert.Equal(480.80m, g.TaxableEur); Assert.Equal(125.00m, g.TaxEur);
        Assert.Equal(480.80m, l.Record(R(TaxCategory.GovBond, "2026-03-11", 9000m, 10000m)).LossAddedEur);
        Assert.Equal(480.80m, Assert.Single(l.Losses).RemainingEur);
    }
    [Fact]
    public void Fees_IgnoredForCrypto_ReduceFinancialGain()
    {
        var c = Dich().Record(R(TaxCategory.Crypto, "2026-05-04", 1000m, 500m, 10m));
        Assert.Equal(500m, c.GainEur); Assert.Equal(165.00m, c.TaxEur);
        var f = Amm().Record(R(TaxCategory.Financial, "2026-05-04", 1000m, 500m, 10m));
        Assert.Equal(490m, f.GainEur); Assert.Equal(127.40m, f.TaxEur);
    }
    [Fact]
    public void Crypto_26In2025_33In2026_EmtEuro26()
    {
        var l = Dich();
        Assert.Equal(260m, l.Record(R(TaxCategory.Crypto, "2025-12-31", 2000m, 1000m)).TaxEur);
        Assert.Equal(330m, l.Record(R(TaxCategory.Crypto, "2026-01-01", 2000m, 1000m)).TaxEur);
        Assert.Equal(260m, l.Record(R(TaxCategory.EmtEuro, "2026-06-01", 2000m, 1000m)).TaxEur);
        Assert.Equal(260m, l.TaxForYear(2025)); Assert.Equal(590m, l.TaxForYear(2026));
    }
    [Fact]
    public void Amministrato_Chronological_LossOffsetsOnlyLaterGains()
    {
        var gainFirst = Amm();
        Assert.Equal(780m, gainFirst.Record(R(TaxCategory.Financial, "2026-03-10", 13000m, 10000m)).TaxEur);
        var loss = gainFirst.Record(R(TaxCategory.Financial, "2026-11-10", 7000m, 10000m));
        Assert.Equal(0m, loss.TaxEur); Assert.Equal(3000m, loss.LossAddedEur);
        Assert.Equal(780m, gainFirst.TaxForYear(2026));
        Assert.Equal(new CarriedLoss(Basket.Financial, 2026, 3000m), Assert.Single(gainFirst.Losses));

        var lossFirst = Amm();
        lossFirst.Record(R(TaxCategory.Financial, "2026-03-10", 7000m, 10000m));
        var g = lossFirst.Record(R(TaxCategory.Financial, "2026-11-10", 13000m, 10000m));
        Assert.Equal(3000m, g.LossUsedEur); Assert.Equal(0m, g.TaxEur);
        Assert.Equal(0m, lossFirst.TaxForYear(2026)); Assert.Empty(lossFirst.Losses);
    }
    [Fact]
    public void Dichiarativo_AnnualNetting_SameYear_TaxZero()
    {
        var l = Dich();
        Assert.Equal(780m, l.Record(R(TaxCategory.Financial, "2026-03-10", 13000m, 10000m)).TaxEur);
        Assert.Equal(-780m, l.Record(R(TaxCategory.Financial, "2026-11-10", 7000m, 10000m)).TaxEur);
        Assert.Equal(0m, l.TaxForYear(2026)); Assert.Empty(l.Losses);
    }
    [Theory]
    [InlineData(TaxRegime.Amministrato)] [InlineData(TaxRegime.Dichiarativo)]
    public void Losses_UsableThroughYearPlus4_ThenDropped(TaxRegime regime)
    {
        var expired = new TaxLedger(regime, new[] { new CarriedLoss(Basket.Financial, 2021, 1000m) });
        expired.Record(R(TaxCategory.Financial, "2026-02-02", 2000m, 1000m));
        Assert.Equal(260m, expired.TaxForYear(2026)); Assert.Empty(expired.Losses);
        var valid = new TaxLedger(regime, new[] { new CarriedLoss(Basket.Financial, 2022, 1000m) });
        valid.Record(R(TaxCategory.Financial, "2026-02-02", 2000m, 1000m));
        Assert.Equal(0m, valid.TaxForYear(2026)); Assert.Empty(valid.Losses);
    }
    [Fact]
    public void OldestLossesUsedFirst()
    {
        var l = Amm(new CarriedLoss(Basket.Financial, 2025, 500m), new CarriedLoss(Basket.Financial, 2023, 500m));
        var o = l.Record(R(TaxCategory.Financial, "2026-02-02", 1600m, 1000m));
        Assert.Equal(600m, o.LossUsedEur); Assert.Equal(0m, o.TaxEur);
        Assert.Equal(new CarriedLoss(Basket.Financial, 2025, 400m), Assert.Single(l.Losses));
    }
    [Fact]
    public void CryptoLossesBefore2023_Rejected()
    {
        Assert.Throws<ArgumentException>(() => Dich(new CarriedLoss(Basket.Crypto, 2022, 100m)));
        Assert.Single(Dich(new CarriedLoss(Basket.Financial, 2022, 100m)).Losses);
        var l = Dich();
        Assert.Equal(0m, l.Record(R(TaxCategory.Crypto, "2022-06-01", 500m, 1000m)).LossAddedEur);
        Assert.Empty(l.Losses);
    }
    [Theory]
    [InlineData(TaxRegime.Amministrato)] [InlineData(TaxRegime.Dichiarativo)]
    public void Baskets_NeverOffsetEachOther(TaxRegime regime)
    {
        var a = new TaxLedger(regime, new[] { new CarriedLoss(Basket.Financial, 2024, 1000m) });
        a.Record(R(TaxCategory.Crypto, "2026-03-10", 2000m, 1000m));
        Assert.Equal(330m, a.TaxForYear(2026));
        var b = new TaxLedger(regime, new[] { new CarriedLoss(Basket.Crypto, 2024, 1000m) });
        b.Record(R(TaxCategory.Financial, "2026-03-10", 2000m, 1000m));
        Assert.Equal(260m, b.TaxForYear(2026));
    }
    [Fact]
    public void ExpiringAtEndOf_AndChronologicalOrder()
    {
        var l = Amm(new CarriedLoss(Basket.Financial, 2022, 500m), new CarriedLoss(Basket.Crypto, 2024, 300m));
        Assert.Equal(new CarriedLoss(Basket.Financial, 2022, 500m), Assert.Single(l.ExpiringAtEndOf(2026)));
        Assert.Equal(new CarriedLoss(Basket.Crypto, 2024, 300m), Assert.Single(l.ExpiringAtEndOf(2028)));
        l.Record(R(TaxCategory.Crypto, "2026-05-04", 1100m, 1000m));
        Assert.Throws<ArgumentException>(() => l.Record(R(TaxCategory.Crypto, "2026-04-01", 1100m, 1000m)));
    }

    [Fact] public void Errors_AreInItalian()                                                                 // final review M5
    {
        Assert.StartsWith("Le minusvalenze residue non possono essere negative",
            Assert.Throws<ArgumentException>(() => Amm(new CarriedLoss(Basket.Crypto, 2024, -1m))).Message);
        Assert.StartsWith("Le minusvalenze crypto prima del 2023 non sono riportabili",
            Assert.Throws<ArgumentException>(() => Dich(new CarriedLoss(Basket.Crypto, 2022, 100m))).Message);
        var l = Amm();
        l.Record(R(TaxCategory.Crypto, "2026-05-01", 1100m, 1000m));
        Assert.StartsWith("Le realizzazioni vanno registrate in ordine di data",
            Assert.Throws<ArgumentException>(() => l.Record(R(TaxCategory.Crypto, "2026-04-01", 1100m, 1000m))).Message);
    }
}
