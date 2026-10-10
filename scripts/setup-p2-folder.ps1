# One-time setup: creates D:\WoL-P2\ - a minimal second-instance folder that
# uses the Goldberg Steam Emulator to bypass Steam's single-instance detection.
# The game data is symlinked from the original install so no 2GB copy is needed.
#
# Requirements: download Goldberg Steam Emulator before running this.
#   https://gitlab.com/Mr_Goldberg/goldberg_emulator/-/releases  (get the Windows zip)
#   Extract it somewhere, then pass the path below.
#
# Usage: .\scripts\setup-p2-folder.ps1 -GoldbergDir "C:\path\to\goldberg"

param(
    [string]$GameDir    = "D:\SteamLibrary\steamapps\common\Wizard of Legend",
    [string]$P2Dir      = "D:\WoL-P2",
    [string]$GoldbergDir = "",
    [string]$AppId      = "445980"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if (-not (Test-Path $GameDir)) {
    Write-Error "Game directory not found: $GameDir"
    exit 1
}

# Find Goldberg steam_api64.dll
$goldbergDll = $null
if ($GoldbergDir) {
    $goldbergDll = Get-ChildItem $GoldbergDir -Recurse -Filter "steam_api64.dll" |
                   Where-Object { $_.DirectoryName -notmatch "original_" } |
                   Select-Object -First 1 -ExpandProperty FullName
}
if (-not $goldbergDll) {
    Write-Error @"
Goldberg steam_api64.dll not found.

1. Download from: https://github.com/otavepto/gbe_fork/releases
   (get the zip for Windows x64 - look for 'experimental' or 'release' build)
2. Extract it to a folder
3. Re-run: .\scripts\setup-p2-folder.ps1 -GoldbergDir "C:\path\to\extracted\goldberg"
"@
    exit 1
}
Write-Host "Using Goldberg DLL: $goldbergDll"

# Create P2 folder
New-Item -ItemType Directory -Force -Path $P2Dir | Out-Null
Write-Host "Created: $P2Dir"

# Copy exe
Copy-Item "$GameDir\WizardOfLegend.exe" "$P2Dir\WizardOfLegend.exe" -Force
Write-Host "Copied: WizardOfLegend.exe"

# Place Goldberg steam_api64.dll (replaces the real one)
Copy-Item $goldbergDll "$P2Dir\steam_api64.dll" -Force
Write-Host "Placed: steam_api64.dll (Goldberg emulator)"

# steam_appid.txt - tells Goldberg which AppID to emulate
Set-Content "$P2Dir\steam_appid.txt" $AppId -Encoding ASCII
Write-Host "Created: steam_appid.txt ($AppId)"

# Symlink WizardOfLegend_Data -> original (avoids copying ~2GB of game data)
$dataLink = "$P2Dir\WizardOfLegend_Data"
if (Test-Path $dataLink) { Remove-Item $dataLink -Recurse -Force }
New-Item -ItemType Junction -Path $dataLink -Target "$GameDir\WizardOfLegend_Data" | Out-Null
Write-Host "Linked:  WizardOfLegend_Data -> $GameDir\WizardOfLegend_Data"

# Copy BepInEx (doorstop + core + plugins) so P2 runs the same mod in client mode
foreach ($item in @("winhttp.dll", "doorstop_config.ini", ".doorstop_version", "BepInEx")) {
    $src = "$GameDir\$item"
    if (Test-Path $src) {
        Copy-Item $src "$P2Dir\$item" -Recurse -Force
        Write-Host "Copied: $item"
    }
}

Write-Host ""
Write-Host "P2 folder ready at: $P2Dir"
Write-Host "Run .\scripts\launch-second-instance.ps1 to start both instances."
