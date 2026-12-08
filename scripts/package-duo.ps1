param(
    [Parameter(Mandatory = $true)][string]$BepInExDir,
    [Parameter(Mandatory = $true)][string]$BepInExLicense,
    [Parameter(Mandatory = $true)][string]$OutputDir
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDir)
$version = ([xml](Get-Content -LiteralPath "$repo\WolMultiplayer\WolMultiplayer.csproj" -Raw)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$stage = Join-Path $output "WizardOfLegend-Duo-$version-preview"
if (Test-Path -LiteralPath $stage) { throw 'Use a fresh OutputDir.' }
Push-Location $repo
try {
    & dotnet build WolMultiplayer/WolMultiplayer.csproj -c Release -p:DeployOnBuild=false "-p:BepInExCoreDir=$BepInExDir\BepInEx\core" --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw 'Mod Release build failed.' }
    & dotnet publish WolSteamBridge/WolSteamBridge.csproj -c Release --self-contained true --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw 'Bridge Release build failed.' }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Get-ChildItem -LiteralPath $BepInExDir -Force | Copy-Item -Destination $stage -Recurse
    $plugins = Join-Path $stage 'BepInEx\plugins'
    New-Item -ItemType Directory -Force -Path $plugins,"$stage\BepInEx\config","$stage\licenses" | Out-Null
    Copy-Item WolMultiplayer/bin/Release/net35/WolMultiplayer.dll,WolMultiplayer/lib/LiteNetLib.dll,WolMultiplayer/lib/System.Runtime.Serialization.dll -Destination $plugins
    Copy-Item WolMultiplayer/Assets/WolHud -Destination $plugins -Recurse
    Copy-Item WolSteamBridge/bin/Release/net8.0/win-x64/publish -Destination "$stage\WolDuo" -Recurse
    Copy-Item scripts/install-duo.ps1 -Destination "$stage\Install-Duo.ps1"
    $protonScript = [IO.File]::ReadAllText((Join-Path $repo 'scripts\install-duo-proton.sh')).Replace("`r`n", "`n")
    [IO.File]::WriteAllText((Join-Path $stage 'Install-Duo-Proton.sh'), $protonScript, [Text.UTF8Encoding]::new($false))
    Copy-Item docs/DUO.md -Destination "$stage\README-DUO.md"
    Copy-Item docs/PROTON.md -Destination "$stage\README-PROTON.md"
    Copy-Item LICENSE,THIRD-PARTY-NOTICES.md -Destination "$stage\licenses"
    Copy-Item -LiteralPath $BepInExLicense -Destination "$stage\licenses\BepInEx-LICENSE.txt"
    Copy-Item -LiteralPath 'C:\Program Files\dotnet\LICENSE.txt' -Destination "$stage\licenses\dotnet-LICENSE.txt"
    $config = @'
[Network]
Transport = Steam
MaxPlayers = 2
SteamLobby =
[DuoInput]
Enabled = true
OnlineProfile = 1
'@
    Set-Content -LiteralPath "$stage\BepInEx\config\dev.wol.multiplayer.cfg" -Value $config -Encoding ascii
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipPath = Join-Path $output "WizardOfLegend-Duo-$version-preview.zip"
    $zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -LiteralPath $stage -File -Recurse) {
            $name = $file.FullName.Substring($stage.Length + 1).Replace('\','/')
            if ($name -match '(^|/)(Assembly-CSharp|UnityEngine|Rewired).*\.dll$' -or $name -eq 'WizardOfLegend.exe' -or $name -eq 'steam_api64.dll') { throw "Unexpected game file: $name" }
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $name, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally { $zip.Dispose() }
    $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
    Set-Content -LiteralPath "$zipPath.sha256" -Value "$hash  $([IO.Path]::GetFileName($zipPath))" -Encoding ascii
    Write-Output "$zipPath SHA256=$hash"
} finally { Pop-Location }
