namespace BotMercati.Engine;

public sealed record EnginePaths(string Home)
{
    public string Data => Path.Combine(Home, "data");
    public string ConfigFile => Path.Combine(Data, "config.json");
    public string SecretsFile => Path.Combine(Data, "secrets.bin");
    public string Database => Path.Combine(Data, "botmercati.db");
    public string Backups => Path.Combine(Data, "backups");
    public string Logs => Path.Combine(Data, "logs");
    public string App => Path.Combine(Home, "app");
    public string WebView2 => Path.Combine(Home, "webview2");

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Backups);
        Directory.CreateDirectory(Logs);
    }
}

public static class AppPaths
{
    public static string ResolveHome(string? botMercatiHome, string localAppData) =>
        string.IsNullOrWhiteSpace(botMercatiHome)
            ? Path.Combine(localAppData, "BotMercati")
            : botMercatiHome.Trim();

    // Read on every access so tests can point BOTMERCATI_HOME at a temp dir.
    public static string Home => ResolveHome(
        Environment.GetEnvironmentVariable("BOTMERCATI_HOME"),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    public static EnginePaths Current => new(Home);
    public static string Data => Current.Data;
    public static string ConfigFile => Current.ConfigFile;
    public static string SecretsFile => Current.SecretsFile;
    public static string Database => Current.Database;
    public static string Backups => Current.Backups;
    public static string Logs => Current.Logs;
}
