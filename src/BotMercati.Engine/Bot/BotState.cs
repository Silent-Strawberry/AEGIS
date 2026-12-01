using System.Globalization;
using BotMercati.Core.Time;
using BotMercati.Engine.Data;

namespace BotMercati.Engine.Bot;

public enum BotMode { Paper, Live }

/// <summary>
/// Shared bot state persisted in kv: <c>bot.mode</c> ("paper"/"live", default paper), <c>bot.running</c> ("1" = running,
/// default stopped), <c>bot.halted</c>, <c>bot.halt_reason</c>, <c>bot.anomaly_until</c> (round-trip "O").
/// </summary>
public sealed class BotState
{
    const string ModeKey = "bot.mode", RunningKey = "bot.running", HaltedKey = "bot.halted", ReasonKey = "bot.halt_reason", AnomalyKey = "bot.anomaly_until";

    public BotMode Mode { get; set; }
    public bool Halted { get; set; }
    public string? HaltReason { get; set; }
    public bool Running { get; set; }
    public DateTimeOffset? AnomalyPauseUntil { get; set; }
    public DateTimeOffset StartedAt { get; set; }

    /// <summary>Paper and live rows never mix: every row and kv account tag is keyed by this.</summary>
    public bool IsPaper => Mode == BotMode.Paper;

    public static BotState Load(Repositories repo, IClock clock)
    {
        var kv = repo.Kv;
        return new BotState
        {
            Mode = kv.Get(ModeKey) == "live" ? BotMode.Live : BotMode.Paper,
            Running = kv.Get(RunningKey) == "1",
            Halted = kv.Get(HaltedKey) == "1",
            HaltReason = kv.Get(ReasonKey),
            AnomalyPauseUntil = DateTimeOffset.TryParseExact(kv.Get(AnomalyKey), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null,
            StartedAt = clock.UtcNow,
        };
    }

    public void Save(Repositories repo)
    {
        var kv = repo.Kv;
        kv.Set(RunningKey, Running ? "1" : "0");   // running before mode: a failed save never leaves "live + running"
        kv.Set(ModeKey, Mode == BotMode.Live ? "live" : "paper");
        kv.Set(HaltedKey, Halted ? "1" : "0");
        if (HaltReason is null) kv.Delete(ReasonKey); else kv.Set(ReasonKey, HaltReason);
        if (AnomalyPauseUntil is { } until) kv.Set(AnomalyKey, until.ToString("O", CultureInfo.InvariantCulture)); else kv.Delete(AnomalyKey);
    }
}

/// <summary>
/// Final review F8: the halt references of an account (kv <c>bot.peak:{acct}</c> and today's <c>bot.daystart:{acct}:{yyyy-MM-dd}</c>)
/// move with a deposit or a withdrawal (a budget edit, an assigned-holding edit), so only trading results can trigger a halt.
/// </summary>
internal static class HaltReferences
{
    public static string PeakKey(string acct) => $"bot.peak:{acct}";
    public static string DayStartKey(string acct, DateOnly romeDay) => $"bot.daystart:{acct}:{romeDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    /// <summary>Adds <paramref name="delta"/> to the keys that exist; true when at least one moved.</summary>
    public static bool Shift(KvRepository kv, string acct, DateOnly romeDay, decimal delta)
    {
        if (delta == 0m) return false;
        var moved = false;
        foreach (var key in new[] { PeakKey(acct), DayStartKey(acct, romeDay) })
        {
            if (!decimal.TryParse(kv.Get(key), NumberStyles.Number, CultureInfo.InvariantCulture, out var v)) continue;
            kv.Set(key, (v + delta).ToString(CultureInfo.InvariantCulture));
            moved = true;
        }
        return moved;
    }

    /// <summary>Both references restart from the next equity reading.</summary>
    public static void Forget(KvRepository kv, string acct, DateOnly romeDay)
    {
        kv.Delete(PeakKey(acct));
        kv.Delete(DayStartKey(acct, romeDay));
    }
}
