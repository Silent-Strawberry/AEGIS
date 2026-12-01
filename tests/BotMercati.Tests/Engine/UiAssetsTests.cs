using System.Net;
using System.Text.RegularExpressions;

namespace BotMercati.Tests.Engine;

public class UiAssetsTests
{
    public static readonly string[] Modules = ["app.js", "api.js", "ui.js", "format.js", "icons.js", "charts.js", "views/pannello.js", "views/crypto.js",
        "views/azioni.js", "views/simulazioni.js", "views/stime.js", "views/diario.js", "views/impostazioni.js", "strategy.js"];
    static readonly string[] KairaColors = ["#050507", "#0b0b0f", "#121218", "#181822", "#1d1d2a", "#222230", "#2d2d40", "#f4f4f5", "#d4d4d8", "#a1a1aa",
        "#8b5cf6", "#a78bfa", "#6366f1", "#06b6d4", "#10b981", "#f59e0b", "#f43f5e", "#4f46e5", "#9333ea", "#22d3ee"];
    static string WebRoot => Path.Combine(AppContext.BaseDirectory, "wwwroot");

    [Fact] public async Task UiFiles_ServedWithTypeAndNoCache()
    {
        await using var h = await EngineTestHost.StartAsync();
        Task<HttpResponseMessage> Get(string p) => h.Client.SendAsync(h.Req(HttpMethod.Get, "/" + p, withToken: false));
        foreach (var m in Modules)
        {
            var r = await Get(m);
            Assert.True(r.StatusCode == HttpStatusCode.OK, m);
            Assert.Equal(("text/javascript", "utf-8"), (r.Content.Headers.ContentType!.MediaType, r.Content.Headers.ContentType.CharSet));
            Assert.True(r.Headers.CacheControl?.NoCache, m);
        }
        Assert.Equal("text/css", (await Get("app.css")).Content.Headers.ContentType!.MediaType);
        Assert.Equal("image/svg+xml", (await Get("logo.svg")).Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await Get("views/nope.js")).StatusCode);
    }
    [Fact] public async Task Index_TokenMeta_ModuleEntry_NoInlineCode()
    {
        await using var h = await EngineTestHost.StartAsync();
        var html = await (await h.Client.SendAsync(h.Req(HttpMethod.Get, "/", withToken: false))).Content.ReadAsStringAsync();
        Assert.Contains($"<meta name=\"bm-token\" content=\"{h.Token}\">", html);
        Assert.Single(Regex.Matches(html, "name=\"bm-token\""));
        Assert.Contains("<link rel=\"stylesheet\" href=\"app.css\">", html);
        Assert.Contains("<script type=\"module\" src=\"app.js\"></script>", html);
        Assert.Empty(Regex.Matches(html, "<script(?![^>]*\\ssrc=)"));
        Assert.DoesNotContain("<style", html); Assert.DoesNotContain("style=", html);
        Assert.Empty(Regex.Matches(html, "\\son[a-z]+\\s*="));
        foreach (var id in new[] { "rail", "nav", "topbar", "banners", "view", "live", "watermark", "log-panel", "toasts", "modal" })
            Assert.Contains($"id=\"{id}\"", html);
        Assert.DoesNotContain("id=\"stop-btn\"", html);   // user request 2026-12-01: the only STOP is the topbar "Stop bot"
    }
    [Fact] public void Sources_FollowCsp_AndUseKairaTokens()
    {
        foreach (var m in Modules) Assert.True(File.Exists(Path.Combine(WebRoot, m)), m);
        var externalLoad = new Regex("(?:\\bfrom\\s*|import\\(\\s*|fetch\\(\\s*|EventSource\\(\\s*)['\"`]https?:");
        foreach (var file in Directory.EnumerateFiles(WebRoot, "*.js", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(WebRoot, file).Replace('\\', '/'); var js = File.ReadAllText(file);
            foreach (var bad in new[] { "style=", "setAttribute('style'", "eval(", "new Function(", "document.write" })
                Assert.False(js.Contains(bad, StringComparison.Ordinal), $"{name}: {bad}");
            Assert.False(externalLoad.IsMatch(js), $"{name}: external load");
            if (name is not ("ui.js" or "icons.js"))
                foreach (var raw in new[] { "innerHTML", "outerHTML", "insertAdjacentHTML" }) Assert.False(js.Contains(raw, StringComparison.Ordinal), $"{name}: {raw}");
        }
        var css = File.ReadAllText(Path.Combine(WebRoot, "app.css"));
        foreach (var c in KairaColors) Assert.Contains(c, css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", css); Assert.DoesNotContain("url(http", css); Assert.Contains("prefers-reduced-motion", css);
    }
}
