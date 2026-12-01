using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Logging;
using BotMercati.Engine.Market;

namespace BotMercati.Engine.Api;

/// <summary>Crypto: exchange connection and test, balances, rules, orders, positions and the REALE gate (spec 13 Crypto, 17, 18).</summary>
internal static class EndpointsCrypto
{
    const string CapabilitiesKey = "crypto.capabilities";
    const string ZeroCostWarning = "Costo zero = tasse sull'intero incasso";

    public static void MapCryptoEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/crypto/exchanges", () => Results.Ok(ExchangeCatalog.All));
        api.MapGet("/crypto/connection", (ConfigStore store, SecretStore secrets, Repositories repo) => Results.Ok(Connection(store.Current, secrets, repo)));
        api.MapPut("/crypto/connection", PutConnection);
        api.MapPost("/crypto/connection/test", TestConnection);
        api.MapGet("/crypto/balances", Balances);
        api.MapGet("/crypto/settings", (ConfigStore store) => Results.Ok(Settings(store.Current.Crypto)));
        api.MapPut("/crypto/settings", PutSettings);
        api.MapGet("/crypto/orders", (string? state, BotState bot, Repositories repo) =>
        {
            var isPaper = bot.IsPaper;
            return (state ?? "open").ToLowerInvariant() switch
            {
                "open" => Results.Ok(repo.Orders.GetOpen(isPaper).Select(ApiViews.Order).ToList()),
                "closed" => Results.Ok(repo.Orders.GetClosed(isPaper).Select(ApiViews.Order).ToList()),
                _ => ApiHelpers.Invalid("Stato non valido: usa open o closed."),
            };
        });
        api.MapGet("/crypto/positions", Positions);
        api.MapGet("/crypto/live-eligibility", (LiveGate gate) =>
        {
            var g = gate.Evaluate();
            return Results.Ok(new EligibilityDto(g.Eligible, g.Checks));
        });
        api.MapPost("/crypto/mode", PostMode);
    }

    static ConnectionDto Connection(AppConfig cfg, SecretStore secrets, Repositories repo) => new(cfg.Crypto.ExchangeId, secrets.Last4(SecretNames.ExchangeApiKey),
        secrets.IsSet(SecretNames.ExchangeSecret), secrets.IsSet(SecretNames.ExchangePassphrase), cfg.Crypto.NoWithdrawAck, cfg.Crypto.LastTestOk, cfg.Crypto.LastTestAt,
        StoredCapabilities(repo));

    static ExchangeCapabilities? StoredCapabilities(Repositories repo)
    {
        try { return repo.Kv.GetJson<ExchangeCapabilities>(CapabilitiesKey); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    static CryptoSettingsDto Settings(CryptoSettings c, IReadOnlyList<string>? warnings = null) =>
        new(c.BudgetEur, c.Watchlist, c.Strategy, c.AssignedHoldings, warnings);

    // ---- connection ----

    static async Task<IResult> PutConnection(HttpContext ctx, ConfigStore store, SecretStore secrets, Repositories repo, BotState state, CryptoBot crypto,
        ExchangeProvider provider, Journal journal, IClock clock)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<ConnectionRequest>(ctx);
        if (err is not null) return err;
        if (ApiHelpers.RequirePassword(store.Current, req!.Password) is { } denied) return denied;

        var info = ExchangeCatalog.All.FirstOrDefault(e => string.Equals(e.Id, (req.ExchangeId ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        if (info is null) return ApiHelpers.Invalid($"Exchange non supportato: {req.ExchangeId}");
        var key = (req.ApiKey ?? "").Trim();
        var secret = (req.Secret ?? "").Trim();
        if (key.Length == 0 || secret.Length == 0) return ApiHelpers.Invalid("Inserisci chiave e segreto.");
        var passphrase = string.IsNullOrWhiteSpace(req.Passphrase) ? null : req.Passphrase.Trim();

        // ruling P55: a new exchange resets SIMULAZIONE, and is refused while anything REALE exists on the old one
        var old = store.Current.Crypto.ExchangeId;
        var changing = !string.Equals(info.Id, old, StringComparison.OrdinalIgnoreCase);
        if (changing)
        {
            if (state.Mode == BotMode.Live || repo.Orders.GetOpen(false).Count > 0 || repo.Positions.All(false).Count > 0)
                return ApiHelpers.Invalid($"Per cambiare exchange torna alla SIMULAZIONE, rimuovi le monete assegnate e chiudi ordini e posizioni REALI su {old}.");
            if (state.Running) await crypto.StopAsync("exchange", CancellationToken.None);   // outside the config lock
        }

        lock (store)
        {
            secrets.Set(SecretNames.ExchangeApiKey, key);
            secrets.Set(SecretNames.ExchangeSecret, secret);
            if (passphrase is null) secrets.Remove(SecretNames.ExchangePassphrase); else secrets.Set(SecretNames.ExchangePassphrase, passphrase);
            var cfg = store.Current;
            cfg.Crypto.ExchangeId = info.Id;
            cfg.Crypto.NoWithdrawAck = req.NoWithdrawAck;
            cfg.Crypto.LastTestOk = false;
            cfg.Crypto.LastTestAt = null;
            store.Save(cfg);
            repo.Kv.Delete(CapabilitiesKey);                                     // ruling P54
            provider.Reset();
            journal.Write("config", $"Chiavi API aggiornate per {info.Id}", MarketKind.Crypto);
        }

        if (changing)
        {
            await PaperReset.RunAsync(store.Current.Paper.InitialEur, skipStop: true, crypto, state, provider, repo, clock);
            journal.Write("config", $"Exchange cambiato da {old} a {info.Id}: SIMULAZIONE azzerata", MarketKind.Crypto);
        }
        return Results.Ok(Connection(store.Current, secrets, repo));
    }

    static async Task<IResult> TestConnection(HttpContext ctx, ConfigStore store, SecretStore secrets, Repositories repo, Func<BotMode, ICryptoExchange> exchangeFor,
        Journal journal, IClock clock)
    {
        if (!secrets.IsSet(SecretNames.ExchangeApiKey) || !secrets.IsSet(SecretNames.ExchangeSecret))
            return Results.Ok(new ConnectionTestDto(false, "Chiavi API non impostate", null, null, []));
        var ct = ctx.RequestAborted;
        var exchangeId = store.Current.Crypto.ExchangeId;
        try
        {
            var ex = exchangeFor(BotMode.Live);
            var server = await ex.GetServerTimeMsAsync(ct);
            var skew = server - clock.UtcNow.ToUnixTimeMilliseconds();
            var caps = await ex.GetCapabilitiesAsync(ct);
            var balances = await ex.GetBalancesAsync(ct);
            var preview = balances.Where(b => b.Value != 0m)
                .OrderBy(b => string.Equals(b.Key, "EUR", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(b => b.Key, StringComparer.Ordinal)
                .Take(5).Select(b => new BalancePreviewDto(b.Key, b.Value)).ToList();
            RecordTest(store, journal, clock, ok: true, $"Test della connessione a {exchangeId} riuscito");
            repo.Kv.SetJson(CapabilitiesKey, caps);                              // ruling P54
            var maxSkew = store.Current.Risk.MaxClockSkewMs;
            var message = Math.Abs(skew) > maxSkew
                ? $"Connessione riuscita, ma l'orologio del PC è sfasato di {skew} ms (massimo {maxSkew} ms): sincronizza l'ora di Windows"
                : "Connessione riuscita";
            return Results.Ok(new ConnectionTestDto(true, message, skew, caps, preview));
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            var message = LogScrubber.Scrub(e.Message, secrets.CurrentValues());
            RecordTest(store, journal, clock, ok: false, $"Test della connessione a {exchangeId} non riuscito: {message}");
            return Results.Ok(new ConnectionTestDto(false, message, null, null, []));
        }
    }

    static void RecordTest(ConfigStore store, Journal journal, IClock clock, bool ok, string message)
    {
        lock (store)
        {
            var cfg = store.Current;
            cfg.Crypto.LastTestOk = ok;
            cfg.Crypto.LastTestAt = clock.UtcNow;
            store.Save(cfg);
            journal.Write("config", message, MarketKind.Crypto);
        }
    }

    static async Task<IResult> Balances(HttpContext ctx, BotState state, Func<BotMode, ICryptoExchange> exchangeFor, IClock clock)
    {
        var ct = ctx.RequestAborted;
        var ex = exchangeFor(state.Mode);
        IReadOnlyDictionary<string, decimal> balances;
        try { balances = await ex.GetBalancesAsync(ct); }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { return Results.Ok(new BalancesDto(null, [])); }
        var asOf = clock.UtcNow;
        var items = new List<BalanceItemDto>();
        foreach (var (asset, total) in balances.Where(b => b.Value != 0m)
                     .OrderBy(b => string.Equals(b.Key, "EUR", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(b => b.Key, StringComparer.Ordinal))
        {
            decimal? eur = null;
            if (string.Equals(asset, "EUR", StringComparison.OrdinalIgnoreCase)) eur = total;
            else
            {
                try { if ((await ex.GetQuoteAsync($"{asset}/EUR", ct)).Last is > 0 and var last) eur = total * last; }
                catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { }
            }
            items.Add(new BalanceItemDto(asset, total, eur));
        }
        return Results.Ok(new BalancesDto(asOf, items));
    }

    // ---- rules ----

    static async Task<IResult> PutSettings(HttpContext ctx, ConfigStore store, Repositories repo, Journal journal)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<CryptoSettingsRequest>(ctx);
        if (err is not null) return err;
        if (ApiHelpers.RequirePassword(store.Current, req!.Password) is { } denied) return denied;

        // ruling P06: the strategy is validated before anything else
        if (req.Strategy is null) return ApiHelpers.Invalid("Strategia mancante.");
        IStrategy strategy;
        try { strategy = StrategyFactory.Create(req.Strategy); }
        catch (ArgumentException e) { return ApiHelpers.Invalid(ApiHelpers.MessageOf(e)); }

        if (req.BudgetEur < 0) return ApiHelpers.Invalid("Il budget non può essere negativo.");
        // ruling P17: EUR pairs only, whatever AllowNonEurPairs says
        var watchlist = new List<string>();
        foreach (var raw in req.Watchlist ?? [])
        {
            var s = ApiHelpers.Normalize(raw);
            if (s.Length == 0) continue;
            if (!ApiHelpers.CryptoSymbol().IsMatch(s)) return ApiHelpers.Invalid("solo coppie in EUR");
            if (!watchlist.Contains(s, StringComparer.Ordinal)) watchlist.Add(s);
        }
        var holdings = new List<AssignedHolding>();
        foreach (var h in req.AssignedHoldings ?? [])
        {
            var asset = ApiHelpers.Normalize(h.Asset);
            if (!ApiHelpers.CryptoAsset().IsMatch(asset) || asset == "EUR") return ApiHelpers.Invalid($"Moneta non valida: {h.Asset}");
            if (h.Quantity <= 0) return ApiHelpers.Invalid($"Quantità non valida per {asset}");
            if (h.UnitCostEur < 0) return ApiHelpers.Invalid($"Costo unitario non valido per {asset}");
            if (holdings.Any(x => x.Asset == asset)) return ApiHelpers.Invalid($"Moneta ripetuta: {asset}");
            holdings.Add(new AssignedHolding(asset, h.Quantity, h.UnitCostEur));
        }

        lock (store)
        {
            var cfg = store.Current;
            ApplyHoldingDeltas(repo, cfg.Crypto.AssignedHoldings, holdings, strategy.Id);
            // ruling P58: fresh collections, never mutated in place (the bot loops read them without the lock)
            cfg.Crypto.BudgetEur = req.BudgetEur;
            cfg.Crypto.Watchlist = watchlist.ToList();
            cfg.Crypto.Strategy = req.Strategy;
            cfg.Crypto.AssignedHoldings = [.. holdings];
            store.Save(cfg);
            journal.Write("config", "Regole crypto aggiornate", MarketKind.Crypto, null,
                new { budgetEur = req.BudgetEur, watchlist, strategy = req.Strategy.Kind, assignedHoldings = holdings.Count });
        }
        IReadOnlyList<string> warnings = holdings.Any(h => h.UnitCostEur == 0m) ? [ZeroCostWarning] : [];
        return Results.Ok(Settings(store.Current.Crypto, warnings));
    }

    /// <summary>Ruling P50: live positions change only by the quantity delta of each assigned holding; stops, highest price and steps stay.</summary>
    static void ApplyHoldingDeltas(Repositories repo, IReadOnlyList<AssignedHolding> before, IReadOnlyList<AssignedHolding> after, string strategyId)
    {
        static decimal Qty(IReadOnlyList<AssignedHolding> list, string asset) =>
            list.Where(h => string.Equals(h.Asset, asset, StringComparison.OrdinalIgnoreCase)).Sum(h => h.Quantity);

        var assets = before.Concat(after).Select(h => h.Asset.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList();
        foreach (var asset in assets)
        {
            var delta = Qty(after, asset) - Qty(before, asset);
            if (delta == 0m) continue;
            var symbol = asset + "/EUR";
            var pos = repo.Positions.Get(symbol, isPaper: false);
            if (delta > 0)
            {
                var cost = after.First(h => string.Equals(h.Asset, asset, StringComparison.OrdinalIgnoreCase)).UnitCostEur;
                if (pos is null) repo.Positions.Upsert(new PositionState(symbol, delta, cost, cost, 0m, 0, strategyId, true), isPaper: false);
                else
                {
                    var q = pos.Quantity + delta;
                    repo.Positions.Upsert(pos with { Quantity = q, AverageEntryPrice = (pos.Quantity * pos.AverageEntryPrice + delta * cost) / q }, isPaper: false);
                }
            }
            else if (pos is not null)
            {
                var q = Math.Max(0m, pos.Quantity + delta);
                if (q == 0m)
                {
                    repo.Positions.Delete(symbol, isPaper: false);
                    repo.Kv.Delete($"crypto.review:live:{symbol}");
                }
                else repo.Positions.Upsert(pos with { Quantity = q }, isPaper: false);
            }
        }
    }

    // ---- positions and mode ----

    static IResult Positions(ConfigStore store, BotState state, Repositories repo, MarketDataHub hub)
    {
        var isPaper = state.IsPaper;
        var trend = store.Current.Crypto.Strategy.Trend ?? new TrendAtrParams();
        var emergency = repo.Orders.GetOpen(isPaper).Where(o => o.Request.Purpose == OrderPurpose.EmergencyStop).ToList();
        var list = repo.Positions.All(isPaper).Select(p =>
        {
            decimal? last = hub.GetQuote(p.Symbol).Value is { Last: > 0 } q ? q.Last : null;
            // ruling P45: no phantom stop for positions without one
            var hasStop = p.StrategyId == "trend" && p.InitialStopDistance > 0;
            var openStop = emergency.FirstOrDefault(o => o.Request.Symbol == p.Symbol)?.Request.StopPrice;
            return new PositionDto(p.Symbol, p.Quantity, p.AverageEntryPrice, last, last * p.Quantity, last is { } l ? (l - p.AverageEntryPrice) * p.Quantity : null,
                hasStop ? ExitRules.StopPrice(p) : null, openStop ?? (hasStop ? ExitRules.EmergencyStopPrice(p, trend) : null), p.StrategyId, isPaper);
        }).ToList();
        return Results.Ok(list);
    }

    static async Task<IResult> PostMode(HttpContext ctx, ConfigStore store, BotState state, CryptoBot crypto, LiveGate gate, ApiViews views, SseHub sse)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<ModeRequest>(ctx);
        if (err is not null) return err;
        var mode = (req!.Mode ?? "").Trim();
        if (string.Equals(mode, "paper", StringComparison.OrdinalIgnoreCase))
        {
            if (state.Mode == BotMode.Live)
            {
                await crypto.StopAsync("mode", CancellationToken.None);         // carry-over 15: stop while still live, emergency stops stay
                gate.SwitchToPaper("ui");
            }
            return EndpointsBot.StatusChanged(views, sse);
        }
        if (!string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase)) return ApiHelpers.Invalid("Modalità non valida: usa paper o live.");

        // ruling P51: confirm text, then a missing password, then the gate
        if (!string.Equals(req.Confirm, "ATTIVA", StringComparison.Ordinal))
            return ApiHelpers.Error(400, "confirm_required", "Scrivi ATTIVA per confermare.");
        if (!ApiHelpers.PasswordSet(store.Current)) return ApiHelpers.PasswordNotSet();
        var r = gate.Activate(req.Confirm!, req.Password ?? "");
        if (r.Ok) return EndpointsBot.StatusChanged(views, sse);
        return r.Error switch
        {
            "live_not_allowed" => Results.Json(new LiveRefusedDto("live_not_allowed", "Requisiti per la modalità REALE non soddisfatti", r.Gate.Checks), statusCode: 422),
            "wrong_password" => ApiHelpers.WrongPassword(),
            _ => ApiHelpers.Error(400, "confirm_required", "Scrivi ATTIVA per confermare."),
        };
    }
}
