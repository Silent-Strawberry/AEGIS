using BotMercati.Core.Model;

namespace BotMercati.Core.Calendar;

public enum SessionPhase { Closed, OpeningAuction, Continuous, ClosingAuction, AfterHours, PreMarket, Open24h }

public static class MarketCalendar
{
    static readonly TimeZoneInfo Rome = Resolve("Europe/Rome");
    static readonly TimeZoneInfo NewYork = Resolve("America/New_York");
    static readonly DateOnly ItalyT1From = new(2027, 10, 11);

    static TimeZoneInfo Resolve(string ianaId)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(ianaId); }
        catch (TimeZoneNotFoundException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(ianaId, out var windowsId) && windowsId is not null)
                return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
            throw;
        }
    }

    public static TimeZoneInfo TimeZoneFor(Venue venue) => venue == Venue.Nyse ? NewYork : Rome;

    public static DateOnly LocalDate(Venue venue, DateTimeOffset utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, TimeZoneFor(venue)).DateTime);

    public static bool IsTradingDay(Venue venue, DateOnly date)
    {
        if (venue == Venue.Crypto) return true;
        if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        return !HolidayTables.Holidays(venue, date.Year).Contains(date);
    }

    static bool In(TimeOnly t, TimeOnly a, TimeOnly b) => t >= a && t < b;

    public static SessionPhase GetPhase(Venue venue, DateTimeOffset utcNow)
    {
        if (venue == Venue.Crypto) return SessionPhase.Open24h;
        var local = TimeZoneInfo.ConvertTime(utcNow, TimeZoneFor(venue)).DateTime;
        var date = DateOnly.FromDateTime(local);
        if (!IsTradingDay(venue, date)) return SessionPhase.Closed;
        var t = TimeOnly.FromDateTime(local);

        if (venue == Venue.BorsaItaliana)
        {
            if (In(t, new(7, 30), new(9, 0))) return SessionPhase.OpeningAuction;
            if (In(t, new(9, 0), new(17, 30))) return SessionPhase.Continuous;
            if (In(t, new(17, 30), new(17, 35))) return SessionPhase.ClosingAuction;
            if (In(t, new(18, 0), new(20, 30))) return SessionPhase.AfterHours;
            return SessionPhase.Closed;
        }

        var close = HolidayTables.EarlyClose(venue, date) ?? new TimeOnly(16, 0);
        if (In(t, new(4, 0), new(9, 30))) return SessionPhase.PreMarket;
        if (In(t, new(9, 30), close)) return SessionPhase.Continuous;
        if (In(t, close, close.AddHours(4))) return SessionPhase.AfterHours;
        return SessionPhase.Closed;
    }

    public static DateTimeOffset? NextOpenUtc(Venue venue, DateTimeOffset utcNow)
    {
        if (venue == Venue.Crypto) return null;
        var tz = TimeZoneFor(venue);
        var start = venue == Venue.BorsaItaliana ? new TimeOnly(9, 0) : new TimeOnly(9, 30);
        var first = LocalDate(venue, utcNow);
        for (var i = 0; i < 15; i++)
        {
            var date = first.AddDays(i);
            if (!IsTradingDay(venue, date)) continue;
            var local = DateTime.SpecifyKind(date.ToDateTime(start), DateTimeKind.Unspecified);
            var result = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, tz), TimeSpan.Zero);
            if (result > utcNow) return result;
        }
        return null;
    }

    public static DateOnly SettlementDate(Venue venue, DateOnly tradeDate)
    {
        var n = venue switch
        {
            Venue.Crypto => 0,
            Venue.Nyse => 1,
            _ => tradeDate < ItalyT1From ? 2 : 1,
        };
        var d = tradeDate;
        while (n > 0)
        {
            d = d.AddDays(1);
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            if (HolidayTables.IsSettlementHoliday(venue, d)) continue;
            n--;
        }
        return d;
    }

    public static DateOnly LastTradeDateSettlingInYear(Venue venue, int year)
    {
        for (var d = new DateOnly(year, 12, 31); d.Year == year; d = d.AddDays(-1))
            if (IsTradingDay(venue, d) && SettlementDate(venue, d).Year == year) return d;
        throw new InvalidOperationException($"No trade date settling in {year} for {venue}");
    }
}
