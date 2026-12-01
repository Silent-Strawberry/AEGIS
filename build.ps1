param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
if (-not $SkipTests) {
    dotnet test BotMercati.sln -c Release
    if ($LASTEXITCODE -ne 0) { throw "Test falliti: build interrotta." }
    & "$PSScriptRoot\tests\ui\run-ui-checks.ps1" -Optional
}

# Publish (Task 28). Ruling P69: each app is published into its own staging folder, then both are merged into $dist.
$dist = Join-Path $PSScriptRoot 'dist\BotMercati'
$stage = [IO.Path]::GetFullPath((Join-Path $dist '..\_publish'))
foreach ($d in $dist, $stage) { if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force } }
foreach ($p in 'BotMercati.Engine', 'BotMercati.Desktop') {
    dotnet publish "src\$p\$p.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o (Join-Path $stage $p)
    if ($LASTEXITCODE -ne 0) { throw "Pubblicazione di $p non riuscita." }
}
$engineDir = Join-Path $stage 'BotMercati.Engine'
$desktopDir = Join-Path $stage 'BotMercati.Desktop'

# Same runtime: both apps share one folder, so the shared runtime files must be identical.
function Get-NetCoreVersion([string]$file) {
    $cfg = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    @($cfg.runtimeOptions.includedFrameworks | Where-Object { $_.name -eq 'Microsoft.NETCore.App' })[0].version
}
$rtEngine = Get-NetCoreVersion (Join-Path $engineDir 'BotMercati.Engine.runtimeconfig.json')
$rtDesktop = Get-NetCoreVersion (Join-Path $desktopDir 'BotMercati.Desktop.runtimeconfig.json')
if (-not $rtEngine -or $rtEngine -ne $rtDesktop) { throw "Versioni del runtime diverse tra Engine e Desktop." }

# Same relative path, different content: refuse two managed assemblies with different versions.
# Exception: files both apps take from their shared-framework runtime packs (deps.json library of type "runtimepack").
# Microsoft.NETCore.App ships facades (System.Drawing 4.0, WindowsBase 4.0, Microsoft.VisualBasic 10.0) that
# Microsoft.WindowsDesktop.App replaces with 8.0 / 10.1; like the SDK inside one app, the higher version is kept,
# since the binder accepts a higher version. Equal assembly versions: the higher file version is kept (SDK rule too);
# a tie, or a native file, keeps the Engine copy.
function Get-AssemblyVersion([string]$file) {
    try { [Reflection.AssemblyName]::GetAssemblyName($file).Version } catch { $null }
}
function Get-FileVersion([string]$file) {
    $vi = [Diagnostics.FileVersionInfo]::GetVersionInfo($file)
    New-Object Version $vi.FileMajorPart, $vi.FileMinorPart, $vi.FileBuildPart, $vi.FilePrivatePart
}
function Get-RuntimePackFiles([string]$depsFile) {
    $files = @{}
    $deps = Get-Content -LiteralPath $depsFile -Raw | ConvertFrom-Json
    foreach ($target in $deps.targets.PSObject.Properties) {
        foreach ($lib in $target.Value.PSObject.Properties) {
            $info = $deps.libraries.PSObject.Properties[$lib.Name]
            if ($lib.Name -notlike 'runtimepack.*' -or -not $info -or $info.Value.type -ne 'runtimepack') { continue }
            foreach ($kind in 'runtime', 'native') {
                if ($lib.Value.$kind) { foreach ($n in $lib.Value.$kind.PSObject.Properties.Name) { $files[$n.Replace('/', '\')] = $true } }
            }
        }
    }
    $files
}
$fwEngine = Get-RuntimePackFiles (Join-Path $engineDir 'BotMercati.Engine.deps.json')
$fwDesktop = Get-RuntimePackFiles (Join-Path $desktopDir 'BotMercati.Desktop.deps.json')
$keepDesktop = @()
foreach ($f in Get-ChildItem -LiteralPath $desktopDir -Recurse -File) {
    $rel = $f.FullName.Substring($desktopDir.Length + 1)
    $other = Join-Path $engineDir $rel
    if (-not (Test-Path -LiteralPath $other -PathType Leaf)) { continue }
    if ((Get-FileHash -LiteralPath $f.FullName).Hash -eq (Get-FileHash -LiteralPath $other).Hash) { continue }
    $va = Get-AssemblyVersion $other
    $vb = Get-AssemblyVersion $f.FullName
    if (-not ($va -and $vb)) { continue }
    if ($va -eq $vb) {
        $fa = Get-FileVersion $other
        $fb = Get-FileVersion $f.FullName
        if ($fb -gt $fa) { $keepDesktop += $rel }
        Write-Host "Stessa versione: $rel ($va, file $fa / $fb), tenuta la copia $(if ($fb -gt $fa) { 'del Desktop' } else { "dell'Engine" })."
        continue
    }
    if (-not ($fwEngine.ContainsKey($rel) -and $fwDesktop.ContainsKey($rel))) { throw "File in conflitto tra Engine e Desktop: $rel ($va / $vb)." }
    if ($vb -gt $va) { $keepDesktop += $rel }
    Write-Host "Runtime condiviso: $rel ($va / $vb), tenuta la $(if ($vb -gt $va) { $vb } else { $va })."
}

# Desktop first, then the Engine over it: the Engine wins unless the Desktop copy was chosen above.
foreach ($src in $desktopDir, $engineDir) {
    robocopy $src $dist /E /IS /IT /R:1 /W:1 /NFL /NDL /NJH /NJS /NP
    if ($LASTEXITCODE -ge 8) { throw "Copia non riuscita (robocopy $LASTEXITCODE)." }
}
foreach ($rel in $keepDesktop) { Copy-Item -LiteralPath (Join-Path $desktopDir $rel) -Destination (Join-Path $dist $rel) -Force }
Remove-Item -LiteralPath $stage -Recurse -Force

New-Item -ItemType Directory -Force "$dist\wwwroot" | Out-Null
Copy-Item "src\BotMercati.Engine\wwwroot\*" "$dist\wwwroot" -Recurse -Force
Copy-Item uninstall.ps1, README.md $dist -Force

foreach ($name in 'BotMercati.Engine.exe', 'BotMercati.Desktop.exe', 'WebView2Loader.dll', 'wwwroot\index.html') {
    if (-not (Test-Path -LiteralPath (Join-Path $dist $name) -PathType Leaf)) { throw "File mancante nel pacchetto: $name" }
}

$hash = (git rev-parse --short HEAD | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or -not $hash) { throw "git rev-parse non riuscito." }
$dirty = if ((git status --porcelain | Out-String).Trim()) { '-dirty' } else { '' }
[IO.File]::WriteAllText((Join-Path $dist 'version.txt'), "$hash$dirty $(Get-Date -Format 'yyyy-MM-dd HH:mm')", (New-Object Text.UTF8Encoding $false))

Write-Host "Pacchetto pronto: $dist ($(Get-Content $dist\version.txt))"
