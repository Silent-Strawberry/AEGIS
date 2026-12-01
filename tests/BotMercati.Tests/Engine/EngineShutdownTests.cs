using System.Net;
using System.Net.Http.Json;
using BotMercati.Engine.Config;
using BotMercati.Engine.Data;
using Microsoft.Extensions.DependencyInjection;

namespace BotMercati.Tests.Engine;

public class EngineShutdownTests
{
    [Fact] public async Task Shutdown_FromLoopbackWithToken_StopsHostGracefully()
    {
        await using var h = await EngineTestHost.StartAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await h.Client.SendAsync(h.Req(HttpMethod.Post, "/api/engine/shutdown"))).StatusCode);
        Assert.True(h.App.Lifetime.ApplicationStopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.Contains(h.App.Services.GetRequiredService<Repositories>().Journal.Query(kind: "manual"),
            e => e.Message == "Arresto del motore richiesto dall'app desktop");
    }
    [Fact] public async Task Shutdown_RequiresTokenOriginAndLoopback()
    {
        await using var h = await EngineTestHost.StartAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.SendAsync(h.Req(HttpMethod.Post, "/api/engine/shutdown", withToken: false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.SendAsync(h.Req(HttpMethod.Post, "/api/engine/shutdown", origin: null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.SendAsync(h.Req(HttpMethod.Post, "/api/engine/shutdown", remoteIp: "192.168.1.50"))).StatusCode);
        await Task.Delay(500);
        Assert.False(h.App.Lifetime.ApplicationStopping.IsCancellationRequested);
    }

    // Extra (defence in depth): a valid LAN session passes the middleware, the route itself still refuses it.
    [Fact] public async Task Shutdown_LanSession_Refused403LoopbackOnly()
    {
        const string LanHost = "192.168.1.10:8791", Phone = "192.168.1.50";
        await using var h = await EngineTestHost.StartAsync(c => { c.Security.LanEnabled = true; c.Security.PasswordHash = PasswordHasher.Hash("Giusta-123"); });
        var login = h.Req(HttpMethod.Post, "/api/login", withToken: false, host: LanHost, remoteIp: Phone);
        login.Content = JsonContent.Create(new { password = "Giusta-123" });
        var cookie = (await h.Client.SendAsync(login)).Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var req = h.Req(HttpMethod.Post, "/api/engine/shutdown", withToken: false, host: LanHost, remoteIp: Phone);
        req.Headers.Add("Cookie", cookie);
        var res = await h.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Contains("\"error\":\"loopback_only\"", await res.Content.ReadAsStringAsync());
        await Task.Delay(500);
        Assert.False(h.App.Lifetime.ApplicationStopping.IsCancellationRequested);
        Assert.DoesNotContain(h.App.Services.GetRequiredService<Repositories>().Journal.Query(kind: "manual"),
            e => e.Message == "Arresto del motore richiesto dall'app desktop");
    }
}
