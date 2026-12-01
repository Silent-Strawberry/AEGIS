using System.Globalization;
using System.Text.Json;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Market;

namespace BotMercati.Engine.Bot;

/// <summary>The bot's diary (spec 9.7): every decision, order, fill and manual action, with its reason and data.</summary>
public sealed class Journal
{
    static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
        { "decision", "order", "fill", "halt", "mode", "stop", "config", "suggestion", "alert", "restart", "manual" };

    static readonly JsonSerializerOptions Compact = new(ConfigStore.JsonOptions) { WriteIndented = false };

    readonly Repositories _repo;
    readonly IClock _clock;
    readonly Func<IEnumerable<string>>? _secrets;

    /// <param name="secrets">Final review M14: the stored secret values; every message and data line is scrubbed of them before it is stored.</param>
    public Journal(Repositories repo, IClock clock, Func<IEnumerable<string>>? secrets = null) { _repo = repo; _clock = clock; _secrets = secrets; }

    /// <summary>Final review M14: <paramref name="text"/> without the stored secret values.</summary>
    public string Scrub(string text) => _secrets is null ? text : Logging.LogScrubber.Scrub(text, _secrets());

    /// <summary>Raised after an entry is stored. Exceptions thrown by subscribers are swallowed.</summary>
    public event Action<JournalEntry>? Written;

    public void Write(string kind, string message, MarketKind? market = null, string? symbol = null, object? data = null)
    {
        if (!Kinds.Contains(kind)) throw new ArgumentException($"tipo di voce del diario sconosciuto: {kind}", nameof(kind));
        var json = data is null ? null : JsonSerializer.Serialize(data, data.GetType(), Compact);
        message = Scrub(message);
        if (json is not null) json = Scrub(json);
        var entry = new JournalEntry(0, _clock.UtcNow, kind, market, symbol, message, json);
        entry = entry with { Id = _repo.Journal.Add(entry) };
        if (Written is not { } handlers) return;
        foreach (var h in handlers.GetInvocationList().Cast<Action<JournalEntry>>())
        {
            try { h(entry); }
            catch (Exception) { /* a failing subscriber (notifier, SSE) never breaks the journal */ }
        }
    }

    /// <summary>The only source of stale-data alerts: one per stale episode and one on recovery (the hub dedupes).</summary>
    public void AttachMarketAlerts(MarketDataHub hub) =>
        hub.Alert += a => Write("alert", a.Message, InstrumentResolver.For(a.Symbol).Market, a.Symbol);
}

/// <summary>Italian texts shared by the bot's journal messages.</summary>
internal static class BotText
{
    static readonly NumberFormatInfo It = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = ".", NumberGroupSizes = [3], NegativeSign = "-" };

    /// <summary>it-IT number without trailing zeros: 1,98807157 · 117,81 · 500.</summary>
    public static string Num(decimal v) => v.ToString("#,##0.############", It);

    public static string RomeHhMm(DateTimeOffset t) =>
        TimeZoneInfo.ConvertTime(t, MarketCalendar.TimeZoneFor(Venue.Crypto)).ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string Side(OrderSide side) => side == OrderSide.Buy ? "Acquisto" : "Vendita";
}
