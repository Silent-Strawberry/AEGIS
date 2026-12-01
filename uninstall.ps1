# Bot Mercati — disinstallazione (Task 28). Funziona anche dalla sola cartella del programma.
# Esegui da PowerShell amministratore, con lo stesso utente Windows che usa Bot Mercati:
#   powershell -NoProfile -ExecutionPolicy Bypass -File "<cartella di Bot Mercati>\app\uninstall.ps1"   (di solito %LOCALAPPDATA%\BotMercati)
# I dati restano salvo -RemoveData (che chiede anche CANCELLA). -WhatIf mostra cosa verrebbe fatto senza modificare nulla.
# Salvato come UTF-8 con BOM (ruling P61).
[CmdletBinding(SupportsShouldProcess)]
param([switch]$RemoveData)
$ErrorActionPreference = 'Stop'
# The script may run from inside $App, which it deletes: leave it, for PowerShell and for child processes.
Set-Location $env:TEMP
[Environment]::CurrentDirectory = $env:TEMP
$TaskName = 'BotMercati Engine'
# The folder of Bot Mercati: the one holding this script (<Root>\app, with BotMercati.home), else the registered task's, else %LOCALAPPDATA%\BotMercati.
function Get-BotRoot {
    $own = Split-Path -Parent $PSCommandPath
    $parent = Split-Path -Parent $own
    if ((Split-Path -Leaf $own) -ieq 'app' -and $parent -and (Test-Path -LiteralPath (Join-Path $parent 'BotMercati.home') -PathType Leaf)) { return $parent }
    $t = Get-ScheduledTask -TaskName 'BotMercati Engine' -TaskPath '\' -ErrorAction SilentlyContinue
    if ($t) {
        $exe = "$(@($t.Actions)[0].Execute)".Trim().Trim('"')
        if ($exe -match '^(.+)\\app\\BotMercati\.Engine\.exe$') { return $Matches[1] }
    }
    Join-Path $env:LOCALAPPDATA 'BotMercati'
}
$Root = Get-BotRoot
$App = Join-Path $Root 'app'
$Marker = Join-Path $Root 'BotMercati.home'
$Data = Join-Path $Root 'data'
$WebView2 = Join-Path $Root 'webview2'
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

# Processes that just exited (the desktop's WebView2 helpers too) may hold files for a moment.
function Remove-Folder([string]$Path) {
    for ($attempt = 1; ; $attempt++) {
        try { Remove-Item -LiteralPath $Path -Recurse -Force; return }
        catch { if ($attempt -ge 3) { throw }; Start-Sleep -Seconds 2 }
    }
}

# Administrator, same user as the desktop session (not under -WhatIf).
if (-not $WhatIfPreference) { Assert-AdminSameUser 'uninstall.ps1' }

# Explicit consent (not under -WhatIf).
if (-not $WhatIfPreference) {
    Write-Host @"
Bot Mercati — disinstallazione
Questo script modifica il sistema di questo PC:
  1. chiude l'app Bot Mercati e ferma il motore
  2. rimuove l'attività pianificata "BotMercati Engine"
  3. toglie l'avvio dell'app quando accedi a Windows (valore "BotMercati" nella chiave Run)
  4. elimina il collegamento "Bot Mercati" dal Desktop e dal menu Start
  5. elimina il programma in $App (e il file BotMercati.home)
  6. elimina la cache del browser interno in $WebView2
I dati (configurazione, chiavi cifrate, database, backup) restano in $Data salvo -RemoveData.
Se hai usato la modalità REALE: le posizioni aperte e gli stop di emergenza restano sull'exchange e nessuno li sorveglierà più (vedi README, Disinstallazione).
"@
    $answer = Read-Host "Scrivi SI per continuare"
    if ("$answer".Trim() -ne 'SI') {
        Write-Host "Disinstallazione annullata: nessuna modifica."
        exit 1
    }
}

# Ruling P70: every action asks ShouldProcess unconditionally and checks inside whether its target exists,
# so -WhatIf always lists all seven.
# The stop disables the task first, so nothing restarts the engine before the task is removed.
if ($PSCmdlet.ShouldProcess('Bot Mercati (app e motore)', 'Arresta')) { $null = Stop-BotMercati }

if ($PSCmdlet.ShouldProcess($TaskName, "Rimuovi l'attività pianificata")) {
    if (Get-ScheduledTask -TaskName $TaskName -TaskPath '\' -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskName 'BotMercati Engine' -TaskPath '\' -Confirm:$false
    }
}

if ($PSCmdlet.ShouldProcess("$RunKey\BotMercati", "Rimuovi l'avvio dell'app all'accesso")) {
    if (Get-ItemProperty $RunKey -Name 'BotMercati' -ErrorAction SilentlyContinue) {
        Remove-ItemProperty $RunKey -Name 'BotMercati'
    }
}

$lnkDesktop = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Bot Mercati.lnk'
if ($PSCmdlet.ShouldProcess($lnkDesktop, 'Elimina il collegamento')) {
    if (Test-Path -LiteralPath $lnkDesktop -PathType Leaf) { Remove-Item -LiteralPath $lnkDesktop -Force }
}
$lnkPrograms = Join-Path ([Environment]::GetFolderPath('Programs')) 'Bot Mercati.lnk'
if ($PSCmdlet.ShouldProcess($lnkPrograms, 'Elimina il collegamento')) {
    if (Test-Path -LiteralPath $lnkPrograms -PathType Leaf) { Remove-Item -LiteralPath $lnkPrograms -Force }
}

if ($PSCmdlet.ShouldProcess($App, 'Elimina il programma')) {
    if (Test-Path -LiteralPath $App) { Remove-Folder $App }
}

if ($PSCmdlet.ShouldProcess($Marker, 'Elimina il file di cartella')) {
    if (Test-Path -LiteralPath $Marker -PathType Leaf) { Remove-Item -LiteralPath $Marker -Force }
}

if ($PSCmdlet.ShouldProcess($WebView2, 'Elimina la cache del browser interno')) {
    if (Test-Path -LiteralPath $WebView2) { Remove-Folder $WebView2 }
}

# Data: only with -RemoveData and only after CANCELLA (no prompt under -WhatIf: just its WhatIf line).
$removeConfirmed = $false
if ($RemoveData) {
    if ($WhatIfPreference) { $removeConfirmed = $true }
    else {
        $answer = Read-Host "Scrivi CANCELLA per eliminare definitivamente anche i dati in $Data"
        $removeConfirmed = "$answer".Trim() -ceq 'CANCELLA'
    }
}
if ($removeConfirmed) {
    if ($PSCmdlet.ShouldProcess($Data, 'Elimina definitivamente i dati')) {
        if (Test-Path -LiteralPath $Data) { Remove-Folder $Data }
        if ((Test-Path -LiteralPath $Root) -and -not (Get-ChildItem -LiteralPath $Root -Force | Select-Object -First 1)) {
            Remove-Item -LiteralPath $Root -Force
        }
        Write-Host "Dati eliminati."
    }
} else {
    Write-Host "Dati conservati in $Data."
}

if (-not $WhatIfPreference) { Write-Host "Disinstallazione completata." }
