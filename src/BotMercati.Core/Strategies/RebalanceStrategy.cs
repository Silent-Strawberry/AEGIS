using System.Globalization;
using BotMercati.Core.Model;

namespace BotMercati.Core.Strategies;

public sealed class RebalanceStrategy : IStrategy
{
    private static readonly CultureInfo It = CultureInfo.GetCultureInfo("it-IT");
    private readonly RebalanceParams _p;

    public RebalanceStrategy(RebalanceParams p)
    {
        _p = p;
        ParamsHash = ParamsHasher.Sha256Hex(new
        {
            TargetWeights = new SortedDictionary<string, decimal>(p.TargetWeights.ToDictionary(x => x.Key, x => x.Value), StringComparer.Ordinal),
            p.AbsoluteBand,
            p.RelativeBand,
        });
    }

    public string Id => "rebalance";
    public string ParamsHash { get; }

    public Signal Evaluate(MarketSnapshot snapshot, PositionState? position, PortfolioContext portfolio)
    {
        var sym = snapshot.Instrument.Symbol;
        Signal None(string reason) => new(SignalAction.None, sym, 0m, 0m, OrderPurpose.Rebalance, reason);

        var total = portfolio.CashEur + portfolio.PositionValuesEur.Values.Sum();
        if (!_p.TargetWeights.TryGetValue(sym, out var target) || total <= 0) return None("simbolo senza obiettivo di ribilanciamento");

        var v = portfolio.PositionValuesEur.GetValueOrDefault(sym);
        var w = v / total;
        var band = Math.Min(_p.AbsoluteBand, _p.RelativeBand * target);
        if (Math.Abs(w - target) <= band) return None("pesi entro la banda di ribilanciamento");

        var reason = string.Create(It, $"ribilanciamento: peso {w * 100:0.0}% contro obiettivo {target * 100:0.0}%");
        if (w > target)
            return new Signal(SignalAction.Sell, sym, (v - target * total) / v, 0m, OrderPurpose.Rebalance, reason);

        var amount = Math.Min(target * total - v, portfolio.CashEur);
        if (amount <= 0) return None("liquidità insufficiente per il ribilanciamento");
        return new Signal(SignalAction.Buy, sym, 0m, amount, OrderPurpose.Rebalance, reason);
    }
}
