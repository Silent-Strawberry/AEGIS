namespace BotMercati.Desktop;

public enum NavigationVerdict { Allow, OpenExternal, Block }

/// <summary>What the WebView2 window may load: only the engine's own origin; other web links go to the default browser.</summary>
public static class NavigationPolicy
{
    public static NavigationVerdict Classify(string? uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u)) return NavigationVerdict.Block;
        if (u.Scheme == Uri.UriSchemeHttp && u.Host == "127.0.0.1" && u.Port == 8790 && u.UserInfo.Length == 0) return NavigationVerdict.Allow;
        if (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) return NavigationVerdict.OpenExternal;
        return NavigationVerdict.Block;
    }
}
