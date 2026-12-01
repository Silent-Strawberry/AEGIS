using BotMercati.Core.Calendar;
using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Text;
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
    /// <summary>Final review F15 (also used by the stock settings).</summary>
    internal const string OwnerWarning = "Le posizioni esistenti restano della strategia precedente: escono solo con le sue regole o a mano";
    const string ChangedDuringTest = "Le impostazioni dell'exchange sono cambiate durante il test: ripeti il test.";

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
            GateResult g;
            try { g = gate.Evaluate(); }
            catch (ArgumentException e) { return ApiHelpers.Invalid(ApiHelpers.MessageOf(e)); }   // fix round 1 (I4): a stored strategy that no longer validates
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

    static bool LiveStateExists(BotState state, Repositories repo) =>
        state.Mode == BotMode.Live || repo.Orders.GetOpen(false).Count > 0 || repo.Positions.All(false).Count > 0;

    // ---- connection ----

    static async Task<IResult> PutConnection(HttpContext ctx, ConfigStore store, SecretStore secrets, Repositories repo, BotState state, CryptoBot crypto,
        ExchangeProvider provider, Journal journal, IClock clock, ApiViews views, SseHub sse, Reconciler reconciler)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<ConnectionRequest>(ctx);
        if (err is not null) return err;
        if (ApiHelpers.RequirePassword(store.Current, req!.Password) is { } denied) return denied;

        var info = ExchangeCatalog.All.FirstOrDefault(e => string.Equals(e.Id, (req.ExchangeId ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        if (info is null) return ApiHelpers.Invalid($"Exchange non supportato: {req.ExchangeId}");
        var key = (req.ApiKey ?? "").Trim();
        var secret = (req.Secret ?? "").Trim();
        if (key.Length == 0 || secret.Length == 0) return ApiHelpers.Invalid("Inserisci chiave e segreto.");
        // fix round 1 (R6): null keeps the stored passphrase, "" clears it; an exchange that needs one refuses to go without
        var clearPassphrase = req.Passphrase is not null && req.Passphrase.Trim().Length == 0;
        var newPassphrase = clearPassphrase ? null : req.Passphrase?.Trim();
        var effective = req.Passphrase is null ? secrets.Get(SecretNames.ExchangePassphrase) : newPassphrase;
        if (ExchangeCatalog.ProfileFor(info.Id).RequiresPassphrase && string.IsNullOrEmpty(effective))
            return ApiHelpers.Invalid($"{info.Name} richiede la passphrase della chiave API.");

        // ruling P55: a new exchange resets SIMULAZIONE, and is refused while anything REALE exists on the old one
        var old = store.Current.Crypto.ExchangeId;
        var changing = !string.Equals(info.Id, old, StringComparison.OrdinalIgnoreCase);
        var refused = ApiHelpers.Invalid($"Per cambiare exchange torna alla SIMULAZIONE, rimuovi le monete assegnate e chiudi ordini e posizioni REALI su {old}.");
        if (changing)
        {
            if (LiveStateExists(state, repo)) return refused;
            if (state.Running) await crypto.StopAsync("exchange", CancellationToken.None);   // outside the config lock and the cycle gate
        }
        // final review M10: new keys while REALE is active stop the bot (outside the gate) and force a full reconcile at the next start
        var liveKeys = !changing && state.Mode == BotMode.Live;
        if (liveKeys && state.Running) await crypto.StopSafelyAsync("chiavi");

        // fix round 1 (R1): the save and the paper reset run between two cycles
        var result = await crypto.EditBetweenCyclesAsync<IResult?>(() =>
        {
            if (changing && LiveStateExists(state, repo)) return refused;
            lock (store)
            {
                secrets.Set(SecretNames.ExchangeApiKey, key);
                secrets.Set(SecretNames.ExchangeSecret, secret);
                if (clearPassphrase) secrets.Remove(SecretNames.ExchangePassphrase);
                else if (newPassphrase is not null) secrets.Set(SecretNames.ExchangePassphrase, newPassphrase);
                var cfg = store.Current;
                cfg.Crypto.ExchangeId = info.Id;
                cfg.Crypto.NoWithdrawAck = req.NoWithdrawAck;
                cfg.Crypto.LastTestOk = false;
                cfg.Crypto.LastTestAt = null;
                store.Save(cfg);
                repo.Kv.Delete(CapabilitiesKey);                                 // ruling P54
                provider.Reset();
                journal.Write("config", $"Chiavi API aggiornate per {info.Id}", MarketKind.Crypto);
            }
            if (changing)
            {
                PaperReset.Run(store.Current.Paper.InitialEur, provider, repo, clock);
                journal.Write("config", $"Exchange cambiato da {old} a {info.Id}: SIMULAZIONE azzerata", MarketKind.Crypto);
            }
            return null;
        }, CancellationToken.None);
        if (result is not null) return result;
        if (liveKeys) reconciler.Invalidate();
        if (changing || liveKeys) sse.Publish("status", views.Status());
        return Results.Ok(Connection(store.Current, secrets, repo));
    }

    static async Task<IResult> TestConnection(HttpContext ctx, ConfigStore store, SecretStore secrets, Repositories repo, Func<BotMode, ICryptoExchange> exchangeFor,
        Journal journal, IClock clock)
    {
        if (!secrets.IsSet(SecretNames.ExchangeApiKey) || !secrets.IsSet(SecretNames.ExchangeSecret))
            return Results.Ok(new ConnectionTestDto(false, ExchangeProvider.NoKeysMessage, null, null, []));
        var ct = ctx.RequestAborted;
        // fix round 1 (R2): what was tested; a result for other settings is never recorded
        var exchangeId = store.Current.Crypto.ExchangeId;
        var apiKey = secrets.Get(SecretNames.ExchangeApiKey);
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
            if (!RecordTest(store, secrets, repo, journal, clock, exchangeId, apiKey, caps, $"Test della connessione a {exchangeId} riuscito"))
                return Results.Ok(new ConnectionTestDto(false, ChangedDuringTest, null, null, []));
            var maxSkew = store.Current.Risk.MaxClockSkewMs;
            var message = Math.Abs(skew) > maxSkew
                ? $"Connessione riuscita, ma l'orologio del PC è sfasato di {skew} ms (massimo {maxSkew} ms): sincronizza l'ora di Windows"
                : "Connessione riuscita";
            return Results.Ok(new ConnectionTestDto(true, message, skew, caps, preview));
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            var message = LogScrubber.Scrub(e.Message, secrets.CurrentValues());
            if (!RecordTest(store, secrets, repo, journal, clock, exchangeId, apiKey, null, $"Test della connessione a {exchangeId} non riuscito: {message}"))
                return Results.Ok(new ConnectionTestDto(false, ChangedDuringTest, null, null, []));
            return Results.Ok(new ConnectionTestDto(false, message, null, null, []));
        }
    }

    /// <summary>Records the outcome (<paramref name="caps"/> null = failed) unless exchange or key changed meanwhile; false then.</summary>
    static bool RecordTest(ConfigStore store, SecretStore secrets, Repositories repo, Journal journal, IClock clock, string exchangeId, string? apiKey,
        ExchangeCapabilities? caps, string message)
    {
        lock (store)
        {
            var cfg = store.Current;
            if (cfg.Crypto.ExchangeId != exchangeId || secrets.Get(SecretNames.ExchangeApiKey) != apiKey) return false;
            cfg.Crypto.LastTestOk = caps is not null;
            cfg.Crypto.LastTestAt = clock.UtcNow;
            store.Save(cfg);
            if (caps is not null) repo.Kv.SetJson(CapabilitiesKey, caps);       // ruling P54
            journal.Write("config", message, MarketKind.Crypto);
            return true;
        }
    }

    static async Task<IResult> Balances(HttpContext ctx, BotState state, SecretStore secrets, Func<BotMode, ICryptoExchange> exchangeFor, IClock clock)
    {
        var ct = ctx.RequestAborted;
        ICryptoExchange ex;
        IReadOnlyDictionary<string, decimal> balances;
        try
        {
            ex = exchangeFor(state.Mode);                                        // REALE without keys throws (fix round 1, R12)
            balances = await ex.GetBalancesAsync(ct);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            // fix round 1 (R8): the UI says why there is nothing to show
            return Results.Ok(new BalancesDto(null, [], "Exchange non raggiungibile: " + LogScrubber.Scrub(e.Message, secrets.CurrentValues())));
        }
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

    static async Task<IResult> PutSettings(HttpContext ctx, ConfigStore store, Repositories repo, Journal journal, CryptoBot crypto, MarketDataHub hub, IClock clock)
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

        // fix round 1 (I1): between two cycles (gate first, then the config lock; nothing awaits inside the lock), so the cycle
        // and the reconciler never write back a position this edit changed
        var refused = await crypto.EditBetweenCyclesAsync<IResult?>(() =>
        {
            lock (store)
            {
                var cfg = store.Current;
                var changes = PlanHoldingChanges(repo, cfg.Crypto.AssignedHoldings, holdings, strategy.Id);
                // fix round 1 (I2): an emergency stop or another REALE order sized for the old quantity must go first
                var open = repo.Orders.GetOpen(false);
                if (changes.FirstOrDefault(c => c.Delta < 0 && open.Any(o => o.Request.Symbol == c.Symbol)) is { } blocked)
                    return ApiHelpers.Invalid($"Prima rimuovi gli stop di emergenza e attendi la chiusura degli ordini REALI su {blocked.Symbol}");

                // A-M5: config.json first, positions second; a failed save changes neither (and restores the in-memory config)
                var before = (cfg.Crypto.BudgetEur, cfg.Crypto.Watchlist, cfg.Crypto.Strategy, cfg.Crypto.AssignedHoldings);
                // ruling P58: fresh collections, never mutated in place (the bot loops read them without the lock)
                cfg.Crypto.BudgetEur = req.BudgetEur;
                cfg.Crypto.Watchlist = watchlist.ToList();
                cfg.Crypto.Strategy = req.Strategy;
                cfg.Crypto.AssignedHoldings = [.. holdings];
                try { store.Save(cfg); }
                catch
                {
                    (cfg.Crypto.BudgetEur, cfg.Crypto.Watchlist, cfg.Crypto.Strategy, cfg.Crypto.AssignedHoldings) = before;
                    throw;
                }
                foreach (var c in changes) Apply(repo, c);
                journal.Write("config", "Regole crypto aggiornate", MarketKind.Crypto, null,
                    new { budgetEur = req.BudgetEur, watchlist, strategy = req.Strategy.Kind, assignedHoldings = holdings.Count });

                // final review F8: a budget change and an assigned-holding change are a deposit or a withdrawal, not a trading result
                var budgetDelta = req.BudgetEur - before.BudgetEur;
                var holdingsDelta = changes.Sum(c => c.Delta * HandOverPrice(hub, c.Symbol, before.AssignedHoldings, holdings));
                var day = MarketCalendar.LocalDate(Venue.Crypto, clock.UtcNow);
                var paper = HaltReferences.Shift(repo.Kv, "paper", day, budgetDelta);
                var live = HaltReferences.Shift(repo.Kv, "live", day, budgetDelta + holdingsDelta);
                if (paper || live)
                    journal.Write("config", $"Riferimenti dei limiti di perdita spostati come un versamento o un prelievo: SIMULAZIONE {ItalianNumber.FormatEur(paper ? budgetDelta : 0m)}, REALE {ItalianNumber.FormatEur(live ? budgetDelta + holdingsDelta : 0m)}",
                        MarketKind.Crypto, null, new { budgetDeltaEur = budgetDelta, holdingsDeltaEur = holdingsDelta });
                return null;
            }
        }, CancellationToken.None);
        if (refused is not null) return refused;
        var warnings = new List<string>();
        if (holdings.Any(h => h.UnitCostEur == 0m)) warnings.Add(ZeroCostWarning);
        // final review F15: positions keep the strategy that opened them
        if (repo.Positions.All(true).Concat(repo.Positions.All(false)).Any(p => p.Quantity > 0 && !string.Equals(p.StrategyId, strategy.Id, StringComparison.OrdinalIgnoreCase)))
            warnings.Add(OwnerWarning);
        return Results.Ok(Settings(store.Current.Crypto, warnings));
    }

    /// <summary>Final review F8: the hub's last fresh price of the symbol, else the holding's unit cost.</summary>
    static decimal HandOverPrice(MarketDataHub hub, string symbol, IReadOnlyList<AssignedHolding> before, IReadOnlyList<AssignedHolding> after)
    {
        var p = hub.GetQuote(symbol);
        if (!p.Stale && p.Value is { Last: > 0 } q) return q.Last;
        var asset = CryptoAccount.BaseOf(symbol);
        return after.Concat(before).FirstOrDefault(h => string.Equals(h.Asset, asset, StringComparison.OrdinalIgnoreCase))?.UnitCostEur ?? 0m;
    }

    /// <summary>One live position change: <c>After</c> null with a negative delta = delete (when <c>Before</c> exists).</summary>
    internal sealed record HoldingChange(string Symbol, decimal Delta, PositionState? Before, PositionState? After);

    /// <summary>
    /// Ruling P50: live positions change only by the quantity delta of each assigned holding; stops, highest price and steps
    /// stay. Planned from the old list and the stored positions, written only after config.json is saved.
    /// </summary>
    internal static List<HoldingChange> PlanHoldingChanges(Repositories repo, IReadOnlyList<AssignedHolding> before, IReadOnlyList<AssignedHolding> after, string strategyId)
    {
        static decimal Qty(IReadOnlyList<AssignedHolding> list, string asset) =>
            list.Where(h => string.Equals(h.Asset, asset, StringComparison.OrdinalIgnoreCase)).Sum(h => h.Quantity);

        var changes = new List<HoldingChange>();
        foreach (var asset in before.Concat(after).Select(h => h.Asset.ToUpperInvariant()).Distinct(StringComparer.Ordinal))
        {
            var delta = Qty(after, asset) - Qty(before, asset);
            if (delta == 0m) continue;
            var symbol = asset + "/EUR";
            var pos = repo.Positions.Get(symbol, isPaper: false);
            PositionState? next;
            if (delta > 0)
            {
                var cost = after.First(h => string.Equals(h.Asset, asset, StringComparison.OrdinalIgnoreCase)).UnitCostEur;
                if (pos is null) next = new PositionState(symbol, delta, cost, cost, 0m, 0, strategyId, true);
                else
                {
                    var q = pos.Quantity + delta;
                    // final review residual R1: the blended tax cost never becomes the exit anchor; the stops stay where they were.
                    // Residual 2: only a position that already has its stop; without one, GiveStop anchors it at Last on the first REALE cycle.
                    next = pos with
                    {
                        Quantity = q, AverageEntryPrice = (pos.Quantity * pos.AverageEntryPrice + delta * cost) / q,
                        ExitReference = pos.InitialStopDistance > 0 ? pos.ExitReference ?? pos.AverageEntryPrice : pos.ExitReference,
                    };
                }
            }
            else
            {
                var q = pos is null ? 0m : Math.Max(0m, pos.Quantity + delta);
                next = pos is null || q == 0m ? null : pos with { Quantity = q };
            }
            changes.Add(new HoldingChange(symbol, delta, pos, next));
        }
        return changes;
    }

    internal static void Apply(Repositories repo, HoldingChange c)
    {
        if (c.After is not null) repo.Positions.Upsert(c.After, isPaper: false);
        else if (c.Before is not null)
        {
            repo.Positions.Delete(c.Symbol, isPaper: false);
            repo.Kv.Delete($"crypto.review:live:{c.Symbol}");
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
            var point = hub.GetQuote(p.Symbol);                                    // final review M22: the UI dims a stale row
            decimal? last = point.Value is { Last: > 0 } q ? q.Last : null;
            // ruling P45: no phantom stop for positions without one
            var hasStop = p.StrategyId == "trend" && p.InitialStopDistance > 0;
            var openStop = emergency.FirstOrDefault(o => o.Request.Symbol == p.Symbol)?.Request.StopPrice;
            // final review F13: in REALE the price is the open order's only; SIMULAZIONE shows the computed level and places none (P32)
            decimal? esPrice = openStop ?? (hasStop && isPaper ? ExitRules.EmergencyStopPrice(p, trend) : null);
            bool? placed = isPaper || !(hasStop || openStop is not null) ? null : openStop is not null;
            return new PositionDto(p.Symbol, p.Quantity, p.AverageEntryPrice, last, last * p.Quantity, last is { } l ? (l - p.AverageEntryPrice) * p.Quantity : null,
                hasStop ? ExitRules.StopPrice(p) : null, esPrice, p.StrategyId, isPaper, placed, point.Stale, point.AsOf);
        }).ToList();
        return Results.Ok(list);
    }

    static async Task<IResult> PostMode(HttpContext ctx, ConfigStore store, BotState state, CryptoBot crypto, LiveGate gate, Journal journal, ApiViews views, SseHub sse)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<ModeRequest>(ctx);
        if (err is not null) return err;
        var mode = (req!.Mode ?? "").Trim();
        if (string.Equals(mode, "paper", StringComparison.OrdinalIgnoreCase))
        {
            if (state.Mode == BotMode.Live)
            {
                await EndpointsBot.StopAsync(crypto, journal, "mode");          // carry-over 15: stop while still live, emergency stops stay
                gate.SwitchToPaper("ui");
            }
            return EndpointsBot.StatusChanged(views, sse);
        }
        if (!string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase)) return ApiHelpers.Invalid("Modalità non valida: usa paper o live.");

        // ruling P51: confirm text, then a missing password, then the gate
        if (!string.Equals(req.Confirm, "ATTIVA", StringComparison.Ordinal))
            return ApiHelpers.Error(400, "confirm_required", "Scrivi ATTIVA per confermare.");
        if (!ApiHelpers.PasswordSet(store.Current)) return ApiHelpers.PasswordNotSet();
        ActivationResult r;
        try { r = gate.Activate(req.Confirm!, req.Password ?? ""); }
        catch (ArgumentException e) { return ApiHelpers.Invalid(ApiHelpers.MessageOf(e)); }   // fix round 1 (I4)
        if (r.Ok) return EndpointsBot.StatusChanged(views, sse);
        return r.Error switch
        {
            "live_not_allowed" => Results.Json(new LiveRefusedDto("live_not_allowed", "Requisiti per la modalità REALE non soddisfatti", r.Gate.Checks), statusCode: 422),
            "wrong_password" => ApiHelpers.WrongPassword(),
            _ => ApiHelpers.Error(400, "confirm_required", "Scrivi ATTIVA per confermare."),
        };
    }
}
