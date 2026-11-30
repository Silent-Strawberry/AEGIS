using BotMercati.Core.Model;
using BotMercati.Core.Tax;

namespace BotMercati.Tests.Core;

public class CostLedgerTests
{
    static readonly DateTimeOffset T0 = new(2026, 1, 10, 9, 0, 0, TimeSpan.Zero);
    static DateTimeOffset Y(int year) => new(year, 3, 1, 0, 0, 0, TimeSpan.Zero);
    [Fact]
    public void SpecExample_AverageGain300_LifoLossMinus200()
    {
        var avg = new WeightedAverageLedger(); avg.Buy(T0, 100m, 1000m); avg.Buy(T0.AddDays(1), 100m, 2000m);
        var lifo = new LifoLedger(); lifo.Buy(T0, 100m, 1000m); lifo.Buy(T0.AddDays(1), 100m, 2000m);
        var avgCost = avg.Sell(T0.AddDays(2), 100m);
        var lifoCost = lifo.Sell(T0.AddDays(2), 100m);
        Assert.Equal(1500m, avgCost); Assert.Equal(300m, 100m * 18m - avgCost);
        Assert.Equal(2000m, lifoCost); Assert.Equal(-200m, 100m * 18m - lifoCost);
        Assert.Equal(100m, avg.Quantity);
        Assert.Equal(1500m, avg.Sell(T0.AddDays(3), 100m)); Assert.Equal(0m, avg.Quantity);
        Assert.Equal(1000m, lifo.Sell(T0.AddDays(3), 100m));
    }
    [Fact]
    public void Crypto_LifoGain10000_AverageGain30000()
    {
        var lifo = new LifoLedger(); lifo.Buy(Y(2021), 1m, 20000m); lifo.Buy(Y(2025), 1m, 60000m);
        var avg = new WeightedAverageLedger(); avg.Buy(Y(2021), 1m, 20000m); avg.Buy(Y(2025), 1m, 60000m);
        Assert.Equal(10000m, 70000m - lifo.Sell(Y(2026), 1m));
        Assert.Equal(30000m, 70000m - avg.Sell(Y(2026), 1m));
    }
    [Fact]
    public void Lifo_PartialLots_OrderedByBuyTime()
    {
        var l = new LifoLedger(); l.Buy(T0, 10m, 10m); l.Buy(T0.AddDays(1), 5m, 10m);
        Assert.Equal(13m, l.Sell(T0.AddDays(2), 8m));
        Assert.Equal(7m, l.Quantity);
        var o = new LifoLedger(); o.Buy(Y(2025), 1m, 60000m); o.Buy(Y(2021), 1m, 20000m);   // recorded out of order
        Assert.Equal(60000m, o.Sell(Y(2026), 1m));
    }
    [Fact]
    public void SellingMoreThanHeld_Throws_StateUnchanged()
    {
        foreach (var l in new ICostLedger[] { new WeightedAverageLedger(), new LifoLedger() })
        {
            l.Buy(T0, 1m, 100m);
            Assert.Throws<InvalidOperationException>(() => l.Sell(T0.AddDays(1), 1.5m));
            Assert.Equal(1m, l.Quantity);
            Assert.Throws<ArgumentOutOfRangeException>(() => l.Sell(T0.AddDays(1), 0m));
        }
    }
    [Fact]
    public void Factory_MethodForRegimeAndCategory()
    {
        Assert.Equal(CostMethod.WeightedAverage, CostLedgerFactory.MethodFor(TaxRegime.Amministrato, TaxCategory.Financial));
        Assert.Equal(CostMethod.Lifo, CostLedgerFactory.MethodFor(TaxRegime.Dichiarativo, TaxCategory.Crypto));
        Assert.Equal(CostMethod.Lifo, CostLedgerFactory.MethodFor(TaxRegime.Dichiarativo, TaxCategory.Financial));
        Assert.Equal(CostMethod.WeightedAverage, CostLedgerFactory.MethodFor(TaxRegime.Dichiarativo, TaxCategory.Fund));
        Assert.IsType<LifoLedger>(CostLedgerFactory.Create(CostMethod.Lifo));
        Assert.IsType<WeightedAverageLedger>(CostLedgerFactory.Create(CostMethod.WeightedAverage));
    }
}
