param(
    [ValidateSet('Local', 'Native', 'UI')][string]$Scenario = 'Local',
    [string]$GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Wizard of Legend',
    [Parameter(Mandatory = $true)][string]$BepInExDir,
    [Parameter(Mandatory = $true)][string]$TestRoot,
    [int]$TimeoutSec = 180,
    [ValidateSet('coop-move-smoke','network-duo-input','session-contract','shop-contract','relic-contract','reconnect-suite','peer-drop-recovery','handshake-mismatch')][string]$GameScenario = 'coop-move-smoke',
    [ValidateRange(0,2500)][int]$LatencyMs = 0,
    [ValidateRange(0,50)][int]$LossPercent = 0,
    [int]$WindowWidth = 1280,
    [int]$WindowHeight = 720,
    [ValidateSet('duo-ui-preview','duo-ui-online','duo-ui-join','duo-ui-host','duo-ui-navigation','duo-ui-session')][string]$UiState = 'duo-ui-preview',
    [switch]$SkipBuild
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$source = [IO.Path]::GetFullPath($GameDir).TrimEnd('\')
$target = [IO.Path]::GetFullPath($TestRoot).TrimEnd('\')
if ($target -eq $source -or $target.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'TestRoot must be outside the original installation.'
}
if (-not (Test-Path -LiteralPath "$source\WizardOfLegend.exe")) { throw 'Game installation not found.' }
if (-not (Test-Path -LiteralPath "$BepInExDir\BepInEx\core\BepInEx.dll")) { throw 'BepInExDir must contain the extracted BepInEx archive.' }
Push-Location $repo
$processes = @()
$uiLock = $null
try {
    if ($Scenario -eq 'UI') {
        $uiLock = [Threading.Mutex]::new($false, 'Local\WizardOfLegendDuoUiProof')
        if (-not $uiLock.WaitOne(0)) { $uiLock.Dispose(); $uiLock=$null; throw 'Another graphical Duo test is running. Run UI captures sequentially.' }
        $graphics = @(Get-CimInstance Win32_Process -Filter "Name='WizardOfLegend.exe'" | Where-Object { $_.CommandLine -notmatch '-batchmode' })
        if ($graphics.Count -gt 0) { throw 'A graphical Wizard of Legend is already running. Close it before a UI test.' }
    }
    if (-not $SkipBuild) {
        & dotnet build WolMultiplayer/WolMultiplayer.csproj -c Debug -p:DeployOnBuild=false "-p:BepInExCoreDir=$BepInExDir\BepInEx\core" --nologo -v:q
        if ($LASTEXITCODE -ne 0) { throw 'Mod build failed.' }
        & dotnet publish WolSteamBridge/WolSteamBridge.csproj -c Debug --self-contained true --nologo -v:q
        if ($LASTEXITCODE -ne 0) { throw 'Bridge build failed.' }
    }
    $count = if ($Scenario -eq 'Native') { 2 } else { 1 }
    $labPort = Get-Random -Minimum 20000 -Maximum 60000
    $logs = @()
    for ($i = 0; $i -lt $count; $i++) {
        $fixture = Join-Path $target "client-$i"
        if (Test-Path -LiteralPath $fixture) { throw "Use a fresh TestRoot; fixture already exists: $fixture" }
        New-Item -ItemType Directory -Force -Path $fixture | Out-Null
        foreach ($name in @('WizardOfLegend.exe', 'steam_api64.dll', 'WizardOfLegend_Data')) {
            Copy-Item -LiteralPath (Join-Path $source $name) -Destination $fixture -Recurse
        }
        Get-ChildItem -LiteralPath $BepInExDir -Force | Copy-Item -Destination $fixture -Recurse -Force
        $plugins = Join-Path $fixture 'BepInEx\plugins'
        $configDir = Join-Path $fixture 'BepInEx\config'
        New-Item -ItemType Directory -Force -Path $plugins,$configDir | Out-Null
        Copy-Item WolMultiplayer/bin/Debug/net35/WolMultiplayer.dll,WolMultiplayer/lib/LiteNetLib.dll,WolMultiplayer/lib/System.Runtime.Serialization.dll -Destination $plugins
        Copy-Item WolSteamBridge/bin/Debug/net8.0/win-x64/publish -Destination "$fixture\WolDuo" -Recurse
        Set-Content -LiteralPath "$fixture\steam_appid.txt" -Value '445980' -Encoding ascii
        $name = if ($Scenario -eq 'UI') { $UiState } elseif ($Scenario -eq 'Local') { 'local-duo-input' } else { $GameScenario }
        $transport = if ($Scenario -eq 'Native' -or ($Scenario -eq 'UI' -and $UiState -ne 'duo-ui-preview')) { 'Steam' } else { 'Direct' }
        $role = if ($i -eq 0) { 'host' } else { 'client' }
        $inputEnabled = if ($Scenario -eq 'Native' -and $GameScenario -notin @('network-duo-input','session-contract','shop-contract','relic-contract')) { 'false' } else { 'true' }
        $config = @"
[Network]
Transport = $transport
HostIP = 1
MaxPlayers = 2
[AutoTest]
Scenario = $name
Role = $role
SteamLabPort = $(if ($Scenario -eq 'Native') { $labPort } else { 0 })
SteamLabLag = $LatencyMs
SteamLabLoss = $LossPercent
[DuoInput]
Enabled = $inputEnabled
"@
        Set-Content -LiteralPath "$configDir\dev.wol.multiplayer.cfg" -Value $config -Encoding ascii
        Set-Content -LiteralPath "$configDir\BepInEx.cfg" -Value "[Logging.Disk]`nEnabled = true`nInstantFlushing = true`nWriteUnityLog = true" -Encoding ascii
        $logs += "$fixture\BepInEx\LogOutput.log"
        $launchArgs = if ($Scenario -eq 'UI') { @('-screen-fullscreen','0','-screen-width',"$WindowWidth",'-screen-height',"$WindowHeight",'-force-d3d11') } else { @('-batchmode','-nographics') }
        $processes += Start-Process -FilePath "$fixture\WizardOfLegend.exe" -ArgumentList $launchArgs -WorkingDirectory $fixture -WindowStyle Hidden -PassThru
    }
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSec)
    do {
        $complete = $true
        foreach ($log in $logs) {
            $text = ''
            if (Test-Path -LiteralPath $log) {
                $stream = [IO.File]::Open($log, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
                $reader = [IO.StreamReader]::new($stream)
                try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
            }
            if ($text -match '\[AUTOTEST-RESULT\].*failed=([1-9][0-9]*)') { throw "Scenario failed; inspect $log" }
            if ($text -notmatch '\[AUTOTEST-RESULT\].*passed=[1-9][0-9]* failed=0') { $complete = $false }
        }
        if ($complete) { break }
        if ([DateTime]::UtcNow -gt $deadline) { throw "Timed out; inspect $target" }
        Start-Sleep -Seconds 3
    } while ($true)
    foreach ($log in $logs) {
        Select-String -LiteralPath $log -Pattern '\[AUTOTEST\] PASS|\[AUTOTEST-RESULT\]' | ForEach-Object { $_.Line }
    }
    $rendering = if ($Scenario -eq 'UI') { 'rendered game capture' } else { 'headless real game instances' }
    Write-Output "PASS $Scenario ($rendering; no physical input or WAN relay certification)"
} finally {
    # Terminate only processes launched by this run, never the owner's other game sessions.
    $testOwners = @($processes | ForEach-Object { $_.Id })
    $helpers = @(Get-CimInstance Win32_Process -Filter "Name='WolSteamBridge.exe'" | Where-Object {
        $_.ParentProcessId -in $testOwners -and $_.ExecutablePath -and
        $_.ExecutablePath.StartsWith($target + '\', [StringComparison]::OrdinalIgnoreCase)
    })
    foreach ($process in $processes) {
        if (-not $process.HasExited) { Stop-Process -InputObject $process -ErrorAction SilentlyContinue; [void]$process.WaitForExit(3000) }
    }
    # A bridge blocked inside Steam initialization cannot observe its parent's IPC close.
    foreach ($helper in $helpers) {
        $current = Get-CimInstance Win32_Process -Filter "ProcessId=$($helper.ProcessId)"
        if ($current -and $current.ExecutablePath -eq $helper.ExecutablePath -and $current.ParentProcessId -eq $helper.ParentProcessId) {
            Stop-Process -Id $helper.ProcessId -ErrorAction SilentlyContinue
        }
    }
    if ($uiLock) { $uiLock.ReleaseMutex(); $uiLock.Dispose() }
    Pop-Location
}
