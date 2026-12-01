using System.Security.Cryptography;
using BotMercati.Core.Time;
using BotMercati.Engine.Config;

namespace BotMercati.Engine.Security;

public sealed record LoginResult(bool Ok, string? SessionId, string? Error);

public sealed class LanAuth
{
    const int MaxAttempts = 5;
    static readonly TimeSpan AttemptWindow = TimeSpan.FromMinutes(10);
    static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);

    readonly IClock _clock;
    readonly object _gate = new();
    readonly Dictionary<string, List<DateTimeOffset>> _attempts = new();
    readonly Dictionary<string, DateTimeOffset> _sessions = new();

    public LanAuth(IClock clock) { _clock = clock; }

    public LoginResult TryLogin(string remoteIp, string password, string? passwordHash)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            if (!_attempts.TryGetValue(remoteIp, out var list)) _attempts[remoteIp] = list = new List<DateTimeOffset>();
            list.RemoveAll(t => now - t >= AttemptWindow);
            if (list.Count >= MaxAttempts) return new LoginResult(false, null, "rate_limited");
            list.Add(now);
            if (string.IsNullOrEmpty(passwordHash)) return new LoginResult(false, null, "password_not_set");   // final review M16
            if (!PasswordHasher.Verify(password, passwordHash)) return new LoginResult(false, null, "wrong_password");
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            _sessions[id] = now + SessionLifetime;
            return new LoginResult(true, id, null);
        }
    }

    public bool IsValidSession(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return false;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var expires)) return false;
            if (_clock.UtcNow >= expires) { _sessions.Remove(sessionId); return false; }
            return true;
        }
    }

    /// <summary>Final review M15: raised after <see cref="RevokeAll"/>; the SSE hub closes the LAN streams.</summary>
    public event Action? Revoked;

    public void RevokeAll()
    {
        lock (_gate) _sessions.Clear();
        Revoked?.Invoke();
    }
}
