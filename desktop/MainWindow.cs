using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Aegis.Desktop;

/// <summary>
/// La finestra di AEGIS: un WebView2 sull'interfaccia del motore locale, come la finestra di BotMercati.
/// Dentro si carica solo l'indirizzo del motore; gli altri link web si aprono nel browser predefinito.
/// Senza il Runtime WebView2 l'interfaccia si apre nel browser e questa finestra tiene acceso il motore.
/// </summary>
internal sealed class MainWindow : Form
{
    static readonly Color Background = ColorTranslator.FromHtml("#050507");
    readonly EngineHost _engine = new();
    readonly EventWaitHandle _show;
    readonly Label _status;
    readonly CancellationTokenSource _cts = new();
    readonly NotifyIcon _tray;
    readonly ContextMenuStrip _trayMenu;
    WebView2? _web;
    bool _allowClose;
    bool _trayNotified;

    public MainWindow(EventWaitHandle show)
    {
        _show = show;
        Text = "AEGIS";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { /* icona predefinita */ }
        ClientSize = new Size(1440, 900);
        MinimumSize = new Size(1024, 700);
        BackColor = Background;
        ForeColor = ColorTranslator.FromHtml("#a1a1aa");
        StartPosition = FormStartPosition.CenterScreen;
        _status = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 12f),
            Text = "Avvio di AEGIS…",
        };
        Controls.Add(_status);
        _trayMenu = new ContextMenuStrip();
        var openItem = new ToolStripMenuItem("Apri AEGIS", null, (_, _) => RestoreFromTray())
        {
            Font = new Font(SystemFonts.MenuFont ?? Font, FontStyle.Bold),
        };
        var browserItem = new ToolStripMenuItem("Apri nel browser", null, (_, _) => OpenInBrowser(_engine.Url));
        var exitItem = new ToolStripMenuItem("Esci (chiudi AEGIS)", null, (_, _) =>
        {
            _allowClose = true;
            Close();
        });
        _trayMenu.Items.AddRange([openItem, browserItem, new ToolStripSeparator(), exitItem]);
        _tray = new NotifyIcon
        {
            Icon = Icon ?? SystemIcons.Application,
            Text = "AEGIS — attivo in background",
            ContextMenuStrip = _trayMenu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => RestoreFromTray();
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) RestoreFromTray(); };
        // seconda apertura dell'app: porta avanti questa finestra (anche se ridotta nell'area di notifica)
        var wait = new Thread(() =>
        {
            while (true)
            {
                try { _show.WaitOne(); } catch { return; }
                if (IsDisposed) return;
                try { BeginInvoke(RestoreFromTray); } catch { return; }
            }
        }) { IsBackground = true };
        wait.Start();
    }

    void RestoreFromTray()
    {
        if (IsDisposed) return;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        BringToFront();
        Activate();
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _status.Text = "Avvio del motore di AEGIS…";
        var error = await _engine.StartAsync(_cts.Token);
        if (IsDisposed) return;
        if (error is not null)
        {
            _status.ForeColor = ColorTranslator.FromHtml("#f43f5e");
            _status.Text = error;
            return;
        }
        _status.Text = "Carico l'interfaccia…";
        await InitWebViewAsync();
    }

    async Task InitWebViewAsync()
    {
        try
        {
            string? version;
            try { version = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch (WebView2RuntimeNotFoundException) { version = null; }
            if (string.IsNullOrEmpty(version)) { FallBackToBrowser("Runtime WebView2 non installato"); return; }

            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AEGIS", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, data);
            if (IsDisposed) return;
            _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Background };
            Controls.Add(_web);
            _web.BringToFront();
            await _web.EnsureCoreWebView2Async(env);
            if (IsDisposed) return;
            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.DocumentTitleChanged += (_, _) => Text = core.DocumentTitle is { Length: > 0 } t ? t : "AEGIS";
            core.Navigate(_engine.Url);
        }
        catch (Exception ex) when (!IsDisposed)
        {
            FallBackToBrowser($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    void FallBackToBrowser(string why)
    {
        _status.Text = $"{why}.\nL'interfaccia di AEGIS è aperta nel browser predefinito ({_engine.Url}).\nTieni aperta questa finestra: chiudendola si ferma AEGIS.";
        OpenInBrowser(_engine.Url);
    }

    bool IsEngine(string? uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttp && u.Host == "127.0.0.1" && u.Port == _engine.Port;

    void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (IsEngine(e.Uri)) return;
        e.Cancel = true;
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)) OpenInBrowser(e.Uri);
    }

    void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (IsEngine(e.Uri)) _web?.CoreWebView2?.Navigate(e.Uri);
        else if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)) OpenInBrowser(e.Uri);
    }

    static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { /* nessun browser */ }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!_trayNotified)
            {
                _trayNotified = true;
                _tray.ShowBalloonTip(2500, "AEGIS", "AEGIS resta attivo nell'area di notifica. Clicca l'icona per riaprirlo o tasto destro → Esci.", ToolTipIcon.Info);
            }
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _tray.Visible = false;
        _tray.Dispose();
        _trayMenu.Dispose();
        _cts.Cancel();
        _engine.Dispose();
        base.OnFormClosed(e);
    }
}
