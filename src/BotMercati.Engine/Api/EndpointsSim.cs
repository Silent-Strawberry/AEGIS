using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotMercati.Core.Backtest;
using BotMercati.Core.Calendar;
using BotMercati.Core.Estimates;
using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Core.Text;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Market;

namespace BotMercati.Engine.Api;

/// <summary>
/// The synchronous paper-reset steps shared by <c>POST /api/sim/paper/reset</c> and an exchange change (ruling P55). Callers
/// stop the bot first (outside any lock) and run this inside <see cref="CryptoBot.EditBetweenCyclesAsync"/> (fix round 1, R1).
/// </summary>
internal static class PaperReset
{
    public static void Run(decimal initialEur, ExchangeProvider provider, Repositories repo, IClock clock)
    {
        provider.ResetPaper(initialEur);
        repo.Positions.DeleteAll(true);
        var now = clock.UtcNow;
        foreach (var o in repo.Orders.GetOpen(true)) repo.Orders.Upsert(o with { State = OrderState.Cancelled, UpdatedAt = now });
        repo.Kv.Set("paper.reset_at", now.ToString("O", CultureInfo.InvariantCulture));
        repo.Kv.Delete("paper.fingerprint");                                     // carry-over 13: the 7-day clock restarts
        // the new portfolio starts its own peak and day start: an old paper peak would halt it at once for drawdown
        repo.Kv.Delete("bot.peak:paper");
        repo.Kv.Delete($"bot.daystart:paper:{MarketCalendar.LocalDate(Venue.Crypto, now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
    }
}

/// <summary>Backtests, paper reset and market estimates (spec 11, 12, 18.5–18.6).</summary>
internal static class EndpointsSim
{
    const string CoinbaseId = "coinbase";
    const string StockSource = "stocks";
    const int EstimateDays = 400;

    public static void MapSimEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/sim/backtest", RunBacktest);
        api.MapGet("/sim/backtests", (Repositories repo) =>
            Results.Ok(repo.Backtests.List().Select(b => new BacktestListItem(b.Id, b.CreatedAt, b.Symbols, b.StrategyKind, b.Cagr, b.MaxDrawdown)).ToList()));
        api.MapGet("/sim/backtests/{id:long}", (long id, Repositories repo) =>
        {
            // ruling P48: the stored flat dto with its real id, never re-deserialized
            if (repo.Backtests.Get(id) is not { } rec) return ApiHelpers.NotFound("Backtest non trovato.");
            var o = JsonNode.Parse(rec.ResultJson)!.AsObject();
            o["id"] = rec.Id;
            return Results.Content(o.ToJsonString(), "application/json; charset=utf-8");
        });
        api.MapPost("/sim/paper/reset", PostPaperReset);
        api.MapGet("/estimates", Estimates);
    }

    const int MaxYears = 15;

    static async Task<IResult> RunBacktest(HttpContext ctx, ConfigStore store, Repositories repo, Func<BotMode, ICryptoExchange> exchangeFor, ExchangeProvider provider,
        IStockData stockData, SecretStore secrets, ILoggerFactory logs, IClock clock)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<BacktestRequest>(ctx);
        if (err is not null) return err;

        // ruling P06: the strategy is validated before any fetch or run
        if (req!.Strategy is null) return ApiHelpers.Invalid("Strategia mancante.");
        IStrategy strategy;
        try { strategy = StrategyFactory.Create(req.Strategy); }
        catch (ArgumentException e) { return ApiHelpers.Invalid(ApiHelpers.MessageOf(e)); }

        var symbols = (req.Symbols ?? []).Select(ApiHelpers.Normalize).Where(s => s.Length > 0).ToList();
        if (symbols.Count is < 1 or > 10) return ApiHelpers.Invalid("Da 1 a 10 simboli.");
        foreach (var s in symbols)
            if (!(s.Contains('/') ? ApiHelpers.CryptoSymbol().IsMatch(s) : ApiHelpers.StockSymbol().IsMatch(s))) return ApiHelpers.Invalid($"Simbolo non valido: {s}");
        // fix round 1 (R15): every check before any fetch
        if (symbols.GroupBy(s => s, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } dup) return ApiHelpers.Invalid($"Simbolo ripetuto: {dup.Key}");
        if (req.From is not { } from || req.To is not { } to || from >= to) return ApiHelpers.Invalid("La data iniziale deve precedere quella finale.");
        if (to > MarketCalendar.LocalDate(Venue.Crypto, clock.UtcNow)) return ApiHelpers.Invalid("La data finale non può essere nel futuro.");
        if (from < to.AddYears(-MaxYears)) return ApiHelpers.Invalid($"Il periodo può essere al massimo di {MaxYears} anni.");
        if (!Enum.IsDefined(req.Regime)) return ApiHelpers.Invalid("Regime fiscale non valido.");
        if (req.InitialCapitalEur <= 0) return ApiHelpers.Invalid("Il capitale iniziale deve essere maggiore di 0.");
        if (req.FeeRate is < 0 or >= 1 || req.SlippageRate is < 0 or >= 1) return ApiHelpers.Invalid("Commissioni e slippage devono essere frazioni tra 0 e 1.");
        var inSample = req.InSampleFraction ?? 1.0;
        if (!(inSample > 0 && inSample <= 1)) return ApiHelpers.Invalid("La quota del periodo di prova deve essere tra 0 e 1.");

        var cfg = store.Current;
        var now = clock.UtcNow;
        var ct = ctx.RequestAborted;
        var loader = new CandleLoader(repo, exchangeFor, provider, stockData, now, logs.CreateLogger("BotMercati.Engine.Api.Candles"), secrets);
        var instruments = new List<Instrument>();
        var daily = new Dictionary<string, IReadOnlyList<Candle>>(StringComparer.Ordinal);
        var warnings = new List<string>();
        foreach (var s in symbols)
        {
            var inst = InstrumentFor(cfg, s);
            var candles = await loader.LoadAsync(inst, from, to, warnings, ct);
            if (candles.Count == 0)
                return ApiHelpers.Error(422, "no_data", $"Nessun dato storico per {inst.Symbol} nel periodo scelto."
                    + (loader.FetchError(inst.Symbol) is { } why ? $" Download non riuscito: {why}" : ""));   // fix round 1 (R13)
            instruments.Add(inst);
            daily[inst.Symbol] = candles;
        }

        var bcfg = new BacktestConfig(instruments, daily, req.Strategy, req.InitialCapitalEur, req.FeeRate, req.SlippageRate, req.ApplyTaxes, req.Regime, cfg.Risk, inSample,
            StockWholeShares: true, StockFeeMinEur: cfg.Stocks.StockFeeMinEur);                // final review M4: whole shares, the broker's minimum fee
        BacktestResult result;
        try { result = await Task.Run(() => Backtester.Run(bcfg), ct); }
        catch (ArgumentException e) { return ApiHelpers.Invalid(ApiHelpers.MessageOf(e)); }   // carry-over 3: duplicate symbols, two candles on one date, bad prices
        if (warnings.Count > 0) result = result with { Warnings = result.Warnings.Concat(warnings).ToList() };

        // ruling P48: the stored JSON is the flat dto (HTTP options, NaN → null); the response carries the real id
        var dto = BacktestDto.From(result, 0, inSample);
        var json = JsonSerializer.Serialize(dto, ApiHelpers.JsonOf(ctx));
        var id = repo.Backtests.Add(new BacktestRecord(0, now, instruments.Select(i => i.Symbol).ToList(), req.Strategy.Kind.ToLowerInvariant(), strategy.ParamsHash,
            result.Stats.Cagr, result.Stats.MaxDrawdown, json));
        return Results.Ok(dto with { Id = id });
    }

    /// <summary>Ruling P39: stocks carry their configured tax category; crypto is unchanged.</summary>
    static Instrument InstrumentFor(AppConfig cfg, string symbol)
    {
        var inst = InstrumentResolver.For(symbol);
        return inst.Market == MarketKind.Stock ? inst with { TaxCategory = cfg.Stocks.TaxCategoryFor(inst.Symbol) } : inst;
    }

    static async Task<IResult> PostPaperReset(HttpContext ctx, ConfigStore store, CryptoBot crypto, BotState state, ExchangeProvider provider, Repositories repo,
        Journal journal, IClock clock, ApiViews views, SseHub sse)
    {
        var (req, err) = await ApiHelpers.ReadRequiredAsync<PaperResetRequest>(ctx);
        if (err is not null) return err;
        if (ApiHelpers.RequirePassword(store.Current, req!.Password) is { } denied) return denied;
        if (req.InitialEur <= 0) return ApiHelpers.Invalid("Il saldo iniziale deve essere maggiore di 0.");
        if (state.Mode == BotMode.Paper) await crypto.StopAsync("reset", CancellationToken.None);   // outside any lock
        await crypto.EditBetweenCyclesAsync(() =>                                // fix round 1 (R1): between two cycles
        {
            PaperReset.Run(req.InitialEur, provider, repo, clock);
            lock (store)
            {
                var cfg = store.Current;
                cfg.Paper.InitialEur = req.InitialEur;
                store.Save(cfg);
                journal.Write("config", $"SIMULAZIONE azzerata: saldo iniziale {ItalianNumber.FormatEur(req.InitialEur)}", MarketKind.Crypto, null, new { initialEur = req.InitialEur });
            }
            return true;
        }, CancellationToken.None);
        return EndpointsBot.StatusChanged(views, sse);
    }

    static async Task<IResult> Estimates(HttpContext ctx, string? symbols, ConfigStore store, Repositories repo, Func<BotMode, ICryptoExchange> exchangeFor,
        ExchangeProvider provider, IStockData stockData, MarketDataHub hub, SecretStore secrets, ILoggerFactory logs, IClock clock)
    {
        var cfg = store.Current;
        var now = clock.UtcNow;
        var ct = ctx.RequestAborted;
        var today = MarketCalendar.LocalDate(Venue.Crypto, now);
        var loader = new CandleLoader(repo, exchangeFor, provider, stockData, now, logs.CreateLogger("BotMercati.Engine.Api.Candles"), secrets);
        var list = (symbols ?? "").Split(',').Select(ApiHelpers.Normalize).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).Take(50).ToList();
        var estimates = new List<Estimate>();
        foreach (var s in list)
        {
            // a symbol without candles (or not supported) is left out: the UI lists it as "Dati insufficienti"
            if (!(s.Contains('/') ? ApiHelpers.CryptoSymbol().IsMatch(s) : ApiHelpers.StockSymbol().IsMatch(s))) continue;
            var inst = InstrumentFor(cfg, s);
            var candles = await loader.LoadAsync(inst, today.AddDays(-EstimateDays), today, [], ct);
            if (candles.Count == 0) continue;
            estimates.Add(MarketEstimator.Estimate(inst, candles));
        }
        var fg = hub.FearGreed;
        var crypto = MarketEstimator.Crypto(today, fg.AsOf is null ? null : fg.Value, hub.FearGreedLabel, null);   // funding rate not fetched in this version
        return Results.Ok(new EstimatesDto(estimates, crypto));
    }

    /// <summary>
    /// Daily candles from the cache, gaps filled from the connected exchange (crypto, source = its id) or the stock data
    /// (source "stocks"), then stored. Crypto history that still starts more than 7 days after <c>from</c> is completed
    /// before the exchange's first candle with Coinbase public candles (spec 18.5–18.6), with a warning.
    /// Only completed, sane candles are returned. A fetch that succeeded is not repeated the same UTC day for the same or a
    /// later start (kv <c>candles.fetched:{source}:{symbol}</c>); a failed one is logged and its cause kept for <c>no_data</c>.
    /// </summary>
    sealed class CandleLoader(Repositories repo, Func<BotMode, ICryptoExchange> exchangeFor, ExchangeProvider provider, IStockData stockData, DateTimeOffset now,
        ILogger log, SecretStore secrets)
    {
        static readonly TimeSpan Tolerance = TimeSpan.FromDays(4);   // weekends and holidays
        // final review F24: the widest gap two consecutive cached candles may have (crypto trades every day; stocks: Easter, Christmas)
        static readonly TimeSpan CryptoMaxGap = TimeSpan.FromDays(2), StockMaxGap = TimeSpan.FromDays(7);
        readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);

        /// <summary>The scrubbed cause of the last failed download for <paramref name="symbol"/>, if any.</summary>
        public string? FetchError(string symbol) => _errors.TryGetValue(symbol, out var e) ? e : null;

        public async Task<IReadOnlyList<Candle>> LoadAsync(Instrument inst, DateOnly from, DateOnly to, List<string> warnings, CancellationToken ct)
        {
            var fromT = Utc(from);
            var toT = Utc(to);
            if (inst.Market == MarketKind.Stock)
            {
                var today = MarketCalendar.LocalDate(inst.Venue, now);
                return await CachedAsync(StockSource, inst.Symbol, fromT, toT, today, StockMaxGap, warnings,
                    () => stockData.GetDailyAsync(inst.Symbol, from, ct), ct);
            }

            var utcToday = DateOnly.FromDateTime(now.UtcDateTime);
            ICryptoExchange ex;
            try { ex = exchangeFor(BotMode.Paper); }
            catch (Exception e) when (e is not OperationCanceledException) { Failed(inst.Symbol, "exchange", e); return []; }
            var main = await CachedAsync(ex.ExchangeId, inst.Symbol, fromT, toT, utcToday, CryptoMaxGap, warnings,
                () => ex.GetDailyCandlesAsync(inst.Symbol, fromT, ct), ct);
            var first = main.Count > 0 ? main[0].Time : (DateTimeOffset?)null;
            if (first is { } f && f <= fromT.AddDays(7)) return main;
            if (string.Equals(ex.ExchangeId, CoinbaseId, StringComparison.OrdinalIgnoreCase)) return main;

            var until = first ?? toT.AddDays(1);
            var cb = await CachedAsync(CoinbaseId, inst.Symbol, fromT, until.AddDays(-1), utcToday, CryptoMaxGap, warnings,
                () => provider.PublicFor(CoinbaseId).GetDailyCandlesAsync(inst.Symbol, fromT, ct), ct);
            var extra = cb.Where(k => k.Time < until).ToList();
            if (extra.Count == 0) return main;
            var boundary = first ?? extra[^1].Time.AddDays(1);
            warnings.Add($"Storico prima del {boundary.UtcDateTime.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)} preso dalle candele pubbliche di Coinbase.");
            return extra.Concat(main).ToList();
        }

        async Task<IReadOnlyList<Candle>> CachedAsync(string source, string symbol, DateTimeOffset fromT, DateTimeOffset toT, DateOnly today, TimeSpan maxGap,
            List<string> warnings, Func<Task<IReadOnlyList<Candle>>> fetch, CancellationToken ct)
        {
            List<Candle> Read() => repo.Candles.Get(source, symbol, fromT, toT)
                .Where(k => DateOnly.FromDateTime(k.Time.UtcDateTime) < today && k.Open > 0 && k.High > 0 && k.Low > 0 && k.Close > 0)
                .OrderBy(k => k.Time).ToList();

            var cached = Read();
            var lastExpected = Min(toT, Utc(today).AddDays(-1));
            var complete = cached.Count > 0 && cached[0].Time <= fromT + Tolerance && cached[^1].Time >= lastExpected - Tolerance
                && Holes(cached, maxGap).Count == 0;                                   // final review F24: the inside counts too
            if (complete) return cached;

            // fix round 1 (R13): one successful download per source, symbol and UTC day (unless an earlier start is asked)
            var memoKey = $"candles.fetched:{source}:{symbol}";
            var utcDay = DateOnly.FromDateTime(now.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var start = fromT.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (repo.Kv.Get(memoKey)?.Split('|') is [var day, var memoFrom] && day == utcDay && string.CompareOrdinal(memoFrom, start) <= 0)
                return Warned(cached);
            try
            {
                var fetched = await fetch();
                if (fetched.Count > 0) repo.Candles.Upsert(source, symbol, fetched);
                repo.Kv.Set(memoKey, $"{utcDay}|{start}");
                if (fetched is TruncatedCandles)
                    warnings.Add($"Storico di {symbol} da {source} incompleto: l'exchange ha restituito troppe pagine, risultati non affidabili");
            }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { Failed(symbol, source, e); }   // keep what the cache has
            return Warned(Read());

            // final review F24: every hole left after the download is named
            List<Candle> Warned(List<Candle> candles)
            {
                foreach (var (a, b) in Holes(candles, maxGap))
                    warnings.Add($"Mancano candele di {symbol} dal {a.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)} al {b.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}: risultati non affidabili");
                return candles;
            }
        }

        /// <summary>The missing days between consecutive candles more than <paramref name="maxGap"/> apart (first and last missing day).</summary>
        static List<(DateOnly From, DateOnly To)> Holes(IReadOnlyList<Candle> candles, TimeSpan maxGap)
        {
            var holes = new List<(DateOnly, DateOnly)>();
            for (var i = 1; i < candles.Count; i++)
                if (candles[i].Time - candles[i - 1].Time > maxGap)
                    holes.Add((DateOnly.FromDateTime(candles[i - 1].Time.UtcDateTime).AddDays(1), DateOnly.FromDateTime(candles[i].Time.UtcDateTime).AddDays(-1)));
            return holes;
        }

        void Failed(string symbol, string source, Exception e)
        {
            var message = Logging.LogScrubber.Scrub(e.Message, secrets.CurrentValues());
            _errors[symbol] = message;
            log.LogWarning("Candele di {Symbol} da {Source} non scaricate: {Message}", symbol, source, message);
        }

        static DateTimeOffset Utc(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
    }
}
