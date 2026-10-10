# Changelog

All notable changes to Wizard of Legend Online Multiplayer are listed here.
Every player in a session needs the same version of the mod.

## [1.1.0] - 2026-10-11

First public release.

### Added
- **Online co-op for 2-4 players**: hub, loadout NPCs, dungeon runs and floor transitions,
  with enemies, gold, health orbs, relics and shop purchases kept in sync for everyone.
- **Online versus for 2-4 players**: free-for-all rounds (last wizard standing wins), win
  counters for every player, and a rematch/exit choice at the end of a match.
- **Online Multiplayer menu** on the title screen: Host Game, or Join Game by typing the host's
  IP address (remembered for next time).
- **Your own wizard**: every player keeps their own outfit and arcana from their own save.
- **Join mid-game**: players can join, or rejoin after a disconnect, while a session is running.
- **Connection display**: your ping and signal strength in the top-right corner.
- **Version check**: players with a different mod version are told to update instead of
  joining a broken session.
- **Settings** in `BepInEx/config/dev.wol.multiplayer.cfg`: maximum players, network mode, and
  two fairness options (`OwnSnapThreshold`, experimental `InputDelayEqualization`).

### Known issues
- Guests play with their connection's delay; the host does not. Best with low ping.
- In co-op, a few enemy animations and effects may look slightly different on guests' screens,
  and summoned minions can behave a little differently between screens.
- The end-of-match winner text may show "P1"/"P2"-style names for players 3 and 4.
- Tested on Windows. Linux / Steam Deck (Proton) and macOS are untested.

[1.1.0]: https://github.com/SlightlyEpic/wizard-of-legend-multiplayer-mod/releases/tag/v1.1.0
