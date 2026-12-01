using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BotMercati.Desktop;

public sealed record EngineStatus(string Mode, bool Running, bool Halted, string? HaltReason);

public sealed record PendingSuggestion(long Id, string Symbol, string Side, decimal Quantity, decimal LimitPrice);

/// <summary>
/// The desktop's calls to the local engine. The session token comes from the <c>bm-token</c> meta of <c>GET /</c> (served
/// to loopback clients only) and is read again once after a 401, since the engine makes a new token at every start.
/// No call throws for engine or network failures: they give null/false. Only the caller's cancellation is rethrown.
/// </summary>
public sealed class EngineClient
{
    public const string BaseUrl = "http://127.0.0.1:8790";

    static readonly Regex TokenMeta = new("<meta name=\"bm-token\" content=\"([0-9a-f]{64})\">", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly HttpClient _http;
    volatile string? _token;

    /// <param name="handler">Production: <c>new SocketsHttpHandler { UseProxy = false }</c>; tests: a fake.</param>
    public EngineClient(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
    }

    public static string? ExtractToken(string html)
    {
        var m = TokenMeta.Match(html ?? "");
        return m.Success ? m.Groups[1].Value : null;
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var res = await _http.GetAsync("/api/health", cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }

    public async Task<EngineStatus?> GetStatusAsync(CancellationToken ct)
    {
        var status = await GetJsonAsync<EngineStatus>("/api/status", ct).ConfigureAwait(false);
        return status is { Mode: not null } ? status : null;
    }

    public async Task<IReadOnlyList<PendingSuggestion>?> GetPendingSuggestionsAsync(CancellationToken ct) =>
        await GetJsonAsync<List<PendingSuggestion>>("/api/stocks/suggestions?state=pending", ct).ConfigureAwait(false);

    public Task<bool> StartBotAsync(CancellationToken ct) => PostAsync("/api/bot/start", ct);

    public Task<bool> StopBotAsync(CancellationToken ct) => PostAsync("/api/bot/stop", ct);

    /// <summary>True when the engine accepted the graceful shutdown (202).</summary>
    public async Task<bool> ShutdownEngineAsync(CancellationToken ct) =>
        await SendAsync(HttpMethod.Post, "/api/engine/shutdown", ct).ConfigureAwait(false) is { Status: HttpStatusCode.Accepted };

    async Task<bool> PostAsync(string path, CancellationToken ct) =>
        await SendAsync(HttpMethod.Post, path, ct).ConfigureAwait(false) is { } r && IsSuccess(r.Status);

    async Task<T?> GetJsonAsync<T>(string path, CancellationToken ct) where T : class
    {
        if (await SendAsync(HttpMethod.Get, path, ct).ConfigureAwait(false) is not { } r || !IsSuccess(r.Status)) return null;
        try { return JsonSerializer.Deserialize<T>(r.Body, Json); }
        catch (JsonException) { return null; }
    }

    static bool IsSuccess(HttpStatusCode s) => (int)s is >= 200 and <= 299;

    /// <summary>Every authenticated call: token from <c>/</c> when missing; a 401 drops it, reads <c>/</c> again once and resends once.</summary>
    async Task<(HttpStatusCode Status, string Body)?> SendAsync(HttpMethod method, string path, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var token = _token ??= await ReadTokenAsync(ct).ConfigureAwait(false);
                if (token is null) return null;
                using var req = new HttpRequestMessage(method, path);
                req.Headers.Add("X-BM-Token", token);
                if (method == HttpMethod.Post) req.Headers.Add("Origin", BaseUrl);
                using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    _token = null;
                    continue;
                }
                return (res.StatusCode, await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    async Task<string?> ReadTokenAsync(CancellationToken ct)
    {
        using var res = await _http.GetAsync("/", ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) return null;
        return ExtractToken(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }
}
