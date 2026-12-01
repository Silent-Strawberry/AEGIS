using System.Globalization;

namespace BotMercati.Desktop;

/// <summary>Italian texts of the tray icon: tooltip and balloons (it-IT numbers as <c>ItalianNumber</c> formats them).</summary>
public static class TrayText
{
    public const string HaltTitle = "Bot Mercati — blocco di rischio", SuggestionTitle = "Bot Mercati — nuovo ordine suggerito";

    const int TooltipMax = 63;                                                  // NotifyIcon.Text limit
    const string DefaultHaltReason = "limite di rischio raggiunto";

    static readonly NumberFormatInfo It = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = ".", NumberGroupSizes = [3], NegativeSign = "-" };

    public const string StatusUnknown = "Stato del motore non disponibile, riprova";
    public const string LiveStartQuestion = "Avviare il bot in modalità REALE? Invierà ordini veri sull'exchange.";

    /// <summary>Final review F28: what "Avvia bot" must do first.</summary>
    public enum StartDecision { StatusUnknown, ConfirmLive, Start }

    /// <summary>Final review F28: never start without knowing the mode; REALE asks first (as the app does).</summary>
    public static StartDecision StartDecisionFor(EngineStatus? status) =>
        status is null ? StartDecision.StatusUnknown : status.Mode == "live" ? StartDecision.ConfirmLive : StartDecision.Start;

    /// <summary>Final review F28: the menu item says when it starts REALE trading.</summary>
    public static string StartLabel(EngineStatus? status) => status?.Mode == "live" ? "Avvia bot (REALE)" : "Avvia bot";

    /// <summary>Final review M27: a missing WebView2 runtime makes the browser permanent; any other failure only this time.</summary>
    public static (bool BrowserOnly, string Message) WindowFallback(bool runtimeMissing) => runtimeMissing
        ? (true, MainWindow.RuntimeMissingMessage)
        : (false, MainWindow.WindowFailedMessage);

    public static string Tooltip(EngineStatus? status)
    {
        var text = status is null
            ? "Bot Mercati — motore non raggiungibile"
            : $"Bot Mercati — {ModeLabel(status.Mode)} — {(status.Halted ? "bloccato" : status.Running ? "attivo" : "fermo")}";
        return text.Length > TooltipMax ? text[..TooltipMax] : text;
    }

    static string ModeLabel(string mode) => mode switch
    {
        "paper" => "SIMULAZIONE",
        "live" => "REALE",
        _ => mode,
    };

    /// <summary>The balloon text when the bot is halted now and was not halted (or not known) before; otherwise null.</summary>
    public static string? HaltBalloon(EngineStatus? previous, EngineStatus current)
    {
        if (!current.Halted || previous is { Halted: true }) return null;
        var reason = string.IsNullOrWhiteSpace(current.HaltReason) ? DefaultHaltReason : current.HaltReason.Trim();
        return $"Bot bloccato: {reason}. Lo sblocco si fa solo dall'app.";
    }

    /// <summary>First call (null): baseline, nothing is new. Later: suggestions with an id above the last seen one.</summary>
    public static (IReadOnlyList<PendingSuggestion> New, long MaxId) NewSuggestions(long? lastSeenMaxId, IReadOnlyList<PendingSuggestion> pending)
    {
        var max = pending.Count == 0 ? 0 : pending.Max(s => s.Id);
        if (lastSeenMaxId is not { } last) return ([], max);
        return (pending.Where(s => s.Id > last).OrderBy(s => s.Id).ToList(), Math.Max(last, max));
    }

    public static string SuggestionBalloon(PendingSuggestion s)
    {
        var verb = string.Equals(s.Side, "sell", StringComparison.OrdinalIgnoreCase) ? "Vendi" : "Acquista";
        var currency = s.Symbol.EndsWith(".MI", StringComparison.OrdinalIgnoreCase) ? "€" : "USD";
        return $"{verb} {s.Quantity.ToString("#,##0.########", It)} {s.Symbol} con limite {s.LimitPrice.ToString("#,##0.00#", It)} {currency}: eseguilo sul broker e confermalo.";
    }
}
