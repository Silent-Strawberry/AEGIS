using System.Globalization;
using System.Net;
using System.Text.Json;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using Microsoft.Extensions.Logging;

namespace BotMercati.Engine.Market;

/// <summary>Stock quotes and daily candles. Implementations never throw, except <see cref="OperationCanceledException"/> from the caller's token.</summary>
public interface IStockData
{
    Task<Quote?> GetQuoteAsync(string symbol, CancellationToken ct);
    Task<IReadOnlyList<Candle>> GetDailyAsync(string symbol, DateOnly from, CancellationToken ct);
}

public static class StockSymbols
{
    public static Venue VenueFor(string symbol) => symbol.EndsWith(".MI", StringComparison.OrdinalIgnoreCase) ? Venue.BorsaItaliana : Venue.Nyse;
    public static string CurrencyFor(string symbol) => VenueFor(symbol) == Venue.BorsaItaliana ? "EUR" : "USD";
}

/// <summary>Yahoo chart API. Max one request per 60 s per symbol and kind; HTTP 429 pauses every request for 5 minutes.</summary>
public sealed class YahooStockData : IStockData
{
    static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(60);
    static readonly TimeSpan PauseAfter429 = TimeSpan.FromMinutes(5);
    const string Base = "https://query1.finance.yahoo.com/v8/finance/chart/";

    sealed record Cached<T>(DateTimeOffset At, T Value);

    readonly HttpClient _http;
    readonly IClock _clock;
    readonly ILogger<YahooStockData>? _log;
    readonly object _gate = new();
    readonly Dictionary<string, Cached<Quote?>> _quotes = new();
    readonly Dictionary<string, Cached<IReadOnlyList<Candle>>> _history = new();
    readonly Dictionary<string, string?> _quoteErrors = new();
    readonly Dictionary<string, string?> _historyErrors = new();
    readonly HashSet<string> _droppedLogged = new();
    DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;

    public YahooStockData(HttpClient http, IClock clock, ILogger<YahooStockData>? log = null) { _http = http; _clock = clock; _log = log; }

    public string? LastError(string symbol)
    {
        lock (_gate)
        {
            if (_quoteErrors.TryGetValue(symbol, out var q) && q is not null) return q;
            return _historyErrors.TryGetValue(symbol, out var h) ? h : null;
        }
    }

    public async Task<Quote?> GetQuoteAsync(string symbol, CancellationToken ct)
    {
        var url = $"{Base}{Uri.EscapeDataString(symbol)}?range=5d&interval=1d";
        var now = _clock.UtcNow;
        lock (_gate)
        {
            if (_quotes.TryGetValue(symbol, out var c) && now - c.At < MinInterval) return c.Value;
            if (now < _pausedUntil) { NotePause(_quoteErrors, symbol); return null; }
        }
        Quote? result = null; string? error = null;
        var (json, err) = await FetchAsync(url, ct);
        if (json is null) error = err;
        else
        {
            try
            {
                using (json)
                {
                    var res = ResultOf(json.RootElement, out error);
                    if (res is { } r)
                    {
                        var meta = r.GetProperty("meta");
                        var price = meta.GetProperty("regularMarketPrice").GetDecimal();
                        var time = DateTimeOffset.FromUnixTimeSeconds(meta.GetProperty("regularMarketTime").GetInt64());
                        if (price > 0) result = new Quote(symbol, price, price, price, time); else error = "nessun dato";
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { error = ex.Message; }
        }
        lock (_gate)
        {
            _quotes[symbol] = new Cached<Quote?>(now, result);
            _quoteErrors[symbol] = result is null ? error ?? "nessun dato" : null;
        }
        return result;
    }

    public async Task<IReadOnlyList<Candle>> GetDailyAsync(string symbol, DateOnly from, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var days = DateOnly.FromDateTime(now.UtcDateTime).DayNumber - from.DayNumber;
        var range = days switch { <= 5 => "5d", <= 30 => "1mo", <= 90 => "3mo", <= 180 => "6mo", <= 365 => "1y", <= 730 => "2y", <= 1825 => "5y", <= 3650 => "10y", _ => "max" };
        var key = symbol + "|" + range;
        var url = $"{Base}{Uri.EscapeDataString(symbol)}?range={range}&interval=1d";
        lock (_gate)
        {
            if (_history.TryGetValue(key, out var c) && now - c.At < MinInterval) return Since(c.Value, from);
            if (now < _pausedUntil) { NotePause(_historyErrors, symbol); return []; }
        }
        IReadOnlyList<Candle> all = [];
        string? error = null;
        var (json, err) = await FetchAsync(url, ct);
        if (json is null) error = err;
        else
        {
            try
            {
                using (json)
                {
                    var res = ResultOf(json.RootElement, out error);
                    if (res is { } r) { all = ParseCandles(symbol, r); if (all.Count == 0) error = "nessun dato"; }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { error = ex.Message; all = []; }
        }
        lock (_gate)
        {
            _history[key] = new Cached<IReadOnlyList<Candle>>(now, all);
            _historyErrors[symbol] = all.Count == 0 ? error ?? "nessun dato" : null;
        }
        return Since(all, from);
    }

    static IReadOnlyList<Candle> Since(IReadOnlyList<Candle> all, DateOnly from)
    {
        var min = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return all.Where(c => c.Time >= min).ToList();
    }

    void NotePause(Dictionary<string, string?> errors, string symbol)
    {
        if (!errors.TryGetValue(symbol, out var e) || e is null) errors[symbol] = "HTTP 429 (in pausa)";
    }

    // Returns the parsed body, or the error text. A 429 starts the shared pause.
    async Task<(JsonDocument? Json, string? Error)> FetchAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (resp.StatusCode == (HttpStatusCode)429)
                {
                    lock (_gate) _pausedUntil = _clock.UtcNow + PauseAfter429;
                    _log?.LogWarning("Yahoo: HTTP 429, richieste sospese per 5 minuti");
                }
                return (null, $"HTTP {(int)resp.StatusCode}");
            }
            var body = await resp.Content.ReadAsStringAsync(ct);
            return (JsonDocument.Parse(body), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return (null, "timeout"); }
        catch (Exception ex) { return (null, ex.Message); }
    }

    static JsonElement? ResultOf(JsonElement root, out string? error)
    {
        error = null;
        if (root.TryGetProperty("chart", out var chart))
        {
            if (chart.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Array && res.GetArrayLength() > 0) return res[0];
            if (chart.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String)
            { error = d.GetString(); return null; }
        }
        error = "nessun dato";
        return null;
    }

    IReadOnlyList<Candle> ParseCandles(string symbol, JsonElement r)
    {
        var offset = r.TryGetProperty("meta", out var meta) && meta.TryGetProperty("gmtoffset", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetInt64() : 0;
        var ts = r.GetProperty("timestamp");
        var q = r.GetProperty("indicators").GetProperty("quote")[0];
        JsonElement open = q.GetProperty("open"), high = q.GetProperty("high"), low = q.GetProperty("low"), close = q.GetProperty("close");
        q.TryGetProperty("volume", out var vol);
        var list = new List<Candle>(); var dropped = 0;
        for (var i = 0; i < ts.GetArrayLength(); i++)
        {
            var o = At(open, i); var h = At(high, i); var l = At(low, i); var c = At(close, i);
            if (o is not > 0 || h is not > 0 || l is not > 0 || c is not > 0)   // missing or non-positive OHLC never reaches the indicators
            {
                if (o is not null || h is not null || l is not null || c is not null) dropped++;   // an all-null row is Yahoo's placeholder for a day without data
                continue;
            }
            var v = vol.ValueKind == JsonValueKind.Array ? At(vol, i) ?? 0m : 0m;
            var day = DateTimeOffset.FromUnixTimeSeconds(ts[i].GetInt64() + offset).UtcDateTime.Date;
            list.Add(new Candle(new DateTimeOffset(day, TimeSpan.Zero), o.Value, h.Value, l.Value, c.Value, Math.Max(v, 0m)));
        }
        // Partly filled bad rows are logged once per symbol.
        if (dropped > 0)
        {
            bool first; lock (_gate) first = _droppedLogged.Add(symbol);
            if (first) _log?.LogWarning("Yahoo {Symbol}: {Count} candele scartate (OHLC mancante o non positivo)", symbol, dropped);
        }
        return list;
    }

    static decimal? At(JsonElement arr, int i)
        => arr.ValueKind == JsonValueKind.Array && i < arr.GetArrayLength() && arr[i].ValueKind == JsonValueKind.Number ? arr[i].GetDecimal() : null;
}

/// <summary>Stooq daily CSV: history only. Without a mapped code only US symbols (no dot) are queried: a wrong guess could fetch another instrument.</summary>
public sealed class StooqData : IStockData
{
    readonly HttpClient _http;
    readonly IReadOnlyDictionary<string, string> _map;

    public StooqData(HttpClient http, IReadOnlyDictionary<string, string>? symbolMap = null)
    {
        _http = http;
        _map = symbolMap ?? new Dictionary<string, string>();
    }

    public Task<Quote?> GetQuoteAsync(string symbol, CancellationToken ct) => Task.FromResult<Quote?>(null);

    public async Task<IReadOnlyList<Candle>> GetDailyAsync(string symbol, DateOnly from, CancellationToken ct)
    {
        string? code = null;
        if (_map.TryGetValue(symbol, out var mapped) && !string.IsNullOrWhiteSpace(mapped)) code = mapped.Trim();
        else if (!symbol.Contains('.')) code = symbol.ToLowerInvariant() + ".us";
        if (code is null) return [];
        try
        {
            using var resp = await _http.GetAsync($"https://stooq.com/q/d/l/?s={code}&i=d", ct);
            if (!resp.IsSuccessStatusCode) return [];
            return Parse(await resp.Content.ReadAsStringAsync(ct), from);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return []; }
    }

    internal static IReadOnlyList<Candle> Parse(string csv, DateOnly from)
    {
        var list = new List<Candle>();
        using var reader = new StringReader(csv);          // handles \r\n, \n and \r
        string? raw;
        while ((raw = reader.ReadLine()) is not null)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("Date", StringComparison.OrdinalIgnoreCase) || line.Equals("No data", StringComparison.OrdinalIgnoreCase)) continue;
            var f = line.Split(',');
            if (f.Length < 5) continue;
            if (!DateOnly.TryParseExact(f[0].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
            if (!Dec(f[1], out var o) || !Dec(f[2], out var h) || !Dec(f[3], out var l) || !Dec(f[4], out var c)) continue;
            if (o <= 0 || h <= 0 || l <= 0 || c <= 0) continue;
            var v = f.Length > 5 && Dec(f[5], out var vv) ? Math.Max(vv, 0m) : 0m;
            if (date < from) continue;
            list.Add(new Candle(new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), o, h, l, c, v));
        }
        return list;
    }

    static bool Dec(string s, out decimal v) => decimal.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
}

/// <summary>Primary first; the fallback answers only when the primary has nothing.</summary>
public sealed class FallbackStockData : IStockData
{
    readonly IStockData _primary, _fallback;
    public FallbackStockData(IStockData primary, IStockData fallback) { _primary = primary; _fallback = fallback; }

    public async Task<Quote?> GetQuoteAsync(string symbol, CancellationToken ct)
        => await _primary.GetQuoteAsync(symbol, ct) ?? await _fallback.GetQuoteAsync(symbol, ct);

    public async Task<IReadOnlyList<Candle>> GetDailyAsync(string symbol, DateOnly from, CancellationToken ct)
    {
        var c = await _primary.GetDailyAsync(symbol, from, ct);
        return c.Count > 0 ? c : await _fallback.GetDailyAsync(symbol, from, ct);
    }
}
