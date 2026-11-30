using System.Net;
using System.Text;

namespace BotMercati.Tests.Engine;

/// <summary>Fake network: records every request and answers <see cref="Respond"/>; an exception it throws propagates like a network failure.</summary>
public sealed class FakeHttpHandler : HttpMessageHandler
{
    readonly object _gate = new();
    readonly List<HttpRequestMessage> _requests = new();
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; }

    public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => Respond = respond;

    public IReadOnlyList<HttpRequestMessage> Requests { get { lock (_gate) return _requests.ToArray(); } }

    public static HttpResponseMessage Text(string body, HttpStatusCode code = HttpStatusCode.OK)
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_gate) _requests.Add(request);
        return Task.FromResult(Respond(request));
    }
}
