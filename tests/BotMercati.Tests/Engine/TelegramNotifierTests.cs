using System.Text.Json;
using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Engine.Notify;
using BotMercati.Tests.Core;

namespace BotMercati.Tests.Engine;

public class TelegramNotifierTests
{
    static (TelegramNotifier T, RecordingHttpHandler H, FakeCommands C) Make()
    { var h = new RecordingHttpHandler(); var c = new FakeCommands(); return (new TelegramNotifier(new HttpClient(h), () => "123456:SEGRETO", () => "42", c), h, c); }

    [Fact] public async Task SendAsync_PostsSendMessageWithInlineKeyboard()
    {
        var (t, h, _) = Make();
        await t.SendAsync("Acquista 34 ENI.MI", [("Eseguito", "exec:7"), ("Ignora", "ign:7")], default);
        var (method, url, body) = Assert.Single(h.Requests);
        Assert.Equal((HttpMethod.Post, "https://api.telegram.org/bot123456:SEGRETO/sendMessage"), (method, url));
        var j = JsonDocument.Parse(body).RootElement; var row = j.GetProperty("reply_markup").GetProperty("inline_keyboard")[0];
        Assert.Equal(("42", "Acquista 34 ENI.MI"), (j.GetProperty("chat_id").GetString(), j.GetProperty("text").GetString()));
        Assert.Equal(("Eseguito", "exec:7", "ign:7"), (row[0].GetProperty("text").GetString(), row[0].GetProperty("callback_data").GetString(), row[1].GetProperty("callback_data").GetString()));
    }
    [Fact] public async Task Poll_OnlyConfiguredChat_LimitedCommands_AdvancesOffset()
    {
        var (t, h, c) = Make();
        h.Updates.Enqueue(Fixture.Text("telegram_updates.json"));
        Assert.Equal(6, await t.PollOnceAsync(default));
        Assert.Equal(new[] { "status", "stop", "exec:7", "ign:8" }, c.Calls);
        var sent = h.Requests.Where(r => r.Url.EndsWith("/sendMessage")).Select(r => JsonDocument.Parse(r.Body).RootElement).ToList();
        Assert.Equal(5, sent.Count);                                                       // nothing goes to chat 999
        Assert.All(sent, s => Assert.Equal("42", s.GetProperty("chat_id").GetString()));
        Assert.Contains(sent, s => s.GetProperty("text").GetString() == "Comando non consentito da Telegram.");
        Assert.Equal(2, h.Requests.Count(r => r.Url.EndsWith("/answerCallbackQuery")));
        Assert.Contains("\"timeout\":25", h.Requests.First(r => r.Url.EndsWith("/getUpdates")).Body);
        await t.PollOnceAsync(default);
        Assert.Contains("\"offset\":106", h.Requests.Last(r => r.Url.EndsWith("/getUpdates")).Body);
    }
    [Fact] public async Task TestAsync_Failure_NeverLeaksToken()
    {
        var (t, h, _) = Make();
        h.Respond = req => throw new HttpRequestException($"Errore di rete verso {req.RequestUri}");
        var (ok, message) = await t.TestAsync(default);
        Assert.False(ok); Assert.DoesNotContain("SEGRETO", message);
    }
    [Fact] public async Task BotCommands_Stop_JournalsTelegramSource()
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var bot = f.NewBot(_ => new ScriptedStrategy((s, p) => new Signal(SignalAction.None, s.Instrument.Symbol, 0m, 0m, OrderPurpose.Entry, "x")));
        var cmds = new BotCommands(bot, f.Advisor(), f.Repo, f.State, f.Clock);
        Assert.Contains("SIMULAZIONE", await cmds.StatusTextAsync(default));
        await cmds.StopAsync(default);
        Assert.Contains("telegram", Assert.Single(f.Repo.Journal.Query(kind: "stop")).Message); Assert.False(f.State.Running);
    }
}
