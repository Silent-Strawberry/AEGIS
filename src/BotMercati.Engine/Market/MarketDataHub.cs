using System.Globalization;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Time;

namespace BotMercati.Engine.Market;

public sealed record DataPoint<T>(T? Value, DateTimeOffset? AsOf, bool Stale, string? Error);

public sealed record MarketAlert(string Symbol, bool Stale, string Message, DateTimeOffset Time);

/// <summary>Latest data per symbol with live staleness. One alert when a symbol becomes stale and one when it recovers, never one per cycle.</summary>
public sealed class MarketDataHub
{
    public const int FearGreedMaxAgeHours = 48;

    sealed class Entry
    {
        public MarketKind Market;
        public string Symbol = "";
        public Quote? Quote;
        public string? Error;
        public bool? ReportedStale;
    }

    readonly IClock _clock;
    readonly object _gate = new();
    readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    FearGreedReading? _fg;
    string? _fgError;

    public MarketDataHub(IClock clock, int cryptoMaxAgeSeconds = 120, int stockMaxAgeSeconds = 1200)
    {
        _clock = clock; CryptoMaxAgeSeconds = cryptoMaxAgeSeconds; StockMaxAgeSeconds = stockMaxAgeSeconds;
    }

    public int CryptoMaxAgeSeconds { get; set; }
    public int StockMaxAgeSeconds { get; set; }
    public event Action<MarketAlert>? Alert;
    public event Action<string, DataPoint<Quote>>? QuoteChanged;

    public IReadOnlyCollection<string> Symbols { get { lock (_gate) return _entries.Keys.ToArray(); } }

    public DataPoint<Quote> GetQuote(string symbol)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(symbol, out var e) ? Point(e, _clock.UtcNow) : new DataPoint<Quote>(null, null, true, null);
        }
    }

    public void UpdateQuote(MarketKind market, string symbol, Quote? quote, string? error)
    {
        MarketAlert? alert; DataPoint<Quote> point;
        lock (_gate)
        {
            if (!_entries.TryGetValue(symbol, out var e)) _entries[symbol] = e = new Entry { Market = market, Symbol = symbol };
            e.Market = market;
            if (quote is not null) { e.Quote = quote; e.Error = null; }
            else e.Error = error;
            var now = _clock.UtcNow;
            alert = Evaluate(symbol, e, now);
            point = Point(e, now);
        }
        Deliver([(symbol, point, alert)]);
    }

    /// <summary>
    /// Final review F26: silently forgets the <paramref name="market"/> entries not in <paramref name="tracked"/> (a symbol removed from
    /// the watchlist, a closed position): no alert and no event, so it never turns stale. Stock symbols match case-insensitively.
    /// </summary>
    public void Retain(MarketKind market, IReadOnlyCollection<string> tracked)
    {
        lock (_gate)
        {
            var keep = new HashSet<string>(tracked, market == MarketKind.Stock ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var symbol in _entries.Where(kv => kv.Value.Market == market && !keep.Contains(kv.Key)).Select(kv => kv.Key).ToList())
                _entries.Remove(symbol);
        }
    }

    public void EvaluateStaleness()
    {
        var raised = new List<(string Symbol, DataPoint<Quote> Point, MarketAlert? Alert)>();
        lock (_gate)
        {
            var now = _clock.UtcNow;
            foreach (var (symbol, e) in _entries)
                if (Evaluate(symbol, e, now) is { } a) raised.Add((symbol, Point(e, now), a));
        }
        Deliver(raised);
    }

    // Every alert and change is delivered even when a subscriber throws (the stale state is already recorded, so a lost
    // alert would never be re-raised). Alert goes first; exceptions are rethrown once at the end.
    void Deliver(IEnumerable<(string Symbol, DataPoint<Quote> Point, MarketAlert? Alert)> items)
    {
        List<Exception>? errors = null;
        void Call(Delegate? d, params object?[] args)
        {
            if (d is null) return;
            foreach (var h in d.GetInvocationList())
            {
                try { h.DynamicInvoke(args); }
                catch (System.Reflection.TargetInvocationException ex) { (errors ??= []).Add(ex.InnerException ?? ex); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
        }
        foreach (var (symbol, point, alert) in items)
        {
            if (alert is not null) Call(Alert, alert);
            Call(QuoteChanged, symbol, point);
        }
        if (errors is { Count: 1 }) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    public DataPoint<int> FearGreed
    {
        get
        {
            lock (_gate)
            {
                if (_fg is null) return new DataPoint<int>(0, null, true, _fgError);
                var stale = _clock.UtcNow - _fg.AsOf > TimeSpan.FromHours(FearGreedMaxAgeHours);
                return new DataPoint<int>(_fg.Value, _fg.AsOf, stale, _fgError);
            }
        }
    }

    public string? FearGreedLabel { get { lock (_gate) return _fg?.Label; } }

    public void UpdateFearGreed(FearGreedReading? reading, string? error)
    {
        lock (_gate)
        {
            if (reading is not null) { _fg = reading; _fgError = null; }
            else _fgError = error;
        }
    }

    DataPoint<Quote> Point(Entry e, DateTimeOffset now) => new(e.Quote, e.Quote?.Time, IsStale(e, now), e.Error);

    // Caller holds the lock. Returns an alert only when the stale state differs from the last reported one
    // (a first evaluation that is stale counts as a change; a first fresh one does not).
    MarketAlert? Evaluate(string symbol, Entry e, DateTimeOffset now)
    {
        var stale = IsStale(e, now);
        var previous = e.ReportedStale;
        e.ReportedStale = stale;
        if (previous is null ? !stale : previous == stale) return null;
        string message;
        if (!stale) message = $"Dati di nuovo aggiornati per {symbol}.";
        else if (e.Quote is null) message = $"Dati non disponibili per {symbol}.";
        else
        {
            var rome = TimeZoneInfo.ConvertTime(e.Quote.Time, MarketCalendar.TimeZoneFor(Venue.BorsaItaliana));
            message = $"Dati non aggiornati per {symbol}: ultimo dato delle {rome.ToString("HH:mm", CultureInfo.InvariantCulture)} (ora italiana). Nessun ordine finché non tornano aggiornati.";
        }
        return new MarketAlert(symbol, stale, message, now);
    }

    bool IsStale(Entry e, DateTimeOffset now)
    {
        if (e.Quote is null) return true;
        if (e.Market == MarketKind.Crypto) return (now - e.Quote.Time).TotalSeconds > CryptoMaxAgeSeconds;
        var venue = StockSymbols.VenueFor(e.Symbol);
        var phase = MarketCalendar.GetPhase(venue, now);
        if (phase is not (SessionPhase.Continuous or SessionPhase.ClosingAuction)) return false;
        // Data older than today's open is judged from the open: no alert every evening or each morning before the first fetch.
        var todayOpen = MarketCalendar.NextOpenUtc(venue, now - TimeSpan.FromHours(12));
        var reference = todayOpen is { } open && open > e.Quote.Time ? open : e.Quote.Time;
        return (now - reference).TotalSeconds > StockMaxAgeSeconds;
    }
}
