using Microsoft.Extensions.DependencyInjection;
using BotMercati.Engine;
using Microsoft.Extensions.Logging;

namespace BotMercati.Tests.Engine;

public class EngineHostTests
{
    [Fact] public async Task CorruptDatabase_LogLineWritten_DistinctExitCode()                         // final review M13
    {
        using var dir = new TempDir();
        var paths = new EnginePaths(dir.Path); paths.EnsureCreated();
        File.WriteAllText(paths.Database, "questo non è un database SQLite, solo testo per il test");
        File.WriteAllText(Path.Combine(paths.Backups, "botmercati-20261130.db"), "x");
        var code = await EngineMain.RunAsync(new EngineOptions(Headless: true, Port: 8797, Home: dir.Path),
            b => Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.UseTestServer(b.WebHost));   // never binds a port
        Assert.Equal(EngineMain.ExitDatabase, code);
        var log = Assert.Single(Directory.GetFiles(paths.Logs, "engine-*.log"));
        var text = File.ReadAllText(log);
        Assert.Contains("Database danneggiato", text);
        Assert.Contains("botmercati-20261130.db", text);
    }
    [Fact] public void EmptyPasswordHash_LanNotBound()                                                    // final review M16
    {
        var security = new BotMercati.Engine.Config.SecuritySettings { LanEnabled = true, PasswordHash = "" };
        Assert.Single(EngineHost.ListenEndpoints(new EngineOptions(Headless: true), security));
    }
    [Fact] public async Task DisposingHost_ReleasesLogFile_TempDirDeletes()
    {
        var home = Path.Combine(Path.GetTempPath(), "BotMercatiTests", Guid.NewGuid().ToString("N"));
        var app = EngineHost.Build(new EngineOptions(Headless: true, Port: 8796, Home: home));
        app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Test").LogInformation("riga di prova");
        await app.DisposeAsync();
        Directory.Delete(home, recursive: true);        // throws IOException if the log file is still open
        Assert.False(Directory.Exists(home));
    }
}
