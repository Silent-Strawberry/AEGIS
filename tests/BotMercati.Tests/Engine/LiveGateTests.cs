using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;

namespace BotMercati.Tests.Engine;

public class LiveGateTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    // Everything satisfied except what the arguments break; SIMULAZIONE ran from T0 to T0 + paperDays.
    // The bot cycles at least daily: record activity after every elapsed day (gaps over 24 h restart the clock).
    static void Elapse(EngineFixture f, LiveGate gate, double days)
    {
        for (var left = TimeSpan.FromDays(days); left > TimeSpan.Zero;)
        { var step = left > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : left; f.Clock.Advance(step); gate.RecordPaperActivity(); left -= step; }
    }
    static EngineFixture Setup(out LiveGate gate, bool backtest = true, double paperDays = 7)
    {
        var f = new EngineFixture(T0);
        f.Config.Crypto.LastTestOk = true; f.Config.Crypto.LastTestAt = T0; f.Config.Crypto.NoWithdrawAck = true; f.Config.Crypto.BudgetEur = 1_000m;
        f.Config.Security.PasswordHash = PasswordHasher.Hash("pass-1234");
        if (backtest) f.Repo.Backtests.Add(new BacktestRecord(0, T0, ["BTC/EUR"], "trend", StrategyFactory.Create(f.Config.Crypto.Strategy).ParamsHash, 0.1, -0.2, "{}"));
        gate = new LiveGate(f.Repo, f.Journal, f.State, () => f.Config, f.Clock);
        gate.RecordPaperActivity(); Elapse(f, gate, paperDays);
        return f;
    }
    [Fact] public async Task Activate_ForgetsAnOldLivePeak_FirstLiveCycleDoesNotHalt()                 // final review F8
    {
        using var f = Setup(out var gate);
        var today = $"bot.daystart:live:{f.Clock.UtcNow.AddHours(1):yyyy-MM-dd}";
        f.Repo.Kv.Set("bot.peak:live", "5000"); f.Repo.Kv.Set(today, "5000");                      // an earlier REALE period with a larger budget
        Assert.True(gate.Activate("ATTIVA", "pass-1234").Ok);
        Assert.Null(f.Repo.Kv.Get("bot.peak:live")); Assert.Null(f.Repo.Kv.Get(today));
        var bot = f.NewBot(_ => new BotMercati.Tests.Core.ScriptedStrategy((s, p) => new Signal(SignalAction.None, s.Instrument.Symbol, 0m, 0m, OrderPurpose.Entry, "x")));
        f.State.Running = true; f.State.Save(f.Repo);
        f.Quote("BTC/EUR", 100m); await bot.RunCycleAsync(default);
        Assert.False(f.State.Halted);
    }
    [Fact] public void FreshInstall_NotEligible_SixChecksInOrder()
    {
        using var f = new EngineFixture(T0);
        f.Config.Crypto.BudgetEur = 0m;
        var r = new LiveGate(f.Repo, f.Journal, f.State, () => f.Config, f.Clock).Evaluate();
        Assert.False(r.Eligible);
        Assert.Equal(new[] { "connection", "noWithdraw", "budget", "password", "backtest", "paper7d" }, r.Checks.Select(c => c.Id));
        Assert.All(r.Checks, c => Assert.False(c.Ok));
    }
    [Theory, InlineData("connection"), InlineData("noWithdraw"), InlineData("budget"), InlineData("password"), InlineData("backtest"), InlineData("paper7d")]
    public void SingleFailingCheck_BlocksEligibility(string broken)
    {
        using var f = Setup(out var gate, backtest: broken != "backtest", paperDays: broken == "paper7d" ? 6.9 : 7);
        if (broken == "connection") f.Config.Crypto.LastTestOk = false;
        if (broken == "noWithdraw") f.Config.Crypto.NoWithdrawAck = false;
        if (broken == "budget") f.Config.Crypto.BudgetEur = 0m;
        if (broken == "password") f.Config.Security.PasswordHash = null;
        var r = gate.Evaluate();
        Assert.False(r.Eligible); Assert.Equal(broken, Assert.Single(r.Checks, c => !c.Ok).Id);
    }
    [Fact] public void Eligible_AfterSevenDays_ChangedLimitsRestartTheClock()
    {
        using var f = Setup(out var gate);
        Assert.True(gate.Evaluate().Eligible);
        // P38: equal limits hash equal whatever the decimal scale (UI numbers vs stored 0.10m)
        Assert.Equal(LiveGate.LimitsHash(f.Config.Risk), LiveGate.LimitsHash(f.Config.Risk with { MaxPositionWeight = 0.1m, MaxCryptoShareOfWealth = 0.2m }));
        f.Config.Risk = f.Config.Risk with { MaxPositionWeight = 0.1m, MaxCryptoShareOfWealth = 0.2m }; gate.RecordPaperActivity();
        Assert.True(gate.Evaluate().Eligible);
        f.Config.Risk = f.Config.Risk with { MaxOrderEur = 400m }; gate.RecordPaperActivity();
        Assert.False(gate.Evaluate().Checks.Single(c => c.Id == "paper7d").Ok);
        Elapse(f, gate, 7);
        Assert.True(gate.Evaluate().Eligible);
    }
    [Fact] public void Activate_Refusals_ModeStaysPaper()
    {
        using var f = Setup(out var gate, paperDays: 6);
        Assert.Equal("confirm_required", gate.Activate("attiva", "pass-1234").Error);
        var a = gate.Activate("ATTIVA", "pass-1234");
        Assert.Equal((false, "live_not_allowed"), (a.Ok, a.Error)); Assert.Contains(a.Gate.Checks, c => c.Id == "paper7d" && !c.Ok);
        f.Clock.Advance(TimeSpan.FromDays(1)); gate.RecordPaperActivity();
        Assert.Equal("wrong_password", gate.Activate("ATTIVA", "sbagliata").Error);
        Assert.Equal(BotMode.Paper, BotState.Load(f.Repo, f.Clock).Mode);
    }
    [Fact] public void Activate_PersistsLive_StopsBot_DoesNotCopyPaperPortfolio_PaperAlwaysAllowed()
    {
        using var f = Setup(out var gate);
        f.Repo.Positions.Upsert(new PositionState("BTC/EUR", 1m, 100m, 100m, 9m, 0, "trend", true), isPaper: true);
        Assert.True(gate.Activate("ATTIVA", "pass-1234").Ok);
        var st = BotState.Load(f.Repo, f.Clock);
        Assert.Equal((BotMode.Live, false), (st.Mode, st.Running));
        Assert.Empty(f.Repo.Positions.All(isPaper: false)); Assert.Single(f.Repo.Positions.All(isPaper: true));
        Assert.Contains("REALE", Assert.Single(f.Repo.Journal.Query(kind: "mode")).Message);
        f.Config.Security.PasswordHash = null;                            // going back to paper never needs checks or a password
        gate.SwitchToPaper("ui");
        Assert.Equal(BotMode.Paper, BotState.Load(f.Repo, f.Clock).Mode); Assert.Equal(2, f.Repo.Journal.Query(kind: "mode").Count);
    }
    static string Paper7d(LiveGate g) => g.Evaluate().Checks.Single(c => c.Id == "paper7d").Detail;

    [Fact] public void GapOverTwentyFourHours_RestartsTheClock_AndJournalsOnce()
    {
        using var f = Setup(out var gate);
        Assert.True(gate.Evaluate().Eligible);
        f.Clock.Advance(TimeSpan.FromHours(25)); gate.RecordPaperActivity();
        Assert.False(gate.Evaluate().Checks.Single(c => c.Id == "paper7d").Ok);
        Assert.Equal("0,0 giorni su 7", Paper7d(gate));
        Assert.Single(f.Repo.Journal.Query(kind: "alert"), e => e.Message.Contains("interrotta per più di 24 ore"));
    }
    [Fact] public void GapOfExactlyTwentyFourHours_IsTolerated()
    {
        using var f = Setup(out var gate);
        f.Clock.Advance(TimeSpan.FromHours(24)); gate.RecordPaperActivity();
        Assert.True(gate.Evaluate().Eligible);
    }
    [Fact] public void Detail_FloorsToOneDecimal_ItalianFormat()
    {
        using var f = Setup(out var gate, paperDays: 6.96);
        Assert.Equal("6,9 giorni su 7", Paper7d(gate));
    }
    [Fact] public void RecordPaperActivity_IgnoredWhenStopped()
    {
        using var f = new EngineFixture(T0);
        f.State.Running = false; f.State.Save(f.Repo);
        var gate = new LiveGate(f.Repo, f.Journal, f.State, () => f.Config, f.Clock);
        gate.RecordPaperActivity();
        Assert.Null(f.Repo.Kv.Get("paper.since")); Assert.Null(f.Repo.Kv.Get("paper.last_seen")); Assert.Null(f.Repo.Kv.Get("paper.fingerprint"));
    }
    [Fact] public void DeletingTheFingerprint_RestartsTheClock()
    {
        using var f = Setup(out var gate);
        Assert.True(gate.Evaluate().Eligible);
        f.Repo.Kv.Delete("paper.fingerprint");                           // paper reset (Task 21)
        gate.RecordPaperActivity();
        Assert.False(gate.Evaluate().Checks.Single(c => c.Id == "paper7d").Ok);
        Assert.Equal(f.Clock.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture), f.Repo.Kv.Get("paper.since"));
    }
    [Fact] public void SwitchToPaper_StopsARunningBot()
    {
        using var f = Setup(out var gate);
        Assert.True(f.State.Running);
        gate.SwitchToPaper("ui");
        Assert.False(BotState.Load(f.Repo, f.Clock).Running);
    }
    [Fact] public void Activate_WhenAlreadyLive_ChangesNothing()
    {
        using var f = Setup(out var gate);
        Assert.True(gate.Activate("ATTIVA", "pass-1234").Ok);
        f.State.Running = true; f.State.Save(f.Repo);                    // user pressed Avvia
        Assert.True(gate.Activate("", "").Ok);
        Assert.True(BotState.Load(f.Repo, f.Clock).Running); Assert.Single(f.Repo.Journal.Query(kind: "mode"));
    }
    [Fact] public void Activate_WhenSaveFails_LeavesInMemoryStateUnchanged_AndDoesNotJournal()
    {
        using var f = Setup(out var gate);
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={f.Dir.File("bm.db")}"))
        {
            c.Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER no_mode_i BEFORE INSERT ON kv WHEN NEW.key='bot.mode' BEGIN SELECT RAISE(ABORT,'boom'); END;" +
                              "CREATE TRIGGER no_mode_u BEFORE UPDATE ON kv WHEN NEW.key='bot.mode' BEGIN SELECT RAISE(ABORT,'boom'); END;";
            cmd.ExecuteNonQuery();
        }
        Assert.ThrowsAny<Exception>(() => gate.Activate("ATTIVA", "pass-1234"));
        Assert.Equal((BotMode.Paper, true), (f.State.Mode, f.State.Running));
        Assert.Empty(f.Repo.Journal.Query(kind: "mode"));
        Assert.Equal(BotMode.Paper, BotState.Load(f.Repo, f.Clock).Mode);
    }
}
