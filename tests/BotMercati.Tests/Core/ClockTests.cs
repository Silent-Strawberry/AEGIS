using BotMercati.Core.Time;

namespace BotMercati.Tests.Core;

public class ClockTests
{
    [Fact]
    public void FakeClock_AdvanceAndSet_AreUtc()
    {
        var c = new FakeClock(new DateTimeOffset(2026, 11, 30, 8, 0, 0, TimeSpan.Zero));
        c.Advance(TimeSpan.FromMinutes(90));
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 9, 30, 0, TimeSpan.Zero), c.UtcNow);
        c.Set(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(1)));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), c.UtcNow);
        Assert.Equal(TimeSpan.Zero, c.UtcNow.Offset);
        Assert.Equal(TimeSpan.Zero, new SystemClock().UtcNow.Offset);
    }
}