using System.Text;
using Microsoft.AspNetCore.Http.Features;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;

namespace BotMercati.Engine.Api;

/// <summary>Stocks traded by hand at the broker: rules, portfolio (manual and CSV), suggested orders, calendar (spec 9.6, 13 Azioni, 17.1).</summary>
internal static class EndpointsStocks
{
    const long MaxCsvBytes = 5 * 1024 * 1024;

    public static void MapStockEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/stocks/settings", (ConfigStore store) => Results.Ok(Settings(store.Current.Stocks)));
        api.MapPut("/stocks/settings", PutSettings);
        api.MapGet("/stocks/portfolio", async (HttpContext ctx, ApiViews views) =>
            Results.Ok((await views.StockRowsAsync(ctx.RequestAborted)).Select(ApiViews.StockPosition).ToList()));
        api.MapPost("/stocks/portfolio", AddHolding);
        api.MapPatch("/stocks/portfolio/{id:long}", PatchHolding);
        api.MapPost("/stocks/portfolio/import", Import);
        api.MapGet("/stocks/suggestions", (string? state, Repositories repo) =>
        {
            SuggestionState? filter = null;
            if (!string.IsNullOrWhiteSpace(state))
            {
                var name = Enum.GetNames<SuggestionState>().FirstOrDefault(n => string.Equals(n, state.Trim(), StringComparison.OrdinalIgnoreCase));
                if (name is null) return ApiHelpers.Invalid("Stato non valido: usa pending, executed o ignored.");
                filter = Enum.Parse<SuggestionState>(name);
            }
            return Results.Ok(repo.Suggestions.List(filter).Select(ApiViews.Suggestion).ToList());
        });
        api.MapPost("/stocks/suggestions/{id:long}/executed", Executed);
        api.MapPost("/stocks/suggestions/{id:long}/ignore", (long id, StockAdvisor stocks) => Answer(() => Task.FromResult(stocks.Ignore(id))));
        api.MapGet("/stocks/calendar", (IClock clock) => Results.Ok(Calendar(clock.UtcNow)));
    }

    static StockSettingsDto Settings(StockSettings s, IReadOnlyList<string>? warnings = null) => new(s.BudgetEur, s.Watchlist, s.Strategy, s.Regime, s.TaxCategories, warnings);

    static async Task<IResult> PutSettings(HttpContext ctx, ConfigStore store, Journal journal, Repositories repo)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<StockSettingsRequest>(ctx);
        if (err is not null) return err;
        if (ApiHelpers.RequirePassword(store.Current, req!.Password) is { } denied) return denied;

        // ruling P06: the strategy is validated before anything else
        if (req.Strategy is null) return ApiHelpers.Invalid("Strategia mancante.");
        try { StrategyFactory.Create(req.Strategy); }
        catch (ArgumentException e) { return ApiHelpers.Invalid(ApiHelpers.MessageOf(e)); }

        if (req.BudgetEur < 0) return ApiHelpers.Invalid("Il budget non può essere negativo.");
        if (req.Regime is { } r && !Enum.IsDefined(r)) return ApiHelpers.Invalid("Regime fiscale non valido.");   // fix round 1 (R16)
        var watchlist = new List<string>();
        foreach (var raw in req.Watchlist ?? [])
        {
            var s = ApiHelpers.Normalize(raw);
            if (s.Length == 0) continue;
            if (ApiHelpers.StockSymbolError(s) is { } why) return ApiHelpers.Invalid(why);      // carry-over 10
            if (!watchlist.Contains(s, StringComparer.Ordinal)) watchlist.Add(s);
        }
        // ruling P39: per-symbol tax categories, stocks only
        var categories = new Dictionary<string, TaxCategory>(StringComparer.Ordinal);
        foreach (var (rawKey, rawValue) in req.TaxCategories ?? new Dictionary<string, string>())
        {
            var key = ApiHelpers.Normalize(rawKey);
            if (key.Length == 0 || key.Contains('/')) return ApiHelpers.Invalid($"Categoria fiscale solo per titoli azionari: {rawKey}");
            if (ApiHelpers.StockSymbolError(key) is { } why) return ApiHelpers.Invalid(why);
            TaxCategory? category = (rawValue ?? "").Trim() switch
            {
                var v when string.Equals(v, "financial", StringComparison.OrdinalIgnoreCase) => TaxCategory.Financial,
                var v when string.Equals(v, "govBond", StringComparison.OrdinalIgnoreCase) => TaxCategory.GovBond,
                var v when string.Equals(v, "fund", StringComparison.OrdinalIgnoreCase) => TaxCategory.Fund,
                _ => null,
            };
            if (category is null) return ApiHelpers.Invalid($"Categoria fiscale non valida per {key}: usa financial, govBond o fund.");
            categories[key] = category.Value;
        }

        lock (store)
        {
            var cfg = store.Current;
            cfg.Stocks.BudgetEur = req.BudgetEur;
            cfg.Stocks.Watchlist = watchlist.ToList();                          // ruling P58: fresh collections
            cfg.Stocks.Strategy = req.Strategy;
            if (req.Regime is { } regime) cfg.Stocks.Regime = regime;
            cfg.Stocks.TaxCategories = new(categories);
            store.Save(cfg);
            journal.Write("config", "Regole azioni aggiornate", MarketKind.Stock, null,
                new { budgetEur = req.BudgetEur, watchlist, strategy = req.Strategy.Kind, regime = cfg.Stocks.Regime });
        }
        // final review F15: managed positions keep the strategy that opened them
        IReadOnlyList<string> warnings = repo.StockPositions.All().Any(p => p.ManagedByBot && !string.Equals(p.StrategyId, req.Strategy.Kind, StringComparison.OrdinalIgnoreCase))
            ? [EndpointsCrypto.OwnerWarning] : [];
        return Results.Ok(Settings(store.Current.Stocks, warnings));
    }

    static async Task<IResult> AddHolding(HttpContext ctx, StockAdvisor stocks, ApiViews views, IClock clock)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<AddHoldingRequest>(ctx);
        if (err is not null) return err;
        var symbol = ApiHelpers.Normalize(req!.Symbol);
        if (symbol.Length == 0) return ApiHelpers.Invalid("Simbolo mancante.");
        if (ApiHelpers.StockSymbolError(symbol) is { } why) return ApiHelpers.Invalid(why);
        StockPositionRecord saved;
        try { saved = await stocks.AddHoldingAsync(symbol, req.Quantity, req.UnitCostEur, req.Date, req.FeesEur, managedByBot: false, "manual", ctx.RequestAborted); }
        catch (ArgumentException e) { return ApiHelpers.Invalid(ApiHelpers.MessageOf(e)); }   // ruling P22 (no ECB rate) and the managed-flag mismatch
        return Results.Ok(ApiViews.StockPosition(await views.StockRowAsync(saved, clock.UtcNow, ctx.RequestAborted)));
    }

    static async Task<IResult> PatchHolding(long id, HttpContext ctx, StockAdvisor stocks, ApiViews views, IClock clock)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<PatchHoldingRequest>(ctx);
        if (err is not null) return err;
        if (req!.ManagedByBot is not { } managed) return ApiHelpers.Invalid("Indica managedByBot.");
        // fix round 1 (I3): under the advisor gate, so a running cycle never writes the old flag back
        if (await stocks.SetManagedByBotAsync(id, managed, CancellationToken.None) is not { } updated) return ApiHelpers.NotFound("Posizione non trovata.");
        return Results.Ok(ApiViews.StockPosition(await views.StockRowAsync(updated, clock.UtcNow, ctx.RequestAborted)));
    }

    static async Task<IResult> Import(HttpContext ctx, StockAdvisor stocks, Journal journal, SecretStore secrets, ILoggerFactory logs)
    {
        // fix round 1 (R14): an oversized body is refused before it is buffered
        if (ctx.Request.ContentLength > MaxCsvBytes) return TooLarge();
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxCsvBytes;
        byte[] bytes;
        try { bytes = await ReadAtMostAsync(ctx.Request.Body, MaxCsvBytes, ctx.RequestAborted); }
        catch (BadHttpRequestException) { return TooLarge(); }
        if (bytes.Length > MaxCsvBytes) return TooLarge();
        // UTF-8 first; an invalid sequence means an Italian broker's Windows-1252 export
        var text = Encoding.UTF8.GetString(bytes);
        if (text.Contains('\uFFFD')) text = Encoding.GetEncoding(1252).GetString(bytes);

        var errors = new List<CsvRowError>();
        var imported = 0;
        try
        {
            var parsed = CsvImport.Parse(text);
            errors.AddRange(parsed.Errors);
            foreach (var row in parsed.Rows)
            {
                var symbol = ApiHelpers.Normalize(row.Symbol);
                if (ApiHelpers.StockSymbolError(symbol) is { } why) { errors.Add(new CsvRowError(row.Row, $"Riga {row.Row}: {why}")); continue; }
                try
                {
                    // the rows already accepted are kept even if the client goes away
                    await stocks.AddHoldingAsync(symbol, row.Quantity, row.AverageCostEur, row.Date, row.FeesEur, managedByBot: false, "csv", CancellationToken.None);
                    imported++;
                }
                catch (ArgumentException e) { errors.Add(new CsvRowError(row.Row, $"Riga {row.Row}: {ApiHelpers.MessageOf(e)}")); }   // carry-over 16
                catch (Exception e)                                                 // fix round 1 (R14): any row failure is that row's error
                {
                    var message = Logging.LogScrubber.Scrub(e.Message, secrets.CurrentValues());
                    logs.CreateLogger("BotMercati.Engine.Api.CsvImport").LogWarning(e, "Riga {Row} del CSV non importata", row.Row);
                    errors.Add(new CsvRowError(row.Row, $"Riga {row.Row}: errore imprevisto ({message})"));
                }
            }
        }
        finally
        {
            journal.Write("manual", $"Importati {imported} titoli da CSV", MarketKind.Stock, null, new { imported, errors = errors.Count });
        }
        return Results.Ok(new ImportResultDto(imported, errors.OrderBy(e => e.Row).ToList()));
    }

    static IResult TooLarge() => ApiHelpers.Invalid("File CSV troppo grande (massimo 5 MB).");

    /// <summary>Reads at most <paramref name="max"/> + 1 bytes: a longer body is detected without buffering all of it.</summary>
    static async Task<byte[]> ReadAtMostAsync(Stream body, long max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await body.ReadAsync(buffer, ct)) > 0)
        {
            ms.Write(buffer, 0, n);
            if (ms.Length > max) break;
        }
        return ms.ToArray();
    }

    static async Task<IResult> Executed(long id, HttpContext ctx, StockAdvisor stocks, IClock clock)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<ExecutedRequest>(ctx);
        if (err is not null) return err;
        return await Answer(() => stocks.MarkExecutedAsync(id, req!.Price, req.Quantity, req.FeesEur, req.ExecutedAt ?? clock.UtcNow, CancellationToken.None));
    }

    /// <summary>Carry-over 17: not found → 404, not pending → 409, bad values (or no ECB rate) → 422.</summary>
    static async Task<IResult> Answer(Func<Task<StockSuggestion>> action)
    {
        try { return Results.Ok(ApiViews.Suggestion(await action())); }
        catch (KeyNotFoundException) { return ApiHelpers.NotFound("Ordine suggerito non trovato."); }
        catch (InvalidOperationException) { return ApiHelpers.Error(409, "not_pending", "Ordine già confermato o ignorato."); }
        catch (ArgumentException e) { return ApiHelpers.Invalid(ApiHelpers.MessageOf(e)); }
    }

    static CalendarDto Calendar(DateTimeOffset now)
    {
        var year = MarketCalendar.LocalDate(Venue.BorsaItaliana, now).Year;
        VenueCalendarDto For(Venue v) => new(MarketCalendar.GetPhase(v, now), MarketCalendar.NextOpenUtc(v, now),
            HolidayTables.Holidays(v, year).Concat(HolidayTables.Holidays(v, year + 1)).OrderBy(d => d).ToList());
        return new CalendarDto(For(Venue.BorsaItaliana), For(Venue.Nyse),
            MarketCalendar.LastTradeDateSettlingInYear(Venue.BorsaItaliana, year), MarketCalendar.LastTradeDateSettlingInYear(Venue.Nyse, year));
    }
}
