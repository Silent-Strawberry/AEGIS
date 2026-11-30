param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
if (-not $SkipTests) {
    dotnet test BotMercati.sln -c Release
    if ($LASTEXITCODE -ne 0) { throw "Test falliti: build interrotta." }
}
# Task 28: publish stage goes here