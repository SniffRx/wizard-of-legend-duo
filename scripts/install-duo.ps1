param(
    [string]$GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Wizard of Legend',
    [string]$RestoreBackup = ''
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$gameRoot = [IO.Path]::GetFullPath($GameDir).TrimEnd('\')
if (-not (Test-Path -LiteralPath "$gameRoot\WizardOfLegend.exe")) { throw 'WizardOfLegend.exe was not found in GameDir.' }
if (Get-Process WizardOfLegend -ErrorAction SilentlyContinue) { throw 'Close Wizard of Legend before installing or restoring.' }
function Resolve-GameFile([string]$Relative) {
    $resolved = [IO.Path]::GetFullPath((Join-Path $gameRoot $Relative))
    if (-not $resolved.StartsWith($gameRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe destination path.' }
    return $resolved
}
if ($RestoreBackup) {
    $backupRoot = [IO.Path]::GetFullPath($RestoreBackup)
    $manifest = Get-Content -LiteralPath "$backupRoot\manifest.json" -Raw | ConvertFrom-Json
    if ($manifest.GameDir -ne $gameRoot) { throw 'This backup belongs to another GameDir.' }
    foreach ($entry in $manifest.Files) {
        $destination = Resolve-GameFile $entry.Path
        if ($entry.HadOriginal) {
            $original = [IO.Path]::GetFullPath((Join-Path $backupRoot $entry.Path))
            if (-not $original.StartsWith($backupRoot.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe backup path.' }
            New-Item -ItemType Directory -Force -Path (Split-Path $destination -Parent) | Out-Null
            Copy-Item -LiteralPath $original -Destination $destination -Force
        } elseif (Test-Path -LiteralPath $destination) {
            if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -eq $entry.InstalledHash) { Remove-Item -LiteralPath $destination }
            else { Write-Warning "Kept a file changed after installation: $destination" }
        }
    }
    Write-Output 'Previous mod files restored. Save backups remain available; saves were not overwritten.'
    exit 0
}
$packageRoot = $PSScriptRoot
$existingCore = Test-Path -LiteralPath "$gameRoot\BepInEx\core\BepInEx.dll"
if ($existingCore) {
    $version = [Reflection.AssemblyName]::GetAssemblyName("$gameRoot\BepInEx\core\BepInEx.dll").Version
    if ($version.Major -ne 5) { throw 'This package needs BepInEx 5. Existing loader was left unchanged.' }
}
$entries = @()
foreach ($directory in @('BepInEx','WolDuo')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $packageRoot $directory) -File -Recurse) {
        $relative = $file.FullName.Substring($packageRoot.TrimEnd('\').Length + 1)
        if ($existingCore -and $relative.StartsWith('BepInEx\core\', [StringComparison]::OrdinalIgnoreCase)) { continue }
        if ($relative -eq 'BepInEx\config\dev.wol.multiplayer.cfg' -and (Test-Path -LiteralPath (Resolve-GameFile $relative))) { continue }
        $entries += [pscustomobject]@{ Path=$relative; Source=$file.FullName }
    }
}
foreach ($name in @('winhttp.dll','doorstop_config.ini','.doorstop_version')) {
    if ($existingCore -and (Test-Path -LiteralPath (Resolve-GameFile $name))) { continue }
    $source = Join-Path $packageRoot $name
    if (Test-Path -LiteralPath $source) { $entries += [pscustomobject]@{ Path=$name; Source=$source } }
}
$backupRoot = Join-Path $gameRoot ('WolDuo-backups\' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss-fff'))
New-Item -ItemType Directory -Force -Path $backupRoot | Out-Null
$manifestFiles = @()
foreach ($entry in $entries) {
    $destination = Resolve-GameFile $entry.Path
    $hadOriginal = Test-Path -LiteralPath $destination
    if ($hadOriginal) {
        $backup = Join-Path $backupRoot $entry.Path
        New-Item -ItemType Directory -Force -Path (Split-Path $backup -Parent) | Out-Null
        Copy-Item -LiteralPath $destination -Destination $backup
    }
    $manifestFiles += [pscustomobject]@{ Path=$entry.Path; HadOriginal=$hadOriginal; InstalledHash=(Get-FileHash -LiteralPath $entry.Source -Algorithm SHA256).Hash }
}
$saves = Join-Path $env:USERPROFILE 'AppData\LocalLow\Contingent99\Wizard of Legend'
if (Test-Path -LiteralPath $saves) { Copy-Item -LiteralPath $saves -Destination "$backupRoot\save-backup" -Recurse }
@{ GameDir=$gameRoot; Files=$manifestFiles } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$backupRoot\manifest.json" -Encoding UTF8
foreach ($entry in $entries) {
    $destination = Resolve-GameFile $entry.Path
    New-Item -ItemType Directory -Force -Path (Split-Path $destination -Parent) | Out-Null
    Copy-Item -LiteralPath $entry.Source -Destination $destination -Force
}
Write-Output "Installed experimental Duo build. Backup: $backupRoot"
Write-Output 'Start Wizard of Legend through Steam. F6 opens device setup.'
