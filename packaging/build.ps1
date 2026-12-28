param(
    [string]$BuildRoot = (Join-Path $env:LOCALAPPDATA 'AeroPilotBuild'),
    [string]$ReleaseRoot = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release'),
    [string]$Python = (Join-Path (Split-Path $PSScriptRoot -Parent) '.venv\Scripts\python.exe'),
    [switch]$ReuseApp,
    [switch]$ReusePortable,
    [switch]$RequireInstaller
)
$ErrorActionPreference = 'Stop'
$Root = Split-Path $PSScriptRoot -Parent
if (-not (Test-Path -LiteralPath $Python)) { throw 'Build Python was not found. Supply -Python.' }
$Runtime = Join-Path $PSScriptRoot 'runtime'
if (-not (Test-Path -LiteralPath (Join-Path $Runtime 'versions.json'))) {
    throw 'Run packaging/prepare-runtimes.ps1 before building.'
}
$Dist = Join-Path $BuildRoot 'dist'
$Work = Join-Path $BuildRoot 'work'
New-Item -ItemType Directory -Force -Path $Dist, $Work, $ReleaseRoot | Out-Null
$AppDist = Join-Path $Dist 'AeroPilot'
$RuntimeDest = Join-Path $AppDist '_runtime'
if (-not $ReuseApp) {
    & $Python (Join-Path $PSScriptRoot 'make_icon.py')
    if ($LASTEXITCODE -ne 0) { throw 'Icon generation failed.' }
    & $Python -m PyInstaller --noconfirm --distpath $Dist --workpath $Work (Join-Path $PSScriptRoot 'AeroPilot.spec')
    if ($LASTEXITCODE -ne 0) { throw 'PyInstaller failed.' }
    & robocopy.exe $Runtime $RuntimeDest /E /XD __pycache__ .links /XF '*.pyc' /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'Copying bundled runtimes failed.' }
}
if (-not (Test-Path -LiteralPath (Join-Path $AppDist 'AeroPilot.exe'))) { throw 'Built application not found.' }
$BrowserLinks = Join-Path $RuntimeDest 'browsers\.links'
if (Test-Path -LiteralPath $BrowserLinks) {
    Get-ChildItem -LiteralPath $BrowserLinks -File -Force | ForEach-Object { Remove-Item -LiteralPath $_.FullName }
}
& (Join-Path $PSScriptRoot 'clean-runtime.ps1') -RuntimeDirectory $RuntimeDest
$Report = Join-Path $ReleaseRoot 'startup-check.json'
$Process = Start-Process -FilePath (Join-Path $AppDist 'AeroPilot.exe') -ArgumentList @('--self-test', ('"' + $Report + '"')) -Wait -PassThru
if ($Process.ExitCode -ne 0) { throw "Bundled startup check failed. See $Report" }
$Zip = Join-Path $ReleaseRoot 'AeroPilot-Portable.zip'
if ($ReusePortable) {
    if (-not (Test-Path -LiteralPath $Zip) -or (Get-Item -LiteralPath $Zip).Length -eq 0) {
        throw 'The portable archive is missing or empty.'
    }
} else {
    if (Test-Path -LiteralPath $Zip) { Remove-Item -LiteralPath $Zip }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($AppDist, $Zip, [System.IO.Compression.CompressionLevel]::Optimal, $true)
}
& $Python (Join-Path $PSScriptRoot 'source_archive.py') (Join-Path $ReleaseRoot 'AeroPilot-Source.zip')
if ($LASTEXITCODE -ne 0) { throw 'Source archive creation failed.' }
$Compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1
if (-not $Compiler) {
    $Compiler = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if ($Compiler) {
    & $Compiler "/DAppDist=$AppDist" "/DOutputRoot=$ReleaseRoot" (Join-Path $PSScriptRoot 'AeroPilot.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }
} elseif ($RequireInstaller) { throw 'Inno Setup 6 was not found.' }
else { Write-Warning 'Inno Setup 6 was not found. Installer compilation skipped.' }
$Notes = @'
AeroPilot 0.4.0-beta.1 Windows beta

Portable: extract the entire ZIP and run AeroPilot\AeroPilot.exe.
Installer: run AeroPilot-Setup.exe.
The bundled Python, Node.js, uv, Windows-MCP and Playwright runtimes need no separate installation.
An online provider and model are required for cloud tasks. Live voice requires Gemini.
Clean Windows interactive validation remains a separate release check.
'@
Set-Content -LiteralPath (Join-Path $ReleaseRoot 'Release-Notes.txt') -Value $Notes -Encoding utf8
$Hashes = Get-ChildItem -LiteralPath $ReleaseRoot -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object Name | ForEach-Object {
    $Hash = Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256
    '{0}  {1}' -f $Hash.Hash.ToLowerInvariant(), $_.Name
}
Set-Content -LiteralPath (Join-Path $ReleaseRoot 'SHA256SUMS.txt') -Value $Hashes -Encoding ascii
Write-Output "Release output: $ReleaseRoot"
