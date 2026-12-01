using System.Globalization;
using System.Net;
using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Tax;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Market;

namespace BotMercati.Engine.Api;

/// <summary>Status, start/stop, halt, HUD (spec 13 Pannello).</summary>
internal static class EndpointsBot
{
    public static void MapBotEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/status", (ApiViews views) => Results.Ok(views.Status()));

        api.MapPost("/bot/start", (CryptoBot bot, BotState state, ConfigStore store, ApiViews views, SseHub sse) =>
        {
            // final review M10: REALE starts only on keys whose connection test passed
            if (state.Mode == BotMode.Live && !store.Current.Crypto.LastTestOk)
                return ApiHelpers.Error(409, "connection_test_required", "Esegui il test della connessione prima di avviare in REALE");
            bot.Start("ui");
            return StatusChanged(views, sse);
        });

        api.MapPost("/bot/stop", async (CryptoBot bot, Journal journal, ApiViews views, SseHub sse) =>
        {
            await StopAsync(bot, journal, "ui");
            return StatusChanged(views, sse);
        });

        api.MapPost("/bot/unhalt", async (HttpContext ctx, ConfigStore store, CryptoBot bot, StockAdvisor stocks, ApiViews views, SseHub sse) =>
        {
            var (body, err) = await ApiHelpers.ReadJsonAsync<PasswordBody>(ctx);
            if (err is not null) return err;
            if (ApiHelpers.RequirePassword(store.Current, body?.Password) is { } denied) return denied;
            await bot.UnhaltAsync("ui", CancellationToken.None);                          // final review M9: between two cycles
            await stocks.UnhaltAsync("ui", CancellationToken.None);                       // final review F23: both markets
            return StatusChanged(views, sse);
        });

        api.MapPost("/bot/remove-emergency-stops", async (HttpContext ctx, ConfigStore store, CryptoBot bot, BotState state, ApiViews views, SseHub sse) =>
        {
            var (body, err) = await ApiHelpers.ReadJsonAsync<PasswordBody>(ctx);
            if (err is not null) return err;
            if (ApiHelpers.RequirePassword(store.Current, body?.Password) is { } denied) return denied;
            // final review F12: a running REALE cycle would place them again within a minute
            if (state.Running && state.Mode == BotMode.Live) return ApiHelpers.Error(409, "bot_running", "Ferma il bot prima di rimuovere gli stop di emergenza.");
            int n;
            try { n = await bot.RemoveEmergencyStopsAsync(CancellationToken.None); }
            catch (ExchangeException e) { return ApiHelpers.Invalid(e.Message); }       // REALE without keys (fix round 1, R12)
            sse.Publish("status", views.Status());
            return Results.Ok(new CancelledDto(n));
        });

        api.MapGet("/hud", Hud);

        api.MapPost("/engine/shutdown", Shutdown);
    }

    /// <summary>
    /// Task 27: graceful engine stop for the desktop app. Token + Origin are checked by the middleware; loopback only
    /// (defence in depth: a LAN session cookie would otherwise pass). The 202 goes out before <c>StopApplication</c>, which
    /// makes <c>RunAsync</c> stop the host so <c>BotRunner.StopAsync</c> marks the clean shutdown.
    /// </summary>
    static IResult Shutdown(HttpContext ctx, IHostApplicationLifetime life, Journal journal)
    {
        if (ctx.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip))
            return ApiHelpers.Error(403, "loopback_only", "Consentito solo da questo PC.");
        journal.Write("manual", "Arresto del motore richiesto dall'app desktop");
        _ = Task.Run(async () =>
        {
            await Task.Delay(200);
            life.StopApplication();
        });
        return Results.Json(new { ok = true }, statusCode: StatusCodes.Status202Accepted);
    }

    /// <summary>
    /// STOP that never fails the request: Running is false before any exchange call. A closed browser never cancels it, and
    /// REALE without keys (fix round 1, R12) only journals that open orders could not be cancelled.
    /// </summary>
    public static async Task StopAsync(CryptoBot bot, Journal journal, string source) => await bot.StopSafelyAsync(source);   // final review M11

    public static IResult StatusChanged(ApiViews views, SseHub sse)
    {
        var status = views.Status();
        sse.Publish("status", status);
        return Results.Ok(status);
    }

    static async Task<IResult> Hud(HttpContext ctx, ConfigStore store, SecretStore secrets, BotState state, CryptoBot crypto, StockAdvisor stocks, Reconciler reconciler,
        Repositories repo, MarketDataHub hub, ApiViews views, IClock clock)
    {
        var cfg = store.Current;
        var now = clock.UtcNow;
        var year = MarketCalendar.LocalDate(Venue.Crypto, now).Year;

        // ruling P57: crypto from GetEquity (current mode), stocks from the portfolio helper; one missing stock value makes the totals null
        var eq = crypto.GetEquity();
        var rows = await views.StockRowsAsync(ctx.RequestAborted);
        decimal? stocksEur = rows.Any(r => r.ValueEur is null) ? null : rows.Sum(r => r.ValueEur!.Value);
        var assignedCost = state.Mode == BotMode.Live ? cfg.Crypto.AssignedHoldings.Sum(h => h.Quantity * h.UnitCostEur) : 0m;
        decimal? pnlTotal = stocksEur is null ? null
            : eq.EquityEur - cfg.Crypto.BudgetEur - assignedCost + rows.Sum(r => r.ValueEur!.Value - r.Position.Quantity * r.Position.AverageCostEur);
        var portfolio = new PortfolioDto(stocksEur is null ? null : eq.EquityEur + stocksEur, eq.EquityEur, stocksEur, eq.CashEur, eq.EquityEur - eq.DayStartEquityEur, pnlTotal);

        // quotes: watchlists and positions of both markets
        var symbols = cfg.Crypto.Watchlist
            .Concat(repo.Positions.All(state.IsPaper).Select(p => p.Symbol))
            .Concat(cfg.Stocks.Watchlist)
            .Concat(rows.Select(r => r.Position.Symbol))
            .Select(s => s.Trim()).Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var quotes = symbols.Select(s => views.BuildQuoteDto(s, hub.GetQuote(s), withSpark: true)).ToList();

        // ruling P56: a missing Fear & Greed reading is null, not 0
        var fg = hub.FearGreed;
        var fearGreed = new FearGreedDto(fg.AsOf is null ? null : fg.Value, fg.AsOf is null ? null : hub.FearGreedLabel, fg.AsOf, fg.Stale);

        TaxLedger cryptoLedger, stockLedger;
        try { cryptoLedger = reconciler.LedgerFor(false); stockLedger = stocks.StocksLedger(); }
        catch (ArgumentException e) { return ApiHelpers.Invalid("Minusvalenze iniziali non valide: " + ApiHelpers.MessageOf(e)); }   // fix round 1 (I4)
        var alerts = Alerts(store, secrets, state, repo, hub, symbols, now, year, cryptoLedger, stockLedger);

        var tax = TaxSummaryBuilder.Build(year, [cryptoLedger, stockLedger], 0m, 0m);
        return Results.Ok(new HudDto(portfolio, quotes, fearGreed, alerts, new TaxYearDto(year, tax.TaxEur, tax.SetAsideEur)));
    }

    static List<AlertDto> Alerts(ConfigStore store, SecretStore secrets, BotState state, Repositories repo, MarketDataHub hub, IReadOnlyList<string> shown,
        DateTimeOffset now, int year, TaxLedger cryptoLedger, TaxLedger stockLedger)
    {
        var alerts = new List<AlertDto>();
        var pending = repo.Suggestions.List(SuggestionState.Pending, 1000).Count;
        if (pending > 0) alerts.Add(new AlertDto("pending-suggestions", "warn", pending == 1 ? "1 ordine azioni da confermare" : $"{pending} ordini azioni da confermare", "#/azioni"));   // final review M24

        if (state.Halted)
            alerts.Add(new AlertDto("halted", "danger",
                $"Bot bloccato: {state.HaltReason ?? "limite di rischio raggiunto"}. Nuovi ingressi rifiutati; uscite protettive e stop di emergenza restano attivi.", "#/crypto"));
        if (repo.Kv.Get("stocks.halted") == "1")                                         // final review F23
            alerts.Add(new AlertDto("stocks-halted", "danger",
                $"Azioni: blocco di rischio: {repo.Kv.Get("stocks.halt_reason") ?? "limite di rischio raggiunto"}. Nuovi acquisti non suggeriti; le vendite restano.", "#/azioni"));

        // only symbols the HUD shows and the hub has data for: a symbol dropped from a watchlist never alerts forever
        var known = hub.Symbols.ToHashSet(StringComparer.Ordinal);
        foreach (var symbol in shown.Where(known.Contains))
        {
            var p = hub.GetQuote(symbol);
            if (!p.Stale) continue;
            var text = p.AsOf is { } at
                ? $"Dati non aggiornati per {symbol}: ultimo dato delle {TimeZoneInfo.ConvertTime(at, MarketCalendar.TimeZoneFor(Venue.BorsaItaliana)).ToString("HH:mm", CultureInfo.InvariantCulture)} (ora italiana)"
                : $"Dati non disponibili per {symbol}";
            alerts.Add(new AlertDto($"stale:{symbol}", "warn", text, null));
        }

        // ruling P44: one alert, naming the realization year (every expiring entry has YearRealized = year − 4)
        if (cryptoLedger.ExpiringAtEndOf(year).Count + stockLedger.ExpiringAtEndOf(year).Count > 0)
            alerts.Add(new AlertDto("losses-expiring", "warn", $"minusvalenze {year - 4} scadono il 31/12", "#/impostazioni"));

        // spec 10 + ruling P43: from 1 December, the last trade dates settling this year
        if (MarketCalendar.LocalDate(Venue.Crypto, now).Month == 12)
        {
            var milan = MarketCalendar.LastTradeDateSettlingInYear(Venue.BorsaItaliana, year);
            var nyse = MarketCalendar.LastTradeDateSettlingInYear(Venue.Nyse, year);
            alerts.Add(new AlertDto("year-end", "info",
                $"Fine anno: ultimo giorno per vendere con regolamento nel {year}: Milano {milan.ToString("dd/MM", CultureInfo.InvariantCulture)}, NYSE {nyse.ToString("dd/MM", CultureInfo.InvariantCulture)}, crypto 31/12 entro le 23:00 UTC (mezzanotte a Roma)",
                "#/impostazioni"));
        }

        // ruling P54: only when a connection test stored capabilities without stop-limit
        ExchangeCapabilities? caps = null;
        try { caps = repo.Kv.GetJson<ExchangeCapabilities>("crypto.capabilities"); } catch (System.Text.Json.JsonException) { }
        if (caps is { StopLimit: false })
            alerts.Add(new AlertDto("no-stop-limit", "warn",
                "Senza stop-limit gli stop di emergenza non sono possibili: le posizioni sono protette solo mentre NERV è acceso.", "#/crypto"));

        if (store.LoadWarning is { } cw) alerts.Add(new AlertDto("config-warning", "danger", cw, "#/impostazioni"));
        if (secrets.LoadWarning is { } sw) alerts.Add(new AlertDto("secrets-warning", "danger", sw, "#/crypto"));
        return alerts;
    }
}
