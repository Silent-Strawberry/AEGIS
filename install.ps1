# Bot Mercati — installazione su questo PC (Task 28).
# Esegui da PowerShell amministratore, con lo stesso utente Windows che userà Bot Mercati:
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
# -WhatIf mostra cosa verrebbe fatto senza modificare nulla. Salvato come UTF-8 con BOM (ruling P61).
[CmdletBinding(SupportsShouldProcess)]
param([string]$Source)
$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 leaves $PSScriptRoot empty in param() defaults under -File: the default is set here.
if (-not $Source) { $Source = Join-Path $PSScriptRoot 'dist\BotMercati' }
$TaskName = 'BotMercati Engine'
$Root = Join-Path $env:LOCALAPPDATA 'BotMercati'
$App = Join-Path $Root 'app'
$RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

function Assert-AdminSameUser([string]$Script) {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not ([Security.Principal.WindowsPrincipal]$id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Apri PowerShell come amministratore e riesegui $Script."
    }
    # %LOCALAPPDATA% and HKCU must belong to the user signed in to this session, not to another administrator account.
    $session = (Get-Process -Id $PID).SessionId
    $owners = @(Get-CimInstance Win32_Process -Filter "Name='explorer.exe' AND SessionId=$session" |
        Invoke-CimMethod -MethodName GetOwner | Where-Object { $_.ReturnValue -eq 0 } | ForEach-Object { "$($_.Domain)\$($_.User)" })
    if ($owners -notcontains $id.Name) {
        throw "Esegui lo script come amministratore con lo stesso utente Windows che userà Bot Mercati."
    }
}

# Returns $true when it disabled the registered task (the caller may enable it again).
function Stop-BotMercati {
    Get-Process BotMercati.Desktop -ErrorAction SilentlyContinue | Stop-Process -Force
    # Disabled before the engine stops: the task's 5-minute repetition and restart-on-failure must not start it again mid-way.
    $disabled = $false
    $task = Get-ScheduledTask -TaskName 'BotMercati Engine' -TaskPath '\' -ErrorAction SilentlyContinue
    # $script:oldTaskDisabled is set at once (final review F29): a Ctrl+C or an error during the 20 s wait still re-enables it
    if ($task -and $task.State -ne 'Disabled') { $task | Disable-ScheduledTask | Out-Null; $disabled = $true; $script:oldTaskDisabled = $true }
    try {
        $html = (Invoke-WebRequest 'http://127.0.0.1:8790/' -UseBasicParsing -TimeoutSec 3).Content
        if ($html -match '<meta name="bm-token" content="([0-9a-f]{64})">') {
            Invoke-RestMethod 'http://127.0.0.1:8790/api/engine/shutdown' -Method Post -TimeoutSec 5 -Headers @{ 'X-BM-Token' = $Matches[1]; Origin = 'http://127.0.0.1:8790' } | Out-Null
            Wait-Process BotMercati.Engine -Timeout 20 -ErrorAction SilentlyContinue
        }
    } catch { }
    Stop-ScheduledTask -TaskName 'BotMercati Engine' -TaskPath '\' -ErrorAction SilentlyContinue | Out-Null
    Get-Process BotMercati.Engine -ErrorAction SilentlyContinue | Stop-Process -Force
    $disabled
}

function New-BotShortcut([string]$Path) {
    $s = (New-Object -ComObject WScript.Shell).CreateShortcut($Path)
    $s.TargetPath = Join-Path $App 'BotMercati.Desktop.exe'
    $s.WorkingDirectory = $App
    $s.IconLocation = "$App\BotMercati.Desktop.exe,0"
    $s.Description = 'Bot Mercati'
    $s.Save()
}

# 1. Administrator, same user as the desktop session (not under -WhatIf).
if (-not $WhatIfPreference) { Assert-AdminSameUser 'install.ps1' }

# 2. The package built by build.ps1.
foreach ($f in 'BotMercati.Engine.exe', 'BotMercati.Desktop.exe', 'wwwroot\index.html', 'version.txt') {
    if (-not (Test-Path -LiteralPath (Join-Path $Source $f) -PathType Leaf)) { throw "Esegui prima build.ps1." }
}
$Version = (Get-Content -LiteralPath (Join-Path $Source 'version.txt') -TotalCount 1).Trim()

# 3. Explicit consent (not under -WhatIf).
if (-not $WhatIfPreference) {
    Write-Host @"
Bot Mercati — installazione (versione $Version)
Questo script modifica il sistema di questo PC:
  1. copia il programma in $App
  2. crea il collegamento "Bot Mercati" sul Desktop e nel menu Start
  3. registra l'attività pianificata "BotMercati Engine": avvia il motore all'accensione del PC,
     anche senza accesso, con il tuo account Windows (chiede una volta la password di Windows, non il PIN;
     se l'account non ha password, lascia il campo vuoto: il motore partirà all'accesso a Windows)
  4. avvia l'app Bot Mercati quando accedi a Windows (valore "BotMercati" nella chiave Run)
  5. avvia subito il motore
Se è un aggiornamento, prima chiude l'app e ferma il motore: gli stop di emergenza già piazzati restano sull'exchange.
I dati in $Root\data non vengono toccati.
"@
    $answer = Read-Host "Scrivi SI per continuare"
    if ("$answer".Trim() -ne 'SI') {
        Write-Host "Installazione annullata: nessuna modifica."
        exit 1
    }
}

$oldTaskDisabled = $false
$registered = $false
$copyStarted = $false
$copyDone = $false
try {
    # 4. Upgrade: stop the desktop (its watchdog would restart the engine during the copy), disable the task, stop the engine.
    if ($PSCmdlet.ShouldProcess('Bot Mercati (app e motore)', 'Arresta')) { $oldTaskDisabled = Stop-BotMercati }

    # 5. Copy the program.
    if ($PSCmdlet.ShouldProcess($App, "Copia il programma da $Source")) {
        $copyStarted = $true
        robocopy $Source $App /MIR /R:3 /W:2 /NFL /NDL /NJH /NJS
        if ($LASTEXITCODE -ge 8) { throw "Copia non riuscita (robocopy $LASTEXITCODE)." }
        $copyDone = $true
    }

    # 6. Shortcuts on the Desktop and in the Start Menu.
    $lnkDesktop = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Bot Mercati.lnk'
    if ($PSCmdlet.ShouldProcess($lnkDesktop, 'Crea il collegamento')) { New-BotShortcut $lnkDesktop }
    $lnkPrograms = Join-Path ([Environment]::GetFolderPath('Programs')) 'Bot Mercati.lnk'
    if ($PSCmdlet.ShouldProcess($lnkPrograms, 'Crea il collegamento')) { New-BotShortcut $lnkPrograms }

    # 7. Scheduled task: the engine at boot, without logon, with the user's stored password (also unlocks DPAPI for secrets.bin).
    if ($PSCmdlet.ShouldProcess($TaskName, "Registra l'attività pianificata (all'accensione: $App\BotMercati.Engine.exe --headless)")) {
        $action = New-ScheduledTaskAction -Execute "$App\BotMercati.Engine.exe" -Argument '--headless' -WorkingDirectory $App
        $trigger = New-ScheduledTaskTrigger -AtStartup
        $trigger.Delay = 'PT30S'
        # Safety net: restart-on-failure may not fire after a crash; IgnoreNew makes repetitions no-ops while the engine runs.
        $trigger.Repetition = (New-ScheduledTaskTrigger -Once -At '2026-01-01T00:00' -RepetitionInterval (New-TimeSpan -Minutes 5)).Repetition
        # -Priority 5 = normal process priority (the task default 7 is below normal, with low I/O priority).
        $settings = New-ScheduledTaskSettingsSet -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero) `
            -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -Priority 5

        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $cred = $null
        $sid = $null
        $atLogon = $false
        for ($attempt = 1; $attempt -le 3 -and -not $registered; $attempt++) {
            $cred = Get-Credential -UserName "$env:USERDOMAIN\$env:USERNAME" -Message "Password di Windows (non il PIN) per avviare Bot Mercati all'accensione, anche senza accesso. Se il tuo account non ha password, lascia il campo vuoto e premi OK."
            if (-not $cred) { Write-Warning "Nessuna password inserita (tentativo $attempt di 3)."; continue }
            # The task must run as the user of this session (same %LOCALAPPDATA%, HKCU and DPAPI keys).
            try { $sid = ([Security.Principal.NTAccount]$cred.UserName).Translate([Security.Principal.SecurityIdentifier]) } catch { $sid = $null }
            if ($sid -ne $me) { Write-Warning "La password deve essere quella dell'utente che usa Bot Mercati. (tentativo $attempt di 3)"; continue }
            try {
                if ($cred.GetNetworkCredential().Password -eq '') {
                    # Account without a password: Windows refuses a stored blank password for a background logon.
                    # The engine then starts at this user's sign-in (automatic at boot on an account without a password).
                    $atLogon = $true
                    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $cred.UserName
                    $trigger.Delay = 'PT30S'
                    $trigger.Repetition = (New-ScheduledTaskTrigger -Once -At '2026-01-01T00:00' -RepetitionInterval (New-TimeSpan -Minutes 5)).Repetition
                    $principal = New-ScheduledTaskPrincipal -UserId $cred.UserName -LogonType Interactive -RunLevel Limited
                    Register-ScheduledTask -TaskName 'BotMercati Engine' -TaskPath '\' -Description 'Motore di Bot Mercati (24/7)' -Action $action -Trigger $trigger -Settings $settings `
                        -Principal $principal -Force | Out-Null
                } else {
                    Register-ScheduledTask -TaskName 'BotMercati Engine' -TaskPath '\' -Description 'Motore di Bot Mercati (24/7)' -Action $action -Trigger $trigger -Settings $settings `
                        -User $cred.UserName -Password $cred.GetNetworkCredential().Password -RunLevel Limited -Force | Out-Null
                }
                $registered = $true
            } catch {
                Write-Warning "Attività non registrata (tentativo $attempt di 3): $($_.Exception.Message)"
            }
        }
        if (-not $registered) { throw "Password non accettata: attività non registrata. Riesegui install.ps1." }
        if ($atLogon) { Write-Host "Account senza password: il motore partirà all'accesso a Windows (automatico all'accensione)." }

        # On Windows 10 an omitted repetition duration means "indefinitely"; clear it if Windows stored one.
        $task = Get-ScheduledTask -TaskName $TaskName -TaskPath '\'
        if ($task.Triggers[0].Repetition.Duration) {
            $task.Triggers[0].Repetition.Duration = ''
            if ($atLogon) { Set-ScheduledTask -InputObject $task | Out-Null }
            else { Set-ScheduledTask -InputObject $task -User $cred.UserName -Password $cred.GetNetworkCredential().Password | Out-Null }
        }

        # Read + run for the user, so the non-elevated desktop and /api/settings/autostart can read the task and start it.
        $service = New-Object -ComObject Schedule.Service
        $service.Connect()
        $t = $service.GetFolder('\').GetTask($TaskName)
        $sddl = $t.GetSecurityDescriptor(4)
        $ace = "(A;;GRGX;;;$($sid.Value))"
        if (-not $sddl.Contains($ace)) { $t.SetSecurityDescriptor($sddl + $ace, 0) }
    }
} finally {
    # A failed upgrade must not leave autostart off: the old task, disabled above, is enabled again and the old engine restarted.
    # A copy that stopped half-way keeps it disabled: its 5-minute repetition would boot a half-copied program (final review F29).
    if ($oldTaskDisabled -and -not $registered) {
        if ($copyStarted -and -not $copyDone) {
            Write-Warning "Copia non completata: l'avvio automatico resta disattivato per non avviare un programma copiato a metà. Chiudi i programmi che usano i file in $App e riesegui install.ps1."
        } else {
            try {
                Get-ScheduledTask -TaskName $TaskName -TaskPath '\' -ErrorAction Stop | Enable-ScheduledTask | Out-Null
                Start-ScheduledTask -TaskName $TaskName -TaskPath '\'
                Write-Host "Il motore precedente è stato riavviato; riapri Bot Mercati."
            }
            catch { Write-Warning "Attività ""$TaskName"" non riattivata: $($_.Exception.Message)" }
        }
    }
}

# 8. The desktop app in the tray at logon.
if ($PSCmdlet.ShouldProcess("$RunKey\BotMercati", "Imposta l'avvio dell'app all'accesso")) {
    Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'BotMercati' -Value "`"$App\BotMercati.Desktop.exe`" --tray"
}

# 9. Start the engine now and wait for /api/health (never under -WhatIf, ruling P70).
if ($PSCmdlet.ShouldProcess($TaskName, 'Avvia il motore')) {
    Start-ScheduledTask -TaskName $TaskName -TaskPath '\'
    $health = $null
    $deadline = (Get-Date).AddSeconds(30)
    while (-not $health -and (Get-Date) -lt $deadline) {
        try { $health = Invoke-RestMethod 'http://127.0.0.1:8790/api/health' -TimeoutSec 2 } catch { Start-Sleep -Seconds 1 }
    }
    if ($health) { Write-Host "Motore avviato (versione $($health.version))." }
    else { Write-Warning "Il motore non risponde ancora: guarda i log in $Root\data\logs." }
}

# 10. The script never launches the desktop itself: it would run elevated.
if (-not $WhatIfPreference) { Write-Host "Installazione completata. Apri «Bot Mercati» dal collegamento sul Desktop." }
