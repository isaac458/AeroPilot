param([string]$RuntimeRoot = (Join-Path $PSScriptRoot 'runtime'))
$ErrorActionPreference = 'Stop'
$NodeVersion = '24.13.0'
$UvVersion = '0.14.0'
$PythonVersion = '3.14.11'
$WindowsMcpVersion = '0.8.8'
$PlaywrightMcpVersion = '0.0.88'
$RuntimeRoot = [System.IO.Path]::GetFullPath($RuntimeRoot)
$Cache = Join-Path (Split-Path $RuntimeRoot -Parent) 'runtime-downloads'
New-Item -ItemType Directory -Force -Path $RuntimeRoot, $Cache | Out-Null

function Get-ReleaseArchive([string]$Uri, [string]$Name) {
    $File = Join-Path $Cache $Name
    if (-not (Test-Path -LiteralPath $File)) { Invoke-WebRequest -Uri $Uri -OutFile $File }
    return $File
}

$NodeArchive = Get-ReleaseArchive "https://nodejs.org/dist/v$NodeVersion/node-v$NodeVersion-win-x64.zip" "node-v$NodeVersion-win-x64.zip"
$UvArchive = Get-ReleaseArchive "https://github.com/astral-sh/uv/releases/download/$UvVersion/uv-x86_64-pc-windows-msvc.zip" "uv-$UvVersion-win-x64.zip"
$NodeDir = Join-Path $RuntimeRoot 'node'
if (-not (Test-Path -LiteralPath (Join-Path $NodeDir 'node.exe'))) {
    $Unpack = Join-Path $Cache 'node-unpack'
    Expand-Archive -LiteralPath $NodeArchive -DestinationPath $Unpack -Force
    Move-Item -LiteralPath (Join-Path $Unpack "node-v$NodeVersion-win-x64") -Destination $NodeDir
}
$UvDir = Join-Path $RuntimeRoot 'uv'
if (-not (Test-Path -LiteralPath (Join-Path $UvDir 'uv.exe'))) {
    Expand-Archive -LiteralPath $UvArchive -DestinationPath $UvDir -Force
}
$Uv = Join-Path $UvDir 'uv.exe'
$PythonRoot = Join-Path $RuntimeRoot 'python'
& $Uv python install $PythonVersion --install-dir $PythonRoot --no-bin --no-registry
if ($LASTEXITCODE -ne 0) { throw 'Portable Python installation failed.' }
$Python = Get-ChildItem -LiteralPath $PythonRoot -Directory -Filter "cpython-$PythonVersion-windows-x86_64*" |
    ForEach-Object { Join-Path $_.FullName 'python.exe' } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $Python) { throw 'Portable Python executable not found.' }
$WindowsRoot = Join-Path $RuntimeRoot 'windows-mcp'
$Site = Join-Path $WindowsRoot 'site-packages'
New-Item -ItemType Directory -Force -Path $WindowsRoot | Out-Null
& $Uv pip install --python $Python --target $Site --no-deps -r (Join-Path $PSScriptRoot 'windows-mcp-requirements.txt')
if ($LASTEXITCODE -ne 0) { throw 'Windows-MCP installation failed.' }

$PlayRoot = Join-Path $RuntimeRoot 'playwright'
New-Item -ItemType Directory -Force -Path $PlayRoot | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'playwright-package.json') -Destination (Join-Path $PlayRoot 'package.json') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'playwright-package-lock.json') -Destination (Join-Path $PlayRoot 'package-lock.json') -Force
$NpmCli = Join-Path $NodeDir 'node_modules\npm\bin\npm-cli.js'
& (Join-Path $NodeDir 'node.exe') $NpmCli ci --prefix $PlayRoot --omit=dev --no-audit --no-fund
if ($LASTEXITCODE -ne 0) { throw 'Playwright MCP installation failed.' }
$BrowserRoot = Join-Path $RuntimeRoot 'browsers'
$OldBrowserPath = $env:PLAYWRIGHT_BROWSERS_PATH
try {
    $env:PLAYWRIGHT_BROWSERS_PATH = $BrowserRoot
    & (Join-Path $NodeDir 'node.exe') (Join-Path $PlayRoot 'node_modules\playwright\cli.js') install chromium
    if ($LASTEXITCODE -ne 0) { throw 'Chromium installation failed.' }
} finally { $env:PLAYWRIGHT_BROWSERS_PATH = $OldBrowserPath }

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'windows_mcp_launcher.py') -Destination $WindowsRoot -Force
& $Python (Join-Path $PSScriptRoot 'collect-licenses.py') $RuntimeRoot
if ($LASTEXITCODE -ne 0) { throw 'License collection failed.' }
foreach ($License in @('LICENSE-MIT', 'LICENSE-APACHE')) {
    $Destination = Join-Path $UvDir $License
    if (-not (Test-Path -LiteralPath $Destination)) {
        Invoke-WebRequest -Uri "https://raw.githubusercontent.com/astral-sh/uv/$UvVersion/$License" -OutFile $Destination
    }
}
@{ node = $NodeVersion; uv = $UvVersion; python = $PythonVersion; windows_mcp = $WindowsMcpVersion;
   playwright_mcp = $PlaywrightMcpVersion } | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $RuntimeRoot 'versions.json') -Encoding utf8
Write-Output "Runtime prepared: $RuntimeRoot"
