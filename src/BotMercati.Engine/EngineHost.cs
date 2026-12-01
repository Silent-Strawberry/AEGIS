using System.Net;
using System.Reflection;
using BotMercati.Core.Time;
using BotMercati.Engine.Api;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using BotMercati.Engine.Security;
using BotMercati.Engine.Logging;
using BotMercati.Engine.Market;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace BotMercati.Engine;

public static class EngineHost
{
    public static string Version { get; } = ReadVersion();

    static string ReadVersion()
    {
        var v = typeof(EngineHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(EngineHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var plus = v.IndexOf('+');
        return plus >= 0 ? v[..plus] : v;
    }

    public static IReadOnlyList<IPEndPoint> ListenEndpoints(EngineOptions options, SecuritySettings security)
    {
        var list = new List<IPEndPoint> { new(IPAddress.Loopback, options.Port) };
        if (security.LanEnabled && !string.IsNullOrEmpty(security.PasswordHash)) list.Add(new IPEndPoint(IPAddress.Any, security.LanPort));   // final review M16
        return list;
    }

    // Module scripts need a JavaScript MIME type under nosniff (Task 23).
    static Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider UiContentTypes()
    {
        var p = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
        p.Mappings[".js"] = "text/javascript; charset=utf-8";
        p.Mappings[".mjs"] = "text/javascript; charset=utf-8";
        p.Mappings[".css"] = "text/css; charset=utf-8";
        p.Mappings[".svg"] = "image/svg+xml";
        return p;
    }

    // Returns an unstarted app. Tests may map endpoints and replace services (configure runs last).
    public static WebApplication Build(EngineOptions options, Action<WebApplicationBuilder>? configure = null)
    {
        var paths = options.Home is null ? AppPaths.Current : new EnginePaths(options.Home);
        paths.EnsureCreated();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        });
        builder.Configuration["FORWARDEDHEADERS_ENABLED"] = "false";   // final review M18: a proxy header never makes a LAN client look local

        var configStore = new ConfigStore(paths.ConfigFile);
        var cfg = configStore.Load();
        cfg.ApplyCalendarOverrides();
        var secrets = new SecretStore(paths.SecretsFile);

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(configStore);
        builder.Services.AddSingleton(secrets);
        builder.Services.AddSingleton<IClock, SystemClock>();   // ruling P16: consumers resolve IClock from DI

        builder.Logging.ClearProviders();
        // Registered through the container so the host disposes it (closes the log file).
        builder.Services.AddSingleton<ILoggerProvider>(_ => new ScrubbingLoggerProvider(paths.Logs, secrets.CurrentValues,
            writeToConsole: !options.Headless, maxFileBytes: cfg.LogMaxFileMb * 1_048_576L));
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

        var db = new Db(paths.Database);
        db.Migrate();
        var repos = new Repositories(db);
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(repos);
        builder.Services.AddSingleton(repos.Orders);
        builder.Services.AddSingleton(repos.Fills);
        builder.Services.AddSingleton(repos.Positions);
        builder.Services.AddSingleton(repos.StockPositions);
        builder.Services.AddSingleton(repos.Journal);
        builder.Services.AddSingleton(repos.Suggestions);
        builder.Services.AddSingleton(repos.Candles);
        builder.Services.AddSingleton(repos.Fx);
        builder.Services.AddSingleton(repos.Backtests);
        builder.Services.AddSingleton(repos.Kv);
        builder.Services.AddSingleton(repos.Tax);
        builder.Services.AddSingleton(sp => new Backup(sp.GetRequiredService<Db>(), paths.Backups, sp.GetRequiredService<IClock>()));   // ruling P16

        // Market data clients (ruling P16: every IClock consumer is built from the container)
        builder.Services.AddHttpClient("market", c =>
        {
            c.Timeout = TimeSpan.FromSeconds(15);
            c.DefaultRequestHeaders.UserAgent.ParseAdd($"Mozilla/5.0 (Windows NT 10.0; Win64; x64) BotMercati/{Version}");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });   // DNS refresh for the 24/7 engine
        builder.Services.AddSingleton(sp => new YahooStockData(sp.GetRequiredService<IHttpClientFactory>().CreateClient("market"), sp.GetRequiredService<IClock>(), sp.GetService<ILogger<YahooStockData>>()));
        builder.Services.AddSingleton(sp => new StooqData(sp.GetRequiredService<IHttpClientFactory>().CreateClient("market"), cfg.Stocks.StooqSymbols));
        builder.Services.AddSingleton<IStockData>(sp => new FallbackStockData(sp.GetRequiredService<YahooStockData>(), sp.GetRequiredService<StooqData>()));
        builder.Services.AddSingleton(sp => new EcbFx(sp.GetRequiredService<IHttpClientFactory>().CreateClient("market"), sp.GetRequiredService<FxRepository>(), sp.GetRequiredService<IClock>(), sp.GetService<ILogger<EcbFx>>()));
        builder.Services.AddSingleton<IFxRates>(sp => sp.GetRequiredService<EcbFx>());
        builder.Services.AddSingleton(sp => new FearGreedClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("market")));
        builder.Services.AddSingleton(sp => new MarketDataHub(sp.GetRequiredService<IClock>(), cfg.Risk.MaxDataAgeSeconds));

        builder.Services.AddSingleton<SqlitePoolReleaser>();   // container-created so host disposal releases pooled file handles

        builder.Services.AddSingleton<SessionToken>();
        builder.Services.AddSingleton(sp => new LanAuth(sp.GetRequiredService<IClock>()));   // ruling P16

        var endpoints = ListenEndpoints(options, cfg.Security);   // LAN changes apply at the next engine start
        builder.WebHost.ConfigureKestrel(k => { foreach (var ep in endpoints) k.Listen(ep.Address, ep.Port); });

        builder.Services.AddBotMercati();   // before configure: test overrides registered later win

        configure?.Invoke(builder);

        var app = builder.Build();
        _ = app.Services.GetRequiredService<SqlitePoolReleaser>();   // instantiate so the container disposes it with the host
        app.UseMiddleware<SecurityMiddleware>();
        app.UseRouting();
        app.UseStaticFiles(new StaticFileOptions
        {
            ContentTypeProvider = UiContentTypes(),
            OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",   // WebView2 must not keep stale views after an update
        });   // after routing so the "/index.html" endpoint wins over the raw file
        app.MapSecurityEndpoints();
        app.MapBotMercatiApi();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Engine");
        if (configStore.LoadWarning is { } cw) log.LogWarning("{Warning}", cw);
        if (secrets.LoadWarning is { } sw) log.LogWarning("{Warning}", sw);
        return app;
    }
}
