using BotMercati.Core.Model;
namespace BotMercati.Tests.Core;

public static class SyntheticCandles
{
    public static readonly DateTimeOffset DefaultStart = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    // One candle per calendar day. Open = previous close (first: own close); High = max(O,C)*(1+wick); Low = min(O,C)*(1-wick).
    public static List<Candle> FromCloses(IEnumerable<decimal> closes, DateTimeOffset? start = null, decimal wick = 0.01m)
    {
        var list = new List<Candle>(); decimal? prev = null; var t = start ?? DefaultStart;
        foreach (var c in closes)
        {
            var o = prev ?? c;
            list.Add(new Candle(t, o, Math.Max(o, c) * (1 + wick), Math.Min(o, c) * (1 - wick), c, 1000m));
            prev = c; t = t.AddDays(1);
        }
        return list;
    }
    // close[0] = startPrice; close[i] = close[i-1] * (1 + (i odd ? up : down)).
    public static List<Candle> Zigzag(int count, decimal startPrice, decimal up, decimal down, DateTimeOffset? start = null)
    {
        var closes = new List<decimal> { startPrice };
        for (var i = 1; i < count; i++) closes.Add(closes[^1] * (1 + (i % 2 == 1 ? up : down)));
        return FromCloses(closes, start);
    }
}
