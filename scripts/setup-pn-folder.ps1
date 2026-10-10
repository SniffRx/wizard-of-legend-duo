# Creates additional second-instance folders (D:\WoL-P3, D:\WoL-P4, ...) using
# the SAME mechanism as setup-p2-folder.ps1: game exe + Goldberg steam_api64 +
# steam_appid.txt + junctioned WizardOfLegend_Data + own BepInEx tree.
#
# By default reuses the Goldberg DLL already deployed in D:\WoL-P2 so no download
# is needed. Usage:
#   .\scripts\setup-pn-folder.ps1 -Slot 3
#   .\scripts\setup-pn-folder.ps1 -Slot 4 -GoldbergSource "C:\path\steam_api64.dll"

param(
    [Parameter(Mandatory = $true)][int]$Slot,
    [string]$GameDir        = "D:\SteamLibrary\steamapps\common\Wizard of Legend",
    [string]$PnDir          = "",
    [string]$GoldbergSource = "D:\WoL-P2\steam_api64.dll",
    [string]$AppId          = "445980"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ($Slot -lt 3 -or $Slot -gt 9) { throw "Slot must be 3..9 (2 is setup-p2-folder.ps1's job)." }
if (-not $PnDir) { $PnDir = "D:\WoL-P$Slot" }

if (-not (Test-Path $GameDir)) { throw "Game directory not found: $GameDir" }
if (-not (Test-Path $GoldbergSource)) {
    throw "Goldberg steam_api64.dll not found at '$GoldbergSource'. Pass -GoldbergSource."
}

New-Item -ItemType Directory -Force -Path $PnDir | Out-Null
Write-Host "[setup] Creating $PnDir"

Copy-Item "$GameDir\WizardOfLegend.exe" "$PnDir\WizardOfLegend.exe" -Force
Copy-Item $GoldbergSource "$PnDir\steam_api64.dll" -Force
Set-Content "$PnDir\steam_appid.txt" $AppId -Encoding ASCII

$dataLink = "$PnDir\WizardOfLegend_Data"
if (Test-Path $dataLink) { Remove-Item $dataLink -Recurse -Force }
New-Item -ItemType Junction -Path $dataLink -Target "$GameDir\WizardOfLegend_Data" | Out-Null

foreach ($item in @("winhttp.dll", "doorstop_config.ini", ".doorstop_version", "BepInEx")) {
    $src = "$GameDir\$item"
    if (Test-Path $src) { Copy-Item $src "$PnDir\$item" -Recurse -Force }
}
Write-Host "[setup] Done: $PnDir ready (slot-capable client instance)."
