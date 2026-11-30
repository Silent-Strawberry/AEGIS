using BotMercati.Engine.Logging;
using Microsoft.Extensions.Logging;

namespace BotMercati.Tests.Engine;

public class ScrubbingLoggerTests
{
    [Fact] public void Scrub_SecretValuesQueryParamsTelegramUrlsAndJson()
    {
        Assert.Equal("chiave *** usata", LogScrubber.Scrub("chiave k3yV4lue-XYZ usata", ["k3yV4lue-XYZ"]));
        Assert.Equal("GET /x?apiKey=***&secret=***&symbol=BTC", LogScrubber.Scrub("GET /x?apiKey=abc123&secret=def&symbol=BTC", []));
        Assert.Equal("/api/stream?token=***", LogScrubber.Scrub("/api/stream?token=0123abcd", []));
        Assert.Equal("POST https://api.telegram.org/bot***/sendMessage", LogScrubber.Scrub("POST https://api.telegram.org/bot123456:AAF-x_y/sendMessage", []));
        Assert.Equal("{\"apiKey\":\"***\",\"n\":1}", LogScrubber.Scrub("{\"apiKey\":\"zzz\",\"n\":1}", []));
    }
    [Fact] public void LogLineContainingSecret_IsScrubbedInFile()
    {
        using var dir = new TempDir();
        const string secret = "S3cr3t-Value-99";
        using (var provider = new ScrubbingLoggerProvider(dir.Path, () => [secret]))
        {
            var log = provider.CreateLogger("Test");
            log.LogInformation("token {Token} caricato", secret);
            log.LogError(new InvalidOperationException("chiave " + secret + " rifiutata"), "errore exchange");
        }
        var text = string.Concat(Directory.GetFiles(dir.Path, "engine-*.log").Select(File.ReadAllText));
        Assert.Contains("token *** caricato", text);
        Assert.Contains("chiave *** rifiutata", text);
        Assert.DoesNotContain(secret, text);
    }
    [Fact] public void SecretsUnavailable_FailsClosed()
    {
        using var dir = new TempDir();
        using (var provider = new ScrubbingLoggerProvider(dir.Path, () => throw new InvalidOperationException("boom")))
            provider.CreateLogger("Test").LogInformation("chiave Un-Segreto-123 in chiaro");
        var text = string.Concat(Directory.GetFiles(dir.Path, "engine-*.log").Select(File.ReadAllText));
        Assert.Contains("*** (messaggio omesso: segreti non disponibili)", text);
        Assert.DoesNotContain("Un-Segreto-123", text);
    }
    [Fact] public void Rotation_PrunesOnlyEngineLogs_Newest_MaxFiles()   // ruling P18
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("desktop-20240101.log"), "keep");
        File.WriteAllText(dir.File("engine-notes.log"), "keep");
        for (var d = 1; d <= 5; d++) File.WriteAllText(dir.File($"engine-2024010{d}.log"), "x");
        File.WriteAllText(dir.File("engine-20240105-2.log"), "x");
        using (new ScrubbingLoggerProvider(dir.Path, () => [], maxFiles: 3)) { }
        var left = Directory.GetFiles(dir.Path, "engine-2024*.log").Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "engine-20240104.log", "engine-20240105-2.log", "engine-20240105.log" }, left);
        Assert.DoesNotContain("engine-20240101.log", left);
        Assert.Contains("engine-20240105-2.log", left);
        Assert.True(File.Exists(dir.File("desktop-20240101.log")));
        Assert.True(File.Exists(dir.File("engine-notes.log")));
    }
    [Fact] public void SizeRoll_CreatesNumberedFile()
    {
        using var dir = new TempDir();
        using (var provider = new ScrubbingLoggerProvider(dir.Path, () => [], maxFileBytes: 200))
        {
            var log = provider.CreateLogger("Test");
            for (var i = 0; i < 6; i++) log.LogWarning("riga numero {N} con testo abbastanza lungo", i);
        }
        Assert.True(Directory.GetFiles(dir.Path, "engine-*-1.log").Length >= 1);
    }
}
