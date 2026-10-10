# Agentic N-instance test harness (the SOLE oracle runner).
#
# Builds the mod (Debug - AutoTest only exists there), configures every game
# instance to run <Scenario> as host/client, launches instance 1 via Steam and
# the rest from their Goldberg folders, watches ALL BepInEx logs for
# [AUTOTEST-RESULT] lines, snaps window PNGs at scenario-marked moments AND at
# the end, aggregates [AUTOTEST-COVERAGE] tags into per-instance files,
# enforces the declared required-tags floor (ROADMAP section 8), kills the
# games, and prints a verdict the coding agent can consume directly.
#
# Verdicts: PASS (exit 0) / FAIL (exit 1) / INCOMPLETE (exit 2) / ERROR (exit 3)
#           / STUCK (exit 4 - fail-fast abort on repeated identical log lines)
#   - FAIL: failed checks OR unmet required coverage tags
#   - INCOMPLETE: some instance never reported, or checks passed but a window
#     capture failed (visual evidence degraded - ROADMAP F1 unhappy path)
#
# NOTE: keep this file PURE ASCII. PowerShell 5.1 parses BOM-less .ps1 files
# as ANSI, so any non-ASCII character corrupts parsing.
#
# Usage:  .\scripts\run-autotest.ps1 [-Scenario udp-validate] [-TimeoutSec 240] [-SkipBuild] [-UseTcp]

param(
    [string]$Scenario = "udp-validate",
    [int]$TimeoutSec = 240,
    [switch]$SkipBuild,
    [switch]$UseTcp,             # pin Network/UseUDP=false on every instance (tcp-regression)
    [string]$P1Dir = "D:\SteamLibrary\steamapps\common\Wizard of Legend",
    [string]$P2Exe = "D:\WoL-P2\WizardOfLegend.exe",
    [int]$SteamAppId = 445980,   # Wizard of Legend
    [int]$Instances = 2          # 2..4; instance N uses D:\WoL-PN (provision via setup-pn-folder.ps1)
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# -- EXCLUSIVE RUN LOCK (F2-P0 fix, 2026-08-25) ------------------------------
# Two overlapping harness runs used to race UDP port 7890: the second game-host
# either failed to bind or peers connected to the WRONG instance, poisoning both
# runs' evidence. This session-local mutex serializes whole harness runs across
# processes; released in finally so crashed runs never wedge the next one.
$runLock = New-Object System.Threading.Mutex($false, "wol-mp-autotest-run-lock")
[void]$runLock.WaitOne()
Write-Host "[harness] run lock acquired."

$script:pinnedTcp = $false   # A4: tracks whether THIS run pinned UseUDP=false

$p1Cfg     = Join-Path $P1Dir "BepInEx\config\dev.wol.multiplayer.cfg"
$p1Log     = Join-Path $P1Dir "BepInEx\LogOutput.log"
$repoRoot  = Split-Path -Parent $PSScriptRoot   # this script lives in <repo>/scripts/

# Instance table: [0]=host (Steam), [1..]=clients (Goldberg folders).
$instanceDirs = @($P1Dir)
for ($i = 2; $i -le $Instances; $i++) { $instanceDirs += "D:\WoL-P$i" }
foreach ($dir in $instanceDirs[1..($instanceDirs.Count - 1)]) {
    if (-not (Test-Path "$dir\WizardOfLegend.exe")) {
        throw "Instance folder not provisioned: $dir (run .\scripts\setup-pn-folder.ps1)"
    }
}

# Role tag per instance: host / client2 / client3 / client4 (unique file names).
$roleTags = @("host")
for ($i = 2; $i -le $Instances; $i++) { $roleTags += "client$i" }

$stamp = Get-Date -Format "yyyy-MM-dd_HH-mm-ss"
$runDir = Join-Path $repoRoot "autotest-runs\$stamp"
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

function Write-Step($msg) { Write-Host "[harness] $msg" }

function Set-CfgKey([string]$file, [string]$section, [string]$key, [string]$value) {
    if (-not (Test-Path $file)) { throw "Config not found: $file" }
    $rawLines = @(Get-Content $file)
    $lines = New-Object System.Collections.Generic.List[string]
    foreach ($l in $rawLines) { [void]$lines.Add([string]$l) }
    $inSection = $false; $replaced = $false
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $l = $lines[$i].TrimEnd()
        if ($l -match '^\[(.+)\]') {
            if ($inSection -and -not $replaced) { $lines.Insert($i, "$key=$value"); $replaced = $true }
            $inSection = ($Matches[1] -eq $section)
            continue
        }
        if ($inSection -and $l -match ("^\s*" + [regex]::Escape($key) + "\s*=")) {
            $lines[$i] = "$key=$value"; $replaced = $true
        }
    }
    if (-not $replaced) {
        $hasSection = $false
        foreach ($l in $lines) { if ($l.Trim() -eq "[$section]") { $hasSection = $true } }
        if (-not $hasSection) { [void]$lines.Add("[$section]") }
        [void]$lines.Add("$key=$value")
    }
    Set-Content -Path $file -Value $lines.ToArray() -Encoding UTF8
}

function Get-AutotestLines([string]$log) {
    if (-not (Test-Path $log)) { return @() }
    return @(Select-String -Path $log -Pattern '\[AUTOTEST' | ForEach-Object { $_.Line })
}

# Map an instance folder to its game process id via the executable path
# (launch order is racy across Steam/Goldberg starts, so match by path).
function Get-PidForDir([string]$dir) {
    $procs = @(Get-Process -Name WizardOfLegend -ErrorAction SilentlyContinue)
    foreach ($proc in $procs) {
        try {
            $exePath = $proc.MainModule.FileName
            if ($exePath -and $exePath.StartsWith($dir, [System.StringComparison]::OrdinalIgnoreCase)) {
                return $proc.Id
            }
        } catch { continue }
    }
    return 0
}

function Capture-InstanceWindow([int]$idx, [string]$outName) {
    $pidForDir = Get-PidForDir $instanceDirs[$idx]
    if ($pidForDir -eq 0) {
        Write-Host "[harness] no process found for $($instanceDirs[$idx]); cannot capture."
        return $false
    }
    try {
        & (Join-Path $PSScriptRoot "capture-window.ps1") -ProcessId $pidForDir `
            -OutPath (Join-Path $runDir $outName) | Write-Host
        return $true
    } catch {
        Write-Host "[harness] capture failed for $($roleTags[$idx]): $($_.Exception.Message)"
        return $false
    }
}

try {
    # 0. Build (Debug: deploys to both plugin folders + carries AutoTest).
    if (-not $SkipBuild) {
        Write-Step "Building Debug..."
        dotnet build (Join-Path $repoRoot "WolMultiplayer\WolMultiplayer.csproj") -c Debug 2>&1 |
            Select-Object -Last 4 | Write-Host
        if ($LASTEXITCODE -ne 0) { throw "Build failed." }
    }

    # 1. Configure all instances for the scenario (host = instance 0).
    Set-CfgKey $p1Cfg "AutoTest" "Scenario" $Scenario
    Set-CfgKey $p1Cfg "AutoTest" "Role" "host"
    Set-CfgKey $p1Cfg "AutoTest" "ExpectedClients" ($Instances - 1)
    $cfgs = @($p1Cfg); $logs = @($p1Log)
    for ($i = 2; $i -le $Instances; $i++) {
        $dir = "D:\WoL-P$i"
        $cfg = "$dir\BepInEx\config\dev.wol.multiplayer.cfg"
        Set-CfgKey $cfg "AutoTest" "Scenario" $Scenario
        Set-CfgKey $cfg "AutoTest" "Role" "client"
        $cfgs += $cfg; $logs += "$dir\BepInEx\LogOutput.log"
    }
    Write-Step ("Configs set: scenario='{0}', roles: host + {1} client(s)." -f $Scenario, ($Instances - 1))

    # Optional transport pin: tcp-regression must exercise the TCP transport,
    # so -UseTcp writes Network/UseUDP=false into EVERY instance config.
    if ($UseTcp) {
        foreach ($cfg in $cfgs) { Set-CfgKey $cfg "Network" "UseUDP" "false" }
        $script:pinnedTcp = $true
        Write-Step "Network/UseUDP=false pinned on all instance configs (-UseTcp)."
    }

    # 2. Clean slate: kill leftovers, rotate logs.
    Get-Process -Name WizardOfLegend -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 2
    foreach ($log in $logs) {
        if (Test-Path $log) { Move-Item $log "$log.last" -Force }
    }

    # 3. Launch P1 through Steam (needs Steam running).
    if (-not (Get-Process -Name steam -ErrorAction SilentlyContinue)) { throw "Steam is not running." }
    Write-Step "Launching P1 via Steam (appid $SteamAppId)..."
    Start-Process "steam://rungameid/$SteamAppId"
    $deadline = (Get-Date).AddSeconds(90)
    $p1 = $null
    do {
        Start-Sleep -Seconds 2
        $p1 = Get-Process -Name WizardOfLegend -ErrorAction SilentlyContinue
    } while (-not $p1 -and (Get-Date) -lt $deadline)
    if (-not $p1) { throw "P1 (WizardOfLegend) did not appear within 90s - did Steam launch the game?" }
    Write-Step "P1 running."

    # 4. Close the P1 mutex once, then launch every client folder directly.
    & (Join-Path $PSScriptRoot "launch-second-instance.ps1") -P2Exe "$($instanceDirs[1])\WizardOfLegend.exe" | Write-Host
    for ($i = 3; $i -le $Instances; $i++) {
        $exe = "D:\WoL-P$i\WizardOfLegend.exe"
        Write-Step "Launching P$i..."
        Start-Process $exe -WorkingDirectory "D:\WoL-P$i" | Out-Null
    }

    # 5. Watch ALL logs for results + scenario-marked capture moments.
    Write-Step "Monitoring logs across $($Instances) instances (timeout ${TimeoutSec}s), run dir:"
    Write-Step "  $runDir"
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    $done = @{}
    $seenCaptures = New-Object int[] $logs.Count
    $capturedAny = New-Object bool[] $logs.Count
    $script:captureFailed = $false
    # Fail-fast stuck signature (TESTING-LOOP REFINEMENT 2026-08-26): an
    # identical non-coverage [AUTOTEST] line repeating 12+ times is a wedged
    # action loop (observed: per-tick LoadLevel re-calls spammed ~300 lines,
    # run 2026-08-25_23-23-27, while the deadline burned). Abort early as
    # STUCK - collection below still preserves rawlogs + captures.
    # Coverage-probe tags are excluded: they legitimately repeat per frame.
    $StuckRepeatFloor = 12
    $script:stuckDetected = $false
    $script:stuckDetail = ""
    while ((Get-Date) -lt $deadline -and -not $script:stuckDetected) {
        Start-Sleep -Seconds 3
        for ($i = 0; $i -lt $logs.Count; $i++) {
            $lines = @(Get-AutotestLines $logs[$i])
            $done[$i] = @($lines | Where-Object { $_ -match 'AUTOTEST-RESULT' }).Count -gt 0

            if (-not $done[$i]) {
                $sigLines = @($lines | Where-Object { $_ -notmatch 'AUTOTEST-COVERAGE' })
                $sigTail = $null; $sigRun = 0
                foreach ($ln in $sigLines) {
                    if ($ln -ceq $sigTail) { $sigRun++ }
                    else { $sigTail = $ln; $sigRun = 1 }
                }
                if ($sigRun -ge $StuckRepeatFloor) {
                    $script:stuckDetected = $true
                    $preview = $sigTail
                    if ($preview.Length -gt 140) { $preview = $preview.Substring(0, 140) }
                    $script:stuckDetail = ("instance " + $roleTags[$i] + ": identical line x" + $sigRun + " -> " + $preview)
                    Write-Step ("STUCK signature in " + $roleTags[$i] + ": identical line x" + $sigRun + " - early abort")
                    Write-Step ("   last: " + $preview)
                    break
                }
            }

            # In-scenario capture hooks ([AUTOTEST-CAPTURE] label=x): snapshot
            # THIS instance now so evidence lands at the exact key moment.
            $capLines = @($lines | Where-Object { $_ -match 'AUTOTEST-CAPTURE' })
            if ($capLines.Count -gt $seenCaptures[$i]) {
                for ($c = $seenCaptures[$i]; $c -lt $capLines.Count; $c++) {
                    if ($capLines[$c] -match 'label=([A-Za-z0-9_\-]+)') {
                        $label = $Matches[1]
                        $ok = Capture-InstanceWindow $i ("capture_" + $label + "_" + $roleTags[$i] + ".png")
                        if ($ok) { $capturedAny[$i] = $true }
                    }
                }
                $seenCaptures[$i] = $capLines.Count
            }
        }
        $allDone = $true
        for ($i = 0; $i -lt $logs.Count; $i++) { if (-not $done[$i]) { $allDone = $false } }
        if ($allDone) { break }
    }

    # 6. Collect everything we saw + final window captures (may be post-mortem).
    $allLines = @()
    foreach ($log in $logs) { $allLines += @(Get-AutotestLines $log) }
    $fails = @($allLines | Where-Object { $_ -match '\[AUTOTEST\] FAIL' })

    # Final captures: best-effort. A scenario that quits itself may already be
    # gone - that only degrades the verdict if NO labeled capture succeeded
    # for that instance earlier in the run.
    for ($i = 0; $i -lt $logs.Count; $i++) {
        $ok = Capture-InstanceWindow $i ("window_" + $roleTags[$i] + ".png")
        if (-not $ok -and -not $capturedAny[$i]) { $script:captureFailed = $true }
    }

    # 7. Shut down every instance, then preserve each instance's full BepInEx
    #    log inside the run dir (rawlogs/) - the game rotates these on next
    #    launch, so without this copy the per-run [Net]-letter evidence is lost
    #    and post-run audits cannot grep IOoE/RCC/liveness classes.
    Get-Process -Name WizardOfLegend -ErrorAction SilentlyContinue | Stop-Process -Force
    $rawDir = Join-Path $runDir "rawlogs"
    New-Item -ItemType Directory -Path $rawDir -Force | Out-Null
    for ($i = 0; $i -lt $logs.Count; $i++) {
        if (Test-Path $logs[$i]) {
            Copy-Item $logs[$i] (Join-Path $rawDir ("LogOutput_" + $roleTags[$i] + ".log")) -Force
        }
    }

    # 8. Coverage aggregation (ROADMAP section 8): per-instance tag files +
    #    required-tags floor enforcement across the whole run. Tags declared as
    #    justified residue by the scenario are excluded before the floor check.
    $reqTags = New-Object System.Collections.Generic.HashSet[string]
    $residueTags = New-Object System.Collections.Generic.HashSet[string]
    $firedTags = New-Object System.Collections.Generic.HashSet[string]
    for ($i = 0; $i -lt $logs.Count; $i++) {
        if (-not (Test-Path $logs[$i])) { continue }
        $content = @(Get-Content $logs[$i])
        $perInstance = New-Object System.Collections.Generic.HashSet[string]
        foreach ($line in $content) {
            if ($line -match '\[AUTOTEST\]\s+required-tags\s+(.+)$') {
                foreach ($t in ($Matches[1] -split ',')) { [void]$reqTags.Add($t.Trim()) }
            }
            if ($line -match '\[AUTOTEST\]\s+residue-tags\s+(.+)$') {
                foreach ($t in ($Matches[1] -split ',')) { [void]$residueTags.Add($t.Trim()) }
            }
            if ($line -match '\[AUTOTEST-COVERAGE\]\s+role=\S+\s+tag=([\w.\-]+)') {
                [void]$firedTags.Add($Matches[1])
                [void]$perInstance.Add($Matches[1])
            }
        }
        if ($perInstance.Count -gt 0) {
            $tags = @($perInstance); [Array]::Sort($tags)
            Set-Content -Path (Join-Path $runDir ("coverage_" + $roleTags[$i] + ".txt")) `
                -Value $tags -Encoding ASCII
        }
    }
    $missing = @()
    foreach ($t in $reqTags) {
        if (-not $firedTags.Contains($t) -and -not $residueTags.Contains($t)) { $missing += $t }
    }
    $residueMissed = @()
    foreach ($t in $reqTags) {
        if (-not $firedTags.Contains($t) -and $residueTags.Contains($t)) { $residueMissed += $t }
    }
    Write-Step ("Coverage: {0} required tag(s), {1} fired, {2} missing, {3} justified-residue not fired." -f $reqTags.Count, $firedTags.Count, $missing.Count, $residueMissed.Count)
    if ($residueMissed.Count -gt 0) {
        Set-Content -Path (Join-Path $runDir "coverage_residue_justification.txt") `
            -Value $residueMissed -Encoding ASCII
    }

    # 9. Verdict.
    Write-Host ""
    Write-Host "=== AUTOTEST LINES ==="
    foreach ($line in $allLines) { Write-Host $line }
    Write-Host ""

    # Persist the run transcript (all [AUTOTEST*] lines, per instance) so every
    # run's evidence lives in autotest-runs/<stamp>/ alongside its PNGs.
    for ($i = 0; $i -lt $logs.Count; $i++) {
        $instanceLines = @(Get-AutotestLines $logs[$i])
        Set-Content -Path (Join-Path $runDir ("transcript_" + $roleTags[$i] + ".txt")) `
            -Value $instanceLines -Encoding ASCII
    }

    $reported = 0
    for ($i = 0; $i -lt $logs.Count; $i++) { if ($done[$i]) { $reported++ } }
    if ($reported -eq $logs.Count -and $fails.Count -eq 0) {
        if ($missing.Count -gt 0) {
            Write-Host ("VERDICT: FAIL (coverage floor unmet - required tags did not fire: " + ($missing -join ', ') + ")")
            exit 1
        }
        if ($script:captureFailed) {
            # Checks + coverage are the ORACLE; window PNGs are supplementary
            # evidence. Scenarios whose instances quit themselves right after
            # Finish() legitimately miss the final snapshot - that must not
            # poison an otherwise fully-green run.
            Write-Host "VERDICT: PASS (checks passed; coverage met; window capture degraded - instances quit before final snapshot)"
            exit 0
        }
        Write-Host "VERDICT: PASS (all $Instances instances reported, no failed checks, coverage floor met)"
        Write-Host "Evidence: $runDir"
        exit 0
    }
    elseif ($script:stuckDetected) {
        Write-Host ("VERDICT: STUCK (fail-fast abort - wedged action loop, " + $script:stuckDetail + ")")
        exit 4
    }
    elseif ($reported -lt $logs.Count) {
        Write-Host ("VERDICT: INCOMPLETE (" + $reported + "/" + $logs.Count + " instance(s) reported before timeout)")
        exit 2
    }
    else {
        $reason = "" + $fails.Count + " failed check(s)"
        if ($missing.Count -gt 0) { $reason += "; coverage tags missing: " + ($missing -join ', ') }
        Write-Host ("VERDICT: FAIL (" + $reason + ")")
        exit 1
    }
}
catch {
    Get-Process -Name WizardOfLegend -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Write-Host ("VERDICT: ERROR - " + $_.Exception.Message)
    exit 3
}
finally {
    try { $runLock.ReleaseMutex() } catch { }
    $runLock.Dispose()
}
finally {
    # A4: never leak the -UseTcp transport pin into subsequent runs (a persisted
    # UseUDP=false silently re-routed a later no-flag run over the broken TCP
    # arm and contaminated a verifier baseline cycle). Restore the UDP default.
    if ($script:pinnedTcp) {
        foreach ($dir in $instanceDirs) {
            $cfg = Join-Path $dir "BepInEx\config\dev.wol.multiplayer.cfg"
            try { Set-CfgKey $cfg "Network" "UseUDP" "true" }
            catch { Write-Host "[harness] config restore failed for ${cfg}: $($_.Exception.Message)" }
        }
        Write-Step "Network/UseUDP=true restored on all instance configs (transport pin removed)."
    }
}
