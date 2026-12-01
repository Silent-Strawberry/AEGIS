using System.Net;
using System.Text;
using BotMercati.Engine.Notify;

namespace BotMercati.Tests.Engine;

public sealed class RecordingHttpHandler : HttpMessageHandler
{
    public List<(HttpMethod Method, string Url, string Body)> Requests { get; } = new();
    public Queue<string> Updates { get; } = new();                      // served to /getUpdates, then an empty result
    public Func<HttpRequestMessage, HttpResponseMessage>? Respond;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Requests.Add((req.Method, req.RequestUri!.ToString(), req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct)));
        if (Respond is not null) return Respond(req);
        var json = req.RequestUri!.AbsolutePath.EndsWith("/getUpdates") ? (Updates.Count > 0 ? Updates.Dequeue() : "{\"ok\":true,\"result\":[]}") : "{\"ok\":true,\"result\":{}}";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
public sealed class ListNotifier : INotifier
{
    public List<string> Texts { get; } = new(); public List<IReadOnlyList<(string Label, string Data)>?> Buttons { get; } = new();
    public Task SendAsync(string text, IReadOnlyList<(string Label, string Data)>? buttons, CancellationToken ct) { Texts.Add(text); Buttons.Add(buttons); return Task.CompletedTask; }
}
public sealed class FakeCommands : ITelegramCommands
{
    public List<string> Calls { get; } = new();
    public Task<string> StatusTextAsync(CancellationToken ct) { Calls.Add("status"); return Task.FromResult("Modalità: SIMULAZIONE"); }
    public Task<string> StopAsync(CancellationToken ct) { Calls.Add("stop"); return Task.FromResult("Bot fermato."); }
    public Task<string> ExecuteSuggestionAsync(long id, CancellationToken ct) { Calls.Add($"exec:{id}"); return Task.FromResult("Segnato come eseguito."); }
    public Task<string> IgnoreSuggestionAsync(long id, CancellationToken ct) { Calls.Add($"ign:{id}"); return Task.FromResult("Ignorato."); }
}
