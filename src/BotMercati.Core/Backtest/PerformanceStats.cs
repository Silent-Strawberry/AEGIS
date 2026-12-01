using BotMercati.Core.Model;
using BotMercati.Core.Risk;
using BotMercati.Core.Strategies;
using BotMercati.Core.Tax;

namespace BotMercati.Core.Backtest;

/// <param name="StockWholeShares">Final review M4: stocks trade whole shares only (the engine's backtests set it).</param>
/// <param name="StockFeeMinEur">Final review M4: a stock order's fee is max(rate × notional, this).</param>
public sealed record BacktestConfig(IReadOnlyList<Instrument> Instruments, IReadOnlyDictionary<string, IReadOnlyList<Candle>> Daily, StrategyConfig Strategy, decimal InitialCapitalEur, decimal FeeRate, decimal SlippageRate, bool ApplyTaxes, TaxRegime Regime, RiskLimits Limits, double InSampleFraction = 1.0,
    bool StockWholeShares = false, decimal StockFeeMinEur = 0m);
public sealed record BacktestTrade(DateTimeOffset Time, string Symbol, OrderSide Side, decimal Quantity, decimal Price, decimal Fee, decimal TaxEur, string Reason);
public sealed record EquityPoint(DateTimeOffset Time, decimal Equity, decimal BuyAndHold);
public sealed record PerformanceStats(double Cagr, double MaxDrawdown, double Sharpe, double WinRate, double Exposure, int TradeCount, decimal FinalEquity);
public sealed record BacktestResult(IReadOnlyList<EquityPoint> Equity, IReadOnlyList<BacktestTrade> Trades, PerformanceStats Stats, PerformanceStats BuyAndHoldStats, decimal TaxesPaidEur, PerformanceStats? OutOfSample, IReadOnlyList<string> Warnings);

public static class Performance
{
    /// <summary>
    /// Statistiche di una curva del capitale. Ratios are fractions; MaxDrawdown is &lt;= 0; Sharpe is annualized with √252.
    /// <paramref name="priorTrades"/> (ruling C03) only seed the positions of the WinRate walk; they are never counted.
    /// </summary>
    public static PerformanceStats Compute(IReadOnlyList<(DateTimeOffset Time, decimal Equity)> curve, IReadOnlyList<BacktestTrade> trades, double exposure,
        IReadOnlyList<BacktestTrade>? priorTrades = null)
    {
        if (curve.Count == 0) return new PerformanceStats(0, 0, 0, 0, 0, 0, 0m);
        var (firstTime, first) = curve[0];
        var (lastTime, last) = curve[^1];

        var days = (lastTime - firstTime).TotalDays;
        var cagr = 0.0;
        if (days > 0 && first > 0)
        {
            var ratio = (double)(last / first);
            cagr = ratio <= 0 ? -1.0 : Math.Pow(ratio, 365.25 / days) - 1;
        }

        var runningMax = first;
        var maxDd = 0m;
        foreach (var (_, e) in curve)
        {
            if (e > runningMax) runningMax = e;
            if (runningMax > 0 && e / runningMax - 1 < maxDd) maxDd = e / runningMax - 1;
        }

        var returns = new List<double>();
        for (var i = 1; i < curve.Count; i++)
            if (curve[i - 1].Equity > 0) returns.Add((double)(curve[i].Equity / curve[i - 1].Equity - 1));
        var sharpe = 0.0;
        if (returns.Count >= 2)
        {
            var mean = returns.Average();
            var sd = Math.Sqrt(returns.Sum(r => (r - mean) * (r - mean)) / (returns.Count - 1));
            if (sd > 0) sharpe = mean / sd * Math.Sqrt(252);
        }

        return new PerformanceStats(cagr, (double)maxDd, sharpe, WinRate(trades, priorTrades), exposure, trades.Count, last);
    }

    static double WinRate(IReadOnlyList<BacktestTrade> trades, IReadOnlyList<BacktestTrade>? priorTrades)
    {
        var held = new Dictionary<string, (decimal Qty, decimal Cost)>();
        foreach (var t in priorTrades ?? Array.Empty<BacktestTrade>()) Walk(held, t);
        int wins = 0, sells = 0;
        foreach (var t in trades)
            if (Walk(held, t) is { } win)
            {
                sells++;
                if (win) wins++;
            }
        return sells == 0 ? 0.0 : (double)wins / sells;
    }

    /// <summary>
    /// Applies one trade to the per-symbol quantity and cost (buy notional plus buy fee); returns whether a closed trip won,
    /// or null when the trade is not a closed trip. Ruling P11: quantity and cost never go below 0 and a sell with nothing
    /// tracked is not a closed trip.
    /// </summary>
    static bool? Walk(Dictionary<string, (decimal Qty, decimal Cost)> held, BacktestTrade t)
    {
        var (qty, cost) = held.GetValueOrDefault(t.Symbol);
        if (t.Side == OrderSide.Buy)
        {
            held[t.Symbol] = (qty + t.Quantity, cost + t.Price * t.Quantity + t.Fee);
            return null;
        }
        if (qty <= 0) return null;
        var avgCost = cost / qty;
        var win = t.Price * t.Quantity - t.Fee - avgCost * t.Quantity > 0;
        var sold = Math.Min(t.Quantity, qty);
        held[t.Symbol] = sold == qty ? (0m, 0m) : (qty - sold, Math.Max(0m, cost - cost * sold / qty));
        return win;
    }
}
