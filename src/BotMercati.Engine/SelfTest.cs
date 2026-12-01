using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using BotMercati.Core.Time;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;

namespace BotMercati.Engine;

/// <summary>
/// <c>--selftest</c>: an Italian report, one line per check (<c>[OK]</c>, <c>[ATTENZIONE]</c>, <c>[ERRORE]</c>). Exit code 0
/// without errors, else 1. Unreachable data sources only warn. Writes nothing outside the engine's data folder and changes
/// no system setting (the port is only bound and released).
/// </summary>
public sealed class SelfTest
{
    const long MaxSkewMs = 5000;
    static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);
    static readonly string[] Sources =
    [
        "https://api.bitvavo.com/v2/time",                                     // reference exchange (spec 18)
        "https://query1.finance.yahoo.com/v8/finance/chart/ENI.MI?range=1d&interval=1d",
        "https://api.alternative.me/fng/",
    ];

    readonly EnginePaths _paths;
    readonly HttpMessageHandler _http;
    readonly Func<CancellationToken, Task<long>> _exchangeServerTimeMs;
    readonly IClock _clock;
    readonly int _port;

    public SelfTest(EnginePaths paths, HttpMessageHandler http, Func<CancellationToken, Task<long>> exchangeServerTimeMs, IClock clock, int port = 8790)
    {
        _paths = paths; _http = http; _exchangeServerTimeMs = exchangeServerTimeMs; _clock = clock; _port = port;
    }

    /// <summary>The configuration check 1 read (null when it failed); the clock check runs after it.</summary>
    internal AppConfig? LoadedConfig { get; private set; }

    /// <summary>
    /// <c>Program</c>'s <c>--selftest</c> (fix round 1): nothing is loaded before check 1, so a corrupt or unreadable config.json
    /// is reported by the check itself. The clock check gets the exchange id of the configuration check 1 read (the default
    /// exchange when it failed).
    /// </summary>
    internal static Task<int> RunForEngineAsync(EngineOptions options, HttpMessageHandler http, Func<string, CancellationToken, Task<long>> serverTimeFor,
        IClock clock, TextWriter output, CancellationToken ct)
    {
        var paths = options.Home is null ? AppPaths.Current : new EnginePaths(options.Home);
        SelfTest? test = null;
        test = new SelfTest(paths, http, c => serverTimeFor((test!.LoadedConfig ?? new AppConfig()).Crypto.ExchangeId, c), clock, options.Port);
        return test.RunAsync(output, ct);
    }

    public async Task<int> RunAsync(TextWriter output, CancellationToken ct)
    {
        var errors = 0;
        void Ok(string text) => output.WriteLine("[OK] " + text);
        void Warn(string text) => output.WriteLine("[ATTENZIONE] " + text);
        void Error(string text) { output.WriteLine("[ERRORE] " + text); errors++; }

        output.WriteLine($"Autotest di Bot Mercati {EngineHost.Version} (cartella dati: {_paths.Data})");
        using var client = new HttpClient(_http, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };   // per-call timeouts below
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Mozilla/5.0 (Windows NT 10.0; Win64; x64) BotMercati/{EngineHost.Version}");

        // 1. configuration
        try
        {
            var existed = File.Exists(_paths.ConfigFile);
            var store = new ConfigStore(_paths.ConfigFile);
            LoadedConfig = store.Load();
            if (store.LoadWarning is { } warning) Warn(warning);
            else if (!existed) Ok("Configurazione predefinita (config.json non ancora creato)");
            else Ok("Configurazione letta");
        }
        catch (Exception e) { Error($"Configurazione non leggibile: {e.Message}"); }

        // 2. DPAPI (CurrentUser): secrets.bin depends on it
        try
        {
            var data = RandomNumberGenerator.GetBytes(32);
            var back = ProtectedData.Unprotect(ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser), null, DataProtectionScope.CurrentUser);
            if (back.AsSpan().SequenceEqual(data)) Ok("Cifratura DPAPI funzionante");
            else Error("Cifratura DPAPI: i dati decifrati non corrispondono");
        }
        catch (Exception e) { Error($"Cifratura DPAPI non disponibile: {e.Message}"); }

        // 2b. final review M17: secrets.bin readable by this Windows user (read only; no value is printed)
        try
        {
            var secrets = new SecretStore(_paths.SecretsFile);
            if (secrets.LoadWarning is { } sw) Warn(sw);
            else Ok(File.Exists(_paths.SecretsFile) ? "Segreti leggibili" : "Nessun segreto salvato");
        }
        catch (Exception e) { Warn($"Segreti non verificabili: {e.Message}"); }

        // 3. database
        try
        {
            _paths.EnsureCreated();
            var db = new Db(_paths.Database);
            db.Migrate();
            Ok($"Database pronto (schema {db.SchemaVersion()})");
        }
        catch (Exception e) { Error($"Database non utilizzabile: {e.Message}"); }

        // 4. port: bound and released at once; busy is fine only when it is this engine
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, _port);
            listener.Start();
            listener.Stop();
            Ok($"Porta {_port} libera");
        }
        catch (SocketException)
        {
            if (await HealthyAsync(client, ct).ConfigureAwait(false)) Ok($"Motore già in esecuzione sulla porta {_port}");
            else Error($"Porta {_port} occupata da un altro programma");
        }

        // 5. data sources: warnings only
        foreach (var url in Sources)
        {
            var host = new Uri(url).Host;
            var problem = await ProbeAsync(client, url, ct).ConfigureAwait(false);
            if (problem is null) Ok($"{host} raggiungibile");
            else Warn($"{host} non raggiungibile ({problem})");
        }

        // 6. exchange clock (spec 9.4: orders are refused beyond 5 s); measured against the middle of the call
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CallTimeout);
            var before = _clock.UtcNow.ToUnixTimeMilliseconds();
            var server = await _exchangeServerTimeMs(cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
            var after = _clock.UtcNow.ToUnixTimeMilliseconds();
            var skew = server - (before + after) / 2;
            if (Math.Abs(skew) > MaxSkewMs)
                Error($"Orologio sfasato di {skew} ms rispetto all'exchange (massimo {MaxSkewMs}): sincronizza l'ora di Windows (w32tm /resync)");
            else Ok($"Ora dell'exchange: scarto {skew} ms");
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            Warn($"Ora dell'exchange non verificabile ({(e is OperationCanceledException ? "timeout" : e.Message)})");
        }

        output.WriteLine(errors == 0 ? "Autotest superato." : $"Autotest fallito: {errors} errore/i.");
        return errors == 0 ? 0 : 1;
    }

    async Task<bool> HealthyAsync(HttpClient client, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CallTimeout);
            using var resp = await client.GetAsync($"http://127.0.0.1:{_port}/api/health", cts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested)) { return false; }
    }

    /// <summary>Null when the source answered 2xx, else "HTTP n" or the error message.</summary>
    static async Task<string?> ProbeAsync(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CallTimeout);
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode ? null : $"HTTP {(int)resp.StatusCode}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "timeout"; }
        catch (Exception e) when (e is not OperationCanceledException) { return e.Message; }
    }
}
