using System.Net.Mail;
using BotMercati.Core.Model;
using BotMercati.Core.Time;
using BotMercati.Engine.Bot;
using BotMercati.Engine.Config;
using BotMercati.Engine.Notify;

namespace BotMercati.Tests.Engine;

public class NotificationHubTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    [Fact] public async Task IdenticalMessage_SuppressedFor10Minutes()
    {
        var clock = new FakeClock(T0); var n = new ListNotifier(); var hub = new NotificationHub([n], clock);
        await hub.NotifyAsync("Dati vecchi per BTC/EUR", null, default); await hub.NotifyAsync("Dati vecchi per BTC/EUR", null, default);
        clock.Advance(TimeSpan.FromMinutes(9.99)); await hub.NotifyAsync("Dati vecchi per BTC/EUR", null, default);
        await hub.NotifyAsync("Altro messaggio", null, default);
        clock.Set(T0.AddMinutes(10)); await hub.NotifyAsync("Dati vecchi per BTC/EUR", null, default);
        Assert.Equal(new[] { "Dati vecchi per BTC/EUR", "Altro messaggio", "Dati vecchi per BTC/EUR" }, n.Texts);
    }
    [Fact] public async Task Forwards_HaltAlertLiveFills_SuggestionsWithButtons_RestartText()
    {
        using var f = new EngineFixture(T0);
        var n = new ListNotifier(); var hub = new NotificationHub([n], f.Clock); var mode = BotMode.Paper;
        hub.AttachJournal(f.Journal, () => mode);
        f.Journal.Write("halt", "limite di perdita giornaliera raggiunto");
        f.Journal.Write("alert", "Dati non aggiornati per BTC/EUR: ultimo dato delle 09:57 (ora italiana).");
        f.Journal.Write("decision", "nessun segnale");
        f.Journal.Write("fill", "Eseguito: Vendita 1 BTC/EUR a 100,00 €");                          // paper: not sent
        mode = BotMode.Live; f.Journal.Write("fill", "Eseguito: Vendita 2 BTC/EUR a 100,00 €");
        hub.NotifySuggestion(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 34m, 14.07m) with { Id = 5, BrokerStopPrice = 12.57m });
        await hub.FlushAsync(default);
        Assert.Equal(4, n.Texts.Count);
        Assert.Equal("Blocco di rischio: limite di perdita giornaliera raggiunto", n.Texts[0]);
        Assert.StartsWith("Dati non aggiornati per BTC/EUR", n.Texts[1]);
        Assert.Equal("REALE: Eseguito: Vendita 2 BTC/EUR a 100,00 €", n.Texts[2]);
        foreach (var s in new[] { "Acquista 34 ENI.MI", "14,07 €", "12,57 €", "Stima, da verificare con un commercialista.", "Dato delle 09:20" }) Assert.Contains(s, n.Texts[3]);
        Assert.Equal(new[] { ("Eseguito", "exec:5"), ("Ignora", "ign:5") }, n.Buttons[3]!);
        Assert.StartsWith("Bot riavviato alle 10:00", NotificationHub.RestartText(T0, previousClean: false));
        Assert.StartsWith("Bot avviato alle 10:00", NotificationHub.RestartText(T0, previousClean: null));
        Assert.Equal("Bot Mercati: Prova", EmailNotifier.BuildMessage("a@x.it", "b@x.it", "Prova\nriga 2", null).Subject);
    }
    [Fact] public async Task FailingNotifier_DoesNotStopTheOthers()
    {
        var good = new ListNotifier(); var hub = new NotificationHub([new ThrowingNotifier(), good], new FakeClock(T0));
        await hub.NotifyAsync("ciao", null, default);
        Assert.Equal(new[] { "ciao" }, good.Texts);
    }
    [Fact] public async Task Email_DisabledSendsNothing_FailureNeverLeaksPassword()
    {
        var sent = 0; var settings = new EmailSettings { Enabled = false, Host = "smtp.test", To = "b@x.it", User = "a@x.it" };
        var mail = new EmailNotifier(() => settings, () => "PW-SEGRETA", (_, _, _, _) => { sent++; throw new InvalidOperationException("auth fallita con PW-SEGRETA"); });
        await mail.SendAsync("x", null, default); Assert.Equal(0, sent);
        settings.Enabled = true;
        var (ok, message) = await mail.TestAsync(default);
        Assert.False(ok); Assert.Equal(1, sent); Assert.DoesNotContain("PW-SEGRETA", message);
        var withButtons = EmailNotifier.BuildMessage("a@x.it", "b@x.it", "Ordine", [("Eseguito", "exec:1")]);
        Assert.Contains("Conferma (Eseguito)", withButtons.Body);
    }
    [Fact] public async Task StalledChannel_DoesNotBlockOthers_AndFailedTextIsNotSuppressed()
    {
        var good = new ListNotifier(); var clock = new FakeClock(T0);
        var hub = new NotificationHub([new HangingNotifier(), good], clock, null, TimeSpan.FromMilliseconds(100));
        await hub.NotifyAsync("allarme", null, default);
        Assert.Equal(new[] { "allarme" }, good.Texts);
        var flaky = new FlakyNotifier(); var hub2 = new NotificationHub([flaky], clock);
        await hub2.NotifyAsync("x", null, default); await hub2.NotifyAsync("x", null, default); await hub2.NotifyAsync("x", null, default);
        Assert.Equal(new[] { "x", "x" }, flaky.Texts);                 // first failed (not suppressed), second delivered, third suppressed
        // final review F25 (pinned test extended): the delivered text is not retried; the stalled channel's copy is
        clock.Advance(TimeSpan.FromSeconds(30)); await hub2.RetryDueAsync(default);
        Assert.Equal(new[] { "x", "x" }, flaky.Texts);
        Assert.Equal(1, hub.PendingRetries);
    }
    [Fact] public async Task FailedTwiceThenDelivered_OnceAfterTheBackoff()                       // final review F25
    {
        var clock = new FakeClock(T0); var n = new CountingNotifier(failures: 3);
        var hub = new NotificationHub([n], clock);
        await hub.NotifyAsync("Bot riavviato alle 10:00", null, default);                            // attempt 1 fails
        clock.Advance(TimeSpan.FromSeconds(29)); await hub.RetryDueAsync(default);
        Assert.Equal(1, n.Attempts);                                                                 // not due before 30 s
        clock.Advance(TimeSpan.FromSeconds(1)); await hub.RetryDueAsync(default);                    // attempt 2 fails: next in 60 s
        clock.Advance(TimeSpan.FromSeconds(59)); await hub.RetryDueAsync(default);
        Assert.Equal(2, n.Attempts);
        clock.Advance(TimeSpan.FromSeconds(1)); await hub.RetryDueAsync(default);                    // attempt 3 fails: next in 120 s
        clock.Advance(TimeSpan.FromSeconds(120)); await hub.RetryDueAsync(default);                  // attempt 4 delivered
        clock.Advance(TimeSpan.FromMinutes(20)); await hub.RetryDueAsync(default);
        Assert.Equal((4, 1), (n.Attempts, n.Delivered.Count));
        Assert.Equal(0, hub.PendingRetries);
    }
    [Fact] public async Task TwoChannels_OnlyTheFailedOneIsRetried_GivesUpAfter24Hours()          // final review F25
    {
        var clock = new FakeClock(T0); var good = new ListNotifier(); var bad = new CountingNotifier(failures: int.MaxValue);
        var hub = new NotificationHub([good, bad], clock);
        await hub.NotifyAsync("Blocco di rischio", null, default);
        await hub.NotifyAsync("Blocco di rischio", null, default);                                   // the 10-minute dedupe still holds
        for (var i = 0; i < 5; i++) { clock.Advance(TimeSpan.FromMinutes(16)); await hub.RetryDueAsync(default); }
        Assert.Equal(new[] { "Blocco di rischio" }, good.Texts);
        Assert.Equal(6, bad.Attempts);
        clock.Advance(TimeSpan.FromHours(24)); await hub.RetryDueAsync(default);
        Assert.Equal(0, hub.PendingRetries);
    }
    [Fact] public async Task Email_StalledServer_FailsWithinTimeout_Scrubbed()
    {
        var settings = new EmailSettings { Enabled = true, Host = "smtp.test", To = "b@x.it", User = "a@x.it" };
        var mail = new EmailNotifier(() => settings, () => "PW-SEGRETA", (_, _, _, ct) => Task.Delay(Timeout.Infinite, ct), TimeSpan.FromMilliseconds(100));
        var (ok, message) = await mail.TestAsync(default);
        Assert.False(ok); Assert.Contains("timeout", message); Assert.DoesNotContain("PW-SEGRETA", message);
    }
    [Fact] public async Task EmailTest_HangingServer_HintWithinTheTestTimeout_RealSendsKeepTheirs()     // final review M12
    {
        Assert.Equal(TimeSpan.FromSeconds(25), EmailNotifier.TestTimeout);
        var settings = new EmailSettings { Enabled = true, Host = "smtp.test", To = "b@x.it", User = "a@x.it" };
        var mail = new EmailNotifier(() => settings, () => "PW", (_, _, _, ct) => Task.Delay(Timeout.Infinite, ct));   // real sends: 60 s
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (ok, message) = await mail.TestAsync(default, TimeSpan.FromMilliseconds(200));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        Assert.False(ok); Assert.Contains("587", message); Assert.Contains("465", message);
    }
    sealed class HangingNotifier : INotifier
    { public Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct) => Task.Delay(Timeout.Infinite); }
    sealed class FlakyNotifier : INotifier
    {
        public List<string> Texts { get; } = new(); int _n;
        public Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct)
        { Texts.Add(text); return ++_n == 1 ? throw new IOException("giù") : Task.CompletedTask; }
    }
    sealed class CountingNotifier(int failures) : INotifier
    {
        public int Attempts; public List<string> Delivered { get; } = new();
        public Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct)
        { if (++Attempts <= failures) throw new IOException("rete giù"); Delivered.Add(text); return Task.CompletedTask; }
    }
    sealed class ThrowingNotifier : INotifier
    { public Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct) => throw new IOException("giù"); }

    [Fact] public async Task HangingChannelWithManyDueRetries_NewTextReachesTheGoodChannelWithinAboutOneTimeout()   // final review residual R7
    {
        var clock = new FakeClock(T0); var good = new ListNotifier(); var hanging = new CountedHangingNotifier();
        var hub = new NotificationHub([hanging, good], clock, null, TimeSpan.FromMilliseconds(300));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => hub.NotifyAsync($"avviso {i}", null, default)));   // each failed on the hanging channel
        Assert.Equal(8, hub.PendingRetries);
        clock.Advance(TimeSpan.FromSeconds(30));                                                       // all eight are due
        using var cts = new CancellationTokenSource();
        hub.Enqueue("primo");
        var run = hub.RunAsync(cts.Token);
        await WaitFor(() => good.Texts.Contains("primo") && hanging.Calls >= 10);                          // 8 + "primo" + the retry pass has begun
        var sw = System.Diagnostics.Stopwatch.StartNew();
        hub.Enqueue("Blocco di rischio: drawdown");
        await WaitFor(() => good.Texts.Contains("Blocco di rischio: drawdown"));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"consegnato dopo {sw.Elapsed}");          // about one timeout, not 8 × 0,3 s
        cts.Cancel(); await run;
    }
    sealed class CountedHangingNotifier : INotifier
    {
        int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct)
        { Interlocked.Increment(ref _calls); return Task.Delay(Timeout.Infinite, CancellationToken.None); }
    }
    static async Task WaitFor(Func<bool> condition)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(10);
        Assert.True(condition());
    }
}
