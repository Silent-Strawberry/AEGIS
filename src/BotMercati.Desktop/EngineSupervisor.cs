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

    readonly IClock _clock;
    DateTimeOffset? _nextAttemptAt;                                             // null = no outage in progress
    DateTimeOffset? _healthySince;

    public SupervisorPolicy(IClock clock) => _clock = clock;

    public int Attempts { get; private set; }

    public SupervisorAction OnCheck(bool healthy, EngineTaskState task, bool ownProcessAlive)
    {
        var now = _clock.UtcNow;
        if (healthy)
        {
            _nextAttemptAt = null;
            _healthySince ??= now;
            if (now - _healthySince.Value >= StableAfter) Attempts = 0;
            return SupervisorAction.None;
        }

        _healthySince = null;
        if (_nextAttemptAt is null)
        {
            _nextAttemptAt = now + RestartBackoff.Delay(Attempts);              // outage first seen: wait for the first attempt
            return SupervisorAction.None;
        }
        if (task == EngineTaskState.Running) return SupervisorAction.None;      // the scheduled task owns the engine
        if (ownProcessAlive) return SupervisorAction.None;                      // our engine is still booting
        if (now < _nextAttemptAt.Value) return SupervisorAction.None;

        Attempts++;
        _nextAttemptAt = now + RestartBackoff.Delay(Attempts);
        return task == EngineTaskState.Ready ? SupervisorAction.StartTask : SupervisorAction.StartProcess;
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
                if (healthy) _problemShown = false;

                var state = healthy ? EngineTaskState.Unknown : _task.GetState();   // COM only while the engine is down
                switch (_policy.OnCheck(healthy, state, StartedByDesktop))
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
        var p = Process.Start(new ProcessStartInfo(exe, "--headless")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
        });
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
        var accepted = await _client.ShutdownEngineAsync(ct).ConfigureAwait(false);
        DesktopLog.Write(accepted ? $"Arresto del motore richiesto (pid {p.Id})" : $"Richiesta di arresto non accettata (pid {p.Id})");
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            wait.CancelAfter(TimeSpan.FromSeconds(20));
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

    public void Dispose()
    {
        var p = _own;
        _own = null;
        p?.Dispose();                                                           // the handle only: the engine keeps running
    }
}
