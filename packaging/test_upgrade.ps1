param(
    [Parameter(Mandatory)][string]$LegacyAppDist,
    [Parameter(Mandatory)][string]$LegacySource,
    [Parameter(Mandatory)][string]$Setup,
    [Parameter(Mandatory)][string]$Python,
    [Parameter(Mandatory)][string]$Report
)
$ErrorActionPreference = 'Stop'
$Registration = @(
    'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AeroPilot.Desktop_is1',
    'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AeroPilot.Desktop_is1',
    'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\AeroPilot.Desktop_is1'
)
if ($Registration | Where-Object { Test-Path -LiteralPath $_ }) {
    throw 'An existing AeroPilot installation was found. Upgrade test was not started.'
}
$Compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1
if (-not $Compiler) { $Compiler = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe' }
if (-not (Test-Path -LiteralPath $Compiler)) { throw 'Inno Setup compiler was not found.' }
$TestRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('AeroPilot-upgrade-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $TestRoot | Out-Null
$InstallDir = Join-Path $TestRoot 'app'
$Profile = Join-Path $TestRoot 'profile'
$Settings = Join-Path $Profile 'AeroPilot\settings.json'
$Result = [ordered]@{ legacyInstalled = $false; newerInstalled = $false; settingsPreserved = $false; settingsLoaded = $false; uninstalled = $false }
$PreviousLocalAppData = $env:LOCALAPPDATA
try {
    & $Compiler "/DAppDist=$LegacyAppDist" "/DOutputRoot=$TestRoot" '/DReleaseVersion=0.3.3' '/DReleaseNumeric=0.3.3.0' '/DOutputName=Legacy-Setup' (Join-Path $PSScriptRoot 'AeroPilot.iss') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Legacy installer compilation failed.' }
    $env:LOCALAPPDATA = $Profile
    $Arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOICONS /DIR="' + $InstallDir + '"'
    $Old = Start-Process -FilePath (Join-Path $TestRoot 'Legacy-Setup.exe') -ArgumentList $Arguments -Wait -PassThru
    $Result.legacyInstalled = ($Old.ExitCode -eq 0) -and (Test-Path -LiteralPath (Join-Path $InstallDir 'AeroPilot.exe'))
    if (-not $Result.legacyInstalled) { throw 'Legacy installation failed.' }
    $env:AP_UPGRADE_SETTINGS = $Settings
    Push-Location $LegacySource
    try {
        & $Python -c "import os; from pathlib import Path; from app.settings import Settings; Settings(provider='Gemini', model='upgrade-test-model').save(Path(os.environ['AP_UPGRADE_SETTINGS']))"
        if ($LASTEXITCODE -ne 0) { throw 'Could not create the test settings.' }
    } finally { Pop-Location }
    $Before = (Get-FileHash -LiteralPath $Settings -Algorithm SHA256).Hash
    $New = Start-Process -FilePath $Setup -ArgumentList $Arguments -Wait -PassThru
    $Result.newerInstalled = ($New.ExitCode -eq 0) -and (Test-Path -LiteralPath (Join-Path $InstallDir 'AeroPilot.exe'))
    if (-not $Result.newerInstalled) { throw 'New installation failed.' }
    $Result.settingsPreserved = (Get-FileHash -LiteralPath $Settings -Algorithm SHA256).Hash -eq $Before
    Push-Location (Split-Path $PSScriptRoot -Parent)
    try {
        & $Python -c "import os; from pathlib import Path; from app.settings import Settings; s=Settings.load(Path(os.environ['AP_UPGRADE_SETTINGS'])); assert s.provider=='Gemini' and s.model=='upgrade-test-model'"
        $Result.settingsLoaded = $LASTEXITCODE -eq 0
    } finally { Pop-Location }
} finally {
    $env:LOCALAPPDATA = $PreviousLocalAppData
    $Uninstaller = Join-Path $InstallDir 'unins000.exe'
    if (Test-Path -LiteralPath $Uninstaller) {
        $Uninstall = Start-Process -FilePath $Uninstaller -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait -PassThru
        $Result.uninstalled = ($Uninstall.ExitCode -eq 0)
    }
    $Result | ConvertTo-Json | Set-Content -LiteralPath $Report -Encoding utf8
}
if ($Result.Values -contains $false) { throw 'Upgrade test failed. See the report.' }
Write-Output 'Upgrade test passed.'
