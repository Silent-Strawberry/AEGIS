using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using BotMercati.Engine.Config;

namespace BotMercati.Engine.Security;

public sealed class SessionToken
{
    public string Value { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public bool Matches(string? candidate)
    {
        if (candidate is null || candidate.Length != Value.Length) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), Encoding.UTF8.GetBytes(Value));
    }
}

public sealed class SecurityMiddleware
{
    public const string CookieName = "bm_session";
    const string Csp = "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'";

    readonly RequestDelegate _next;
    readonly SessionToken _token;
    readonly LanAuth _lan;
    readonly ConfigStore _config;
    readonly EngineOptions _options;

    public SecurityMiddleware(RequestDelegate next, SessionToken token, LanAuth lan, ConfigStore config, EngineOptions options)
    { _next = next; _token = token; _lan = lan; _config = config; _options = options; }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        var path = req.Path;
        ctx.Response.OnStarting(() =>
        {
            var h = ctx.Response.Headers;
            h["Content-Security-Policy"] = Csp;
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            // ruling P19: exact match only, static files keep the no-cache of Task 23
            if (path == "/" || path.Value!.Equals("/index.html", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/api"))
                h["Cache-Control"] = "no-store";
            return Task.CompletedTask;
        });

        if (!HostAllowed(req.Host.Value, _config.Current.Security))
        {
            await Fail(ctx, 403, "bad_host", "Host non consentito.");
            return;
        }
        if (!path.StartsWithSegments("/api")) { await _next(ctx); return; }

        if (HttpMethods.IsPost(req.Method) || HttpMethods.IsPut(req.Method) || HttpMethods.IsPatch(req.Method) || HttpMethods.IsDelete(req.Method))
        {
            if (req.Headers.Origin.ToString() != "http://" + req.Host.Value)
            {
                await Fail(ctx, 403, "bad_origin", "Origine della richiesta non consentita.");
                return;
            }
        }

        if (path == "/api/health" || path == "/api/login") { await _next(ctx); return; }

        var ip = ctx.Connection.RemoteIpAddress;
        if (ip is not null && IPAddress.IsLoopback(ip) && LocalIsLoopback(ctx))
        {
            var ok = _token.Matches(req.Headers["X-BM-Token"].FirstOrDefault());
            if (!ok && HttpMethods.IsGet(req.Method) && (path == "/api/stream" || path == "/api/journal.csv"))
                ok = _token.Matches(req.Query["token"].FirstOrDefault());
            if (ok) { await _next(ctx); return; }
        }
        else if (_lan.IsValidSession(req.Cookies[CookieName]))
        {
            await _next(ctx);
            return;
        }
        await Fail(ctx, 401, "unauthorized", "Accesso richiesto: ricarica la pagina o accedi.");
    }

    /// <summary>Final review M18: the request came in on the loopback listener (a LAN listener's local address is the network card's).</summary>
    public static bool LocalIsLoopback(HttpContext ctx) => ctx.Connection.LocalIpAddress is not { } local || IPAddress.IsLoopback(local);

    bool HostAllowed(string host, SecuritySettings sec)
    {
        var p = _options.Port.ToString(CultureInfo.InvariantCulture);
        if (host.Equals("127.0.0.1:" + p, StringComparison.OrdinalIgnoreCase) || host.Equals("localhost:" + p, StringComparison.OrdinalIgnoreCase)) return true;
        if (!(sec.LanEnabled && !string.IsNullOrEmpty(sec.PasswordHash))) return false;   // final review M16: an empty hash is not set
        var suffix = ":" + sec.LanPort.ToString(CultureInfo.InvariantCulture);
        if (!host.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var name = host[..^suffix.Length];
        if (name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return true;
        return name.Count(c => c == '.') == 3 && IPAddress.TryParse(name, out var addr) && addr.AddressFamily == AddressFamily.InterNetwork;
    }

    static async Task Fail(HttpContext ctx, int status, string error, string message)
    {
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(new { error, message });
    }
}
