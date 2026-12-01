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
    static EngineFixture Setup(out LiveGate gate, bool backtest = true, double paperDays = 7)
    {
        var f = new EngineFixture(T0);
        f.Config.Crypto.LastTestOk = true; f.Config.Crypto.LastTestAt = T0; f.Config.Crypto.NoWithdrawAck = true; f.Config.Crypto.BudgetEur = 1_000m;
        f.Config.Security.PasswordHash = PasswordHasher.Hash("pass-1234");
        if (backtest) f.Repo.Backtests.Add(new BacktestRecord(0, T0, ["BTC/EUR"], "trend", StrategyFactory.Create(f.Config.Crypto.Strategy).ParamsHash, 0.1, -0.2, "{}"));
        gate = new LiveGate(f.Repo, f.Journal, f.State, () => f.Config, f.Clock);
        gate.RecordPaperActivity(); f.Clock.Advance(TimeSpan.FromDays(paperDays)); gate.RecordPaperActivity();
        return f;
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
        f.Clock.Advance(TimeSpan.FromDays(7)); gate.RecordPaperActivity();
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
}
