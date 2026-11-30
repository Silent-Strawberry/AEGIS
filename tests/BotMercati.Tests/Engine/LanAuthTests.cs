using BotMercati.Core.Time;
using BotMercati.Engine.Config;
using BotMercati.Engine.Security;

namespace BotMercati.Tests.Engine;

public class LanAuthTests
{
    [Fact] public void RateLimit_FiveAttemptsPerTenMinutesPerIp_SessionsExpire()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero));
        var auth = new LanAuth(clock); var hash = PasswordHasher.Hash("Giusta-123");
        for (var i = 0; i < 5; i++) Assert.Equal("wrong_password", auth.TryLogin("192.168.1.50", "sbagliata", hash).Error);
        var blocked = auth.TryLogin("192.168.1.50", "Giusta-123", hash);
        Assert.Equal((false, "rate_limited"), (blocked.Ok, blocked.Error));
        Assert.True(auth.TryLogin("192.168.1.51", "Giusta-123", hash).Ok);                      // other IP unaffected
        Assert.Equal("password_not_set", auth.TryLogin("192.168.1.52", "x", null).Error);
        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        var ok = auth.TryLogin("192.168.1.50", "Giusta-123", hash);
        Assert.True(ok.Ok); Assert.True(auth.IsValidSession(ok.SessionId));
        Assert.False(auth.IsValidSession("nope")); Assert.False(auth.IsValidSession(null));
        clock.Advance(TimeSpan.FromHours(12) + TimeSpan.FromSeconds(1));
        Assert.False(auth.IsValidSession(ok.SessionId));
    }
}
