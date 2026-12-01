using System.Text;
using BotMercati.Core.Time;
using BotMercati.Engine;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Exchange;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        EngineOptions options;
        try { options = EngineOptions.Parse(args); }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine(e.Message);
            return 64;
        }

        if (options.SelfTest) return await SelfTestAsync(options);   // no mutex: it also runs next to a running engine

        using var mutex = new Mutex(true, @"Global\BotMercati.Engine", out var created);
        if (!created)
        {
            Console.Error.WriteLine("BotMercati Engine è già in esecuzione.");
            return 2;
        }

        // No ReleaseMutex: it must run on the owning thread and RunAsync resumes on a pool thread.
        // Process-lifetime exclusivity is all that is needed; the handle closes at exit.
        try
        {
            // Only the real engine hosts the loops (EngineTestHost never starts them); 15 s lets a cycle finish before exit.
            var app = EngineHost.Build(options, b =>
            {
                b.Services.AddHostedService<BotRunner>();
                b.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15));
            });
            await app.RunAsync();
            return 0;
        }
        catch (IOException)
        {
            Console.Error.WriteLine($"Porta {options.Port} occupata.");
            return 3;
        }
    }

    static async Task<int> SelfTestAsync(EngineOptions options)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var paths = options.Home is null ? AppPaths.Current : new EnginePaths(options.Home);
        var cfg = new ConfigStore(paths.ConfigFile).Load();
        using var http = new SocketsHttpHandler();
        return await new SelfTest(paths, http,
            ct => new CcxtExchangeAdapter(cfg.Crypto.ExchangeId, null, null, new SystemClock()).GetServerTimeMsAsync(ct),   // public data only, no keys
            new SystemClock(), options.Port).RunAsync(Console.Out, default);
    }
}
