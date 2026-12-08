# Changelog

All notable changes to Wizard of Legend Online Multiplayer are listed here.
Every player in a session needs the same version of the mod.

## [1.3.6] - elemental boss, rewards, Tab and jitter repair, 2026-12-08

- Register directly instantiated elemental bosses in authoritative enemy sync;
  mirror their room lifecycle, outro, gates and exit instead of running two bosses.
- Mirror actual host chest/drop identities and loot properties; suppress guest
  loot rolls and local grants, including duplicate native room chest creation.
  Replay completed static boss scenes on rejoin.
- Restore native Tab inventory action for assigned keyboard/gamepad input.
- Use host simulation timestamps and bounded enemy extrapolation for jitter bursts.
- Rebase large portal corrections absolutely and clear pre-warp prediction history;
  defer ordinary correction during native teleport-to-location states.
- Both players require protocol15/helperp15. Small update from1.3.5; extraction
  works on Windows and existing Proton installations without PowerShell.
- Experimental: controlled Direct UDP tests do not certify a complete boss run,
  Steam WAN, Proton runtime or rollback of every attack at500ms.

## [1.3.5] - guest motion, spike dash and wallet repair, 2026-12-08

- Reconcile against physics-body history with a dead zone and bounded correction;
  defer corrections during dash/fall, smooth camera displacement and interpolate
  remote players. Large teleports still align immediately.
- Respect the native airborne dash floor-contact state when checking spike attacks;
  walking into a spike and landing on one still cause host-authoritative damage.
- Preserve the live crystal wallet while decoding temporary GameData copies;
  apply shared host balances once, reject stale revisions and avoid replayed costs
  or pickup credits on guests.
- Cache unchanged shop, wallet and room snapshots with recovery heartbeats.
- Both players need protocol14/helperp14. Deliver as a small 1.3.4-to-1.3.5 update;
  existing Proton users extract it over the game without PowerShell.

## [1.3.4] - Steam startup/cancellation hotfix, 2026-12-08

- Require explicit SDK readiness after IPC authentication, with bounded startup,
  lobby and connection deadlines and diagnostic Steam InitEx errors.
- Move IPC writes, socket close, thread joins and helper process cleanup off the
  Unity UI thread. Leaving/cancelling remains responsive if the helper is stuck.
- Supervise native SDK startup and parent lifetime; a blocked/orphan helper exits
  independently instead of surviving the game. Both players need protocol13/helperp13.
- No settings/display changes. The unresolved spike-dash limitation remains.

## [1.3.3] - local experimental combat/room update, 2026-12-08

- Make player death/HP and ghost existence/soul count host-authoritative; follow
  the local ghost rather than the corpse and preserve native host resurrection.
- Repeat identified room/gate/wall/spike state for independent exploration and
  packet-loss recovery, including native gate sprites and blocking colliders.
- Limit continuous input to60Hz and player state to30Hz. Preserve reliable skill
  edges and their direction across overtaking motion packets; reconcile movement
  against acknowledged input history, with stale animation/snapshot repair.
- Preserve new-floor data received during loading and order replay after its scene
  boundary. Stream remote player/enemy animation phase and visibility.
- Spike-dash safety at high RTT still fails its native-host assertion. This preview
  does not certify complete hazard lag compensation or rollback.
- Both PCs need full1.3.3 (protocol12 / bridgep12); Proton Bash installer retained.

## [1.3.2] - local experimental relic shop update, 2026-12-08

- Extend authoritative stock identities, goods, prices, sale/currency flags and
  validated purchase requests to relic shops, including cursed relic purchases.
- Distinguish platinum relic unlocks from inventory grants; give runtime relics
  only to the buyer. Restore per-player inventory IDs when a wizard joins/rejoins.
- Include a Bash installer with backups/rollback and Proton instructions for Linux.
  Native Linux game/helper support is not included; actual Proton runtime untested.
- Require both PCs to install the full 1.3.2 update (protocol11 / bridge p11).

## [1.3.1] - local experimental shop fix, 2026-12-08

- Replicate host arcana stock, icons, prices, sale/empowerment/signature flags and
  currency. Disable independent client rolls and replenish/remove exact stock IDs.
- Guest purchases target the displayed stock revision; host validates ownership,
  scene, range and state. Duplicate or stale requests cannot buy another card.
- Distinguish platinum spellbook unlocks from gold purchases of equipped arcana;
  replay guest unlock notices and preserve personal-save isolation.
- Escape cancels native menus as well as opening pause. Hide the session panel
  during gameplay, retaining only a small latency label; F7 opens session actions.
- Both PCs need the full update: protocol10 and bridge wol-duo-1.3.1-p10.

## [1.3.0] - local experimental session update, 2026-12-08

- Online keyboard/mouse now follows the game's settings, including mouse attacks,
  F interaction, M map, Tab equipment and mouse aim. Local physical pairing stays separate.
- Host progress supplies session unlocks and starting profiles. Guests use temporary
  memory with save writes blocked; personal progress and loadouts return after leaving.
- Host snapshots reconcile shared gold, platinum, debt and run counters. Preserve
  wallet balances when another network wizard starts.
- Synchronize all six arcana slots, empowerment and overflow stock from host. Guest
  loadout requests are checked against host unlocks and existing grants; do not replay
  acquisitions over an already-applied authoritative loadout.
- Protocol 9 and bridge compatibility 1.3.0 require both PCs to install the full update.

## [1.2.3] - local experimental hotfix, 2026-12-08

- Reserve online slot 0 for the host's assigned controls and slot 1 for the
  network guest. Prevent native local joining of remote slots while waiting for
  the host, and hide native join panels on guests receiving host-owned spawns.
- Accept Space as shown by the native join prompt, alongside Enter and gamepad
  confirmation, without allowing it to claim the other player's wizard.
- Add real two-instance keyboard-queue tests that join through the actual panel,
  assert distinct wizard/device IDs and move each player separately on both PCs.

## [1.2.2] - local experimental hotfix, 2026-12-08

- Add Start run for the connected host and Waiting for host for the guest.
  Back preserves the connection; Leave lobby disconnects. Clear lobby overlays on
  world entry and prevent guests from starting a separate local run.
- Show only this PC's device profile online, with physical press-to-detect gamepad
  assignment and explicit keyboard instructions.
- Open Steam invitations in the rendered game process and explain unavailable
  Steam Overlay. Use the foreground system pointer over mod menus, restoring the
  game's pointer when they close.

## [1.2.1] - local experimental hotfix, 2026-12-08

- Restore native menu controls alongside Duo bindings, including arrow navigation,
  resolution selection, confirmation and cancellation in the original Options menu.
- Keep native input blocked behind device/session overlays and isolated from each
  wizard's assigned gameplay input.

## [1.2.0] - local experimental build, 2026-12-08

- Steam Relay transport for two players, with private lobbies, invitations, lobby ID
  entry and bounded message handling. The Steam SDK runs outside the old Mono game.
- Separate physical keyboard and gamepad profiles for each local player, shared
  action edges, hotplug/focus reset and a device assignment menu.
- New English device, online and session menus using the game's pixel type and a
  plum/ivory/gold palette. F6 opens device setup; F7 opens session controls.
- Tutorial rejoin restores the scene and wizard stream.
- A packaged Windows installer backs up replaced files and supports restoration.
- Verified local game tests and native Steam loopback tests; physical-device,
  two-account WAN Relay and full-playthrough qualification remain pending.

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
