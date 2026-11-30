using BotMercati.Core.Model;

namespace BotMercati.Core.Tax;

public interface ICostLedger
{
    decimal Quantity { get; }
    void Buy(DateTimeOffset time, decimal quantity, decimal totalCostEur);
    /// <summary>Returns the EUR cost basis of the sold quantity.</summary>
    decimal Sell(DateTimeOffset time, decimal quantity);
}

internal static class LedgerGuard
{
    public const string OversellMessage = "Quantità venduta superiore a quella posseduta";

    public static void CheckBuy(decimal quantity, decimal totalCostEur)
    {
        if (quantity <= 0m) throw new ArgumentOutOfRangeException(nameof(quantity), "La quantità deve essere positiva");
        if (totalCostEur < 0m) throw new ArgumentOutOfRangeException(nameof(totalCostEur), "Il costo non può essere negativo");
    }

    public static void CheckSell(decimal quantity, decimal held)
    {
        if (quantity <= 0m) throw new ArgumentOutOfRangeException(nameof(quantity), "La quantità deve essere positiva");
        if (quantity > held) throw new InvalidOperationException(OversellMessage);
    }
}

public sealed class WeightedAverageLedger : ICostLedger
{
    public decimal Quantity { get; private set; }
    public decimal TotalCost { get; private set; }

    public void Buy(DateTimeOffset time, decimal quantity, decimal totalCostEur)
    {
        LedgerGuard.CheckBuy(quantity, totalCostEur);
        Quantity += quantity;
        TotalCost += totalCostEur;
    }

    public decimal Sell(DateTimeOffset time, decimal quantity)
    {
        LedgerGuard.CheckSell(quantity, Quantity);
        var cost = quantity == Quantity ? TotalCost : TotalCost * quantity / Quantity;
        Quantity -= quantity;
        TotalCost = Quantity == 0m ? 0m : TotalCost - cost;
        return cost;
    }
}

public sealed class LifoLedger : ICostLedger
{
    sealed class Lot(DateTimeOffset time, decimal quantity, decimal cost)
    {
        public DateTimeOffset Time { get; } = time;
        public decimal Quantity { get; set; } = quantity;
        public decimal Cost { get; set; } = cost;
    }

    // ordered by buy time ascending; ties keep insertion order (latest inserted last)
    readonly List<Lot> _lots = new();

    public decimal Quantity => _lots.Sum(l => l.Quantity);

    public void Buy(DateTimeOffset time, decimal quantity, decimal totalCostEur)
    {
        LedgerGuard.CheckBuy(quantity, totalCostEur);
        var i = _lots.Count;
        while (i > 0 && _lots[i - 1].Time > time) i--;
        _lots.Insert(i, new Lot(time, quantity, totalCostEur));
    }

    public decimal Sell(DateTimeOffset time, decimal quantity)
    {
        LedgerGuard.CheckSell(quantity, Quantity);
        var remaining = quantity;
        var cost = 0m;
        for (var i = _lots.Count - 1; i >= 0 && remaining > 0m; i--)
        {
            var lot = _lots[i];
            if (lot.Quantity <= remaining)
            {
                cost += lot.Cost;
                remaining -= lot.Quantity;
                _lots.RemoveAt(i);
            }
            else
            {
                var part = lot.Cost * remaining / lot.Quantity;
                cost += part;
                lot.Cost -= part;
                lot.Quantity -= remaining;
                remaining = 0m;
            }
        }
        return cost;
    }
}

public static class CostLedgerFactory
{
    public static ICostLedger Create(CostMethod method) => method switch
    {
        CostMethod.WeightedAverage => new WeightedAverageLedger(),
        CostMethod.Lifo => new LifoLedger(),
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    public static CostMethod MethodFor(TaxRegime regime, TaxCategory category)
    {
        if (category == TaxCategory.Fund) return CostMethod.WeightedAverage;
        return regime == TaxRegime.Amministrato ? CostMethod.WeightedAverage : CostMethod.Lifo;
    }
}
