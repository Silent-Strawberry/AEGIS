using BotMercati.Engine;

namespace BotMercati.Tests.Engine;

public class EngineOptionsTests
{
    [Fact] public void Parse_DefaultsFlagsAndForbiddenPorts()
    {
        Assert.Equal(new EngineOptions(false, false, 8790, null), EngineOptions.Parse([]));
        Assert.Equal(new EngineOptions(true, false, 8795, null), EngineOptions.Parse(["--headless", "--port", "8795"]));
        Assert.True(EngineOptions.Parse(["--selftest"]).SelfTest);
        foreach (var port in new[] { "8765", "8779", "47420", "80", "abc" })
            Assert.Throws<ArgumentException>(() => EngineOptions.Parse(["--port", port]));
        Assert.Throws<ArgumentException>(() => EngineOptions.Parse(["--live"]));
    }
    [Fact] public void Home_ResolutionOrder_EnvThenMarkerNextToApp_ThenLocalAppData()
    {
        const string local = @"C:\Users\SHC\AppData\Local";
        const string fallback = @"C:\Users\SHC\AppData\Local\BotMercati";
        Func<string, bool> marker = f => f == @"C:\Users\SHC\Desktop\BotMercati\BotMercati.home";
        Assert.Equal(@"D:\bm", AppPaths.ResolveHome(@"D:\bm", local, @"C:\Users\SHC\Desktop\BotMercati\app\", marker));
        Assert.Equal(@"C:\Users\SHC\Desktop\BotMercati", AppPaths.ResolveHome(null, local, @"C:\Users\SHC\Desktop\BotMercati\app\", marker));
        Assert.Equal(@"C:\Users\SHC\Desktop\BotMercati", AppPaths.ResolveHome(null, local, @"C:\Users\SHC\Desktop\BotMercati\APP", marker));
        Assert.Equal(fallback, AppPaths.ResolveHome(null, local, @"C:\Other\app", marker));
        Assert.Equal(fallback, AppPaths.ResolveHome(null, local, @"C:\Users\SHC\Desktop\BotMercati\bin", marker));
    }
    [Fact] public void Paths_HonourBotMercatiHome()
    {
        const string local = @"C:\Users\SHC\AppData\Local";
        Assert.Equal(@"D:\bm", AppPaths.ResolveHome(@"D:\bm", local));
        Assert.Equal(@"C:\Users\SHC\AppData\Local\BotMercati", AppPaths.ResolveHome("  ", local));
        var p = new EnginePaths(@"D:\bm");
        Assert.Equal((@"D:\bm\data\config.json", @"D:\bm\data\secrets.bin", @"D:\bm\data\botmercati.db"), (p.ConfigFile, p.SecretsFile, p.Database));
        Assert.Equal((@"D:\bm\data\backups", @"D:\bm\data\logs", @"D:\bm\webview2"), (p.Backups, p.Logs, p.WebView2));
    }
    // Task 29: a console created only for the task-started engine is released; a terminal's shared console is not.
    [Fact] public void HeadlessConsole_DetachesOnlyAnOwnConsole()
    {
        Assert.True(HeadlessConsole.ShouldDetach(1));
        Assert.False(HeadlessConsole.ShouldDetach(0));   // no console (started by the desktop app with CreateNoWindow)
        Assert.False(HeadlessConsole.ShouldDetach(2));   // shared with the PowerShell that started it
    }
}
