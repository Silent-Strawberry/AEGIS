using System.ComponentModel;
using BotMercati.Core.Time;
using Microsoft.Win32;

namespace BotMercati.Desktop;

/// <summary>The embedded <c>botmercati.ico</c>.</summary>
internal static class AppIcon
{
    public static Icon Load(Size size)
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("BotMercati.Desktop.botmercati.ico")
            ?? throw new InvalidOperationException("Icona di Bot Mercati mancante");
        return new Icon(stream, size);
    }
}

/// <summary>
/// The tray app: icon with menu, the engine watchdog, the 2 s status poll (tooltip, halt and suggestion balloons) and the
/// main window. Exiting leaves the engine running unless this app started it and the user chooses to stop it.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    const string AppTitle = "Bot Mercati";
    const string CommandFailed = "Motore non raggiungibile: comando non inviato.";
    const string StaysInTray = "Bot Mercati resta attivo nella barra delle notifiche.";
    const string ExitQuestion = "Il motore del bot è stato avviato da questa app.\n\nVuoi fermare anche il motore?\n"
        + "Sì: il bot smette di sorvegliare i mercati (gli stop di emergenza già piazzati restano sull'exchange).\n"
        + "No: il motore resta acceso in background.";

    readonly SynchronizationContext _ui;
    readonly CancellationTokenSource _life = new();
    readonly EngineClient _client;
    readonly EngineSupervisor _supervisor;
    readonly Icon _icon;
    readonly ContextMenuStrip _menu;
    readonly ToolStripMenuItem _open, _start, _stop, _exit;
    readonly NotifyIcon _tray;
    readonly System.Windows.Forms.Timer _timer;
    readonly RegisteredWaitHandle _showWait;
    MainWindow? _window;
    EngineStatus? _lastStatus;                                                  // last non-null status (halt balloon)
    long? _lastSuggestionId;                                                    // null until the first baseline
    int _ticks;
    bool _polling, _exiting, _browserOnly, _hiddenNoticeShown;

    public TrayApp(bool showWindow, EventWaitHandle show)
    {
        _open = new ToolStripMenuItem("Apri Bot Mercati", null, (_, _) => ShowWindow());
        _start = new ToolStripMenuItem("Avvia bot", null, (_, _) => SendCommand(start: true)) { Enabled = false };
        _stop = new ToolStripMenuItem("Ferma bot", null, (_, _) => SendCommand(start: false)) { Enabled = false };
        _exit = new ToolStripMenuItem("Esci", null, (_, _) => Exit());
        _menu = new ContextMenuStrip();
        _menu.Items.AddRange(new ToolStripItem[] { _open, _start, _stop, new ToolStripSeparator(), _exit });

        // Creating the menu (a Control) installs the WinForms context on this thread; make sure of it.
        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        _ui = SynchronizationContext.Current!;

        _icon = AppIcon.Load(SystemInformation.SmallIconSize);
        _tray = new NotifyIcon { Icon = _icon, Text = TrayText.Tooltip(null), ContextMenuStrip = _menu, Visible = true };
        _tray.DoubleClick += (_, _) => ShowWindow();
        _tray.BalloonTipClicked += (_, _) => ShowWindow();

        _showWait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => Post(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        _client = new EngineClient(new SocketsHttpHandler { UseProxy = false });
        _supervisor = new EngineSupervisor(_client, new ScheduledTaskProbe(), new SupervisorPolicy(new SystemClock()));
        _supervisor.HealthChanged += healthy => Post(() => OnHealthChanged(healthy));
        _supervisor.Problem += text => Post(() => Balloon(AppTitle, text, ToolTipIcon.Warning));
        var token = _life.Token;
        _ = Task.Run(() => _supervisor.RunAsync(token));

        _timer = new System.Windows.Forms.Timer { Interval = 2000 };
        _timer.Tick += OnTick;
        _timer.Start();

        SystemEvents.SessionEnding += OnSessionEnding;
        DesktopLog.Write(showWindow ? "App desktop avviata" : "App desktop avviata nella barra delle notifiche (--tray)");
        if (showWindow) Post(ShowWindow);
    }

    void Post(Action action)
    {
        try { _ui.Post(_ => { if (!_exiting) action(); }, null); }
        catch (Exception e) when (e is InvalidOperationException or InvalidAsynchronousStateException) { }
    }

    void ShowWindow()
    {
        if (_exiting) return;
        if (_browserOnly)
        {
            MainWindow.OpenInBrowser(MainWindow.Url);
            return;
        }
        if (_window is null || _window.IsDisposed) _window = new MainWindow(OnRuntimeMissing, OnWindowHidden);
        _window.Show();
        if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
        _window.Activate();
        _window.BringToFront();
    }

    void OnRuntimeMissing(bool runtimeMissing)
    {
        // final review M27: only a missing runtime makes the browser permanent; another failure lets the next "Apri" try the window again
        var (browserOnly, message) = TrayText.WindowFallback(runtimeMissing);
        _browserOnly = browserOnly;
        Balloon(AppTitle, message, ToolTipIcon.Warning);
        Post(() =>                                                              // after the window's Load has returned
        {
            _window?.Dispose();
            _window = null;
        });
    }

    void OnWindowHidden()
    {
        if (_hiddenNoticeShown) return;
        _hiddenNoticeShown = true;
        Balloon(AppTitle, StaysInTray, ToolTipIcon.Info);
    }

    void OnHealthChanged(bool healthy)
    {
        if (healthy) _window?.OnEngineHealthy();
    }

    void Balloon(string title, string text, ToolTipIcon icon, int timeoutMs = 5000)
    {
        if (_exiting) return;
        _tray.ShowBalloonTip(timeoutMs, title, text, icon);
    }

    async void OnTick(object? sender, EventArgs e)
    {
        if (_polling || _exiting) return;
        _polling = true;
        try
        {
            var status = await _client.GetStatusAsync(_life.Token);
            if (_exiting) return;
            _tray.Text = TrayText.Tooltip(status);
            _start.Enabled = status is { Running: false };
            _start.Text = TrayText.StartLabel(status ?? _lastStatus);                // final review F28
            _stop.Enabled = status is { Running: true };
            if (status is not null)
            {
                if (TrayText.HaltBalloon(_lastStatus, status) is { } halt) Balloon(TrayText.HaltTitle, halt, ToolTipIcon.Warning, 10_000);
                _lastStatus = status;
            }

            if (++_ticks % 5 == 0 && await _client.GetPendingSuggestionsAsync(_life.Token) is { } pending && !_exiting)
            {
                var (fresh, maxId) = TrayText.NewSuggestions(_lastSuggestionId, pending);
                _lastSuggestionId = maxId;
                foreach (var s in fresh) Balloon(TrayText.SuggestionTitle, TrayText.SuggestionBalloon(s), ToolTipIcon.Info);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DesktopLog.Write($"Aggiornamento dello stato non riuscito: {ex.GetType().Name}: {ex.Message}"); }
        finally { _polling = false; }
    }

    async void SendCommand(bool start)
    {
        try
        {
            if (start)                                                          // final review F28: the same guard as the app's Avvia
            {
                switch (TrayText.StartDecisionFor(_lastStatus))
                {
                    case TrayText.StartDecision.StatusUnknown:
                        Balloon(AppTitle, TrayText.StatusUnknown, ToolTipIcon.Warning);
                        return;
                    case TrayText.StartDecision.ConfirmLive:
                        if (MessageBox.Show(TrayText.LiveStartQuestion, AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                            return;
                        break;
                }
            }
            var ok = start ? await _client.StartBotAsync(_life.Token) : await _client.StopBotAsync(_life.Token);
            if (!ok) Balloon(AppTitle, CommandFailed, ToolTipIcon.Warning);
        }
        catch (OperationCanceledException) { }
    }

    async void Exit()
    {
        if (_exiting) return;
        var stopEngine = false;
        if (_supervisor.StartedByDesktop)
        {
            var answer = _window is { Visible: true } owner
                ? MessageBox.Show(owner, ExitQuestion, "Esci da Bot Mercati", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
                : MessageBox.Show(ExitQuestion, "Esci da Bot Mercati", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (answer == DialogResult.Cancel) return;
            stopEngine = answer == DialogResult.Yes;
        }
        BeginExit();                                                            // the watchdog stops first: it must not restart the engine
        if (stopEngine)
        {
            _tray.Text = "Bot Mercati — arresto del motore…";
            try { await _supervisor.StopOwnedEngineAsync(CancellationToken.None); }
            catch (Exception e) { DesktopLog.Write($"Arresto del motore non riuscito: {e.GetType().Name}: {e.Message}"); }
        }
        FinishExit();
    }

    // Logoff or shutdown: an engine this app started gets the graceful stop before Windows ends it; no dialogs.
    void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        if (_exiting) return;
        var owned = _supervisor.StartedByDesktop;
        BeginExit();
        if (owned)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var accepted = Task.Run(() => _client.ShutdownEngineAsync(cts.Token)).Wait(TimeSpan.FromSeconds(3));
                DesktopLog.Write(accepted ? "Fine sessione: arresto del motore richiesto" : "Fine sessione: richiesta di arresto senza risposta");
            }
            catch (AggregateException) { DesktopLog.Write("Fine sessione: richiesta di arresto senza risposta"); }
        }
        FinishExit();
    }

    void BeginExit()
    {
        _exiting = true;
        _timer.Stop();
        _life.Cancel();
        foreach (var item in new[] { _open, _start, _stop, _exit }) item.Enabled = false;
    }

    void FinishExit()
    {
        SystemEvents.SessionEnding -= OnSessionEnding;
        _showWait.Unregister(null);
        _tray.Visible = false;
        _window?.Dispose();
        _window = null;
        _tray.Dispose();
        _menu.Dispose();
        _icon.Dispose();
        _timer.Dispose();
        _supervisor.Dispose();
        DesktopLog.Write("App desktop chiusa");
        ExitThread();
    }
}
