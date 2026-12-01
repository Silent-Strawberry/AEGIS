using System.ComponentModel;
using System.Diagnostics;
using BotMercati.Core.Time;

namespace BotMercati.Desktop;

/// <summary>Wait before the next engine start attempt: 1, 2, 5, 30 s, then every 60 s.</summary>
public static class RestartBackoff
{
    public static TimeSpan Delay(int attemptsSoFar) => TimeSpan.FromSeconds(attemptsSoFar switch
    {
        <= 0 => 1,
        1 => 2,
        2 => 5,
        3 => 30,
        _ => 60,
    });
}

public enum EngineTaskState { NotRegistered, Unknown, Disabled, Ready, Running }

public enum SupervisorAction { None, StartTask, StartProcess }

/// <summary>
/// The watchdog's decisions, without IO: when to start the engine and how (the scheduled task when it is ready, else a
/// process). A running scheduled task owns the engine and is never doubled; the backoff resets after 5 healthy minutes.
/// </summary>
public sealed class SupervisorPolicy
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5), StableAfter = TimeSpan.FromMinutes(5);
    static readonly TimeSpan MinCheck = TimeSpan.FromSeconds(1);
    // final review F27: a queued task run is not a started engine
    static readonly TimeSpan TaskGiveUpAfter = TimeSpan.FromSeconds(60), SilentRunningAfter = TimeSpan.FromMinutes(3);
    const int MaxTaskStarts = 2;
    public const string TaskCannotStartMessage =
        "L'attività pianificata non riesce ad avviare il motore (password di Windows cambiata?): riesegui install.ps1. Il motore è stato avviato dall'app.";

    readonly IClock _clock;
    DateTimeOffset? _nextAttemptAt;                                             // null = no outage in progress
    DateTimeOffset? _healthySince;
    DateTimeOffset? _outageSince;
    int _taskStarts;                                                            // StartTask decisions not followed by health
    DateTimeOffset? _firstTaskStartAt;
    bool _taskGivenUp, _silentReported;
    string? _problem;

    public SupervisorPolicy(IClock clock) => _clock = clock;

    public int Attempts { get; private set; }

    /// <summary>Final review F27: a problem the user must see (raised once per outage), or null; reading it clears it.</summary>
    public string? TakeProblem() { var p = _problem; _problem = null; return p; }

    public SupervisorAction OnCheck(bool healthy, EngineTaskState task, bool ownProcessAlive)
    {
        var now = _clock.UtcNow;
        if (healthy)
        {
            _nextAttemptAt = null;
            _healthySince ??= now;
            if (now - _healthySince.Value >= StableAfter) Attempts = 0;
            (_outageSince, _taskStarts, _firstTaskStartAt, _taskGivenUp, _silentReported) = (null, 0, null, false, false);
            return SupervisorAction.None;
        }

        _healthySince = null;
        _outageSince ??= now;
        if (_nextAttemptAt is null)
        {
            _nextAttemptAt = now + RestartBackoff.Delay(Attempts);              // outage first seen: wait for the first attempt
            return SupervisorAction.None;
        }
        if (task == EngineTaskState.Running)                                     // the scheduled task owns the engine
        {
            if (!_silentReported && now - _outageSince.Value >= SilentRunningAfter)
            {
                _silentReported = true;
                _problem = $"Il motore non risponde da {(int)(now - _outageSince.Value).TotalMinutes} minuti";
            }
            return SupervisorAction.None;
        }
        if (ownProcessAlive) return SupervisorAction.None;                      // our engine is still booting
        if (now < _nextAttemptAt.Value) return SupervisorAction.None;

        Attempts++;
        _nextAttemptAt = now + RestartBackoff.Delay(Attempts);
        if (task != EngineTaskState.Ready || _taskGivenUp) return SupervisorAction.StartProcess;
        // final review F27: after 2 task runs, or 60 s with the task back at Ready, the app starts the engine for the rest of the outage
        if (_taskStarts >= MaxTaskStarts || (_firstTaskStartAt is { } first && now - first >= TaskGiveUpAfter))
        {
            _taskGivenUp = true;
            _problem = TaskCannotStartMessage;
            return SupervisorAction.StartProcess;
        }
        _taskStarts++;
        _firstTaskStartAt ??= now;
        return SupervisorAction.StartTask;
    }

    public TimeSpan NextCheckIn()
    {
        if (_nextAttemptAt is not { } next) return CheckInterval;
        var wait = next - _clock.UtcNow;
        return wait < MinCheck ? MinCheck : wait > CheckInterval ? CheckInterval : wait;
    }
}

/// <summary>
/// Keeps the engine up while the desktop runs: health every 5 s (1–5 s during an outage), the scheduled task when it is
/// registered and ready, else <c>BotMercati.Engine.exe --headless</c>. A second engine exits on its mutex (code 2), so a
/// wrong guess is harmless. Only an engine this app started is ever stopped by it.
/// </summary>
public sealed class EngineSupervisor : IDisposable
{
    public const string MissingEngineMessage = "BotMercati.Engine.exe non trovato: reinstalla Bot Mercati.";

    readonly EngineClient _client;
    readonly IScheduledTaskProbe _task;
    readonly SupervisorPolicy _policy;
    volatile Process? _own;
    bool? _healthy;
    bool _problemShown;                                                         // the missing-exe problem, once per outage
    bool _startFailedShown;                                                     // final review F27: Process.Start threw, once per outage

    public EngineSupervisor(EngineClient client, IScheduledTaskProbe task, SupervisorPolicy policy)
    {
        _client = client; _task = task; _policy = policy;
    }

    /// <summary>Raised on the supervisor's thread when the engine's health changes (also on the first check).</summary>
    public event Action<bool>? HealthChanged;

    /// <summary>A problem the user must act on (Italian text), raised on the supervisor's thread.</summary>
    public event Action<string>? Problem;

    /// <summary>True while an engine process started by this app is running.</summary>
    public bool StartedByDesktop
    {
        get
        {
            var p = _own;
            if (p is null) return false;
            try { return !p.HasExited; }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return false; }
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var healthy = await _client.IsHealthyAsync(ct).ConfigureAwait(false);
                if (_healthy != healthy)
                {
                    _healthy = healthy;
                    DesktopLog.Write(healthy ? "Motore raggiungibile" : "Motore non raggiungibile");
                    HealthChanged?.Invoke(healthy);
                }
                if (healthy) { _problemShown = false; _startFailedShown = false; }

                var state = healthy ? EngineTaskState.Unknown : _task.GetState();   // COM only while the engine is down
                var action = _policy.OnCheck(healthy, state, StartedByDesktop);
                if (_policy.TakeProblem() is { } problem)                          // final review F27
                {
                    DesktopLog.Write(problem);
                    Problem?.Invoke(problem);
                }
                switch (action)
                {
                    case SupervisorAction.StartTask:
                        if (_task.TryRun()) DesktopLog.Write("Motore avviato con l'attività pianificata");
                        else StartProcess();
                        break;
                    case SupervisorAction.StartProcess:
                        StartProcess();
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { DesktopLog.Write($"Sorveglianza del motore: {e.GetType().Name}: {e.Message}"); }

            try { await Task.Delay(_policy.NextCheckIn(), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    void StartProcess()
    {
        var exe = DesktopPaths.EngineExe;
        if (!File.Exists(exe))
        {
            if (_problemShown) return;
            _problemShown = true;
            DesktopLog.Write($"Motore non trovato: {exe}");
            Problem?.Invoke(MissingEngineMessage);
            return;
        }
        Process? p;
        try
        {
            p = Process.Start(new ProcessStartInfo(exe, "--headless")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            });
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            DesktopLog.Write($"Avvio del motore non riuscito: {e.Message}");
            if (!_startFailedShown) { _startFailedShown = true; Problem?.Invoke($"Avvio del motore non riuscito: {e.Message}"); }   // final review F27
            return;
        }
        if (p is null) return;
        var old = _own;
        _own = p;
        old?.Dispose();
        DesktopLog.Write($"Motore avviato dall'app (pid {p.Id})");
    }

    /// <summary>
    /// Only for an engine this app started: graceful shutdown (<c>POST /api/engine/shutdown</c>), up to 20 s for it to exit,
    /// then <c>Kill()</c> of that one process as a last resort. True when it is no longer running; false when there was none.
    /// </summary>
    public async Task<bool> StopOwnedEngineAsync(CancellationToken ct)
    {
        var p = _own;
        if (p is null || !StartedByDesktop) return false;
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        // final review M26: a busy engine may refuse or miss the first request; ask every second until it accepts or exits
        var accepted = await RequestShutdownAsync(_client.ShutdownEngineAsync, () => !StartedByDesktop, TimeSpan.FromSeconds(1), ShutdownDeadline, ct).ConfigureAwait(false);
        DesktopLog.Write(accepted ? $"Arresto del motore richiesto (pid {p.Id})" : $"Richiesta di arresto non accettata (pid {p.Id})");
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var left = ShutdownDeadline - deadline.Elapsed;
            wait.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            try
            {
                await p.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                DesktopLog.Write($"Motore arrestato (pid {p.Id}, codice {p.ExitCode})");
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        DesktopLog.Write($"Il motore non si è fermato entro 20 s: processo terminato (pid {p.Id})");
        try
        {
            p.Kill();
            return p.WaitForExit(5000);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return StartedByDesktop is false; }
    }

    static readonly TimeSpan ShutdownDeadline = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Final review M26: sends the graceful shutdown every <paramref name="every"/> until it is accepted, the engine has exited or
    /// <paramref name="deadline"/> has passed. True when it was accepted.
    /// </summary>
    internal static async Task<bool> RequestShutdownAsync(Func<CancellationToken, Task<bool>> shutdown, Func<bool> exited, TimeSpan every, TimeSpan deadline,
        CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (await shutdown(ct).ConfigureAwait(false)) return true;
            if (exited() || sw.Elapsed + every >= deadline) return false;
            await Task.Delay(every, ct).ConfigureAwait(false);
            if (exited()) return false;
        }
    }

    public void Dispose()
    {
        var p = _own;
        _own = null;
        p?.Dispose();                                                           // the handle only: the engine keeps running
    }
}
