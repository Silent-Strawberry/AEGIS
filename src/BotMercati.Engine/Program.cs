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
        if (options.Headless) HeadlessConsole.DetachIfOwn();         // no closable console window when the task starts it

        using var mutex = new Mutex(true, @"Global\BotMercati.Engine", out var created);
        if (!created)
        {
            Console.Error.WriteLine("BotMercati Engine è già in esecuzione.");
            return 2;
        }

        // No ReleaseMutex: it must run on the owning thread and RunAsync resumes on a pool thread.
        // Process-lifetime exclusivity is all that is needed; the handle closes at exit.
        // Only the real engine hosts the loops (EngineTestHost never starts them). Final review M13: failures are logged with their own code.
        return await EngineMain.RunAsync(options, b => b.Services.AddBotRunner());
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
