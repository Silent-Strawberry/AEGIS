using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace BotMercati.Desktop;

/// <summary>
/// The app window: one WebView2 on <c>http://127.0.0.1:8790/</c> with its own profile in <see cref="DesktopPaths.WebView2"/>.
/// Only the engine's origin loads inside; other web links open in the default browser; everything else is blocked.
/// Without the WebView2 Runtime the UI opens in the default browser and the tray keeps working.
/// </summary>
internal sealed class MainWindow : Form
{
    public const string Url = EngineClient.BaseUrl + "/";
    public const string RuntimeMissingMessage = "Runtime WebView2 non trovato: Bot Mercati si apre nel browser predefinito.";
    public const string WindowFailedMessage = "Finestra non disponibile: interfaccia aperta nel browser";
    static readonly Color Background = ColorTranslator.FromHtml("#050507");

    readonly Action<bool> _runtimeMissing;
    readonly Action _hiddenByUser;
    WebView2? _web;
    bool _needsReload;

    /// <param name="runtimeMissing">Called once when WebView2 cannot be used (the browser was already opened): true = the runtime is not
    /// installed (browser only from now on), false = another failure (final review M27: the next "Apri" tries the window again).</param>
    /// <param name="hiddenByUser">Called when the user closes the window (it is hidden, not closed).</param>
    public MainWindow(Action<bool> runtimeMissing, Action hiddenByUser)
    {
        _runtimeMissing = runtimeMissing;
        _hiddenByUser = hiddenByUser;
        Text = "Bot Mercati";
        Icon = AppIcon.Load(SystemInformation.IconSize);
        ClientSize = new Size(1440, 900);
        MinimumSize = new Size(1024, 700);
        BackColor = Background;
        StartPosition = FormStartPosition.CenterScreen;
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await InitWebViewAsync();
    }

    async Task InitWebViewAsync()
    {
        try
        {
            string? version;
            try { version = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch (WebView2RuntimeNotFoundException) { version = null; }
            if (string.IsNullOrEmpty(version))
            {
                FallBackToBrowser("WebView2 Runtime assente", runtimeMissing: true);
                return;
            }

            var env = await CoreWebView2Environment.CreateAsync(null, DesktopPaths.WebView2);
            if (IsDisposed) return;
            _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Background };
            Controls.Add(_web);
            await _web.EnsureCoreWebView2Async(env);
            if (IsDisposed) return;

            var core = _web.CoreWebView2;
            var settings = core.Settings;
#if DEBUG
            settings.AreDevToolsEnabled = true;
#else
            settings.AreDevToolsEnabled = false;
#endif
            settings.IsStatusBarEnabled = false;
            settings.IsGeneralAutofillEnabled = false;                          // API keys and the app password are never stored by the profile
            settings.IsPasswordAutosaveEnabled = false;
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.NavigationCompleted += (_, a) => { if (!a.IsSuccess) _needsReload = true; };
            core.Navigate(Url);
            DesktopLog.Write($"Finestra aperta (WebView2 {version})");
        }
        catch (Exception e) when (!IsDisposed)
        {
            FallBackToBrowser($"{e.GetType().Name}: {e.Message}", runtimeMissing: false);
        }
    }

    void FallBackToBrowser(string why, bool runtimeMissing)
    {
        DesktopLog.Write($"WebView2 non disponibile ({why}): interfaccia aperta nel browser predefinito");
        OpenInBrowser(Url);
        _runtimeMissing(runtimeMissing);
    }

    /// <summary>The engine is reachable again: reload the UI if its last navigation failed.</summary>
    public void OnEngineHealthy()
    {
        if (!_needsReload || _web?.CoreWebView2 is not { } core) return;
        _needsReload = false;
        core.Navigate(Url);
    }

    void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        var verdict = NavigationPolicy.Classify(e.Uri);
        if (verdict == NavigationVerdict.Allow) return;
        e.Cancel = true;
        if (verdict == NavigationVerdict.OpenExternal) OpenInBrowser(e.Uri);
    }

    void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        switch (NavigationPolicy.Classify(e.Uri))
        {
            case NavigationVerdict.Allow: _web?.CoreWebView2?.Navigate(e.Uri); break;
            case NavigationVerdict.OpenExternal: OpenInBrowser(e.Uri); break;
        }
    }

    /// <summary>Shell-opens an http(s) address in the default browser (never logged: it may carry the session token).</summary>
    public static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { DesktopLog.Write($"Browser non avviato: {e.Message}"); }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            _hiddenByUser();
            return;
        }
        base.OnFormClosing(e);
    }
}
