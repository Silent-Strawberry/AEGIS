using System.Globalization;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;

namespace BotMercati.Tests.Core;

[Collection("HolidayOverrides")]
public class MarketCalendarTests
{
    static DateTimeOffset T(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture);
    static DateOnly D(string iso) => DateOnly.Parse(iso, CultureInfo.InvariantCulture);
    [Theory]
    [InlineData(Venue.BorsaItaliana, "2026-04-06", false)] [InlineData(Venue.BorsaItaliana, "2026-04-07", true)]
    [InlineData(Venue.BorsaItaliana, "2026-12-24", false)] [InlineData(Venue.BorsaItaliana, "2026-12-31", false)]
    [InlineData(Venue.BorsaItaliana, "2026-12-26", false)] [InlineData(Venue.BorsaItaliana, "2027-03-29", false)]
    [InlineData(Venue.Nyse, "2026-06-19", false)] [InlineData(Venue.Nyse, "2026-12-31", true)]
    [InlineData(Venue.Nyse, "2027-07-05", false)] [InlineData(Venue.Nyse, "2027-12-24", false)]
    [InlineData(Venue.Crypto, "2026-12-25", true)]
    public void IsTradingDay_UsesTables(Venue venue, string date, bool expected) =>
        Assert.Equal(expected, MarketCalendar.IsTradingDay(venue, D(date)));
    [Theory]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T07:29:00+01:00", SessionPhase.Closed)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T07:30:00+01:00", SessionPhase.OpeningAuction)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T09:00:00+01:00", SessionPhase.Continuous)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T17:30:00+01:00", SessionPhase.ClosingAuction)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T17:35:00+01:00", SessionPhase.Closed)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T18:00:00+01:00", SessionPhase.AfterHours)]
    [InlineData(Venue.BorsaItaliana, "2026-12-23T20:30:00+01:00", SessionPhase.Closed)]
    [InlineData(Venue.BorsaItaliana, "2026-12-24T10:00:00+01:00", SessionPhase.Closed)]
    [InlineData(Venue.Nyse, "2026-12-23T04:00:00-05:00", SessionPhase.PreMarket)]
    [InlineData(Venue.Nyse, "2026-12-23T09:30:00-05:00", SessionPhase.Continuous)]
    [InlineData(Venue.Nyse, "2026-12-23T16:00:00-05:00", SessionPhase.AfterHours)]
    [InlineData(Venue.Nyse, "2026-12-23T20:00:00-05:00", SessionPhase.Closed)]
    [InlineData(Venue.Nyse, "2026-11-27T12:59:00-05:00", SessionPhase.Continuous)]
    [InlineData(Venue.Nyse, "2026-11-27T13:00:00-05:00", SessionPhase.AfterHours)]   // early close
    [InlineData(Venue.Nyse, "2026-11-27T17:00:00-05:00", SessionPhase.Closed)]
    [InlineData(Venue.Nyse, "2026-11-26T11:00:00-05:00", SessionPhase.Closed)]       // Thanksgiving
    [InlineData(Venue.Crypto, "2026-12-25T03:00:00+00:00", SessionPhase.Open24h)]
    public void GetPhase_LocalSessionTables(Venue venue, string at, SessionPhase expected) =>
        Assert.Equal(expected, MarketCalendar.GetPhase(venue, T(at)));
    // US DST 2026-03-08 .. 2026-11-01, EU DST 2026-03-29 .. 2026-10-25
    [Theory]
    [InlineData("2026-03-16T15:00:00+01:00", SessionPhase.Continuous)]   // 10:00 New York
    [InlineData("2026-03-30T15:00:00+02:00", SessionPhase.PreMarket)]    // 09:00 New York
    [InlineData("2026-10-26T15:00:00+01:00", SessionPhase.Continuous)]   // 10:00 New York
    [InlineData("2026-11-02T15:00:00+01:00", SessionPhase.PreMarket)]    // 09:00 New York
    public void Nyse_SeenFromRome_DstMismatchWeeks(string romeTime, SessionPhase expected) =>
        Assert.Equal(expected, MarketCalendar.GetPhase(Venue.Nyse, T(romeTime)));
    [Fact]
    public void NextOpenUtc_SkipsHolidaysAndWeekends()
    {
        var milan = MarketCalendar.NextOpenUtc(Venue.BorsaItaliana, T("2026-12-23T19:00:00+01:00"));
        Assert.Equal(T("2026-12-28T09:00:00+01:00"), milan);
        Assert.Equal(TimeSpan.Zero, milan!.Value.Offset);
        Assert.Equal(T("2026-11-27T09:30:00-05:00"), MarketCalendar.NextOpenUtc(Venue.Nyse, T("2026-11-26T10:00:00-05:00")));
        Assert.Equal(T("2026-12-24T09:30:00-05:00"), MarketCalendar.NextOpenUtc(Venue.Nyse, T("2026-12-23T10:00:00-05:00")));
        Assert.Null(MarketCalendar.NextOpenUtc(Venue.Crypto, T("2026-12-23T10:00:00+00:00")));
    }
    [Theory]
    [InlineData(Venue.BorsaItaliana, "2027-10-08", "2027-10-12")]   // T+2
    [InlineData(Venue.BorsaItaliana, "2027-10-11", "2027-10-12")]   // T+1 from 2027-10-11
    [InlineData(Venue.BorsaItaliana, "2026-12-29", "2026-12-31")]   // TARGET2 open on 31/12 although Borsa is closed
    [InlineData(Venue.BorsaItaliana, "2026-12-30", "2027-01-04")]
    [InlineData(Venue.Nyse, "2026-12-31", "2027-01-04")]
    [InlineData(Venue.Crypto, "2026-12-31", "2026-12-31")]
    public void SettlementDate_ByVenue(Venue venue, string trade, string expected) =>
        Assert.Equal(D(expected), MarketCalendar.SettlementDate(venue, D(trade)));
    [Theory]
    [InlineData(Venue.BorsaItaliana, 2026, "2026-12-29")] [InlineData(Venue.Nyse, 2026, "2026-12-30")]
    [InlineData(Venue.Crypto, 2026, "2026-12-31")] [InlineData(Venue.BorsaItaliana, 2027, "2027-12-30")]
    public void LastTradeDateSettlingInYear_ByVenue(Venue venue, int year, string expected) =>
        Assert.Equal(D(expected), MarketCalendar.LastTradeDateSettlingInYear(venue, year));
    [Fact]
    public void LocalDate_PerVenueTimeZone()
    {
        Assert.Equal(D("2026-12-30"), MarketCalendar.LocalDate(Venue.Nyse, T("2026-12-31T03:00:00Z")));
        Assert.Equal(D("2027-01-01"), MarketCalendar.LocalDate(Venue.Crypto, T("2026-12-31T23:30:00Z")));
        Assert.Equal(D("2026-12-31"), MarketCalendar.LocalDate(Venue.BorsaItaliana, T("2026-12-31T22:59:00Z")));
    }
    [Fact]
    public void HolidayOverride_FromConfig()
    {
        var day = D("2030-01-02");   // Wednesday, year without built-in table
        Assert.False(HolidayTables.HasTable(Venue.BorsaItaliana, 2030));
        Assert.True(MarketCalendar.IsTradingDay(Venue.BorsaItaliana, day));
        try
        {
            HolidayTables.Override(Venue.BorsaItaliana, 2030, new[] { day });
            Assert.True(HolidayTables.HasTable(Venue.BorsaItaliana, 2030));
            Assert.False(MarketCalendar.IsTradingDay(Venue.BorsaItaliana, day));
        }
        finally { HolidayTables.ResetOverrides(); }
        Assert.True(MarketCalendar.IsTradingDay(Venue.BorsaItaliana, day));
    }
}
