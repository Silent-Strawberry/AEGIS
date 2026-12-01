using BotMercati.Core.Model;

namespace BotMercati.Core.Strategies;

public static class ExitRules
{
    static readonly decimal[] DefaultR = { 2m, 3m };

    public static decimal InitialStopDistance(double atr, decimal multiplier)
    {
        if (double.IsNaN(atr) || atr <= 0) throw new ArgumentOutOfRangeException(nameof(atr), atr, "ATR must be a positive number");
        return (decimal)atr * multiplier;
    }

    /// <summary>Final review F1: exits are measured from <see cref="PositionState.ExitReference"/> (an assigned holding's hand-over price) when set.</summary>
    public static decimal Anchor(PositionState position) => position.ExitReference ?? position.AverageEntryPrice;

    public static decimal StopPrice(PositionState position) =>
        Math.Max(Anchor(position), position.HighestPriceSinceEntry) - position.InitialStopDistance;

    public static decimal EmergencyStopPrice(PositionState position, TrendAtrParams p) =>
        Math.Max(Anchor(position), position.HighestPriceSinceEntry) - p.EmergencyStopFactor * position.InitialStopDistance;

    public static Signal Evaluate(PositionState position, Quote quote, double sma200, TrendAtrParams p, string symbol)
    {
        Signal None(string reason) => new(SignalAction.None, symbol, 0m, 0m, OrderPurpose.Entry, reason);
        if (position.Quantity <= 0) return None("nessuna posizione");

        var last = quote.Last;
        if (position.InitialStopDistance > 0)
        {
            var stop = StopPrice(position);
            if (last <= stop)
            {
                var reason = position.HighestPriceSinceEntry <= Anchor(position) ? "stop iniziale" : "trailing stop";
                return new Signal(SignalAction.Sell, symbol, 1m, 0m, OrderPurpose.StopExit, reason, stop);
            }
        }

        var r = p.TakeProfitR ?? DefaultR;
        var k = position.TakeProfitStepsDone;
        var f = p.TakeProfitFraction;
        if (k < r.Length && position.InitialStopDistance > 0 && last >= Anchor(position) + r[k] * position.InitialStopDistance)
        {
            var denom = 1m - k * f;
            var fraction = denom <= 0 ? 1m : f / denom;
            return new Signal(SignalAction.Sell, symbol, fraction, 0m, OrderPurpose.TakeProfit, $"presa di profitto a +{r[k]:0.##}R");
        }

        if (!double.IsNaN(sma200) && (double)last < sma200)
            return new Signal(SignalAction.Sell, symbol, p.BelowSmaSellFraction, 0m, OrderPurpose.Rebalance, "chiusura sotto SMA200");

        return None("nessuna uscita");
    }
}
