using System.Text.RegularExpressions;

namespace BotMercati.Tests.Desktop;

public class DeliveryFilesTests
{
    static string Read(string name) => File.ReadAllText(RepoFiles.Path(name));

    /// <summary>The script without its comment lines.</summary>
    static string Code(string script) => string.Join("\n", script.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));

    /// <summary>Body ranges of the <c>if ($PSCmdlet.ShouldProcess(...)) { ... }</c> blocks (plain brace matching: the scripts keep braces balanced).</summary>
    static List<(int Start, int End)> ShouldProcessBlocks(string code)
    {
        var blocks = new List<(int, int)>();
        foreach (Match m in Regex.Matches(code, @"ShouldProcess\("))
        {
            var open = code.IndexOf('{', m.Index);
            for (int i = open, depth = 0; i < code.Length; i++)
            {
                if (code[i] == '{') depth++;
                else if (code[i] == '}' && --depth == 0) { blocks.Add((open, i)); break; }
            }
        }
        return blocks;
    }

    [Fact] public void WhatIf_SevenActionsEach_StopAndHealthPollOnlyInsideShouldProcess()
    {
        // Ruling P70: one ShouldProcess call per -WhatIf line; uninstall's -RemoveData data folder is the only extra one.
        // Root change (user request 2026-12-01): install has 7 + marker + data/webview2 move (one call in a loop) + old app + old marker + old folder = 12; uninstall 7 + marker = 8.
        foreach (var (name, expected) in new[] { ("install.ps1", 12), ("uninstall.ps1", 8) })
        {
            var code = Code(Read(name));
            Assert.Equal(expected, Regex.Matches(code, @"ShouldProcess\((?!\$Data\b)").Count);
            var blocks = ShouldProcessBlocks(code);
            var calls = Regex.Matches(code, @"(?<!function )\bStop-BotMercati\b");
            Assert.NotEmpty(calls);
            foreach (Match m in calls) Assert.Contains(blocks, b => b.Start < m.Index && m.Index < b.End);
        }
        Assert.Single(Regex.Matches(Code(Read("uninstall.ps1")), @"ShouldProcess\(\$Data\b"));

        var install = Code(Read("install.ps1"));
        var polls = Regex.Matches(install, "/api/health");
        Assert.NotEmpty(polls);
        foreach (Match m in polls)
        {
            var (start, end) = Assert.Single(ShouldProcessBlocks(install), b => b.Start < m.Index && m.Index < b.End);
            Assert.Contains("Start-ScheduledTask", install[start..end]);
        }
    }
    [Fact] public void Install_RegistersTaskExactlyAsSpecified()
    {
        var s = Read("install.ps1");
        foreach (var needle in new[] { "'BotMercati Engine'", "-AtStartup", "--headless", "-RunLevel Limited", "-RestartCount 999", "-RestartInterval (New-TimeSpan -Minutes 1)",
                 "-ExecutionTimeLimit ([TimeSpan]::Zero)", "-MultipleInstances IgnoreNew", "-StartWhenAvailable", "-AllowStartIfOnBatteries", "-DontStopIfGoingOnBatteries",
                 "Get-Credential", @"CurrentVersion\Run", "-Name 'BotMercati'", "--tray", "SupportsShouldProcess", "Scrivi SI" })
            Assert.Contains(needle, s);
        Assert.DoesNotContain("Highest", s);
    }
    [Fact] public void FailedUpgrade_TaskStateAndEngineAreRestored()                                         // final review F29
    {
        foreach (var name in new[] { "install.ps1", "uninstall.ps1" })
        {
            var code = Code(Read(name));
            var disable = code.IndexOf("Disable-ScheduledTask", StringComparison.Ordinal);
            var flag = code.IndexOf("$script:oldTaskDisabled = $true", StringComparison.Ordinal);
            Assert.True(disable > 0 && flag > disable && flag < code.IndexOf("Invoke-WebRequest", StringComparison.Ordinal), name);   // set at once, before the 20 s wait
        }
        var install = Code(Read("install.ps1"));
        var started = install.IndexOf("$copyStarted = $true", StringComparison.Ordinal);
        var robocopy = install.IndexOf("robocopy $Source", StringComparison.Ordinal);
        var done = install.IndexOf("$copyDone = $true", StringComparison.Ordinal);
        Assert.True(started > 0 && started < robocopy && robocopy < done);
        var fin = install.IndexOf("} finally {", StringComparison.Ordinal);
        Assert.True(fin > done);
        var end = install.IndexOf("ShouldProcess(\"$RunKey", fin, StringComparison.Ordinal);
        var tail = install.Substring(fin, (end > 0 ? end : install.Length) - fin);
        Assert.Contains("$copyStarted -and -not $copyDone", tail);
        Assert.Contains("Copia non completata: l'avvio automatico resta disattivato per non avviare un programma copiato a metà.", tail);
        Assert.True(tail.IndexOf("Enable-ScheduledTask", StringComparison.Ordinal) < tail.IndexOf("Start-ScheduledTask", StringComparison.Ordinal));
        Assert.Contains("Il motore precedente è stato riavviato; riapri Bot Mercati.", tail);
    }
    [Fact] public void Uninstall_KeepsDataUnlessAsked()
    {
        var s = Read("uninstall.ps1");
        foreach (var needle in new[] { "[switch]$RemoveData", "Unregister-ScheduledTask", "'BotMercati Engine'", "CANCELLA", "SupportsShouldProcess" }) Assert.Contains(needle, s);
    }
    [Fact] public void Scripts_FinalReviewPins()                                                             // final review M28, M30, M31
    {
        var install = Read("install.ps1");
        foreach (var needle in new[] { "-RepetitionInterval (New-TimeSpan -Minutes 5)", "Delay = 'PT30S'", "-Priority 5", "(A;;GRGX;;;" }) Assert.Contains(needle, install);
        Assert.Contains("Se hai usato la modalità REALE: le posizioni aperte e gli stop di emergenza restano sull'exchange e nessuno li sorveglierà più", Read("uninstall.ps1"));
        foreach (var name in new[] { "install.ps1", "uninstall.ps1" })
        {
            var code = Code(Read(name)).Replace("\r", "");
            var named = Regex.Matches(code, @"-TaskName\s+('BotMercati Engine'|\$TaskName)(?<rest>[^\n]*)");
            Assert.NotEmpty(named);
            foreach (Match m in named) Assert.StartsWith(@" -TaskPath '\'", m.Groups["rest"].Value);   // the root folder, not a same-named task elsewhere
            var start = code.IndexOf("function Stop-BotMercati", StringComparison.Ordinal);
            var fn = code[start..code.IndexOf("\n}", start, StringComparison.Ordinal)];
            int desktop = fn.IndexOf("Stop-Process", StringComparison.Ordinal), disable = fn.IndexOf("Disable-ScheduledTask", StringComparison.Ordinal),
                shutdown = fn.IndexOf("/api/engine/shutdown", StringComparison.Ordinal);
            Assert.True(desktop > 0 && desktop < disable && disable < shutdown, name);           // app closed, autostart off, then the engine asked to stop
        }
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
