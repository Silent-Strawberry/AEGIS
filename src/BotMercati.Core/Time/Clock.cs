namespace BotMercati.Core.Time;

public interface IClock { DateTimeOffset UtcNow { get; } }

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public sealed class FakeClock : IClock
{
    private readonly object _gate = new();
    private DateTimeOffset _now;

    public FakeClock(DateTimeOffset start) { _now = start.ToUniversalTime(); }

    public DateTimeOffset UtcNow { get { lock (_gate) return _now; } }

    public void Advance(TimeSpan d) { lock (_gate) _now = _now.Add(d); }

    public void Set(DateTimeOffset t) { lock (_gate) _now = t.ToUniversalTime(); }
}