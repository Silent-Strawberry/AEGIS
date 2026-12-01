using System.Globalization;
using System.Text;
using System.Text.Json;
using BotMercati.Core.Text;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Data;
using BotMercati.Engine.Logging;
using Microsoft.Extensions.Logging;

namespace BotMercati.Engine.Notify;

/// <summary>
/// Telegram, two-way and deliberately limited: only /stato, /stop and the Eseguito/Ignora buttons, only from the configured chat.
/// The bot URL contains the token, so every message that leaves this class is scrubbed.
/// </summary>
public sealed class TelegramNotifier : INotifier
{
    public const string Refused = "Comando non consentito da Telegram.";

    readonly HttpClient _http;
    readonly Func<string?> _token;
    readonly Func<string?> _chatId;
    readonly ITelegramCommands _commands;
    readonly ILogger<TelegramNotifier>? _log;
    long _offset;

    public TelegramNotifier(HttpClient http, Func<string?> token, Func<string?> chatId, ITelegramCommands commands,
        ILogger<TelegramNotifier>? log = null)
    { _http = http; _token = token; _chatId = chatId; _commands = commands; _log = log; }

    bool Configured(out string chat)
    {
        chat = _chatId() ?? "";
        return (_token() ?? "").Length > 0 && chat.Length > 0;
    }

    string Scrub(string text, string? token = null) => LogScrubber.Scrub(text, [token ?? _token() ?? ""]);

    public async Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct)
    {
        if (!Configured(out var chat)) return;
        object payload = buttons is { Count: > 0 }
            ? new { chat_id = chat, text, reply_markup = new { inline_keyboard = new[] { buttons.Select(b => new { text = b.Label, callback_data = b.Data }).ToArray() } } }
            : new { chat_id = chat, text };
        await CallAsync("sendMessage", payload, ct).ConfigureAwait(false);
    }

    /// <summary>Long-polls once and handles what arrived; returns the number of updates received.</summary>
    public async Task<int> PollOnceAsync(CancellationToken ct)
    {
        if (!Configured(out var chat))
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return 0;
        }
        string body;
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            linked.CancelAfter(TimeSpan.FromSeconds(35));
            try
            {
                body = await CallAsync("getUpdates", new { offset = _offset, timeout = 25, allowed_updates = new[] { "message", "callback_query" } }, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return 0; }
        }

        List<JsonElement> updates;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array) { doc.Dispose(); return 0; }
            updates = result.EnumerateArray().ToList();
            if (updates.Count == 0) { doc.Dispose(); return 0; }
            _offset = updates.Max(u => u.GetProperty("update_id").GetInt64()) + 1;   // confirmed before handling: within one process a command never runs twice
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException("Risposta di Telegram non valida: " + Scrub(e.Message));
        }

        foreach (var u in updates)
        {
            try { await HandleAsync(u, chat, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { _log?.LogWarning("Aggiornamento Telegram non gestito: {Message}", Scrub(e.Message)); }   // one failed reply never blocks the rest
        }
        doc.Dispose();
        return updates.Count;
    }

    async Task HandleAsync(JsonElement u, string chat, CancellationToken ct)
    {
        if (u.TryGetProperty("callback_query", out var cb))
        {
            if (!cb.TryGetProperty("message", out var cm) || ChatOf(cm) != chat) return;
            var data = cb.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            var reply = await RunAsync(() => ByCallbackAsync(data, ct), ct).ConfigureAwait(false);
            if (cb.TryGetProperty("id", out var cid) && cid.GetString() is { } callbackId)
            {
                try { await CallAsync("answerCallbackQuery", new { callback_query_id = callbackId, text = "Ricevuto" }, ct).ConfigureAwait(false); }
                catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
                { _log?.LogWarning("answerCallbackQuery non riuscito: {Message}", Scrub(e.Message)); }   // best effort: the reply below is always sent
            }
            await SendAsync(reply, null, ct).ConfigureAwait(false);
        }
        else if (u.TryGetProperty("message", out var m))
        {
            if (ChatOf(m) != chat) return;
            if (!m.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String) return;
            var reply = await RunAsync(() => ByTextAsync(t.GetString()!, ct), ct).ConfigureAwait(false);
            await SendAsync(reply, null, ct).ConfigureAwait(false);
        }
    }

    static string? ChatOf(JsonElement message) =>
        message.TryGetProperty("chat", out var c) && c.TryGetProperty("id", out var id) ? id.GetRawText().Trim('"') : null;

    async Task<string> RunAsync(Func<Task<string>> action, CancellationToken ct)
    {
        try { return await action().ConfigureAwait(false); }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { return $"Errore: {Scrub(e.Message)}"; }
    }

    Task<string> ByTextAsync(string text, CancellationToken ct)
    {
        var cmd = text.Trim();
        var at = cmd.IndexOf('@');
        if (at > 0 && !cmd.Contains(' ')) cmd = cmd[..at];             // "/stato@NomeBot"
        return cmd.ToLowerInvariant() switch
        {
            "/stato" => _commands.StatusTextAsync(ct),
            "/stop" => _commands.StopAsync(ct),
            _ => Task.FromResult(Refused),
        };
    }

    Task<string> ByCallbackAsync(string? data, CancellationToken ct)
    {
        if (data is not null)
        {
            var parts = data.Split(':');
            if (parts.Length == 2 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                if (parts[0] == "exec") return _commands.ExecuteSuggestionAsync(id, ct);
                if (parts[0] == "ign") return _commands.IgnoreSuggestionAsync(id, ct);
            }
        }
        return Task.FromResult(Refused);
    }

    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        try
        {
            if (!Configured(out _)) return (false, "Telegram non configurato: servono token e chat id");
            await SendAsync("Test Bot Mercati: notifiche Telegram attive.", null, ct).ConfigureAwait(false);
            return (true, "Messaggio di prova inviato");
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { return (false, Scrub(e.Message)); }
    }

    /// <summary>POSTs one Bot API method. A failure is rethrown as a new exception with a scrubbed message and no inner exception.</summary>
    async Task<string> CallAsync(string method, object payload, CancellationToken ct)
    {
        var token = _token() ?? "";
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"https://api.telegram.org/bot{token}/{method}", content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var detail = "";
                try
                {
                    using var err = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                    if (err.RootElement.TryGetProperty("description", out var dsc) && dsc.ValueKind == JsonValueKind.String) detail = ": " + dsc.GetString();
                }
                catch (Exception) { /* no readable description */ }
                throw new HttpRequestException($"Telegram ha risposto {(int)resp.StatusCode} a {method}{detail}");
            }
            return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new InvalidOperationException("Telegram non risponde (timeout)"); }
        catch (Exception e) { throw new InvalidOperationException(Scrub(e.Message, token)); }
    }
}

/// <summary>What Telegram may trigger: the bot's own commands, nothing else (never REALE, limits or orders).</summary>
public sealed class BotCommands : ITelegramCommands
{
    readonly CryptoBot _crypto;
    readonly StockAdvisor _stocks;
    readonly Repositories _repo;
    readonly BotState _state;
    readonly IClock _clock;

    public BotCommands(CryptoBot crypto, StockAdvisor stocks, Repositories repo, BotState state, IClock clock)
    { _crypto = crypto; _stocks = stocks; _repo = repo; _state = state; _clock = clock; }

    /// <summary>The three status lines shared with the daily summary (ruling P75).</summary>
    public static IReadOnlyList<string> SummaryLines(BotState state, decimal equityEur, decimal todayEur, int pendingSuggestions) =>
    [
        $"Modalità: {(state.IsPaper ? "SIMULAZIONE" : "REALE")} · Bot: {(state.Running ? "attivo" : "fermo")} · Blocco: {(state.Halted ? state.HaltReason ?? "sì" : "no")}",
        $"Crypto: patrimonio {ItalianNumber.FormatEur(equityEur)} (oggi {(todayEur >= 0 ? "+" : "")}{ItalianNumber.FormatEur(todayEur)})",
        $"Ordini azioni in attesa: {pendingSuggestions}",
    ];

    public Task<string> StatusTextAsync(CancellationToken ct)
    {
        var eq = _crypto.GetEquity();
        var pending = _repo.Suggestions.List(SuggestionState.Pending).Count;
        var lines = new List<string> { "Bot Mercati" };
        lines.AddRange(SummaryLines(_state, eq.EquityEur, eq.EquityEur - eq.DayStartEquityEur, pending));
        lines.Add($"Aggiornato alle {BotText.RomeHhMm(_clock.UtcNow)}");
        return Task.FromResult(string.Join("\n", lines));
    }

    public async Task<string> StopAsync(CancellationToken ct)
    {
        var (n, error) = await _crypto.StopSafelyAsync("telegram").ConfigureAwait(false);   // final review M11: never fails
        return error is null ? $"STOP eseguito: annullati {n} ordini, stop di emergenza mantenuti." : $"STOP eseguito: bot fermato; ordini aperti non verificati: {error}";
    }

    public async Task<string> ExecuteSuggestionAsync(long id, CancellationToken ct)
    {
        var s = _repo.Suggestions.Get(id);
        if (s is null || s.State is not (SuggestionState.Pending or SuggestionState.Expired)) return "Ordine già gestito.";
        // final review F20: an expired order pressed in the evening was executed before its validity ended
        var at = s.State == SuggestionState.Expired ? s.ValidUntil : _clock.UtcNow;
        try { await _stocks.MarkExecutedAsync(id, s.LimitPrice, s.Quantity, s.FeeEstimateEur, at, ct).ConfigureAwait(false); }
        catch (SuggestionExpiredException e) { return e.Message + "."; }
        catch (InvalidOperationException) { return "Ordine già gestito."; }
        catch (ArgumentException e) { return $"Ordine {id} non registrato: {e.Message}."; }
        return $"Ordine {id} segnato come eseguito al prezzo suggerito: correggi prezzo e commissioni nell'app se diversi.";
    }

    public Task<string> IgnoreSuggestionAsync(long id, CancellationToken ct)
    {
        try { _stocks.Ignore(id); }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException) { return Task.FromResult("Ordine già gestito."); }
        return Task.FromResult("Ignorato.");
    }
}
