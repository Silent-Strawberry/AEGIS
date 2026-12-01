namespace BotMercati.Tests.Desktop;

public class DeliveryFilesTests
{
    static string Read(string name) => File.ReadAllText(RepoFiles.Path(name));
    [Fact] public void Install_RegistersTaskExactlyAsSpecified()
    {
        var s = Read("install.ps1");
        foreach (var needle in new[] { "'BotMercati Engine'", "-AtStartup", "--headless", "-RunLevel Limited", "-RestartCount 999", "-RestartInterval (New-TimeSpan -Minutes 1)",
                 "-ExecutionTimeLimit ([TimeSpan]::Zero)", "-MultipleInstances IgnoreNew", "-StartWhenAvailable", "-AllowStartIfOnBatteries", "-DontStopIfGoingOnBatteries",
                 "Get-Credential", @"CurrentVersion\Run", "-Name 'BotMercati'", "--tray", "SupportsShouldProcess", "Scrivi SI" })
            Assert.Contains(needle, s);
        Assert.DoesNotContain("Highest", s);
    }
    [Fact] public void Uninstall_KeepsDataUnlessAsked()
    {
        var s = Read("uninstall.ps1");
        foreach (var needle in new[] { "[switch]$RemoveData", "Unregister-ScheduledTask", "'BotMercati Engine'", "CANCELLA", "SupportsShouldProcess" }) Assert.Contains(needle, s);
    }
    [Fact] public void Delivery_NeverUsesKairaResources()
    {
        foreach (var f in new[] { "build.ps1", "install.ps1", "uninstall.ps1", "make_icon.ps1", "README.md" })
            Assert.DoesNotMatch(@"\b(8765|8766|8769|8770|8779|47420)\b|KAIRA\.Desktop\.Singleton|LOCALAPPDATA%?\\KAIRA", Read(f));
        foreach (var f in new[] { "build.ps1", "install.ps1", "uninstall.ps1", "make_icon.ps1", System.IO.Path.Combine("tests", "ui", "run-ui-checks.ps1") })
        {
            var b = File.ReadAllBytes(RepoFiles.Path(f));
            Assert.True(b.All(x => x < 0x80) || (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF), f + ": non-ASCII senza BOM UTF-8");
        }
    }
    [Fact] public void Readme_HasSectionsAndDisclaimers()
    {
        var r = Read("README.md");
        foreach (var h in new[] { "## Che cos'è", "## Installazione", "## Primo avvio", "## Password dell'app", "## Collegare l'exchange", "## Telegram",
                 "## Simulazione e modalità REALE", "## Pulsante STOP", "## Dove sono i dati", "## Backup", "## Aggiornamento", "## Disinstallazione",
                 "## Antivirus ESET", "## Windows Update", "## Accesso da rete (facoltativo)", "## Avvertenze" })
            Assert.Contains(h, r);
        foreach (var p in new[] { "non è consulenza", "Stima, da verificare con un commercialista.", "7 giorni", "ATTIVA", "prelievo", "registro ESMA", "-ExecutionPolicy Bypass" })
            Assert.Contains(p, r);
    }
}
