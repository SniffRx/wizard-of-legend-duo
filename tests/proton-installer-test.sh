#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 ]] || exit 2
installer=$(cd -- "$(dirname -- "$1")" && pwd -P)/$(basename -- "$1")
mkdir -p -- "$2"
root=$(cd -- "$2" && pwd -P)
package="$root/package with spaces"
game="$root/game with spaces"
mkdir -p "$package/BepInEx/core" "$package/BepInEx/config" "$package/BepInEx/plugins" "$package/WolDuo" "$game/BepInEx/core" "$game/BepInEx/config" "$game/BepInEx/plugins"
cp "$installer" "$package/Install-Duo-Proton.sh"
printf 'loader5' > "$package/BepInEx/core/BepInEx.dll"
printf 'new config' > "$package/BepInEx/config/dev.wol.multiplayer.cfg"
printf 'new plugin' > "$package/BepInEx/plugins/WolMultiplayer.dll"
printf 'new bridge' > "$package/WolDuo/WolSteamBridge.exe"
printf 'proxy' > "$package/winhttp.dll"
printf 'exe' > "$game/WizardOfLegend.exe"
cp "$package/BepInEx/core/BepInEx.dll" "$game/BepInEx/core/BepInEx.dll"
printf 'custom keyboard bindings' > "$game/BepInEx/config/dev.wol.multiplayer.cfg"
printf 'old plugin' > "$game/BepInEx/plugins/WolMultiplayer.dll"
printf 'original steam api' > "$game/steam_api64.dll"
bash "$package/Install-Duo-Proton.sh" "$game" > "$root/install.log"
[[ $(cat "$game/BepInEx/plugins/WolMultiplayer.dll") == 'new plugin' ]]
[[ $(cat "$game/BepInEx/config/dev.wol.multiplayer.cfg") == 'custom keyboard bindings' ]]
[[ $(cat "$game/steam_api64.dll") == 'original steam api' ]]
[[ -f "$game/WolDuo/WolSteamBridge.exe" && -f "$game/winhttp.dll" ]]
printf 'PASS install: spaces, existing loader, preserved config and native Steam API\n'
manifest=$(find "$game/WolDuo-backups" -name manifest.tsv -print -quit)
backup=$(dirname "$manifest")
[[ $(cat "$backup/files/BepInEx/plugins/WolMultiplayer.dll") == 'old plugin' ]]
printf 'edited after install' > "$game/BepInEx/plugins/WolMultiplayer.dll"
if bash "$package/Install-Duo-Proton.sh" "$game" --restore "$backup" > "$root/modified-restore.log" 2>&1; then exit 1; fi
[[ $(cat "$game/BepInEx/plugins/WolMultiplayer.dll") == 'edited after install' ]]
printf 'PASS restore refuses to overwrite subsequent edits\n'
cp "$package/BepInEx/plugins/WolMultiplayer.dll" "$game/BepInEx/plugins/WolMultiplayer.dll"
bash "$package/Install-Duo-Proton.sh" "$game" --restore "$backup" > "$root/restore.log"
[[ $(cat "$game/BepInEx/plugins/WolMultiplayer.dll") == 'old plugin' ]]
[[ ! -f "$game/WolDuo/WolSteamBridge.exe" && ! -f "$game/winhttp.dll" ]]
[[ $(cat "$game/BepInEx/config/dev.wol.multiplayer.cfg") == 'custom keyboard bindings' ]]
printf 'PASS rollback restores originals and removes only installed new files\n'
mkdir -p "$root/native-linux" "$root/wrong-loader/BepInEx/core"
printf 'ELF' > "$root/native-linux/WizardOfLegend.x86_64"
if bash "$package/Install-Duo-Proton.sh" "$root/native-linux" > "$root/native-refused.log" 2>&1; then exit 1; fi
[[ ! -e "$root/native-linux/BepInEx" ]]
printf 'exe' > "$root/wrong-loader/WizardOfLegend.exe"
printf 'different core' > "$root/wrong-loader/BepInEx/core/BepInEx.dll"
if bash "$package/Install-Duo-Proton.sh" "$root/wrong-loader" > "$root/core-refused.log" 2>&1; then exit 1; fi
[[ ! -e "$root/wrong-loader/WolDuo-backups" ]]
printf 'PASS native Linux build and mismatched loader rejected before mutation\n'
printf 'PASS Proton installer filesystem contract (not a Proton runtime test)\n'
