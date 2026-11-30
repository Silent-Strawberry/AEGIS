using BotMercati.Engine;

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

        if (options.SelfTest)
        {
            Console.WriteLine("Selftest non ancora disponibile.");   // Task 22 replaces this with SelfTest.RunAsync
            return 0;
        }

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
            var app = EngineHost.Build(options);
            await app.RunAsync();
            return 0;
        }
        catch (IOException)
        {
            Console.Error.WriteLine($"Porta {options.Port} occupata.");
            return 3;
        }
    }
}
