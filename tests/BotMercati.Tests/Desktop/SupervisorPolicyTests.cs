using BotMercati.Desktop;
using BotMercati.Core.Time;
using BotMercati.Tests.Engine;
using System.Net;

namespace BotMercati.Tests.Desktop;

public class SupervisorPolicyTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 7, 0, 0, TimeSpan.Zero);
    const EngineTaskState NoTask = EngineTaskState.NotRegistered;
    // advances 1 s per check; returns the seconds since T0 at which OnCheck returned `want`
    static int[] Tick(SupervisorPolicy p, FakeClock c, int seconds, Func<(bool Healthy, EngineTaskState Task, bool Own)> state, SupervisorAction want)
    {
        var hits = new List<int>();
        for (var i = 0; i < seconds; i++)
        {
            c.Advance(TimeSpan.FromSeconds(1)); var s = state();
            if (p.OnCheck(s.Healthy, s.Task, s.Own) == want) hits.Add((int)(c.UtcNow - T0).TotalSeconds);
        }
        return hits.ToArray();
    }
    [Fact] public void Backoff_1_2_5_30_ThenEvery60s() =>
        Assert.Equal(new[] { 1, 2, 5, 30, 60, 60 }, new[] { 0, 1, 2, 3, 4, 50 }.Select(i => (int)RestartBackoff.Delay(i).TotalSeconds));
    [Fact] public void EngineDown_NoTask_StartsProcessOnBackoffSchedule()
    {
        var c = new FakeClock(T0); var p = new SupervisorPolicy(c);
        Assert.Equal(SupervisorAction.None, p.OnCheck(false, NoTask, false));                     // outage seen at t=0
        Assert.Equal(TimeSpan.FromSeconds(1), p.NextCheckIn());
        Assert.Equal(new[] { 1, 3, 8, 38, 98, 158 }, Tick(p, c, 200, () => (false, NoTask, false), SupervisorAction.StartProcess));
        Assert.Equal(6, p.Attempts);
    }
    [Fact] public void TaskRunning_NeverStarts_TaskReady_RunsTask_OtherStates_StartProcess()
    {
        var c = new FakeClock(T0); var p = new SupervisorPolicy(c);
        p.OnCheck(false, EngineTaskState.Running, false);
        Assert.Empty(Tick(p, c, 300, () => (false, EngineTaskState.Running, false), SupervisorAction.StartProcess));
        Assert.Equal(0, p.Attempts);
        Assert.Equal(new[] { 301 }, Tick(p, c, 1, () => (false, EngineTaskState.Ready, false), SupervisorAction.StartTask));
        foreach (var st in new[] { EngineTaskState.Disabled, EngineTaskState.Unknown })
        {
            var c2 = new FakeClock(T0); var p2 = new SupervisorPolicy(c2);
            p2.OnCheck(false, st, false);
            Assert.Equal(new[] { 1 }, Tick(p2, c2, 1, () => (false, st, false), SupervisorAction.StartProcess));
        }
    }
    [Fact] public void OwnProcessStillBooting_Waits_ThenRetriesWhenItDies()
    {
        var c = new FakeClock(T0); var p = new SupervisorPolicy(c);
        p.OnCheck(false, NoTask, false);
        Assert.Equal(new[] { 1 }, Tick(p, c, 1, () => (false, NoTask, false), SupervisorAction.StartProcess));
        Assert.Empty(Tick(p, c, 20, () => (false, NoTask, true), SupervisorAction.StartProcess));    // t=2..21 alive, not yet healthy
        Assert.Equal(new[] { 22 }, Tick(p, c, 1, () => (false, NoTask, false), SupervisorAction.StartProcess));
    }
    [Fact] public void TaskBackAtReady_AfterTwoRuns_ThirdActionStartsTheProcess_OneProblem()               // final review F27
    {
        var c = new FakeClock(T0); var p = new SupervisorPolicy(c);
        p.OnCheck(false, EngineTaskState.Ready, false);
        var actions = new List<SupervisorAction>();
        for (var i = 0; i < 40 && actions.Count < 4; i++)
        {
            c.Advance(TimeSpan.FromSeconds(1));
            if (p.OnCheck(false, EngineTaskState.Ready, actions.Count >= 3) is not SupervisorAction.None and var a) actions.Add(a);   // the task never starts it
            if (actions.Count == 3) break;
        }
        Assert.Equal(new[] { SupervisorAction.StartTask, SupervisorAction.StartTask, SupervisorAction.StartProcess }, actions);
        Assert.Equal(SupervisorPolicy.TaskCannotStartMessage, p.TakeProblem());
        Assert.Null(p.TakeProblem());                                                                       // once
        Assert.Equal("L'attività pianificata non riesce ad avviare il motore (password di Windows cambiata?): riesegui install.ps1. Il motore è stato avviato dall'app.",
            SupervisorPolicy.TaskCannotStartMessage);
        Assert.Equal(new[] { 38 }, Tick(p, c, 60, () => (false, EngineTaskState.Ready, false), SupervisorAction.StartProcess));   // the rest of the outage: the process
        Assert.Null(p.TakeProblem());
    }
    [Fact] public void TaskRunning_EngineSilentForThreeMinutes_OneProblem()                                  // final review F27
    {
        var c = new FakeClock(T0); var p = new SupervisorPolicy(c);
        p.OnCheck(false, EngineTaskState.Running, false);
        Tick(p, c, 179, () => (false, EngineTaskState.Running, false), SupervisorAction.StartProcess);
        Assert.Null(p.TakeProblem());
        Tick(p, c, 2, () => (false, EngineTaskState.Running, false), SupervisorAction.StartProcess);
        Assert.Equal("Il motore non risponde da 3 minuti", p.TakeProblem());
        Tick(p, c, 120, () => (false, EngineTaskState.Running, false), SupervisorAction.StartProcess);
        Assert.Null(p.TakeProblem());                                                                       // once per outage
        Tick(p, c, 1, () => (true, EngineTaskState.Unknown, false), SupervisorAction.StartProcess);
        p.OnCheck(false, EngineTaskState.Running, false);
        Tick(p, c, 181, () => (false, EngineTaskState.Running, false), SupervisorAction.StartProcess);
        Assert.NotNull(p.TakeProblem());                                                                    // a new outage, a new problem
    }
    [Fact] public void Backoff_ResetsOnlyAfterFiveHealthyMinutes()
    {
        var c = new FakeClock(T0); var p = new SupervisorPolicy(c);
        p.OnCheck(false, NoTask, false);
        Assert.Equal(new[] { 1, 3, 8 }, Tick(p, c, 8, () => (false, NoTask, false), SupervisorAction.StartProcess));
        Assert.Empty(Tick(p, c, 60, () => (true, NoTask, false), SupervisorAction.StartProcess));    // t=9..68: healthy 1 min, no reset
        Assert.Equal(TimeSpan.FromSeconds(5), p.NextCheckIn());
        Assert.Equal(new[] { 99 }, Tick(p, c, 40, () => (false, NoTask, false), SupervisorAction.StartProcess)); // outage at 69, 4th attempt +30 s
        Assert.Empty(Tick(p, c, 301, () => (true, NoTask, false), SupervisorAction.StartProcess));   // t=109..409: stable 5 min → reset
        Assert.Equal(0, p.Attempts);
        Assert.Equal(new[] { 411 }, Tick(p, c, 3, () => (false, NoTask, false), SupervisorAction.StartProcess));
    }
}
