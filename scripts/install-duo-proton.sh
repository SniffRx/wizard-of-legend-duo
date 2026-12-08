#!/usr/bin/env bash
set -euo pipefail

fail() { printf 'ERROR: %s\n' "$*" >&2; exit 1; }
[[ $# == 1 || ( $# == 3 && $2 == --restore ) ]] || fail 'Usage: bash Install-Duo-Proton.sh GAME_DIRECTORY [--restore BACKUP_DIRECTORY]'
package_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
game_root=$(cd -- "$1" && pwd -P) || fail 'Game directory was not found.'
[[ -f "$game_root/WizardOfLegend.exe" ]] || fail 'Windows WizardOfLegend.exe was not found. In Steam, force Proton in Compatibility, let Steam download the Windows game, then Browse local files again. The native Linux build cannot use this package.'
if command -v pgrep >/dev/null && pgrep -f '[W]izardOfLegend.exe' >/dev/null; then
    fail 'Close Wizard of Legend before installing or restoring.'
fi
safe_path() {
    local root=$1 rel=$2 part current=$1
    [[ ! -L "$root" ]] || fail 'Refusing a symbolic-link root.'
    [[ -n "$rel" && "$rel" != /* && "$rel" != *$'\n'* && "$rel" != *$'\t'* ]] || fail 'Invalid relative path.'
    local -a parts
    IFS=/ read -r -a parts <<< "$rel"
    for part in "${parts[@]}"; do
        [[ -n "$part" && "$part" != . && "$part" != .. ]] || fail 'Unsafe relative path.'
        current="$current/$part"
        [[ ! -L "$current" ]] || fail "Refusing to overwrite a symbolic link: $current"
    done
}
hash_file() { sha256sum -- "$1" | cut -d ' ' -f 1; }
if [[ $# == 3 ]]; then
    backup=$(cd -- "$3" && pwd -P) || fail 'Backup directory was not found.'
    [[ "$backup" == "$game_root/WolDuo-backups/"* ]] || fail 'Backup is outside this game directory.'
    [[ $(cat -- "$backup/game-root.txt") == "$game_root" ]] || fail 'Backup belongs to another game directory.'
    while IFS=$'\t' read -r had hash rel; do
        [[ "$had" == 0 || "$had" == 1 ]] || fail 'Invalid backup manifest.'
        safe_path "$game_root" "$rel"; safe_path "$backup/files" "$rel"
        [[ ! -e "$game_root/$rel" || $(hash_file "$game_root/$rel") == "$hash" ]] || fail "File changed after installation; restore it manually from the backup: $rel"
        [[ "$had" == 0 || -f "$backup/files/$rel" ]] || fail "Original file is missing from backup: $rel"
    done < "$backup/manifest.tsv"
    while IFS=$'\t' read -r had hash rel; do
        if [[ "$had" == 1 ]]; then
            mkdir -p -- "$(dirname -- "$game_root/$rel")"
            cp -p -- "$backup/files/$rel" "$game_root/$rel"
        else
            rm -f -- "$game_root/$rel"
        fi
    done < "$backup/manifest.tsv"
    printf 'Previous mod files restored. Save files were not overwritten.\n'
    exit 0
fi
for required in BepInEx/core/BepInEx.dll BepInEx/plugins/WolMultiplayer.dll WolDuo/WolSteamBridge.exe winhttp.dll; do
    [[ -f "$package_root/$required" ]] || fail "Incomplete package: $required"
done
existing_core=false
if [[ -f "$game_root/BepInEx/core/BepInEx.dll" ]]; then
    cmp -s -- "$game_root/BepInEx/core/BepInEx.dll" "$package_root/BepInEx/core/BepInEx.dll" || fail 'Existing BepInEx core differs from bundled 5.4.23.2. No files changed; use a clean Proton game copy or resolve the existing loader first.'
    existing_core=true
fi
files=()
while IFS= read -r -d '' rel; do
    [[ "$existing_core" != true || "$rel" != BepInEx/core/* ]] || continue
    [[ "$rel" != BepInEx/config/dev.wol.multiplayer.cfg || ! -e "$game_root/$rel" ]] || continue
    files+=("$rel")
done < <(cd -- "$package_root" && find BepInEx WolDuo -type f -print0)
for rel in winhttp.dll doorstop_config.ini .doorstop_version; do
    [[ -f "$package_root/$rel" ]] || continue
    [[ "$existing_core" != true || ! -e "$game_root/$rel" ]] || continue
    files+=("$rel")
done
# Complete path validation before any file in the game is changed.
safe_path "$game_root" WolDuo-backups
for rel in "${files[@]}"; do
    safe_path "$game_root" "$rel"
    [[ ! -e "$game_root/$rel" || -f "$game_root/$rel" ]] || fail "Destination is not a regular file: $rel"
done
backup="$game_root/WolDuo-backups/proton-$(date -u +%Y%m%dT%H%M%SZ)-$$"
mkdir -p -- "$backup/files"
printf '%s\n' "$game_root" > "$backup/game-root.txt"
: > "$backup/manifest.tsv"
for rel in "${files[@]}"; do
    had=0
    if [[ -f "$game_root/$rel" ]]; then
        had=1; mkdir -p -- "$(dirname -- "$backup/files/$rel")"
        cp -p -- "$game_root/$rel" "$backup/files/$rel"
    fi
    printf '%s\t%s\t%s\n' "$had" "$(hash_file "$package_root/$rel")" "$rel" >> "$backup/manifest.tsv"
done
saves="$(dirname -- "$(dirname -- "$game_root")")/compatdata/445980/pfx/drive_c/users/steamuser/AppData/LocalLow/Contingent99/Wizard of Legend"
if [[ -d "$saves" ]]; then cp -a -- "$saves" "$backup/proton-save-backup"; fi
for rel in "${files[@]}"; do
    mkdir -p -- "$(dirname -- "$game_root/$rel")"
    cp -p -- "$package_root/$rel" "$game_root/$rel"
done
printf 'Duo installed for Windows game under Proton. Backup: %s\n' "$backup"
printf '%s\n' 'Steam launch options: WINEDLLOVERRIDES="winhttp.dll=n,b" %command%'
printf '%s\n' 'Start the game through Steam using Proton. Do not start the helper EXE separately.'
