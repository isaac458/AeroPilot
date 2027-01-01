param(
    [string]$Version = "1.0.0",
    [string]$ReleaseRoot = (Join-Path (Split-Path $PSScriptRoot -Parent) "release"),
    [switch]$RequireInstaller
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path $PSScriptRoot -Parent
$CleanVersion = $Version.TrimStart('v', 'V')
$Parts = $CleanVersion.Split('-')[0].Split('.')
while ($Parts.Count -lt 4) { $Parts += '0' }
$NumericVersion = ($Parts[0..3] -join '.')

$AppOut = Join-Path $ReleaseRoot "app"
if (Test-Path $ReleaseRoot) { Remove-Item $ReleaseRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $AppOut | Out-Null

Write-Host "==> Publishing AeroPilot v$CleanVersion (win-x64 self-contained Release)..."
dotnet publish (Join-Path $RepoRoot "src\AeroPilot\AeroPilot.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:Version=$CleanVersion `
    -p:AssemblyVersion=$NumericVersion `
    -p:FileVersion=$NumericVersion `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $AppOut `
    --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

$PortableZip = Join-Path $ReleaseRoot "AeroPilot-Portable.zip"
Write-Host "==> Creating $PortableZip..."
Compress-Archive -Path (Join-Path $AppOut "*") -DestinationPath $PortableZip -CompressionLevel Optimal -Force

$Iscc = @(
    "iscc.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
) | ForEach-Object {
    if ($_ -eq "iscc.exe") { (Get-Command iscc -ErrorAction SilentlyContinue).Source }
    elseif (Test-Path $_) { $_ }
} | Where-Object { $_ } | Select-Object -First 1

if ($Iscc) {
    Write-Host "==> Building installer with Inno Setup ($Iscc)..."
    & $Iscc `
        "/DAppDist=$AppOut" `
        "/DOutputRoot=$ReleaseRoot" `
        "/DReleaseVersion=$CleanVersion" `
        "/DReleaseNumeric=$NumericVersion" `
        (Join-Path $PSScriptRoot "AeroPilot.iss")
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed ($LASTEXITCODE)" }
}
elseif ($RequireInstaller) {
    throw "Inno Setup (ISCC.exe) is required but was not found."
}
else {
    Write-Warning "Inno Setup not found; skipped AeroPilot-Setup.exe."
}

$ReleaseNotes = @"
AeroPilot v$CleanVersion

Windows desktop AI assistant built in C# / .NET 6 with WebView2 glass UI.
- Fast local Win32 commands (Arabic, English, French, Spanish) without model latency.
- Gemini Live bidirectional voice with direct parameterized desktop tools.
- Visual background agent (UIA + screenshots + safety gates).
- 8 offline cinematic themes with dark glass capsule and Settings UI.
- In-place upgrade compatible with previous AeroPilot installations.

Requirements:
- Windows 10 or 11 (64-bit)
- Microsoft Edge WebView2 Runtime (pre-installed on Windows 11 and modern Windows 10)
- API key stored locally in Windows Credential Manager (never in settings.json)
"@
Set-Content -Path (Join-Path $ReleaseRoot "Release-Notes.txt") -Value $ReleaseNotes -Encoding UTF8

# Clean staging folder before checksums so only release assets remain
Remove-Item $AppOut -Recurse -Force

$HashLines = Get-ChildItem $ReleaseRoot -File | Sort-Object Name | ForEach-Object {
    $h = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$h  $($_.Name)"
}
Set-Content -Path (Join-Path $ReleaseRoot "SHA256SUMS.txt") -Value $HashLines -Encoding UTF8

Write-Host "==> Release assets ready in ${ReleaseRoot}:"
Get-ChildItem $ReleaseRoot -File | Select-Object Name, Length
