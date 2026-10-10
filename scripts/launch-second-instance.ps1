# Launches a second WizardOfLegend instance on the same desktop.
# Bypasses Steam single-instance detection via Goldberg DLL in D:\WoL-P2.
# Bypasses native mutex check by closing the handle in the first instance.
#
# ONE-TIME SETUP: run .\scripts\setup-p2-folder.ps1 first.

param(
    [string]$P2Exe = "D:\WoL-P2\WizardOfLegend.exe"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# 1. Close the SingleInstanceMutex in the running first instance
$proc = Get-Process -Name WizardOfLegend -ErrorAction SilentlyContinue
if (-not $proc) {
    Write-Error "WizardOfLegend is not running. Launch it through Steam first."
    exit 1
}
$pid1 = $proc.Id
Write-Host "[1] Found WizardOfLegend PID: $pid1"

$handleCmd = Get-Command handle.exe -ErrorAction SilentlyContinue
$handleExe = if ($handleCmd) { $handleCmd.Source } else { "handle.exe" }
$lines     = & $handleExe -p $pid1 -a -nobanner 2>&1
$mutexLine = $lines | Where-Object { $_ -match "SingleInstanceMutex" } | Select-Object -First 1
if ($mutexLine) {
    $handleHex = ($mutexLine -split ":")[0].Trim()
    Write-Host "[2] Closing mutex handle 0x$handleHex..."
    & $handleExe -c $handleHex -p $pid1 -y 2>&1 | Out-Null
    Write-Host "    Done."
} else {
    Write-Host "[2] Mutex not found (may already be closed)."
}

# 2. Launch P2 on the same desktop
if (-not (Test-Path $P2Exe)) {
    Write-Error "P2 exe not found: $P2Exe`nRun .\scripts\setup-p2-folder.ps1 first."
    exit 1
}
Write-Host "[3] Launching P2..."
$p2 = Start-Process $P2Exe -WorkingDirectory (Split-Path $P2Exe) -PassThru
Write-Host "    Done. P2 PID: $($p2.Id)"
Write-Host "To kill P2: Stop-Process -Id $($p2.Id)"
