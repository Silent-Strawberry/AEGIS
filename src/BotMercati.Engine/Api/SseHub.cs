using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Features;

namespace BotMercati.Engine.Api;

/// <summary>
/// Server-sent events for the UI: <c>status</c>, <c>quote</c>, <c>alert</c>, <c>journal</c>, <c>order</c>, <c>suggestion</c>.
/// Each client has a bounded queue (100 frames, oldest dropped); a <c>: ping</c> comment every 15 s keeps the stream open.
/// Payloads are serialized with the HTTP JSON options (ruling P53); streams end on application shutdown (ruling P49).
/// </summary>
public sealed class SseHub
{
    readonly JsonSerializerOptions _json;
    readonly IHostApplicationLifetime _lifetime;
    readonly ConcurrentDictionary<long, Channel<string>> _clients = new();
    long _nextId;

    public SseHub(JsonSerializerOptions json, IHostApplicationLifetime lifetime) { _json = json; _lifetime = lifetime; }

    /// <summary>Interval of the keep-alive comment (15 s; tests may shorten it).</summary>
    internal TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(15);

    public int ClientCount => _clients.Count;

    public void Publish(string evt, object data)
    {
        var json = JsonSerializer.Serialize(data, data.GetType(), _json);
        var frame = $"event: {evt}\ndata: {json}\n\n";
        foreach (var c in _clients.Values) c.Writer.TryWrite(frame);
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        var id = Interlocked.Increment(ref _nextId);
        _clients[id] = channel;                                                  // registered before the headers are flushed: no event is lost
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, _lifetime.ApplicationStopping);
            var ct = cts.Token;
            ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            await ctx.Response.StartAsync(ct);
            await ctx.Response.Body.FlushAsync(ct);                              // carry-over 8: headers flushed at once

            while (true)
            {
                bool more;
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    wait.CancelAfter(PingInterval);
                    try { more = await channel.Reader.WaitToReadAsync(wait.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await ctx.Response.WriteAsync(": ping\n\n", ct);
                        await ctx.Response.Body.FlushAsync(ct);
                        continue;
                    }
                }
                if (!more) break;
                while (channel.Reader.TryRead(out var frame)) await ctx.Response.WriteAsync(frame, ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) { /* client gone or engine stopping: end the response normally */ }
        catch (IOException) { /* connection reset while writing */ }
        finally { _clients.TryRemove(id, out _); }
    }
}
