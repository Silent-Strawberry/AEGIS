using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Aegis.Desktop;

/// <summary>
/// Avvia e ferma il motore: `aegis.exe server --porta N` senza finestra di console. Se un server di AEGIS
/// risponde gia' sulla porta predefinita (es. aperto dal menu), lo riusa senza avviarne un altro.
/// </summary>
internal sealed class EngineHost : IDisposable
{
    public const int DefaultPort = 8791;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };
    Process? _process;

    public int Port { get; private set; } = DefaultPort;
    public string Url => $"http://127.0.0.1:{Port}/";

    /// <summary>aegis.exe nella cartella dell'app o in una cartella superiore (l'app sta in AEGIS\app).</summary>
    public static string? FindEngine()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 4 && dir is not null; i++, dir = dir.Parent)
        {
            var exe = Path.Combine(dir.FullName, "aegis.exe");
            if (File.Exists(exe) && File.Exists(Path.Combine(dir.FullName, "aegis.toml"))) return exe;
        }
        return null;
    }

    public async Task<bool> IsHealthyAsync(int port)
    {
        try
        {
            var body = await Http.GetStringAsync($"http://127.0.0.1:{port}/api/salute");
            return body.Contains("\"ok\":true");
        }
        catch { return false; }
    }

    static bool IsFree(int port)
    {
        try
        {
            var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }

    /// <summary>Avvia il motore (o riusa quello gia' attivo) e aspetta che risponda. Restituisce un messaggio d'errore o null.</summary>
    public async Task<string?> StartAsync(CancellationToken ct)
    {
        if (await IsHealthyAsync(DefaultPort)) { Port = DefaultPort; return null; }
        var exe = FindEngine();
        if (exe is null) return "aegis.exe non trovato: AEGIS.Desktop deve stare nella cartella AEGIS (o in AEGIS\\app).";
        Port = Enumerable.Range(DefaultPort, 9).FirstOrDefault(IsFree);
        if (Port == 0) return "Nessuna porta libera tra 8791 e 8799.";
        var psi = new ProcessStartInfo(exe, $"server --porta {Port}")
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        _process = Process.Start(psi);
        if (_process is null) return "Impossibile avviare aegis.exe.";
        // svuota i flussi per non bloccare il motore quando scrive molto
        _process.OutputDataReceived += (_, _) => { };
        _process.ErrorDataReceived += (_, _) => { };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        for (var i = 0; i < 150; i++)
        {
            if (ct.IsCancellationRequested) return "Avvio annullato.";
            if (_process.HasExited) return $"Il motore si e' chiuso subito (codice {_process.ExitCode}).";
            if (await IsHealthyAsync(Port)) return null;
            await Task.Delay(200, ct).ContinueWith(_ => { });
        }
        return "Il motore non risponde.";
    }

    public void Dispose()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
        }
        catch { /* gia' chiuso */ }
        _process?.Dispose();
    }
}
