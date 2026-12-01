using System.Net;
using System.Net.Sockets;
using BotMercati.Core.Time;
using BotMercati.Engine;
using BotMercati.Engine.Config;
using Microsoft.Data.Sqlite;

namespace BotMercati.Tests.Engine;

public class SelfTestTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    public void Dispose() { SqliteConnection.ClearAllPools(); _dir.Dispose(); }
    async Task<(int Code, string Report)> Run(Func<HttpRequestMessage, HttpStatusCode> status, long skewMs = 120, int? port = null)
    {
        if (port is null) { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); }
        var sw = new StringWriter();
        var code = await new SelfTest(new EnginePaths(_dir.Path), new FakeHttpHandler(r => FakeHttpHandler.Text("{\"ok\":true}", status(r))),
            _ => Task.FromResult(_clock.UtcNow.ToUnixTimeMilliseconds() + skewMs), _clock, port.Value).RunAsync(sw, default);
        return (code, sw.ToString());
    }
    [Fact] public async Task AllGood_ExitCode0_UnreachableSourceOnlyWarns()
    {
        var (code, report) = await Run(_ => HttpStatusCode.OK);
        Assert.Equal(0, code);
        foreach (var s in new[] { "[OK] Configurazione", "[OK] Cifratura DPAPI", "[OK] Database", "[OK] Porta", "[OK] api.bitvavo.com", "[OK] api.alternative.me", "[OK] Ora dell'exchange", "Autotest superato." })
            Assert.Contains(s, report);
        (code, report) = await Run(r => r.RequestUri!.Host == "query1.finance.yahoo.com" ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK);
        Assert.Equal(0, code); Assert.Contains("[ATTENZIONE] query1.finance.yahoo.com", report);
    }
    [Fact] public async Task UnreadableSecrets_Warned_NoValuePrinted()                                     // final review M17
    {
        new EnginePaths(_dir.Path).EnsureCreated();
        File.WriteAllBytes(new EnginePaths(_dir.Path).SecretsFile, [1, 2, 3, 4, 5, 6, 7, 8]);
        var (code, report) = await Run(_ => HttpStatusCode.OK);
        Assert.Equal(0, code);
        Assert.Contains("[ATTENZIONE] Segreti non leggibili con l'utente Windows attuale", report);
        Assert.Equal(8, File.ReadAllBytes(new EnginePaths(_dir.Path).SecretsFile).Length);                   // read only
    }
    [Fact] public async Task ClockSkewOver5s_ExitCode1()
    {
        var (code, report) = await Run(_ => HttpStatusCode.OK, skewMs: 6000);
        Assert.Equal(1, code); Assert.Contains("[ERRORE] Orologio sfasato di 6000 ms", report); Assert.Contains("Autotest fallito", report);
    }
    [Fact] public async Task BusyPort_EngineRunningIsOk_OtherProgramIsError()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var port = ((IPEndPoint)l.LocalEndpoint).Port;
        try
        {
            Assert.Contains("[OK] Motore già in esecuzione", (await Run(_ => HttpStatusCode.OK, port: port)).Report);
            var (code, report) = await Run(r => r.RequestUri!.Host == "127.0.0.1" ? HttpStatusCode.NotFound : HttpStatusCode.OK, port: port);
            Assert.Equal(1, code); Assert.Contains($"[ERRORE] Porta {port} occupata", report);
        }
        finally { l.Stop(); }
    }

    // ---- beyond the brief ----

    [Fact] public async Task Report_ExactLines_SourcesAndClockFailuresOnlyWarn()
    {
        var (code, report) = await Run(_ => HttpStatusCode.OK);
        Assert.Contains("[OK] Configurazione predefinita (config.json non ancora creato)", report);
        Assert.Contains("[OK] api.bitvavo.com raggiungibile", report);
        Assert.Contains("[OK] Ora dell'exchange: scarto 120 ms", report);
        Assert.EndsWith("Autotest superato." + Environment.NewLine, report);

        var sw = new StringWriter();
        code = await new SelfTest(new EnginePaths(_dir.Path), new FakeHttpHandler(_ => throw new HttpRequestException("rete assente")),
            _ => throw new HttpRequestException("rete assente"), _clock, FreePort()).RunAsync(sw, default);
        Assert.Equal(0, code);
        Assert.Contains("[ATTENZIONE] api.alternative.me non raggiungibile (rete assente)", sw.ToString());
        Assert.Contains("[ATTENZIONE] Ora dell'exchange non verificabile", sw.ToString());
    }
    [Fact] public async Task CorruptConfig_Warns_StillPasses()
    {
        var paths = new EnginePaths(_dir.Path); paths.EnsureCreated();
        File.WriteAllText(paths.ConfigFile, "{ non json");
        var (code, report) = await Run(_ => HttpStatusCode.OK);
        Assert.Equal(0, code);
        Assert.Contains("[ATTENZIONE] Configurazione danneggiata", report);
    }

    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    // ---- fix round 1: Program's path (SelfTest.RunForEngineAsync) loads nothing before check 1 ----

    async Task<(int Code, string Report, List<string> Exchanges)> RunAsProgram()
    {
        var exchanges = new List<string>();
        var sw = new StringWriter();
        var code = await SelfTest.RunForEngineAsync(new EngineOptions(SelfTest: true, Port: FreePort(), Home: _dir.Path),
            new FakeHttpHandler(_ => FakeHttpHandler.Text("{\"ok\":true}")),
            (exchangeId, _) => { exchanges.Add(exchangeId); return Task.FromResult(_clock.UtcNow.ToUnixTimeMilliseconds()); }, _clock, sw, default);
        return (code, sw.ToString(), exchanges);
    }
    [Fact] public async Task ProgramPath_CorruptConfig_WarnedByTheCheck_DefaultExchangeForTheClock()
    {
        var paths = new EnginePaths(_dir.Path); paths.EnsureCreated();
        File.WriteAllText(paths.ConfigFile, "{ non json");
        var (code, report, exchanges) = await RunAsProgram();
        Assert.Equal(0, code);
        Assert.Contains("[ATTENZIONE] Configurazione danneggiata", report);
        Assert.DoesNotContain("Configurazione predefinita", report);                                       // not renamed away before the check
        Assert.Equal(["bitvavo"], exchanges);
    }
    [Fact] public async Task ProgramPath_ExchangeIdHandedOverFromCheck1()
    {
        var paths = new EnginePaths(_dir.Path); paths.EnsureCreated();
        var store = new ConfigStore(paths.ConfigFile); var cfg = store.Load(); cfg.Crypto.ExchangeId = "kraken"; store.Save(cfg);
        var (code, report, exchanges) = await RunAsProgram();
        Assert.Equal(0, code);
        Assert.Contains("[OK] Configurazione letta", report);
        Assert.Equal(["kraken"], exchanges);
    }
    [Fact] public async Task ProgramPath_UnreadableConfig_Error_ExitCode1()
    {
        var paths = new EnginePaths(_dir.Path); paths.EnsureCreated();
        File.WriteAllText(paths.ConfigFile, "{}");
        (int Code, string Report, List<string> Exchanges) result;
        using (new FileStream(paths.ConfigFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))   // a persistent IO error
            result = await RunAsProgram();
        Assert.Equal(1, result.Code);
        Assert.Contains("[ERRORE] Configurazione non leggibile", result.Report);
        Assert.Contains("Autotest fallito: 1 errore/i.", result.Report);
        Assert.Equal(["bitvavo"], result.Exchanges);                                                       // the other checks still ran
    }
}
