using System.Net;
using System.Net.Http.Json;
using BotMercati.Engine;
using BotMercati.Engine.Config;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace BotMercati.Tests.Engine;

public class SecurityMiddlewareTests
{
    const string Csp = "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'";
    const string LanHost = "192.168.1.10:8791", Phone = "192.168.1.50";
    static Task<EngineTestHost> Start(Action<AppConfig>? cfg = null) => EngineTestHost.StartAsync(cfg, app: a =>
    {
        a.MapGet("/api/test/echo", () => Results.Ok(new { ok = true }));
        a.MapPost("/api/test/echo", () => Results.Ok(new { ok = true }));
    });
    static void Lan(AppConfig c) { c.Security.LanEnabled = true; c.Security.PasswordHash = PasswordHasher.Hash("Giusta-123"); }
    static async Task<HttpStatusCode> Status(EngineTestHost h, HttpRequestMessage r)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));                     // /api/stream never ends
        using var res = await h.Client.SendAsync(r, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        return res.StatusCode;
    }

    [Fact] public async Task Index_InjectsTokenMeta_AndSecurityHeaders()
    {
        await using var h = await Start();
        Assert.Matches("^[0-9a-f]{64}$", h.Token);
        foreach (var path in new[] { "/", "/index.html" })
        {
            var r = await h.Client.SendAsync(h.Req(HttpMethod.Get, path, withToken: false));
            Assert.Contains($"<meta name=\"bm-token\" content=\"{h.Token}\">", await r.Content.ReadAsStringAsync());
            Assert.Equal(Csp, r.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        }
    }
    [Fact] public async Task Api_RequiresToken_HostAndOrigin()
    {
        await using var h = await Start();
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(h, h.Req(HttpMethod.Get, "/api/test/echo", withToken: false)));
        Assert.Equal(HttpStatusCode.OK, await Status(h, h.Req(HttpMethod.Get, "/api/test/echo")));
        Assert.Equal(HttpStatusCode.OK, await Status(h, h.Req(HttpMethod.Get, "/api/test/echo", host: "localhost:8790")));
        var wrong = h.Req(HttpMethod.Get, "/api/test/echo", withToken: false); wrong.Headers.Add("X-BM-Token", new string('0', 64));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(h, wrong));
        Assert.Contains("\"ok\":true", await (await h.Client.SendAsync(h.Req(HttpMethod.Get, "/api/health", withToken: false))).Content.ReadAsStringAsync());
        Assert.NotEqual(HttpStatusCode.Unauthorized, await Status(h, h.Req(HttpMethod.Get, $"/api/stream?token={h.Token}", withToken: false)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(h, h.Req(HttpMethod.Get, $"/api/test/echo?token={h.Token}", withToken: false)));
        foreach (var path in new[] { "/", "/api/health", "/api/test/echo" })
            Assert.Equal(HttpStatusCode.Forbidden, await Status(h, h.Req(HttpMethod.Get, path, host: "evil.example:8790")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(h, h.Req(HttpMethod.Get, "/api/health", host: LanHost, remoteIp: Phone)));   // LAN off
        Assert.Equal(HttpStatusCode.Forbidden, await Status(h, h.Req(HttpMethod.Post, "/api/test/echo", origin: "http://evil.example")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(h, h.Req(HttpMethod.Post, "/api/test/echo", origin: null)));
        Assert.Equal(HttpStatusCode.OK, await Status(h, h.Req(HttpMethod.Post, "/api/test/echo")));
    }
    [Fact] public async Task Lan_CookieLogin_TokenNeverServedToLan()
    {
        await using var h = await Start(Lan);
        var index = await (await h.Client.SendAsync(h.Req(HttpMethod.Get, "/", withToken: false, host: LanHost, remoteIp: Phone))).Content.ReadAsStringAsync();
        Assert.Contains("<meta name=\"bm-token\" content=\"\">", index); Assert.DoesNotContain(h.Token, index);
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(h, h.Req(HttpMethod.Get, "/api/test/echo", host: LanHost, remoteIp: Phone)));   // token alone is not enough from LAN
        var login = h.Req(HttpMethod.Post, "/api/login", withToken: false, host: LanHost, remoteIp: Phone);
        login.Content = JsonContent.Create(new { password = "Giusta-123" });
        var res = await h.Client.SendAsync(login);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var cookie = res.Headers.GetValues("Set-Cookie").Single();
        foreach (var part in new[] { "bm_session=", "httponly", "samesite=strict", "path=/" }) Assert.Contains(part, cookie.ToLowerInvariant());
        var api = h.Req(HttpMethod.Get, "/api/test/echo", withToken: false, host: LanHost, remoteIp: Phone);
        api.Headers.Add("Cookie", cookie.Split(';')[0]);
        Assert.Equal(HttpStatusCode.OK, await Status(h, api));
        HttpRequestMessage Wrong() { var r = h.Req(HttpMethod.Post, "/api/login", withToken: false, host: LanHost, remoteIp: "192.168.1.60"); r.Content = JsonContent.Create(new { password = "no" }); return r; }
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, await Status(h, Wrong()));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Status(h, Wrong()));
    }
    [Fact] public void ListenEndpoints_LanOnlyWithPassword()
    {
        string[] Eps(SecuritySettings s) => EngineHost.ListenEndpoints(new EngineOptions(), s).Select(e => e.ToString()).ToArray();
        Assert.Equal(new[] { "127.0.0.1:8790" }, Eps(new SecuritySettings()));
        Assert.Equal(new[] { "127.0.0.1:8790" }, Eps(new SecuritySettings { LanEnabled = true }));
        Assert.Equal(new[] { "127.0.0.1:8790", "0.0.0.0:8791" }, Eps(new SecuritySettings { LanEnabled = true, PasswordHash = "pbkdf2$1" }));
    }
}
