using BotMercati.Desktop;
using BotMercati.Core.Time;
using BotMercati.Tests.Engine;
using System.Net;

namespace BotMercati.Tests.Desktop;

public class NavigationPolicyTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8790/", NavigationVerdict.Allow)]
    [InlineData("http://127.0.0.1:8790/#/crypto", NavigationVerdict.Allow)]
    [InlineData("http://127.0.0.1:8790/api/journal.csv?token=ab", NavigationVerdict.Allow)]
    [InlineData("https://registers.esma.europa.eu/publication/", NavigationVerdict.OpenExternal)]
    [InlineData("http://127.0.0.1:8790@evil.example/", NavigationVerdict.OpenExternal)]
    [InlineData("http://127.0.0.1.evil.example:8790/", NavigationVerdict.OpenExternal)]
    [InlineData("https://127.0.0.1:8790/", NavigationVerdict.OpenExternal)]
    [InlineData("http://localhost:8790/", NavigationVerdict.OpenExternal)]
    [InlineData("http://127.0.0.1:8791/", NavigationVerdict.OpenExternal)]
    [InlineData("file:///C:/Windows/win.ini", NavigationVerdict.Block)]
    [InlineData("javascript:alert(1)", NavigationVerdict.Block)]
    [InlineData("ms-settings:windowsupdate", NavigationVerdict.Block)]
    [InlineData("non un indirizzo", NavigationVerdict.Block)]
    [InlineData(null, NavigationVerdict.Block)]
    public void Classify(string? uri, NavigationVerdict expected) => Assert.Equal(expected, NavigationPolicy.Classify(uri));
}
public class DesktopPathsTests
{
    [Fact] public void Home_ResolutionOrder_EnvThenMarkerNextToApp_ThenLocalAppData()
    {
        const string local = @"C:\Users\SHC\AppData\Local";
        const string fallback = @"C:\Users\SHC\AppData\Local\BotMercati";
        Func<string, bool> marker = f => f == @"C:\Users\SHC\Desktop\BotMercati\BotMercati.home";
        Assert.Equal(@"D:\bm", DesktopPaths.ResolveHome(@"D:\bm", local, @"C:\Users\SHC\Desktop\BotMercati\app\", marker));
        Assert.Equal(@"C:\Users\SHC\Desktop\BotMercati", DesktopPaths.ResolveHome(null, local, @"C:\Users\SHC\Desktop\BotMercati\app\", marker));
        Assert.Equal(@"C:\Users\SHC\Desktop\BotMercati", DesktopPaths.ResolveHome(null, local, @"C:\Users\SHC\Desktop\BotMercati\APP", marker));
        Assert.Equal(fallback, DesktopPaths.ResolveHome(null, local, @"C:\Other\app", marker));
        Assert.Equal(fallback, DesktopPaths.ResolveHome(null, local, @"C:\Users\SHC\Desktop\BotMercati\bin", marker));
    }
    [Fact] public void Home_SameRuleAsEngine()
    {
        Assert.Equal(@"D:\bm", DesktopPaths.ResolveHome(@"D:\bm", @"C:\Users\SHC\AppData\Local"));
        Assert.Equal(@"C:\Users\SHC\AppData\Local\BotMercati", DesktopPaths.ResolveHome(" ", @"C:\Users\SHC\AppData\Local"));
    }
}
public class TrayTextTests
{
    static EngineStatus S(string mode = "paper", bool running = true, bool halted = false, string? reason = null) => new(mode, running, halted, reason);
    static PendingSuggestion P(long id) => new(id, "ENI.MI", "buy", 10m, 14.025m);
    [Fact] public void StartFromTheTray_UnknownStatusRefused_RealeAsksFirst_LabelSaysReale()        // final review F28
    {
        Assert.Equal(TrayText.StartDecision.StatusUnknown, TrayText.StartDecisionFor(null));
        Assert.Equal(TrayText.StartDecision.ConfirmLive, TrayText.StartDecisionFor(S("live", running: false)));
        Assert.Equal(TrayText.StartDecision.Start, TrayText.StartDecisionFor(S("paper", running: false)));
        Assert.Equal(("Avvia bot (REALE)", "Avvia bot", "Avvia bot"), (TrayText.StartLabel(S("live")), TrayText.StartLabel(S()), TrayText.StartLabel(null)));
        Assert.Equal("Avviare il bot in modalità REALE? Invierà ordini veri sull'exchange.", TrayText.LiveStartQuestion);
        Assert.Equal("Stato del motore non disponibile, riprova", TrayText.StatusUnknown);
    }
    [Fact] public void Tooltip_ItalianStates()
    {
        Assert.Equal("Bot Mercati — motore non raggiungibile", TrayText.Tooltip(null));
        Assert.Equal("Bot Mercati — SIMULAZIONE — attivo", TrayText.Tooltip(S()));
        Assert.Equal("Bot Mercati — REALE — fermo", TrayText.Tooltip(S("live", running: false)));
        Assert.Equal("Bot Mercati — SIMULAZIONE — bloccato", TrayText.Tooltip(S(halted: true)));
    }
    [Fact] public void HaltBalloon_OnFirstSightOrTransitionOnly()
    {
        Assert.Equal("Bot bloccato: perdita giornaliera oltre il limite. Lo sblocco si fa solo dall'app.",
            TrayText.HaltBalloon(S(), S(halted: true, reason: "perdita giornaliera oltre il limite")));
        Assert.Equal("Bot bloccato: limite di rischio raggiunto. Lo sblocco si fa solo dall'app.", TrayText.HaltBalloon(null, S(halted: true)));
        Assert.Null(TrayText.HaltBalloon(S(halted: true), S(halted: true)));
        Assert.Null(TrayText.HaltBalloon(S(), S()));
    }
    [Fact] public void Suggestions_BaselineThenOnlyNewIds_ItalianText()
    {
        var (first, max) = TrayText.NewSuggestions(null, [P(3), P(5)]);
        Assert.Empty(first); Assert.Equal(5, max);
        Assert.Equal(0, TrayText.NewSuggestions(null, []).MaxId);
        var (next, max2) = TrayText.NewSuggestions(5, [P(5), P(7)]);
        Assert.Equal(7, Assert.Single(next).Id); Assert.Equal(7, max2);
        Assert.Equal(7, TrayText.NewSuggestions(7, []).MaxId);
        Assert.Equal("Acquista 10 ENI.MI con limite 14,025 €: eseguilo sul broker e confermalo.", TrayText.SuggestionBalloon(P(7)));
        Assert.Equal("Vendi 2,5 AAPL con limite 1.190,50 USD: eseguilo sul broker e confermalo.", TrayText.SuggestionBalloon(new(8, "AAPL", "sell", 2.5m, 1190.5m)));
    }
}
public class EngineClientTests
{
    static readonly string TokA = new('a', 64), TokB = new('b', 64);
    static string Index(string t) => $"<!doctype html><html lang=\"it\"><head><meta name=\"bm-token\" content=\"{t}\"><title>Bot Mercati</title></head></html>";
    [Fact] public void ExtractToken_Only64Hex()
    {
        Assert.Equal(TokA, EngineClient.ExtractToken(Index(TokA)));
        Assert.Null(EngineClient.ExtractToken(Index("")));                                          // what LAN clients get
        Assert.Null(EngineClient.ExtractToken("<html><head></head></html>"));
    }
    [Fact] public async Task Status_ReadsTokenFromIndex_RefetchesOnceAfter401()
    {
        var served = new Queue<string>([TokA, TokB]);                                              // engine restarted: A is stale
        var h = new FakeHttpHandler(r => r.RequestUri!.AbsolutePath switch
        {
            "/" => FakeHttpHandler.Text(Index(served.Dequeue())),
            "/api/status" when r.Headers.TryGetValues("X-BM-Token", out var v) && v.Single() == TokB =>
                FakeHttpHandler.Text("{\"mode\":\"paper\",\"running\":true,\"halted\":false,\"haltReason\":null,\"version\":\"0.1.0\"}"),
            _ => FakeHttpHandler.Text("{\"error\":\"unauthorized\"}", HttpStatusCode.Unauthorized),
        });
        var c = new EngineClient(h);
        Assert.Equal(new EngineStatus("paper", true, false, null), await c.GetStatusAsync(default));
        Assert.Equal(new[] { "/", "/api/status", "/", "/api/status" }, h.Requests.Select(r => r.RequestUri!.AbsolutePath));
        await c.GetStatusAsync(default);
        Assert.Equal(5, h.Requests.Count);                                                          // token cached
    }
    [Fact] public async Task Posts_CarryTokenAndOrigin_FailuresNeverThrow()
    {
        var h = new FakeHttpHandler(r => FakeHttpHandler.Text(r.RequestUri!.AbsolutePath == "/" ? Index(TokA) : "{\"ok\":true}"));
        var c = new EngineClient(h);
        Assert.True(await c.StopBotAsync(default));
        var post = h.Requests.Last();
        Assert.Equal((HttpMethod.Post, "/api/bot/stop"), (post.Method, post.RequestUri!.AbsolutePath));
        Assert.Equal("http://127.0.0.1:8790", post.Headers.GetValues("Origin").Single());
        Assert.Equal(TokA, post.Headers.GetValues("X-BM-Token").Single());
        Assert.True(await c.IsHealthyAsync(default));
        h.Respond = _ => throw new HttpRequestException("Connessione rifiutata");
        Assert.False(await c.IsHealthyAsync(default));
        Assert.Null(await c.GetStatusAsync(default));
        Assert.Null(await c.GetPendingSuggestionsAsync(default));
        Assert.False(await c.StartBotAsync(default));
    }
}
// Extra test: the COM task state mapping of ScheduledTaskProbe (the probe itself is never run in tests).
public class ScheduledTaskProbeMappingTests
{
    [Fact] public void Map_TaskSchedulerStatesAndErrors()
    {
        Assert.Equal(EngineTaskState.Running, ScheduledTaskProbe.Map(true, 4));
        Assert.Equal(EngineTaskState.Running, ScheduledTaskProbe.Map(true, 2));
        Assert.Equal(EngineTaskState.Ready, ScheduledTaskProbe.Map(true, 3));
        Assert.Equal(EngineTaskState.Disabled, ScheduledTaskProbe.Map(true, 1));
        Assert.Equal(EngineTaskState.Disabled, ScheduledTaskProbe.Map(false, 3));
        Assert.Equal(EngineTaskState.Unknown, ScheduledTaskProbe.Map(true, 0));
        Assert.Equal(EngineTaskState.NotRegistered, ScheduledTaskProbe.FromError(new FileNotFoundException()));
        Assert.Equal(EngineTaskState.NotRegistered, ScheduledTaskProbe.FromError(new System.Runtime.InteropServices.COMException("x", unchecked((int)0x80070002))));
        Assert.Equal(EngineTaskState.Unknown, ScheduledTaskProbe.FromError(new UnauthorizedAccessException()));
    }
}
// Ruling P18 (extra test): desktop logs are pruned to the newest 10 desktop-*.log on the first write to a UTC day's file.
public class DesktopLogTests
{
    [Fact] public void Write_UtcLine_PrunesToNewestTenDesktopLogs_OnFirstWriteOfTheDayOnly()
    {
        using var dir = new TempDir();
        var logs = System.IO.Path.Combine(dir.Path, "data", "logs");
        Directory.CreateDirectory(logs);
        string F(string name) => System.IO.Path.Combine(logs, name);
        for (var d = 1; d <= 12; d++) File.WriteAllText(F($"desktop-202611{d:00}.log"), "x");
        File.WriteAllText(F("engine-20261101.log"), "e");
        var now = new DateTimeOffset(2026, 12, 1, 7, 5, 9, TimeSpan.Zero);

        DesktopLog.Write("Motore avviato dall'app (pid 42)", logs, now);

        Assert.Equal("2026-12-01T07:05:09Z Motore avviato dall'app (pid 42)" + Environment.NewLine, File.ReadAllText(F("desktop-20261201.log")));
        var left = Directory.GetFiles(logs, "desktop-*.log").Select(System.IO.Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(10, left.Length);                                                              // 12 old + today: 01..03 deleted
        Assert.Equal("desktop-20261104.log", left[0]);
        Assert.True(File.Exists(F("engine-20261101.log")));                                         // the engine's logs are never touched

        File.WriteAllText(F("desktop-20261001.log"), "old");
        DesktopLog.Write("seconda riga", logs, now.AddMinutes(1));                                  // same day's file: no second pruning
        Assert.True(File.Exists(F("desktop-20261001.log")));
        Assert.EndsWith("2026-12-01T07:06:09Z seconda riga" + Environment.NewLine, File.ReadAllText(F("desktop-20261201.log")));
    }
}
// Final review M26: the desktop asks the engine to shut down every second until it accepts, exits or the deadline passes.
public class ShutdownRetryTests
{
    [Fact] public async Task RefusedThreeTimes_AskedAgainUntilAccepted()
    {
        var calls = 0;
        var accepted = await EngineSupervisor.RequestShutdownAsync(_ => Task.FromResult(++calls > 3), () => false,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(20), CancellationToken.None);
        Assert.True(accepted);
        Assert.Equal(4, calls);
    }

    [Fact] public async Task EngineExited_StopsAsking()
    {
        var calls = 0;
        var accepted = await EngineSupervisor.RequestShutdownAsync(_ => { calls++; return Task.FromResult(false); }, () => calls >= 2,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(20), CancellationToken.None);
        Assert.False(accepted);
        Assert.Equal(2, calls);
    }

    [Fact] public async Task DeadlinePassed_GivesUp()
    {
        var calls = 0;
        var accepted = await EngineSupervisor.RequestShutdownAsync(_ => { calls++; return Task.FromResult(false); }, () => false,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(60), CancellationToken.None);
        Assert.False(accepted);
        Assert.InRange(calls, 2, 7);
    }
}
// Final review M27: only a missing WebView2 runtime makes the browser permanent.
public class WindowFallbackTests
{
    [Fact] public void RuntimeMissing_BrowserOnly_OtherFailure_TriesTheWindowAgain()
    {
        Assert.Equal((true, "Runtime WebView2 non trovato: Bot Mercati si apre nel browser predefinito."), TrayText.WindowFallback(true));
        Assert.Equal((false, "Finestra non disponibile: interfaccia aperta nel browser"), TrayText.WindowFallback(false));
    }
}
