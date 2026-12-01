param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
if (-not $SkipTests) {
    dotnet test BotMercati.sln -c Release
    if ($LASTEXITCODE -ne 0) { throw "Test falliti: build interrotta." }
    & "$PSScriptRoot\tests\ui\run-ui-checks.ps1" -Optional
}
# Task 28: publish stage goes here