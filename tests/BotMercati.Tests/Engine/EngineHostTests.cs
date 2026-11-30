using Microsoft.Extensions.DependencyInjection;
using BotMercati.Engine;
using Microsoft.Extensions.Logging;

namespace BotMercati.Tests.Engine;

public class EngineHostTests
{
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
