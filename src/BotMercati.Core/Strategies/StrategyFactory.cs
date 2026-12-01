using System.Globalization;
using BotMercati.Core.Model;

namespace BotMercati.Core.Strategies;

public static class StrategyFactory
{
    public static IStrategy Create(StrategyConfig cfg, Func<string, DateTimeOffset?>? lastBuyTime = null)
    {
        if (string.Equals(cfg.Kind, "trend", StringComparison.OrdinalIgnoreCase))
        {
            var p = cfg.Trend ?? new TrendAtrParams();
            ValidateTrend(p);
            return new TrendAtrStrategy(p);
        }
        if (string.Equals(cfg.Kind, "pac", StringComparison.OrdinalIgnoreCase))
        {
            var p = cfg.Pac ?? throw Missing(cfg);
            ValidatePac(p);
            return new PacStrategy(p, lastBuyTime ?? (_ => null));
        }
        if (string.Equals(cfg.Kind, "rebalance", StringComparison.OrdinalIgnoreCase))
        {
            var p = cfg.Rebalance ?? throw Missing(cfg);
            ValidateRebalance(p);
            return new RebalanceStrategy(p);
        }
        throw new ArgumentException($"strategia sconosciuta: {cfg.Kind}");
    }

    private static ArgumentException Missing(StrategyConfig cfg) => new($"parametri mancanti per la strategia {cfg.Kind}");
    private static ArgumentException Range(string field, object min, object max) =>
        new(string.Format(CultureInfo.InvariantCulture, "Parametri della strategia non validi: {0} fuori dall'intervallo {1}–{2}", field, min, max));
    private static ArgumentException Invalid(string field) => new($"Parametri della strategia non validi: {field} non valido");

    private static void InRange<T>(string field, T v, T min, T max) where T : IComparable<T>
    {
        if (v.CompareTo(min) < 0 || v.CompareTo(max) > 0) throw Range(field, min!, max!);
    }

    /// <summary>
    /// Final review M3: the calendar days of daily history a live decision needs: max(400, ceil(max(SmaLong + 1, momentum bars + 1)
    /// × (stocks 365/252, crypto 1)) + 30). Non-trend strategies need no more than 400.
    /// </summary>
    public static int HistoryDays(StrategyConfig cfg, MarketKind market)
    {
        if (!string.Equals(cfg.Kind, "trend", StringComparison.OrdinalIgnoreCase)) return 400;
        var p = cfg.Trend ?? new TrendAtrParams();
        var bars = Math.Max(p.SmaLong + 1, TrendAtrStrategy.MomentumLookbackFor(market, p.MomentumLookback) + 1);
        var days = (int)Math.Ceiling(bars * (market == MarketKind.Stock ? 365.0 / 252.0 : 1.0)) + 30;
        return Math.Max(400, days);
    }

    private static void ValidateTrend(TrendAtrParams p)
    {
        InRange(nameof(p.SmaLong), p.SmaLong, 20, 400);
        InRange(nameof(p.SmaShort), p.SmaShort, 5, 200);
        if (p.SmaShort >= p.SmaLong) throw Invalid(nameof(p.SmaShort));
        InRange(nameof(p.RsiPeriod), p.RsiPeriod, 2, 50);
        InRange(nameof(p.RsiMaxEntry), p.RsiMaxEntry, 50d, 100d);
        InRange(nameof(p.AtrPeriod), p.AtrPeriod, 2, 50);
        InRange(nameof(p.AtrStopMultiplier), p.AtrStopMultiplier, 1m, 10m);
        InRange(nameof(p.MomentumLookback), p.MomentumLookback, 20, 300);
        InRange(nameof(p.RiskPerTrade), p.RiskPerTrade, 0.001m, 0.05m);
        InRange(nameof(p.MaxPositionWeight), p.MaxPositionWeight, 0.01m, 1m);
        InRange(nameof(p.BelowSmaSellFraction), p.BelowSmaSellFraction, 0m, 1m);
        InRange(nameof(p.EmergencyStopFactor), p.EmergencyStopFactor, 1.5m, 5m);
        if (p.TakeProfitR is { } r)
        {
            if (r.Length < 1 || r.Length > 3 || r.Any(x => x <= 0)) throw Invalid(nameof(p.TakeProfitR));
            for (var i = 1; i < r.Length; i++) if (r[i] <= r[i - 1]) throw Invalid(nameof(p.TakeProfitR));
        }
        if (p.TakeProfitFraction <= 0m || p.TakeProfitFraction > 0.5m) throw Invalid(nameof(p.TakeProfitFraction));
    }

    private static void ValidatePac(PacParams p)
    {
        if (p.AmountEur <= 0) throw Invalid(nameof(p.AmountEur));
        InRange(nameof(p.EveryDays), p.EveryDays, 1, 365);
    }

    private static void ValidateRebalance(RebalanceParams p)
    {
        var w = p.TargetWeights;
        if (w is null || w.Count < 1 || w.Values.Any(x => x <= 0m || x > 1m) || w.Values.Sum() > 1.0001m)
            throw Invalid(nameof(p.TargetWeights));
        if (p.AbsoluteBand <= 0m || p.AbsoluteBand > 0.5m) throw Invalid(nameof(p.AbsoluteBand));
        if (p.RelativeBand <= 0m || p.RelativeBand > 1m) throw Invalid(nameof(p.RelativeBand));
    }
}
