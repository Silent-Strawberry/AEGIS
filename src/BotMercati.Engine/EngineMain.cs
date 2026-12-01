using BotMercati.Engine.Config;
using BotMercati.Engine.Logging;
using Microsoft.Data.Sqlite;

namespace BotMercati.Engine;

/// <summary>
/// Final review M13: builds and runs the engine; a failure to start or run becomes one Italian line on stderr and in
/// <c>&lt;Logs&gt;\engine-yyyyMMdd.log</c> (scrubbed), with a distinct exit code.
/// </summary>
public static class EngineMain
{
    public const int ExitPortInUse = 3, ExitDatabase = 4, ExitFailure = 5;
    const int SqliteCorrupt = 11, SqliteNotADatabase = 26;

    public static async Task<int> RunAsync(EngineOptions options, Action<WebApplicationBuilder>? configure = null)
    {
        try
        {
            var app = EngineHost.Build(options, configure);
            await app.RunAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception e)
        {
            var paths = options.Home is null ? AppPaths.Current : new EnginePaths(options.Home);
            var (code, text) = Describe(e, options, paths);
            Console.Error.WriteLine(text);
            WriteLog(paths, text);
            return code;
        }
    }

    static IEnumerable<Exception> Chain(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            yield return x;
            if (x is AggregateException agg) foreach (var inner in agg.InnerExceptions.SelectMany(Chain)) yield return inner;
        }
    }

    internal static (int Code, string Text) Describe(Exception e, EngineOptions options, EnginePaths paths)
    {
        var chain = Chain(e).ToList();
        if (chain.Any(x => x.GetType().Name == "AddressInUseException")) return (ExitPortInUse, $"Porta {options.Port} occupata.");
        if (chain.OfType<SqliteException>().FirstOrDefault(x => x.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase) is { } db)
        {
            var newest = Directory.Exists(paths.Backups)
                ? Directory.GetFiles(paths.Backups, "botmercati-*.db").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).LastOrDefault()
                : null;
            var hint = newest is null
                ? "nessun backup trovato in " + paths.Backups
                : $"chiudi Bot Mercati e sostituisci {paths.Database} con l'ultimo backup, {newest}";
            return (ExitDatabase, $"Database danneggiato ({db.Message}): {hint}.");
        }
        return (ExitFailure, $"Motore non avviato: {e.GetType().Name}: {e.Message}");
    }

    static void WriteLog(EnginePaths paths, string text)
    {
        try
        {
            Directory.CreateDirectory(paths.Logs);
            IEnumerable<string> secrets = [];
            try { secrets = new SecretStore(paths.SecretsFile).CurrentValues(); } catch (Exception) { /* a broken secrets file must not hide the cause */ }
            var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [ERR] Engine: {LogScrubber.Scrub(text, secrets)}{Environment.NewLine}";
            File.AppendAllText(Path.Combine(paths.Logs, $"engine-{DateTime.Now:yyyyMMdd}.log"), line);
        }
        catch (Exception) { /* the exit code still tells the cause */ }
    }
}
