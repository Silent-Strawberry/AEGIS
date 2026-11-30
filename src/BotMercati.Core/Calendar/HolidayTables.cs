using System.Collections.Concurrent;
using BotMercati.Core.Model;

namespace BotMercati.Core.Calendar;

/// <summary>Full-day closures and early closes per venue and year. Built-in tables cover 2026-2027; config can override a year.</summary>
public static class HolidayTables
{
    sealed record YearTable(IReadOnlySet<DateOnly> Holidays, IReadOnlyDictionary<DateOnly, TimeOnly> EarlyCloses);

    static DateOnly D(int y, int m, int d) => new(y, m, d);
    static readonly TimeOnly OnePm = new(13, 0);
    static readonly IReadOnlyDictionary<DateOnly, TimeOnly> NoEarly = new Dictionary<DateOnly, TimeOnly>();

    static YearTable Make(DateOnly[] holidays, params DateOnly[] early) =>
        new(new HashSet<DateOnly>(holidays), early.Length == 0 ? NoEarly : early.ToDictionary(d => d, _ => OnePm));

    static readonly Dictionary<(Venue, int), YearTable> BuiltIn = new()
    {
        [(Venue.BorsaItaliana, 2026)] = Make(new[] { D(2026, 1, 1), D(2026, 4, 3), D(2026, 4, 6), D(2026, 5, 1), D(2026, 12, 24), D(2026, 12, 25), D(2026, 12, 31) }),
        // 2027-12-24 and 2027-12-31: verify on borsaitaliana.it (2027 calendar not yet published); overridable from config
        [(Venue.BorsaItaliana, 2027)] = Make(new[] { D(2027, 1, 1), D(2027, 3, 26), D(2027, 3, 29), D(2027, 12, 24), D(2027, 12, 31) }),
        [(Venue.Nyse, 2026)] = Make(new[] { D(2026, 1, 1), D(2026, 1, 19), D(2026, 2, 16), D(2026, 4, 3), D(2026, 5, 25), D(2026, 6, 19), D(2026, 7, 3), D(2026, 9, 7), D(2026, 11, 26), D(2026, 12, 25) },
            D(2026, 11, 27), D(2026, 12, 24)),
        [(Venue.Nyse, 2027)] = Make(new[] { D(2027, 1, 1), D(2027, 1, 18), D(2027, 2, 15), D(2027, 3, 26), D(2027, 5, 31), D(2027, 6, 18), D(2027, 7, 5), D(2027, 9, 6), D(2027, 11, 25), D(2027, 12, 24) },
            D(2027, 11, 26)),
    };

    // TARGET2/T2S closing days (settlement calendar of Borsa Italiana)
    static readonly Dictionary<int, HashSet<DateOnly>> Target2 = new()
    {
        [2026] = new() { D(2026, 1, 1), D(2026, 4, 3), D(2026, 4, 6), D(2026, 5, 1), D(2026, 12, 25) },
        [2027] = new() { D(2027, 1, 1), D(2027, 3, 26), D(2027, 3, 29) },
    };

    static readonly ConcurrentDictionary<(Venue, int), YearTable> Overrides = new();

    static YearTable? Find(Venue venue, int year)
    {
        if (Overrides.TryGetValue((venue, year), out var o)) return o;
        return BuiltIn.TryGetValue((venue, year), out var b) ? b : null;
    }

    public static IReadOnlyCollection<DateOnly> Holidays(Venue venue, int year)
    {
        if (venue == Venue.Crypto) return Array.Empty<DateOnly>();
        var t = Find(venue, year);
        return t is null ? Array.Empty<DateOnly>() : t.Holidays.OrderBy(d => d).ToArray();
    }

    public static TimeOnly? EarlyClose(Venue venue, DateOnly date)
    {
        if (venue == Venue.Crypto) return null;
        var t = Find(venue, date.Year);
        return t is not null && t.EarlyCloses.TryGetValue(date, out var c) ? c : null;
    }

    public static bool HasTable(Venue venue, int year) => venue == Venue.Crypto || Find(venue, year) is not null;

    public static void Override(Venue venue, int year, IEnumerable<DateOnly> holidays, IReadOnlyDictionary<DateOnly, TimeOnly>? earlyCloses = null) =>
        Overrides[(venue, year)] = new YearTable(new HashSet<DateOnly>(holidays),
            earlyCloses is null ? NoEarly : new Dictionary<DateOnly, TimeOnly>(earlyCloses));

    public static void ResetOverrides() => Overrides.Clear();

    internal static bool IsSettlementHoliday(Venue venue, DateOnly date) => venue switch
    {
        Venue.BorsaItaliana => Target2.TryGetValue(date.Year, out var s) && s.Contains(date),
        Venue.Nyse => Holidays(Venue.Nyse, date.Year).Contains(date),
        _ => false,
    };
}
