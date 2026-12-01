# Bot Mercati — installazione su questo PC (Task 28).
# Esegui da PowerShell amministratore, con lo stesso utente Windows che userà Bot Mercati:
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
# -Root sceglie la cartella di Bot Mercati (es. -Root "$env:USERPROFILE\Desktop\BotMercati"); senza -Root resta quella già installata,
# oppure %LOCALAPPDATA%\BotMercati. Se cambia, i dati e la cache vengono spostati nella nuova cartella.
# -WhatIf mostra cosa verrebbe fatto senza modificare nulla. Salvato come UTF-8 con BOM (ruling P61).
[CmdletBinding(SupportsShouldProcess)]
param([string]$Source, [string]$Root)
$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 leaves $PSScriptRoot empty in param() defaults under -File: the default is set here.
if (-not $Source) { $Source = Join-Path $PSScriptRoot 'dist\BotMercati' }
$TaskName = 'BotMercati Engine'
$LocalRoot = Join-Path $env:LOCALAPPDATA 'BotMercati'
$MarkerName = 'BotMercati.home'
$RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

# <X> when the registered task runs <X>\app\BotMercati.Engine.exe, else $null (read only).
function Get-TaskRoot {
    $t = Get-ScheduledTask -TaskName 'BotMercati Engine' -TaskPath '\' -ErrorAction SilentlyContinue
    if (-not $t) { return $null }
    $exe = "$(@($t.Actions)[0].Execute)".Trim().Trim('"')
    if ($exe -match '^(.+)\\app\\BotMercati\.Engine\.exe$') { return $Matches[1] }
    $null
}
function Get-FullPath([string]$Path) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path).TrimEnd('\')
}

# The previous root: the task's folder, else the default folder when it holds a program or data.
$TaskRoot = Get-TaskRoot
$OldRoot = $null
if ($TaskRoot) { $OldRoot = Get-FullPath $TaskRoot }
elseif ((Test-Path -LiteralPath (Join-Path $LocalRoot 'app')) -or (Test-Path -LiteralPath (Join-Path $LocalRoot 'data'))) { $OldRoot = Get-FullPath $LocalRoot }

# -Root omitted: the current install (task), else %LOCALAPPDATA%\BotMercati.
if ($Root) { $Root = Get-FullPath $Root } elseif ($TaskRoot) { $Root = Get-FullPath $TaskRoot } else { $Root = Get-FullPath $LocalRoot }
$App = Join-Path $Root 'app'
$Marker = Join-Path $Root $MarkerName
$Migrate = [bool]$OldRoot -and -not [string]::Equals($OldRoot, $Root, [StringComparison]::OrdinalIgnoreCase)
if ($Migrate -and ($Root.StartsWith($OldRoot + '\', [StringComparison]::OrdinalIgnoreCase) -or $OldRoot.StartsWith($Root + '\', [StringComparison]::OrdinalIgnoreCase))) {
    throw "La nuova cartella ($Root) e quella attuale ($OldRoot) non possono essere una dentro l'altra."
}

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
    $moveText = if ($Migrate) { "`n     e sposta i dati da $OldRoot a $Root (cartelle data e webview2), poi elimina il vecchio programma in $OldRoot\app" } else { '' }
    Write-Host @"
Bot Mercati — installazione (versione $Version)
Questo script modifica il sistema di questo PC:
  1. copia il programma in $App (con il file $MarkerName in $Root)$moveText
  2. crea il collegamento "Bot Mercati" sul Desktop e nel menu Start
  3. registra l'attività pianificata "BotMercati Engine": avvia il motore all'accensione del PC,
     anche senza accesso, con il tuo account Windows (chiede una volta la password di Windows, non il PIN;
     se l'account non ha password, lascia il campo vuoto: il motore partirà all'accesso a Windows)
  4. avvia l'app Bot Mercati quando accedi a Windows (valore "BotMercati" nella chiave Run)
  5. avvia subito il motore
Se è un aggiornamento, prima chiude l'app e ferma il motore: gli stop di emergenza già piazzati restano sull'exchange.
I dati in $Root\data non vengono cancellati.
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

    # 5. Marker (the exe finds its home folder from it), then copy the program.
    if ($PSCmdlet.ShouldProcess($Marker, 'Scrivi il file che indica la cartella di Bot Mercati')) {
        New-Item -ItemType Directory -Path $Root -Force | Out-Null
        Set-Content -LiteralPath $Marker -Encoding UTF8 -Value 'Cartella di Bot Mercati: non spostarla e non eliminare questo file.'
    }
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

    # 7b. Folder change: move the data and the browser cache, then remove the previous program.
    # Done only after the new copy and the new task succeeded, so a failed install leaves the old data and the old program in place.
    if ($Migrate) {
        $oldData = Join-Path $OldRoot 'data'
        $newData = Join-Path $Root 'data'
        $keepBoth = (Test-Path -LiteralPath $newData) -and (Test-Path -LiteralPath $oldData)
        if ($keepBoth) { Write-Warning "In $Root esiste già la cartella data: non sposto i dati. Quelli precedenti restano in $oldData." }
        foreach ($name in 'data', 'webview2') {
            $from = Join-Path $OldRoot $name
            $to = Join-Path $Root $name
            if ($PSCmdlet.ShouldProcess($from, "Sposta in $to")) {
                if ((Test-Path -LiteralPath $from) -and -not $keepBoth -and -not (Test-Path -LiteralPath $to)) {
                    # webview2 is only the browser cache: a file still held by a closing WebView2 process must not stop the install.
                    if ($name -eq 'webview2') {
                        try { Move-Item -LiteralPath $from -Destination $to }
                        catch { Write-Warning "Cache del browser non spostata ($($_.Exception.Message)): ne verrà creata una nuova; puoi eliminare $from." }
                    } else { Move-Item -LiteralPath $from -Destination $to }
                }
            }
        }
        $oldApp = Join-Path $OldRoot 'app'
        if ($PSCmdlet.ShouldProcess($oldApp, 'Elimina il vecchio programma')) {
            if (Test-Path -LiteralPath $oldApp) { Remove-Item -LiteralPath $oldApp -Recurse -Force }
        }
        $oldMarker = Join-Path $OldRoot $MarkerName
        if ($PSCmdlet.ShouldProcess($oldMarker, 'Elimina il vecchio file di cartella')) {
            if (Test-Path -LiteralPath $oldMarker) { Remove-Item -LiteralPath $oldMarker -Force }
        }
        if ($PSCmdlet.ShouldProcess($OldRoot, 'Elimina la vecchia cartella se è vuota')) {
            if ((Test-Path -LiteralPath $OldRoot) -and -not (Get-ChildItem -LiteralPath $OldRoot -Force | Select-Object -First 1)) { Remove-Item -LiteralPath $OldRoot -Force }
        }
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
