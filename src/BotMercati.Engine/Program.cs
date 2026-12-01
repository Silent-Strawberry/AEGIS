using System.Text;
using BotMercati.Core.Time;
using BotMercati.Engine;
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
            // Only the real engine hosts the loops (EngineTestHost never starts them).
            var app = EngineHost.Build(options, b => b.Services.AddBotRunner());
            await app.RunAsync();
            return 0;
        }
        catch (IOException)
        {
            Console.Error.WriteLine($"Porta {options.Port} occupata.");
            return 3;
        }
    }

    // Fix round 1: nothing is loaded here; the selftest's own check 1 reads (and reports) config.json.
    static async Task<int> SelfTestAsync(EngineOptions options)
    {
        Console.OutputEncoding = Encoding.UTF8;
        using var http = new SocketsHttpHandler();
        return await SelfTest.RunForEngineAsync(options, http,
            (exchangeId, ct) => new CcxtExchangeAdapter(exchangeId, null, null, new SystemClock()).GetServerTimeMsAsync(ct),   // public data only, no keys
            new SystemClock(), Console.Out, default);
    }
}
