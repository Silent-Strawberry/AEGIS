using System.Net;
using BotMercati.Engine;
using BotMercati.Engine.Config;
using BotMercati.Engine.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BotMercati.Tests.Engine;

public sealed class EngineTestHost : IAsyncDisposable
{
    public const string SameOrigin = "same";
    readonly TempDir _dir;

    public WebApplication App { get; }
    public HttpClient Client { get; }
    public string Token { get; }
    public string Home { get; }

    EngineTestHost(TempDir dir, WebApplication app)
    {
        _dir = dir; App = app; Home = dir.Path;
        Client = app.GetTestClient();
        Token = app.Services.GetRequiredService<SessionToken>().Value;
    }

    public static async Task<EngineTestHost> StartAsync(Action<AppConfig>? config = null, Action<WebApplicationBuilder>? builder = null, Action<WebApplication>? app = null)
    {
        var dir = new TempDir();
        WebApplication? wa = null;
        try
        {
            var store = new ConfigStore(new EnginePaths(dir.Path).ConfigFile);
            var cfg = store.Load();
            config?.Invoke(cfg);
            store.Save(cfg);
            wa = EngineHost.Build(new EngineOptions(Headless: true, Port: 8790, Home: dir.Path), b =>
            {
                b.WebHost.UseTestServer();
                b.Services.AddSingleton<IStartupFilter, TestRemoteIpFilter>();
                builder?.Invoke(b);
            });
            app?.Invoke(wa);
            await wa.StartAsync();
            return new EngineTestHost(dir, wa);
        }
        catch
        {
            if (wa is not null) { try { await wa.DisposeAsync(); } catch { } }
            dir.Dispose();
            throw;
        }
    }

    public HttpRequestMessage Req(HttpMethod method, string path, bool withToken = true, string host = "127.0.0.1:8790", string? remoteIp = null, string? origin = SameOrigin)
    {
        var r = new HttpRequestMessage(method, $"http://{host}{path}");
        if (withToken) r.Headers.Add("X-BM-Token", Token);
        if (remoteIp is not null) r.Headers.Add("X-Test-Remote-Ip", remoteIp);
        var mutating = method == HttpMethod.Post || method == HttpMethod.Put || method == HttpMethod.Patch || method == HttpMethod.Delete;
        if (origin == SameOrigin) { if (mutating) r.Headers.Add("Origin", $"http://{host}"); }
        else if (origin is not null) r.Headers.Add("Origin", origin);
        return r;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        try { await App.StopAsync(); } catch { }
        await App.DisposeAsync();
        _dir.Dispose();
    }

    sealed class TestRemoteIpFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (ctx, nxt) =>
            {
                var h = ctx.Request.Headers["X-Test-Remote-Ip"].FirstOrDefault();
                ctx.Connection.RemoteIpAddress = h is null ? IPAddress.Loopback : IPAddress.Parse(h);
                await nxt();
            });
            next(app);
        };
    }
}
