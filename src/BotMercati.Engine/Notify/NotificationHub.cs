using System.Globalization;
using System.Threading.Channels;
using BotMercati.Core.Model;
using BotMercati.Core.Text;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Data;
using Microsoft.Extensions.Logging;

namespace BotMercati.Engine.Notify;

/// <summary>Routes journal alerts, suggestions and live fills to every channel; identical texts are sent at most once per 10 minutes.</summary>
public sealed class NotificationHub
{
    static readonly TimeSpan DedupeWindow = TimeSpan.FromMinutes(10);

    readonly IReadOnlyList<INotifier> _notifiers;
    readonly IClock _clock;
    readonly ILogger<NotificationHub>? _log;
    readonly TimeSpan _channelTimeout;
    readonly Dictionary<string, DateTimeOffset> _sent = new(StringComparer.Ordinal);
    readonly object _gate = new();
    readonly Channel<(string Text, IReadOnlyList<(string Label, string Data)>? Buttons)> _queue =
        Channel.CreateUnbounded<(string Text, IReadOnlyList<(string Label, string Data)>? Buttons)>();

    public NotificationHub(IEnumerable<INotifier> notifiers, IClock clock, ILogger<NotificationHub>? log = null, TimeSpan? channelTimeout = null)
    { _notifiers = notifiers.ToList(); _clock = clock; _log = log; _channelTimeout = channelTimeout ?? TimeSpan.FromSeconds(90); }

    public async Task NotifyAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            foreach (var old in _sent.Where(kv => now - kv.Value >= DedupeWindow).Select(kv => kv.Key).ToList()) _sent.Remove(old);
            if (_sent.TryGetValue(text, out var last) && now - last < DedupeWindow) return;
        }
        // All channels at once, each bounded: a stalled channel never blocks the others or the queue.
        var results = await Task.WhenAll(_notifiers.Select(n => TrySendAsync(n, text, buttons, ct))).ConfigureAwait(false);
        if (results.Length == 0 || results.Any(r => r))
            lock (_gate) _sent[text] = _clock.UtcNow;                   // a text no channel delivered is not suppressed
    }

    async Task<bool> TrySendAsync(INotifier n, string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct)
    {
        try { await n.SendAsync(text, buttons, ct).WaitAsync(_channelTimeout, ct).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { _log?.LogWarning("Notifica non inviata ({Channel}): {Message}", n.GetType().Name, e.Message); return false; }   // never journaled: no loops
    }

    public void Enqueue(string text, IReadOnlyList<(string Label, string Data)>? buttons = null) => _queue.Writer.TryWrite((text, buttons));

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (text, buttons) in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                await NotifyAsync(text, buttons, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        while (_queue.Reader.TryRead(out var item)) await NotifyAsync(item.Text, item.Buttons, ct).ConfigureAwait(false);
    }

    public void AttachJournal(Journal journal, Func<BotMode> mode) =>
        journal.Written += e =>
        {
            switch (e.Kind)
            {
                case "halt": Enqueue("Blocco di rischio: " + e.Message); break;
                case "alert": Enqueue(e.Message); break;
                case "fill" when IsLiveFill(e, mode): Enqueue("REALE: " + e.Message); break;
            }
        };

    /// <summary>Final review F12: by the fill's own account (a REALE stop can fill while the bot is in SIMULAZIONE); older entries fall back to the mode.</summary>
    static bool IsLiveFill(JournalEntry e, Func<BotMode> mode)
    {
        if (e.DataJson is { } json)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && doc.RootElement.TryGetProperty("isPaper", out var p)
                    && p.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                    return !p.GetBoolean();
            }
            catch (System.Text.Json.JsonException) { }
        }
        return mode() == BotMode.Live;
    }

    public void NotifySuggestion(StockSuggestion s) =>
        Enqueue(SuggestionText(s), [("Eseguito", $"exec:{s.Id}"), ("Ignora", $"ign:{s.Id}")]);

    public static string SuggestionText(StockSuggestion s)
    {
        var cur = InstrumentResolver.For(s.Symbol).Currency;
        string Price(decimal v) => cur == "EUR" ? ItalianNumber.FormatEur(v) : ItalianNumber.FormatEur(v)[..^2] + " " + cur;
        var text = $"{(s.Side == OrderSide.Buy ? "Acquista" : "Vendi")} {s.Quantity.ToString("0.####", CultureInfo.InvariantCulture)} {s.Symbol} a limite {Price(s.LimitPrice)}, valido fino alle {BotText.RomeHhMm(s.ValidUntil)}. Motivo: {s.Reason}.";
        if (s.BrokerStopPrice is { } stop) text += $" Stop consigliato da impostare sul broker: {Price(stop)}.";
        text += $" Tasse stimate: {ItalianNumber.FormatEur(s.TaxEstimateEur)} (Stima, da verificare con un commercialista.) Commissioni stimate: {ItalianNumber.FormatEur(s.FeeEstimateEur)}. Dato delle {BotText.RomeHhMm(s.DataAsOf)}.";
        return text;
    }

    public static string RestartText(DateTimeOffset utcNow, bool? previousClean) =>
        previousClean is null
            ? $"Bot avviato alle {BotText.RomeHhMm(utcNow)}"
            : $"Bot riavviato alle {BotText.RomeHhMm(utcNow)}, causa: {(previousClean == true ? "riavvio regolare" : "arresto imprevisto (crash, blackout o riavvio forzato)")}";
}
