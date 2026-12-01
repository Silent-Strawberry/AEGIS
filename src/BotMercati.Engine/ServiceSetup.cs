using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BotMercati.Core.Time;
using BotMercati.Engine.Api;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Exchange;
using BotMercati.Engine.Market;
using BotMercati.Engine.Notify;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace BotMercati.Engine;

/// <summary>
/// The exchange adapters of the connected exchange: REALE (keyed ccxt adapter) and SIMULAZIONE (paper adapter over the
/// exchange's public data, spec 17.7). <see cref="PublicFor"/> gives keyless public data of any catalog exchange
/// (paper quotes, backtest history from another exchange, spec 18.6).
/// </summary>
public sealed class ExchangeProvider
{
    public const string NoKeysMessage = "Chiavi API non impostate";

    readonly Func<AppConfig> _config;
    readonly SecretStore _secrets;
    readonly Repositories _repo;
    readonly IClock _clock;
    readonly Func<string, ICryptoExchange> _publicFactory;
    readonly Func<string, ExchangeCredentials, ICryptoExchange> _liveFactory;
    readonly object _gate = new();
    readonly Dictionary<string, ICryptoExchange> _public = new(StringComparer.OrdinalIgnoreCase);
    ICryptoExchange? _live;
    string? _liveId;
    PaperExchangeAdapter? _paper;
    string? _paperId;

    /// <param name="logs">Optional: the ccxt adapters log their warnings through it (the engine's logger scrubs secrets).</param>
    /// <param name="journal">Optional (final review F14): the REALE adapter journals the markets and trades it has to skip.</param>
    public ExchangeProvider(Func<AppConfig> config, SecretStore secrets, Repositories repo, IClock clock, ILoggerFactory? logs = null, Journal? journal = null)
        : this(config, secrets, repo, clock, null, null, logs, journal) { }

    /// <summary>Test seam: factories for the keyless public adapters and the keyed REALE adapter.</summary>
    internal ExchangeProvider(Func<AppConfig> config, SecretStore secrets, Repositories repo, IClock clock,
        Func<string, ICryptoExchange>? publicFactory, Func<string, ExchangeCredentials, ICryptoExchange>? liveFactory, ILoggerFactory? logs = null, Journal? journal = null)
    {
        _config = config; _secrets = secrets; _repo = repo; _clock = clock;
        var log = logs?.CreateLogger<CcxtExchangeAdapter>();
        Action<string, string?>? alert = journal is null ? null : (message, symbol) => journal.Write("alert", message, Core.Model.MarketKind.Crypto, symbol);
        _publicFactory = publicFactory ?? (id => new CcxtExchangeAdapter(id, null, null, clock, log));
        _liveFactory = liveFactory ?? ((id, creds) => new CcxtExchangeAdapter(id, creds, repo.Orders, clock, log, alert));
    }

    /// <summary>REALE throws <see cref="ExchangeException"/> "Chiavi API non impostate" without stored keys (fix round 1, R12).</summary>
    public ICryptoExchange For(BotMode mode)
    {
        var cfg = _config();
        var id = cfg.Crypto.ExchangeId;
        lock (_gate)
        {
            if (mode == BotMode.Live)
            {
                var creds = Credentials() ?? throw new ExchangeException(NoKeysMessage, transient: false);
                if (_live is null || _liveId != id) { _live = _liveFactory(id, creds); _liveId = id; }
                return _live;
            }
            return Paper(cfg);
        }
    }

    // One paper adapter per exchange id at a time: two instances must never share kv paper.state.{id} (fix round 1, R9).
    PaperExchangeAdapter Paper(AppConfig cfg)
    {
        var id = cfg.Crypto.ExchangeId;
        if (_paper is null || _paperId != id) { _paper = new PaperExchangeAdapter(PublicFor(id), _repo.Kv, _clock, cfg.Paper.InitialEur); _paperId = id; }
        return _paper;
    }

    public ICryptoExchange PublicFor(string exchangeId)
    {
        lock (_gate)
        {
            if (!_public.TryGetValue(exchangeId, out var ex)) _public[exchangeId] = ex = _publicFactory(exchangeId);
            return ex;
        }
    }

    /// <summary>Drops the keyed REALE adapter (new keys); the paper adapter is rebuilt only when the exchange id changes.</summary>
    public void Reset()
    {
        lock (_gate) { _live = null; _liveId = null; }
    }

    /// <summary>A new simulated portfolio of <paramref name="initialEur"/> on the connected exchange.</summary>
    public void ResetPaper(decimal initialEur)
    {
        lock (_gate) Paper(_config()).Reset(initialEur);
    }

    ExchangeCredentials? Credentials()
    {
        var key = _secrets.Get(SecretNames.ExchangeApiKey);
        var secret = _secrets.Get(SecretNames.ExchangeSecret);
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(secret)) return null;
        var pass = _secrets.Get(SecretNames.ExchangePassphrase);
        return new ExchangeCredentials(key, secret, string.IsNullOrEmpty(pass) ? null : pass);
    }
}

/// <summary>DI wiring of the bot, the notifiers and the HTTP API (Task 21).</summary>
public static class ServiceSetup
{
    /// <summary>
    /// Registers every singleton through a factory, so test overrides of <see cref="IClock"/>, <see cref="IStockData"/>,
    /// <see cref="IFxRates"/> and <c>Func&lt;BotMode, ICryptoExchange&gt;</c> registered later apply.
    /// </summary>
    public static IServiceCollection AddBotMercati(this IServiceCollection services)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);          // Windows-1252 fallback of the CSV import
        services.ConfigureHttpJsonOptions(o => ConfigureJson(o.SerializerOptions));

        services.AddSingleton<Func<AppConfig>>(sp => { var store = sp.GetRequiredService<ConfigStore>(); return () => store.Current; });
        services.AddSingleton(sp => BotState.Load(sp.GetRequiredService<Repositories>(), sp.GetRequiredService<IClock>()));
        services.AddSingleton(sp => new Journal(sp.GetRequiredService<Repositories>(), sp.GetRequiredService<IClock>(), sp.GetRequiredService<SecretStore>().CurrentValues));
        services.AddSingleton(sp => new ExchangeProvider(sp.GetRequiredService<Func<AppConfig>>(), sp.GetRequiredService<SecretStore>(),
            sp.GetRequiredService<Repositories>(), sp.GetRequiredService<IClock>(), sp.GetService<ILoggerFactory>(), sp.GetRequiredService<Journal>()));
        services.AddSingleton<Func<BotMode, ICryptoExchange>>(sp => sp.GetRequiredService<ExchangeProvider>().For);
        services.AddSingleton(sp => new Reconciler(sp.GetRequiredService<Func<BotMode, ICryptoExchange>>(), sp.GetRequiredService<Repositories>(),
            sp.GetRequiredService<Journal>(), sp.GetRequiredService<BotState>(), sp.GetRequiredService<Func<AppConfig>>(), sp.GetRequiredService<IClock>()));
        services.AddSingleton(sp => new CryptoBot(sp.GetRequiredService<Func<BotMode, ICryptoExchange>>(), sp.GetRequiredService<Reconciler>(),
            sp.GetRequiredService<Repositories>(), sp.GetRequiredService<Journal>(), sp.GetRequiredService<MarketDataHub>(), sp.GetRequiredService<BotState>(),
            sp.GetRequiredService<Func<AppConfig>>(), sp.GetRequiredService<IClock>()));
        services.AddSingleton(sp => new LiveGate(sp.GetRequiredService<Repositories>(), sp.GetRequiredService<Journal>(), sp.GetRequiredService<BotState>(),
            sp.GetRequiredService<Func<AppConfig>>(), sp.GetRequiredService<IClock>()));
        services.AddSingleton(sp => new StockAdvisor(sp.GetRequiredService<IStockData>(), sp.GetRequiredService<IFxRates>(), sp.GetRequiredService<MarketDataHub>(),
            sp.GetRequiredService<Repositories>(), sp.GetRequiredService<Journal>(), sp.GetRequiredService<Func<AppConfig>>(), sp.GetRequiredService<IClock>()));
        services.AddSingleton(sp => new BotCommands(sp.GetRequiredService<CryptoBot>(), sp.GetRequiredService<StockAdvisor>(), sp.GetRequiredService<Repositories>(),
            sp.GetRequiredService<BotState>(), sp.GetRequiredService<IClock>()));

        // Ruling P52: one TelegramNotifier with its own client (the 25 s long poll needs more than the "market" client's 15 s);
        // disabled Telegram = not configured (sends nothing, the poll waits). The container owns (and disposes) the client.
        services.AddKeyedSingleton(TelegramClientKey, (_, _) =>
            new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(40) });
        services.AddSingleton(sp =>
        {
            var secrets = sp.GetRequiredService<SecretStore>();
            var config = sp.GetRequiredService<Func<AppConfig>>();
            return new TelegramNotifier(sp.GetRequiredKeyedService<HttpClient>(TelegramClientKey), () => secrets.Get(SecretNames.TelegramToken), TelegramChatId(config),
                sp.GetRequiredService<BotCommands>(), sp.GetService<ILogger<TelegramNotifier>>());
        });
        services.AddSingleton(sp =>
        {
            var secrets = sp.GetRequiredService<SecretStore>();
            var config = sp.GetRequiredService<Func<AppConfig>>();
            return new EmailNotifier(() => config().Notify.Email, () => secrets.Get(SecretNames.SmtpPassword));
        });
        services.AddSingleton(sp => new NotificationHub(new INotifier[] { sp.GetRequiredService<TelegramNotifier>(), sp.GetRequiredService<EmailNotifier>() },
            sp.GetRequiredService<IClock>(), sp.GetService<ILogger<NotificationHub>>()));

        services.AddSingleton(sp => new SseHub(sp.GetRequiredService<IOptions<HttpJsonOptions>>().Value.SerializerOptions, sp.GetRequiredService<IHostApplicationLifetime>(),
            sp.GetService<Security.LanAuth>()));
        services.AddSingleton(sp => new ApiViews(sp.GetRequiredService<Func<AppConfig>>(), sp.GetRequiredService<BotState>(), sp.GetRequiredService<MarketDataHub>(),
            sp.GetRequiredService<Repositories>(), sp.GetRequiredService<IClock>(), sp.GetRequiredService<IFxRates>(),
            sp.GetService<EngineOptions>(), sp.GetService<EnginePaths>()));
        services.AddSingleton<IAutostartProbe>(_ => new WindowsAutostartProbe());

        // Task 22: the 24/7 runner's pieces. Program.Main alone hosts BotRunner, so EngineTestHost never starts the loops.
        services.AddSingleton(sp =>
        {
            var fx = sp.GetRequiredService<IFxRates>();
            var fearGreed = sp.GetRequiredService<FearGreedClient>();
            var yahoo = sp.GetService<YahooStockData>();
            return new MarketRefresher(sp.GetRequiredService<Func<BotMode, ICryptoExchange>>(), sp.GetRequiredService<BotState>(), sp.GetRequiredService<IStockData>(),
                fearGreed.GetAsync, ct => fx is EcbFx ecb ? ecb.RefreshAsync(ct) : Task.FromResult(true),   // only the ECB client has rates to refresh
                sp.GetRequiredService<MarketDataHub>(), sp.GetRequiredService<Func<AppConfig>>(), sp.GetRequiredService<IClock>(),
                sp.GetRequiredService<Repositories>(), symbol => yahoo?.LastError(symbol), sp.GetRequiredService<Journal>());
        });
        services.AddSingleton(sp =>
        {
            var refresher = sp.GetRequiredService<MarketRefresher>();
            var telegram = sp.GetRequiredService<TelegramNotifier>();                 // ruling P52: the one notifier and its 40 s client
            var backup = sp.GetRequiredService<Backup>();
            var sse = sp.GetRequiredService<SseHub>();
            var views = sp.GetRequiredService<ApiViews>();
            var warnings = new[] { sp.GetRequiredService<ConfigStore>().LoadWarning, sp.GetRequiredService<SecretStore>().LoadWarning }.OfType<string>().ToList();
            return new BotRunnerDeps(sp.GetRequiredService<Repositories>(), sp.GetRequiredService<Journal>(), sp.GetRequiredService<BotState>(),
                sp.GetRequiredService<Reconciler>(), sp.GetRequiredService<CryptoBot>(), sp.GetRequiredService<StockAdvisor>(), sp.GetRequiredService<LiveGate>(),
                sp.GetRequiredService<NotificationHub>(), sp.GetRequiredService<IClock>(), refresher.RefreshAsync, telegram.PollOnceAsync, backup.RunIfDue,
                sse.Publish, () => views.Status(), warnings);
        });
        return services;
    }

    /// <summary>
    /// Hosts the 24/7 <see cref="BotRunner"/> with a 15 s shutdown timeout (a cycle can finish before exit). Only
    /// <c>Program.Main</c> calls it, so <c>EngineTestHost</c> never starts the loops; the hosted-runner test calls it too (fix round 1).
    /// </summary>
    public static IServiceCollection AddBotRunner(this IServiceCollection services)
    {
        services.AddHostedService<BotRunner>();
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15));
        return services;
    }

    internal const string TelegramClientKey = "telegram";

    /// <summary>Ruling P52: the configured chat id only while Telegram is enabled; null makes the notifier "not configured".</summary>
    internal static Func<string?> TelegramChatId(Func<AppConfig> config) => () =>
    {
        var t = config().Notify.Telegram;
        return t.Enabled && !string.IsNullOrWhiteSpace(t.ChatId) ? t.ChatId.Trim() : null;
    };

    /// <summary>
    /// The HTTP JSON conventions: <see cref="ConfigStore.JsonOptions"/> (web defaults, camelCase string enums) without
    /// indentation, NaN/±∞ as null. Request enums must be names: integer values are refused (fix round 1, R16).
    /// </summary>
    internal static void ConfigureJson(JsonSerializerOptions o)
    {
        var source = ConfigStore.JsonOptions;
        o.PropertyNamingPolicy = source.PropertyNamingPolicy;
        o.PropertyNameCaseInsensitive = source.PropertyNameCaseInsensitive;
        o.NumberHandling = source.NumberHandling;
        o.WriteIndented = false;
        foreach (var c in source.Converters.Where(c => c is not JsonStringEnumConverter)) o.Converters.Add(c);
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        o.Converters.Add(new NanAsNullDoubleConverter());
    }

    /// <summary>Event wiring (journal, alerts, suggestions → SSE and notifications) and every Task 21 route.</summary>
    public static WebApplication MapBotMercatiApi(this WebApplication app)
    {
        var sp = app.Services;
        var journal = sp.GetRequiredService<Journal>();
        var sse = sp.GetRequiredService<SseHub>();
        var repo = sp.GetRequiredService<Repositories>();
        var state = sp.GetRequiredService<BotState>();
        var notify = sp.GetRequiredService<NotificationHub>();
        var stocks = sp.GetRequiredService<StockAdvisor>();

        journal.Written += e =>
        {
            sse.Publish("journal", ApiViews.Journal(e));
            if (e.Kind is "order" or "fill" && ApiViews.ClientOrderIdOf(e) is { } id && repo.Orders.GetByClientId(id) is { } order)
                sse.Publish("order", ApiViews.Order(order));
            if (e.Kind == "alert") sse.Publish("alert", ApiViews.JournalAlert(e));
        };
        stocks.SuggestionCreated += s =>
        {
            sse.Publish("suggestion", ApiViews.Suggestion(s));
            notify.NotifySuggestion(s);
        };
        stocks.SuggestionChanged += s => sse.Publish("suggestion", ApiViews.Suggestion(s));   // final review F20/F21: expired, executed, ignored, corrected
        notify.AttachJournal(journal, () => state.Mode);
        var hub = sp.GetRequiredService<MarketDataHub>();
        journal.AttachMarketAlerts(hub);
        // ruling P46: the SSE quote is the HUD QuoteDto without spark, never the raw DataPoint. Guarded: the hub rethrows a
        // subscriber's exception to the caller, and a crypto cycle must never fail because the UI could not be told.
        var views = sp.GetRequiredService<ApiViews>();
        var sseLog = sp.GetRequiredService<ILoggerFactory>().CreateLogger("BotMercati.Engine.Api.Sse");
        hub.QuoteChanged += (symbol, point) =>
        {
            if (sse.ClientCount == 0) return;                                 // no UI open: skip the candle read
            try { sse.Publish("quote", views.BuildQuoteDto(symbol, point, withSpark: false)); }
            catch (Exception e) { sseLog.LogWarning("Quotazione {Symbol} non inviata all'interfaccia: {Message}", symbol, e.Message); }
        };

        app.MapGet("/api/stream", (HttpContext ctx) => sse.HandleAsync(ctx));   // a raw RequestDelegate: no filter around the long-lived stream

        var api = app.MapGroup("/api");
        api.AddEndpointFilter<ApiErrorFilter>();
        api.MapBotEndpoints();
        api.MapCryptoEndpoints();
        api.MapStockEndpoints();
        api.MapSimEndpoints();
        api.MapSettingsEndpoints();
        return app;
    }
}
