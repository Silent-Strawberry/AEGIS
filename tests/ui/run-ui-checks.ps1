param([switch]$Optional)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
$node = Get-ChildItem 'C:\Users\SHC\Desktop\KAIRA-handoff-20261123\_tools' -Recurse -Filter node.exe -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
if (-not $node) {
    if ($Optional) { Write-Warning "Controlli UI saltati: node.exe non trovato"; exit 0 }
    throw "node.exe non trovato"
}
$failed = $false
$web = Join-Path $root 'src\BotMercati.Engine\wwwroot'
foreach ($f in Get-ChildItem $web -Recurse -Filter *.js) {
    & $node --check $f.FullName
    if ($LASTEXITCODE -ne 0) { $failed = $true }
}
$paths = @(Get-ChildItem (Join-Path $root 'tests\ui') -Filter *.test.mjs | ForEach-Object { $_.FullName })
& $node --test --test-reporter=tap @paths
if ($LASTEXITCODE -ne 0) { $failed = $true }
if ($failed) { throw "Controlli UI falliti" }
Write-Host "Controlli UI superati."
