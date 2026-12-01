using System.Text.Json;
using System.Text.RegularExpressions;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;

using BotMercati.Engine.Market;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace BotMercati.Engine.Api;

/// <summary>Error results, body reading and the app-password guard shared by every endpoint file.</summary>
internal static partial class ApiHelpers
{
    public const string PasswordNotSetMessage = "Imposta prima la password dell'app in Impostazioni.";

    public static IResult Error(int status, string error, string message) => Results.Json(new ErrorDto(error, message), statusCode: status);
    public static IResult NotFound(string message = "Elemento non trovato.") => Error(404, "not_found", message);
    public static IResult Invalid(string message) => Error(422, "invalid_request", message);
    public static IResult PasswordNotSet() => Error(409, "password_not_set", PasswordNotSetMessage);
    public static IResult WrongPassword() => Error(401, "wrong_password", "Password errata.");

    /// <summary>An <see cref="ArgumentException"/> message without the " (Parameter 'x')" suffix.</summary>
    public static string MessageOf(ArgumentException e) =>
        e.ParamName is { } p ? e.Message.Replace($" (Parameter '{p}')", "", StringComparison.Ordinal) : e.Message;

    /// <summary>Carry-over 7: an empty hash counts as "not set".</summary>
    public static bool PasswordSet(AppConfig cfg) => !string.IsNullOrEmpty(cfg.Security.PasswordHash);

    /// <summary>Null when the password matches; otherwise 409 password_not_set or 401 wrong_password.</summary>
    public static IResult? RequirePassword(AppConfig cfg, string? password)
    {
        if (!PasswordSet(cfg)) return PasswordNotSet();
        return PasswordHasher.Verify(password ?? "", cfg.Security.PasswordHash!) ? null : WrongPassword();
    }

    public static JsonSerializerOptions JsonOf(HttpContext ctx) =>
        ctx.RequestServices.GetRequiredService<IOptions<HttpJsonOptions>>().Value.SerializerOptions;

    /// <summary>Reads a JSON body with the HTTP options. An empty body gives (null, null); malformed JSON gives a 422.</summary>
    public static async Task<(T? Value, IResult? Error)> ReadJsonAsync<T>(HttpContext ctx) where T : class
    {
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
        if (ms.Length == 0) return (null, null);
        try { return (JsonSerializer.Deserialize<T>(ms.ToArray(), JsonOf(ctx)), null); }
        catch (Exception e) when (e is JsonException or FormatException or NotSupportedException)
        {
            return (null, Invalid("Richiesta non valida: dati in formato errato."));
        }
    }

    /// <summary>Reads a JSON body that must be present.</summary>
    public static async Task<(T? Value, IResult? Error)> ReadRequiredAsync<T>(HttpContext ctx) where T : class
    {
        var (v, err) = await ReadJsonAsync<T>(ctx);
        if (err is not null) return (null, err);
        return v is null ? (null, Invalid("Richiesta vuota.")) : (v, null);
    }

    [GeneratedRegex(@"^[A-Z0-9]{2,10}/EUR$", RegexOptions.CultureInvariant)]
    public static partial Regex CryptoSymbol();

    [GeneratedRegex(@"^[A-Z0-9]{2,10}$", RegexOptions.CultureInvariant)]
    public static partial Regex CryptoAsset();

    /// <summary>Borsa Italiana ".MI" or a plain US ticker: any other suffix would silently be treated as NYSE/USD (carry-over 10).</summary>
    [GeneratedRegex(@"^[A-Z0-9][A-Z0-9\-]{0,14}(\.MI)?$", RegexOptions.CultureInvariant)]
    public static partial Regex StockSymbol();

    public const string StockSymbolMessage = "Sono supportati solo titoli di Borsa Italiana (.MI) e USA";

    /// <summary>Null when <paramref name="symbol"/> (already trimmed and upper-cased) is a supported stock symbol.</summary>
    public static string? StockSymbolError(string symbol) => StockSymbol().IsMatch(symbol) ? null : $"{StockSymbolMessage}: {symbol}";

    public static string Normalize(string? s) => (s ?? "").Trim().ToUpperInvariant();
}

/// <summary>
/// Last line of defence: an unexpected exception is logged with its stack (the engine's logger scrubs secrets) and becomes
/// 500 <c>{ error: "internal", message: "Errore interno" }</c>, never an empty response. Known validation errors are mapped
/// to 422 at their call sites, never here (fix round 1, I4).
/// </summary>
internal sealed class ApiErrorFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (Exception e) when (!(e is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested))
        {
            var http = context.HttpContext;
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("BotMercati.Engine.Api")
                .LogError(e, "Errore interno su {Method} {Path}", http.Request.Method, http.Request.Path);
            return ApiHelpers.Error(500, "internal", "Errore interno");
        }
    }
}

/// <summary>One stock position with its hub quote and EUR value (null without a quote or an ECB rate, ruling P22).</summary>
public sealed record StockRow(StockPositionRecord Position, DataPoint<Quote> Point, decimal? ValueEur);

/// <summary>
/// Builders shared by the REST endpoints and the SSE wiring (ruling P46: one shape for both): status, quote, order,
/// journal, alert and suggestion items, and the stock rows with their EUR values.
/// </summary>
public sealed class ApiViews
{
    const int SparkPoints = 30;

    readonly Func<AppConfig> _config;
    readonly BotState _state;
    readonly MarketDataHub _hub;
    readonly Repositories _repo;
    readonly IClock _clock;
    readonly IFxRates _fx;
    readonly int _port;
    readonly string _dataFolder;

    /// <param name="options">UI polish E4: the loopback listen port shown by Impostazioni (default 8790).</param>
    /// <param name="paths">UI polish E4: the data folder shown by Impostazioni (default <see cref="AppPaths.Current"/>).</param>
    public ApiViews(Func<AppConfig> config, BotState state, MarketDataHub hub, Repositories repo, IClock clock, IFxRates fx,
        EngineOptions? options = null, EnginePaths? paths = null)
    {
        _config = config; _state = state; _hub = hub; _repo = repo; _clock = clock; _fx = fx;
        _port = (options ?? new EngineOptions()).Port;
        _dataFolder = (paths ?? AppPaths.Current).Data;
    }

    /// <summary>The <c>/api/status</c> payload (also the SSE <c>status</c> event).</summary>
    public StatusDto Status()
    {
        var now = _clock.UtcNow;
        DateTimeOffset? last = null;
        foreach (var s in _hub.Symbols)
            if (_hub.GetQuote(s).AsOf is { } t && (last is null || t > last)) last = t;
        return new StatusDto(_state.Mode, _state.Running, _state.Halted, _state.HaltReason, _state.AnomalyPauseUntil, _state.StartedAt,
            new MarketsDto(MarketCalendar.GetPhase(Venue.BorsaItaliana, now), MarketCalendar.GetPhase(Venue.Nyse, now), MarketCalendar.GetPhase(Venue.Crypto, now)),
            last, EngineHost.Version, _port, _dataFolder,
            StocksHalted: _repo.Kv.Get("stocks.halted") == "1", StocksHaltReason: _repo.Kv.Get("stocks.halted") == "1" ? _repo.Kv.Get("stocks.halt_reason") : null);
    }

    /// <summary>
    /// The HUD quote item (ruling P46). <c>changePct24h</c> = last / the newest completed daily close − 1 (a fraction, null without a
    /// candle); <c>spark</c> = the last 30 completed daily closes, oldest first, only when <paramref name="withSpark"/> (HUD), null on SSE.
    /// </summary>
    public QuoteDto BuildQuoteDto(string symbol, DataPoint<Quote> dp, bool withSpark)
    {
        var inst = InstrumentResolver.For(symbol);
        var closes = CompletedCloses(inst, symbol);
        decimal? last = dp.Value is { Last: > 0 } q ? q.Last : null;
        double? change = last is { } l && closes.Count > 0 && closes[^1] > 0 ? (double)(l / closes[^1] - 1m) : null;
        return new QuoteDto(symbol, inst.DisplayName, inst.Market, last, change, dp.AsOf, dp.Stale, withSpark ? closes : null);
    }

    List<decimal> CompletedCloses(Instrument inst, string symbol)
    {
        var now = _clock.UtcNow;
        var crypto = inst.Market == MarketKind.Crypto;
        var source = crypto ? _config().Crypto.ExchangeId : "stocks";
        var today = crypto ? DateOnly.FromDateTime(now.UtcDateTime) : MarketCalendar.LocalDate(inst.Venue, now);
        var from = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).AddDays(-45);
        return _repo.Candles.Get(source, symbol, from)
            .Where(k => DateOnly.FromDateTime(k.Time.UtcDateTime) < today && k.Close > 0)
            .OrderBy(k => k.Time).TakeLast(SparkPoints).Select(k => k.Close).ToList();
    }

    public static OrderDto Order(OrderRecord o) => new(o.Request.ClientOrderId, o.Request.Symbol, o.Request.Side, o.Request.Quantity, o.Request.LimitPrice,
        o.Request.StopPrice, o.Request.Purpose, o.Request.Reason, o.State, o.CreatedAt, o.IsPaper);

    public static JournalDto Journal(JournalEntry e) => new(e.Id, e.Time, e.Kind, e.Market, e.Symbol, e.Message, DataOf(e.DataJson));

    static JsonElement? DataOf(string? json)
    {
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    /// <summary>A journal <c>alert</c> as an alert item: id <c>j{entry.Id}</c>, level warn (ruling P46).</summary>
    public static AlertDto JournalAlert(JournalEntry e) => new($"j{e.Id}", "warn", e.Message, null);

    public static SuggestionDto Suggestion(StockSuggestion s) => new(s.Id, s.CreatedAt, s.Symbol, s.Side, s.Quantity, s.LimitPrice, s.BrokerStopPrice, s.ValidUntil,
        s.Reason, s.TaxEstimateEur, s.FeeEstimateEur, s.State, s.DataAsOf, s.ExecutedPrice, s.ExecutedQuantity, s.ExecutedFeesEur, s.ExecutedAt);

    /// <summary>The client order id a journal entry's data refers to, if any.</summary>
    public static string? ClientOrderIdOf(JournalEntry e)
    {
        if (e.DataJson is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(e.DataJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("clientOrderId", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Every stock position with qty × last × ECB rate; a missing quote or rate leaves that row's value null (ruling P22).</summary>
    public async Task<IReadOnlyList<StockRow>> StockRowsAsync(CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var rows = new List<StockRow>();
        foreach (var p in _repo.StockPositions.All()) rows.Add(await StockRowAsync(p, now, ct));
        return rows;
    }

    public async Task<StockRow> StockRowAsync(StockPositionRecord p, DateTimeOffset now, CancellationToken ct)
    {
        var point = _hub.GetQuote(p.Symbol);
        decimal? value = null;
        if (point.Value is { Last: > 0 } q)
        {
            try { value = p.Quantity * q.Last * await _fx.EurPerUnitAsync(p.Currency, MarketCalendar.LocalDate(InstrumentResolver.For(p.Symbol).Venue, now), ct); }
            catch (InvalidOperationException) { }
        }
        return new StockRow(p, point, value);
    }

    public static StockPositionDto StockPosition(StockRow r) => new(r.Position.Id, r.Position.Symbol, r.Position.Quantity, r.Position.AverageCostEur,
        r.Point.Value is { Last: > 0 } q ? q.Last : null, r.ValueEur, r.ValueEur - r.Position.Quantity * r.Position.AverageCostEur, r.Position.ManagedByBot,
        r.Point.AsOf, r.Point.Stale);
}
