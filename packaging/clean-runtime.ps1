param([Parameter(Mandatory)][string]$RuntimeDirectory)
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $RuntimeDirectory).Path.TrimEnd('\')
$Prefix = $Root + '\'
function Remove-GeneratedItem([string]$Path) {
    $Resolved = (Resolve-Path -LiteralPath $Path).Path
    if (-not $Resolved.StartsWith($Prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Generated item is outside the runtime directory.'
    }
    if (Test-Path -LiteralPath $Resolved -PathType Container) {
        Remove-Item -LiteralPath $Resolved -Recurse -Force
    } else { Remove-Item -LiteralPath $Resolved -Force }
}
Get-ChildItem -LiteralPath $Root -Directory -Filter '__pycache__' -Recurse -Force |
    Sort-Object { $_.FullName.Length } -Descending | ForEach-Object { Remove-GeneratedItem $_.FullName }
$Scripts = Join-Path $Root 'windows-mcp\site-packages\bin'
if (Test-Path -LiteralPath $Scripts) { Remove-GeneratedItem $Scripts }
$GeneratedTypes = Join-Path $Root 'windows-mcp\site-packages\comtypes\gen'
if (Test-Path -LiteralPath $GeneratedTypes) {
    Get-ChildItem -LiteralPath $GeneratedTypes -File -Filter '*.py' |
        Where-Object { $_.Name -ne '__init__.py' } | ForEach-Object { Remove-GeneratedItem $_.FullName }
}
$Launcher = Join-Path $PSScriptRoot 'windows_mcp_launcher.py'
Copy-Item -LiteralPath $Launcher -Destination (Join-Path $Root 'windows-mcp') -Force
