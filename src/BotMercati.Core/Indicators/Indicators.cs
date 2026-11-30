using BotMercati.Core.Model;

namespace BotMercati.Core.Indicators;

public static class Indicators
{
    static void CheckPositive(int value, string name)
    {
        if (value < 1) throw new ArgumentOutOfRangeException(name, value, "must be >= 1");
    }

    static double[] NaNs(int n)
    {
        var r = new double[n];
        Array.Fill(r, double.NaN);
        return r;
    }

    public static double[] Sma(IReadOnlyList<double> values, int period)
    {
        CheckPositive(period, nameof(period));
        var r = NaNs(values.Count);
        double sum = 0;
        for (var i = 0; i < values.Count; i++)
        {
            sum += values[i];
            if (i >= period) sum -= values[i - period];
            if (i >= period - 1) r[i] = sum / period;
        }
        return r;
    }

    public static double[] Ema(IReadOnlyList<double> values, int period)
    {
        CheckPositive(period, nameof(period));
        var r = NaNs(values.Count);
        if (values.Count < period) return r;
        var alpha = 2.0 / (period + 1);
        double seed = 0;
        for (var i = 0; i < period; i++) seed += values[i];
        r[period - 1] = seed / period;
        for (var i = period; i < values.Count; i++)
            r[i] = alpha * values[i] + (1 - alpha) * r[i - 1];
        return r;
    }

    public static double[] Rsi(IReadOnlyList<double> closes, int period = 14)
    {
        CheckPositive(period, nameof(period));
        var r = NaNs(closes.Count);
        if (closes.Count <= period) return r;
        double avgGain = 0, avgLoss = 0;
        for (var i = 1; i <= period; i++)
        {
            var d = closes[i] - closes[i - 1];
            if (d > 0) avgGain += d; else avgLoss -= d;
        }
        avgGain /= period;
        avgLoss /= period;
        r[period] = ToRsi(avgGain, avgLoss);
        for (var i = period + 1; i < closes.Count; i++)
        {
            var d = closes[i] - closes[i - 1];
            avgGain = (avgGain * (period - 1) + (d > 0 ? d : 0)) / period;
            avgLoss = (avgLoss * (period - 1) + (d < 0 ? -d : 0)) / period;
            r[i] = ToRsi(avgGain, avgLoss);
        }
        return r;
    }

    static double ToRsi(double avgGain, double avgLoss)
    {
        if (avgLoss == 0) return avgGain == 0 ? 50 : 100;
        return 100 - 100 / (1 + avgGain / avgLoss);
    }

    public static double[] Atr(IReadOnlyList<Candle> candles, int period = 14)
    {
        CheckPositive(period, nameof(period));
        var r = NaNs(candles.Count);
        if (candles.Count <= period) return r;
        double TrueRange(int i)
        {
            var h = (double)candles[i].High;
            var l = (double)candles[i].Low;
            var pc = (double)candles[i - 1].Close;
            return Math.Max(h - l, Math.Max(Math.Abs(h - pc), Math.Abs(l - pc)));
        }
        double atr = 0;
        for (var i = 1; i <= period; i++) atr += TrueRange(i);
        atr /= period;
        r[period] = atr;
        for (var i = period + 1; i < candles.Count; i++)
        {
            atr = (atr * (period - 1) + TrueRange(i)) / period;
            r[i] = atr;
        }
        return r;
    }

    public static double Momentum(IReadOnlyList<double> closes, int lookback)
    {
        CheckPositive(lookback, nameof(lookback));
        if (closes.Count < lookback + 1) return double.NaN;
        return closes[^1] / closes[^(lookback + 1)] - 1;
    }

    public static double AnnualizedVolatility(IReadOnlyList<double> closes, int periodsPerYear)
    {
        if (closes.Count < 3) return double.NaN;
        var n = closes.Count - 1;
        var rets = new double[n];
        for (var i = 1; i < closes.Count; i++) rets[i - 1] = Math.Log(closes[i] / closes[i - 1]);
        var mean = rets.Average();
        var ss = 0.0;
        foreach (var x in rets) ss += (x - mean) * (x - mean);
        return Math.Sqrt(ss / (n - 1)) * Math.Sqrt(periodsPerYear);
    }

    public static double DrawdownFromMax(IReadOnlyList<double> closes)
    {
        if (closes.Count == 0) return double.NaN;
        var max = closes.Max();
        return closes[^1] / max - 1;
    }

    public static (double High, double Low) HighLow(IReadOnlyList<double> closes, int lookback)
    {
        CheckPositive(lookback, nameof(lookback));
        if (closes.Count == 0) return (double.NaN, double.NaN);
        double hi = double.NegativeInfinity, lo = double.PositiveInfinity;
        for (var i = Math.Max(0, closes.Count - lookback); i < closes.Count; i++)
        {
            hi = Math.Max(hi, closes[i]);
            lo = Math.Min(lo, closes[i]);
        }
        return (hi, lo);
    }

    public static double AverageVolume(IReadOnlyList<Candle> candles, int lookback)
    {
        CheckPositive(lookback, nameof(lookback));
        if (candles.Count == 0) return double.NaN;
        var start = Math.Max(0, candles.Count - lookback);
        double sum = 0;
        for (var i = start; i < candles.Count; i++) sum += (double)candles[i].Volume;
        return sum / (candles.Count - start);
    }

    public static double[] Closes(IReadOnlyList<Candle> candles)
    {
        var r = new double[candles.Count];
        for (var i = 0; i < r.Length; i++) r[i] = (double)candles[i].Close;
        return r;
    }
}
