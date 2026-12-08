# Wizard of Legend Duo

**Experimental, unfinished two-player co-op for Wizard of Legend. Issues and pull requests are welcome.**

**Wizard of Legend Duo is an independent project developed and maintained by [SniffRx](https://github.com/SniffRx), based on [SlightlyEpic's MIT-licensed multiplayer mod](https://github.com/slightlyepic/wizard-of-legend-multiplayer-mod).** I am taking Duo in its own direction, with Steam Relay, paired input devices and host-authoritative session state.

The GitHub fork relationship is retained to make the project's origins and development history clear. SlightlyEpic is credited for the original foundation; the original copyright notice and MIT license are preserved alongside the Duo additions in [LICENSE](LICENSE).

Developed with help from [Co-op Anything](https://github.com/cranebeaker/coop-anything) and Codex. Issues, pull requests, testing and documentation contributions are welcome.

I am sharing this work before it is finished because it may already help someone, and because we can improve it together. Bug reports, Linux testing, documentation and small fixes are all useful contributions. You do not need to be a programmer to help.

## Download and install

- [1.3.6 experimental release](https://github.com/SniffRx/wizard-of-legend-duo/releases/tag/v1.3.6-duo-preview) — the full package for a first installation.
- [Windows installation and controls, Russian](docs/DUO.md).
- [Linux through Proton, Russian](docs/PROTON.md) — a Bash installer is included; PowerShell is not required on Linux.

Both players need their own copy of the game, Steam, and the same mod version. Close the game and back up your saves before installing. The package uses your existing game installation; it does not contain the game.

For Windows, extract the full release to a separate directory and run its Install-Duo.ps1 against your game directory. Launch through Steam. The installer preserves an existing input configuration and backs up replaced files.

For Proton, force the Windows version of the game in Steam, run the included Install-Duo-Proton.sh against the game directory, and use the BepInEx winhttp override described in the Proton guide. **Proton installation is prepared, but runtime gameplay has not been independently qualified.** Native Linux and macOS are not supported by this Windows bridge package.

## What this fork adds

- Two-player sessions over Steam Relay, without manual port forwarding.
- Local play with a separate physical keyboard and gamepad assigned to each player. On different PCs, each player uses their own ordinary keyboard/mouse or gamepad.
- English device and session menus. F6 opens device setup; F7 opens session controls. The large session panel is hidden during play.
- Host-owned progression for the shared session, with the guest's personal save preserved separately.
- Replication of player configuration, enemies, elemental boss lifecycle, room gates, wallets, shop stock/prices, purchases and actual host-chosen chest/ground rewards.
- Local movement prediction, bounded reconciliation and enemy interpolation. This is **not full rollback networking**.

The upstream project also contains direct-IP and 3–4-player/versus code. This fork's supported development target and release configuration are **two players**; the inherited modes are not a promise of qualification here.

## Current state

Version 1.3.6 / protocol 15. Tested against Steam build 8336037, Unity 5.6.7, Mono.

Automated checks drive two real, isolated Windows game instances. Focused cases cover native attacks, Tab, movement/portals, death/ghost/revival, gates, spike dashes, shop and wallet state, boss rewards and reconnects. Tests include variable target RTT 150–500 ms, and separate spike-dash cases measured around 507–518 ms. See [test scope and limitations](docs/TESTING.md).

**This is not a stable release or a verified full playthrough.** Human testing has found desync and high-latency combat problems. Bots have dealt genuine damage to the elemental boss, but have not completed an organic boss victory. Lifecycle tests explicitly inject boss death or a duel result before checking the native reward/restore sequence. Passing those tests does not prove a full dungeon works.

At high latency, host-confirmed hits can still arrive late or differ from the locally predicted scene. Full hit rewind is not implemented. New-build Steam WAN, complete dungeon runs and actual Proton gameplay need more testing. A native Steam helper has also been observed surviving its parent game; synthetic shutdown checks do not certify every SDK shutdown path. See [known issues](docs/KNOWN-ISSUES.md).

## Help improve it

- [Report a bug](https://github.com/SniffRx/wizard-of-legend-duo/issues/new/choose): say which side was affected, version, platform, transport and approximate ping. Include reproduction steps and **redacted** logs from both sides when possible.
- [Browse issues](https://github.com/SniffRx/wizard-of-legend-duo/issues) and discuss an approach before a large networking change.
- Send a pull request with a small, explained change and the checks you ran. [Contributing guide](CONTRIBUTING.md).
- [Build from source](docs/BUILDING.md). The plugin targets net35; the separate bridge targets .NET 8 Windows x64. No game assemblies may be uploaded.

This is an unofficial fan mod. It is not affiliated with or endorsed by the game's developers, publishers or Valve. MIT license; third-party components have their own notices in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Development updates: [Telegram](https://t.me/serjiklife) · [Threads](https://www.threads.com/@serjiklife).
