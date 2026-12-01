using System.Text.Json;
using BotMercati.Core.Model;
using BotMercati.Core.Strategies;
using BotMercati.Engine.Data;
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

    static string Upd(string json) => "{\"ok\":true,\"result\":[" + json + "]}";
    static string Cb(int id, long chat, string? data) =>
        "{\"update_id\":" + id + ",\"callback_query\":{\"id\":\"c" + id + "\",\"from\":{\"id\":42},\"message\":{\"message_id\":5,\"chat\":{\"id\":" + chat + ",\"type\":\"private\"}}"
        + (data is null ? "" : ",\"data\":\"" + data + "\"") + "}}";

    [Fact] public async Task Poll_CallbackFromOtherChat_IsIgnored()
    {
        var (t, h, c) = Make();
        h.Updates.Enqueue(Upd(Cb(1, 999, "exec:7")));
        Assert.Equal(1, await t.PollOnceAsync(default));
        Assert.Empty(c.Calls);
        Assert.DoesNotContain(h.Requests, r => r.Url.EndsWith("/sendMessage") || r.Url.EndsWith("/answerCallbackQuery"));
    }
    [Fact] public async Task Poll_MalformedCallbackData_GetsRefusedReply()
    {
        var (t, h, c) = Make();
        h.Updates.Enqueue(Upd(string.Join(",", new[] { "exec:-1", "exec:7:1", "rm:7", null }.Select((d, i) => Cb(10 + i, 42, d)))));
        Assert.Equal(4, await t.PollOnceAsync(default));
        Assert.Empty(c.Calls);
        var texts = h.Requests.Where(r => r.Url.EndsWith("/sendMessage")).Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("text").GetString()).ToList();
        Assert.Equal(4, texts.Count); Assert.All(texts, x => Assert.Equal("Comando non consentito da Telegram.", x));
    }
    [Fact] public async Task Poll_AnswerCallbackFails_ReplyStillSent()
    {
        var (t, h, c) = Make();
        h.Updates.Enqueue(Upd(Cb(1, 42, "exec:7")));
        h.Respond = req => req.RequestUri!.AbsolutePath.EndsWith("/answerCallbackQuery")
            ? new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("{\"ok\":false,\"description\":\"query is too old\"}") }
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(req.RequestUri.AbsolutePath.EndsWith("/getUpdates") ? h.Updates.Dequeue() : "{\"ok\":true,\"result\":{}}") };
        Assert.Equal(1, await t.PollOnceAsync(default));
        Assert.Equal(new[] { "exec:7" }, c.Calls);
        Assert.Contains(h.Requests, r => r.Url.EndsWith("/sendMessage") && r.Body.Contains("Segnato come eseguito."));
    }
    [Fact] public async Task TestAsync_ClientTimeout_ReturnsFailure()
    {
        var t = new TelegramNotifier(new HttpClient(new SlowHandler()) { Timeout = TimeSpan.FromMilliseconds(100) }, () => "123456:SEGRETO", () => "42", new FakeCommands());
        var (ok, message) = await t.TestAsync(default);
        Assert.False(ok); Assert.DoesNotContain("SEGRETO", message);
    }
    [Fact] public async Task TestAsync_ErrorDescription_IncludedAndScrubbed()
    {
        var (t, h, _) = Make();
        h.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("{\"ok\":false,\"description\":\"Bad Request: chat not found 123456:SEGRETO\"}") };
        var (ok, message) = await t.TestAsync(default);
        Assert.False(ok); Assert.Contains("chat not found", message); Assert.DoesNotContain("SEGRETO", message);
    }
    sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        { await Task.Delay(TimeSpan.FromSeconds(10), ct); return new HttpResponseMessage(System.Net.HttpStatusCode.OK); }
    }
    [Fact] public async Task BotCommands_Execute_UsesSuggestedValues_ThenAlreadyHandled_AndIgnore()
    {
        using var f = new EngineFixture(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var bot = f.NewBot(_ => new ScriptedStrategy((s, p) => new Signal(SignalAction.None, s.Instrument.Symbol, 0m, 0m, OrderPurpose.Entry, "x")));
        var cmds = new BotCommands(bot, f.Advisor(), f.Repo, f.State, f.Clock);
        var id = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 34m, 14.07m));
        Assert.StartsWith($"Ordine {id} segnato come eseguito", await cmds.ExecuteSuggestionAsync(id, default));
        var done = f.Repo.Suggestions.Get(id)!;
        Assert.Equal((SuggestionState.Executed, 14.07m, 34m, 2.95m), (done.State, done.ExecutedPrice, done.ExecutedQuantity, done.ExecutedFeesEur));
        Assert.Equal("Ordine già gestito.", await cmds.ExecuteSuggestionAsync(id, default));
        Assert.Equal("Ordine già gestito.", await cmds.ExecuteSuggestionAsync(9999, default));
        var id2 = f.Repo.Suggestions.Add(StockSamples.Sugg("ENI.MI", OrderSide.Buy, 5m, 14m));
        Assert.Equal("Ignorato.", await cmds.IgnoreSuggestionAsync(id2, default));
        Assert.Equal(SuggestionState.Ignored, f.Repo.Suggestions.Get(id2)!.State);
        Assert.Equal("Ordine già gestito.", await cmds.IgnoreSuggestionAsync(id2, default));
    }
}
