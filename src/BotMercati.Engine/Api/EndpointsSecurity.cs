using System.Net;
using BotMercati.Engine.Config;
using BotMercati.Engine.Security;

namespace BotMercati.Engine.Api;

public static class EndpointsSecurity
{
    sealed record LoginRequest(string? Password);

    public static void MapSecurityEndpoints(this WebApplication app)
    {
        var webRoot = app.Environment.WebRootPath;
        var token = app.Services.GetRequiredService<SessionToken>();
        var lan = app.Services.GetRequiredService<LanAuth>();
        var config = app.Services.GetRequiredService<ConfigStore>();

        async Task Index(HttpContext ctx)
        {
            var html = await File.ReadAllTextAsync(Path.Combine(webRoot, "index.html"));
            var ip = ctx.Connection.RemoteIpAddress;
            var value = ip is not null && IPAddress.IsLoopback(ip) && SecurityMiddleware.LocalIsLoopback(ctx) ? token.Value : "";   // final review M18
            var i = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
            if (i >= 0) html = html.Insert(i + "<head>".Length, $"<meta name=\"bm-token\" content=\"{value}\">");
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.WriteAsync(html);
        }
        app.MapGet("/", Index);
        app.MapGet("/index.html", Index);

        app.MapGet("/api/health", () => Results.Ok(new { ok = true, version = EngineHost.Version }));

        app.MapPost("/api/login", (HttpContext ctx, LoginRequest? body) =>
        {
            var sec = config.Current.Security;
            if (!sec.LanEnabled) return Results.Json(new { error = "lan_disabled", message = "Accesso da rete disattivato." }, statusCode: 404);
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var r = lan.TryLogin(ip, body?.Password ?? "", sec.PasswordHash);
            if (!r.Ok)
            {
                return r.Error switch
                {
                    "password_not_set" => Results.Json(new { error = "password_not_set", message = "Imposta prima una password dell'app." }, statusCode: 409),
                    "rate_limited" => Results.Json(new { error = "rate_limited", message = "Troppi tentativi: riprova tra 10 minuti." }, statusCode: 429),
                    _ => Results.Json(new { error = "wrong_password", message = "Password errata." }, statusCode: 401),
                };
            }
            ctx.Response.Cookies.Append(SecurityMiddleware.CookieName, r.SessionId!, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromHours(12), Secure = false, IsEssential = true,
            });
            return Results.Ok(new { ok = true });
        });
    }
}
