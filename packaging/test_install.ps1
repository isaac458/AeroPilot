param(
    [string]$ReleaseRoot = (Join-Path $env:LOCALAPPDATA 'AeroPilotBuild\release')
)
$ErrorActionPreference = 'Stop'
$Registration = @(
    'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AeroPilot.Desktop_is1',
    'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AeroPilot.Desktop_is1',
    'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\AeroPilot.Desktop_is1'
)
if ($Registration | Where-Object { Test-Path $_ }) {
    throw 'An AeroPilot installation is already registered. The installation test was not started.'
}
$Setup = Join-Path $ReleaseRoot 'AeroPilot-Setup.exe'
if (-not (Test-Path $Setup)) { throw 'Build the installer first.' }
$TestRoot = Join-Path (Split-Path $ReleaseRoot -Parent) ('install-check-' + [guid]::NewGuid().ToString('N'))
if (Test-Path $TestRoot) { throw 'The temporary installation directory already exists.' }
$StartupReport = Join-Path $ReleaseRoot 'installed-startup-check.json'
$Report = [ordered]@{ installed = $false; startup = $false; uninstalled = $false }
try {
    $Args = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOICONS /DIR="' + $TestRoot + '"'
    $Install = Start-Process -FilePath $Setup -ArgumentList $Args -Wait -PassThru
    if ($Install.ExitCode -ne 0) { throw "Installer returned $($Install.ExitCode)." }
    $Exe = Join-Path $TestRoot 'AeroPilot.exe'
    $Report.installed = Test-Path $Exe
    if (-not $Report.installed) { throw 'Installed executable was not found.' }
    $Check = Start-Process -FilePath $Exe -ArgumentList @('--self-test', ('"' + $StartupReport + '"')) -Wait -PassThru
    $Report.startup = $Check.ExitCode -eq 0
    if (-not $Report.startup) { throw 'Installed startup check failed.' }
} finally {
    $Uninstaller = Join-Path $TestRoot 'unins000.exe'
    if (Test-Path $Uninstaller) {
        $Uninstall = Start-Process -FilePath $Uninstaller -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait -PassThru
        Start-Sleep -Seconds 2
        $Report.uninstalled = ($Uninstall.ExitCode -eq 0) -and (-not (Test-Path (Join-Path $TestRoot 'AeroPilot.exe')))
    }
    $Report | ConvertTo-Json | Set-Content (Join-Path $ReleaseRoot 'installation-check.json') -Encoding utf8
}
if (-not $Report.uninstalled) { throw 'The test uninstallation was not confirmed.' }
Write-Output 'Installation, bundled startup and uninstallation passed on this machine.'
