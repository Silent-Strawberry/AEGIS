using System.Globalization;

namespace BotMercati.Desktop;

/// <summary>The desktop's folders, by the engine's rule (<c>AppPaths</c>): <c>BOTMERCATI_HOME</c> or <c>%LOCALAPPDATA%\BotMercati</c>.</summary>
public static class DesktopPaths
{
    public static string ResolveHome(string? botMercatiHome, string localAppData) =>
        string.IsNullOrWhiteSpace(botMercatiHome)
            ? Path.Combine(localAppData, "BotMercati")
            : botMercatiHome.Trim();

    /// <summary>Same rule as the engine: BOTMERCATI_HOME; else the parent of the exe folder when it is named "app" and holds BotMercati.home; else %LOCALAPPDATA%\BotMercati.</summary>
    public static string ResolveHome(string? botMercatiHome, string localAppData, string baseDirectory, Func<string, bool> fileExists)
    {
        if (!string.IsNullOrWhiteSpace(botMercatiHome)) return botMercatiHome.Trim();
        var app = Path.TrimEndingDirectorySeparator(baseDirectory ?? "");
        if (string.Equals(Path.GetFileName(app), "app", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(app) is { Length: > 0 } parent
            && fileExists(Path.Combine(parent, "BotMercati.home")))
            return parent;
        return ResolveHome(null, localAppData);
    }

    /// <summary>Read on every access, like the engine's <c>AppPaths.Home</c>.</summary>
    public static string Home => ResolveHome(
        Environment.GetEnvironmentVariable("BOTMERCATI_HOME"),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppContext.BaseDirectory, File.Exists);

    /// <summary>WebView2 user data folder (never the default next to the exe).</summary>
    public static string WebView2 => Path.Combine(Home, "webview2");

    public static string Logs => Path.Combine(Home, "data", "logs");

    /// <summary><c>BOTMERCATI_ENGINE_EXE</c> when set (dev layout only), else the engine next to the desktop exe.</summary>
    public static string EngineExe
    {
        get
        {
            var dev = Environment.GetEnvironmentVariable("BOTMERCATI_ENGINE_EXE");
            return string.IsNullOrWhiteSpace(dev) ? Path.Combine(AppContext.BaseDirectory, "BotMercati.Engine.exe") : dev.Trim();
        }
    }
}

/// <summary>
/// One line per event in <c>Logs\desktop-yyyyMMdd.log</c> (UTC). Never throws for IO; nothing logs the session token.
/// Ruling P18: the first write to a day's file in this process keeps only the newest 10 <c>desktop-*.log</c> (ordinal name order).
/// </summary>
public static class DesktopLog
{
    static readonly object Gate = new();
    static string? _prunedFor;

    public static void Write(string line) => Write(line, DesktopPaths.Logs, DateTimeOffset.UtcNow);

    internal static void Write(string line, string logs, DateTimeOffset now)
    {
        var utc = now.UtcDateTime;
        var file = Path.Combine(logs, "desktop-" + utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
        var text = utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) + " " + line + Environment.NewLine;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(logs);
                File.AppendAllText(file, text);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            if (string.Equals(_prunedFor, file, StringComparison.OrdinalIgnoreCase)) return;
            _prunedFor = file;
            Prune(logs);
        }
    }

    const int Keep = 10;

    static void Prune(string logs)
    {
        try
        {
            var old = Directory.GetFiles(logs, "desktop-*.log")
                .Where(f => Path.GetFileName(f) is var n && n.StartsWith("desktop-", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
                .Skip(Keep)
                .ToList();
            foreach (var f in old)
            {
                try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
