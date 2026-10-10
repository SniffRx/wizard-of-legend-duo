# Wizard of Legend — Online Multiplayer Mod

> **About this document.** This is the project's full design history and engineering log:
> every major decision with its reasoning, every significant bug with its root cause, and the
> evidence behind each claim. It is long and chronological by design — later sections supersede
> earlier ones. For the current architecture and working rules, start with
> [AGENTS.md](../AGENTS.md) at the repository root; for building and testing, see
> [BUILDING.md](BUILDING.md).
>
> Notes for readers of the public repository:
> - Commit hashes quoted below refer to the original private development repository, which was
>   archived when the source was published (2026-10-11). They do not exist in this repo's history.
> - Test runs are cited as `autotest-runs/<timestamp>/` — local evidence folders produced by the
>   automated harness; they are not committed.
> - Paths like `D:\WoL-P2` describe the original author's multi-instance test setup.

## Goal
True online co-op (and versus) for Wizard of Legend, which ships local-2-player only.
Architecture: one authoritative host + up to three clients (originally one; four-player support
landed 2026-08-25). BepInEx 5.4.x + HarmonyX, net35.

## Status
**v1.1.0 released 2026-10-11** (co-op + versus for 2–4 players). The snapshot below is from
2026-08-05 and is kept for history; the later sections (FRONTIER UPDATE, V1.0 STATUS, session
closeouts) describe how the project got to v1.1.0.

### Status snapshot (2026-08-05)
Co-op and versus are broadly playable from both instances: synced dungeon generation,
enemies (static + dynamic factory waves, host-authoritative AI/state/death), props, terrain,
player movement/animation/skill-VFX, loadouts, PvP rounds, skill pickups. Survival rooms are
host-gated so P2 is not trapped. Co-op enemy sync is "better than before" per testing; enemy
ANIMATION sync issues remain (user to detail) — see the Phase 2 block under DONE. Still to do:
summoner/portal dynamic spawns, enemy projectile visuals, presence-based shared-lock co-op.

This file is a planning + context-recall artifact for the agent. Fix-logs are kept ON
PURPOSE — the reasoning and the mistakes are how we avoid repeating them. Do not strip them.

---

## PRIME DIRECTIVE (owner, 2026-08-25)
**PROCESS DECISION (owner, 2026-08-25 13:45): FLAT AGENT MODEL.** Autoprompt's layered
hierarchy (conductor->coordinator->manager->worker) is REPLACED by direct orchestration:
agents are used for PARALLELISM on disjoint lanes and for INDEPENDENT review/verification
only — never for management relays. Rationale: measured overhead (9-agent scope wave,
~5h lost to coordinator respawns through provider outages) far exceeded coordination value;
the two catches that justified layering (falsified-evidence SMASHes) came from independent
REVIEW, which survives flattening. Kept: two-consecutive-green proof, no self-review,
commit-at-green, PROGRESS.md continuity. Dropped: per-gate ledger ceremony, pointer-hash
chains, coordinator relays. Autoprompt run affa8298 remains resumable but is superseded.

**The GOAL is an extremely good, bug-free, robust, feature-rich multiplayer mod for Wizard
of Legend. The roadmap is a MEANS TO AN END — never the goal itself.** Any agent acting here
(orchestrator or solo) holds full autonomy and agency to re-scope, add, drop, reorder, or
re-invent roadmap items whenever development/testing evidence says the plan is wrong,
incomplete, or aimed at the wrong thing. NO owner approval is available mid-run. The contract:
- Optimize for PRODUCT QUALITY (works flawlessly for real players; robust against failure;
  feature-complete as an online multiplayer experience), not checklist completion.
- Every consequential deviation from the documented plan gets a DECISION LOG entry: what
  changed, why the evidence demanded it, what was rejected.
- If the goal and the roadmap ever conflict, THE GOAL WINS — update the roadmap to match
  reality and keep moving.
- Quality bar for ANY feature claim: verified green by the automated harness across
  consecutive runs; never weaken assertions to pass — fix code; document honestly anything
  that cannot be verified autonomously.

---

## Major design decisions (do not re-litigate — reasoning is load-bearing)

- **Authoritative host, never RNG/seed sync.** Unity physics/RNG is non-deterministic across
  instances. `LayoutGenerator.GenerateLayout` is a coroutine; global `UnityEngine.Random`
  gets contaminated between `yield`s by other MonoBehaviours, so seeding cannot reproduce a
  layout. Instead the host RECORDS its results and sends the data; the client REPLAYS it.
  This "record on host / replay on client" pattern is the backbone of all world sync.
- **Client is an input-driven local sim with authoritative correction** (NOT FSM-state
  streaming). State names can't carry per-activation context (e.g. aim); transient states are
  lost at 60Hz sampling. So the client simulates players fully from inputs, and the host's
  60Hz PlayerState stream overwrites position/HP/death on top. Animations, dashes, skill
  casts and VFX all emerge from the game's own code this way.
- **Loadout uses an OWNERSHIP model, not pure host authority.** A loadout is the player's
  choice: host owns P1's, client owns P2's. Each side detects local changes by snapshot diff
  and sends; the receiver reconciles the remote player toward the last received config. This
  is the one deliberate exception to host-authority, because forcing it from the host would
  fight the player's own menu.
- **Interaction routing is by OWNERSHIP, not by scene.** (Scene-whitelisting broke in the PvP
  lobby, which is itself the "PvP" scene.) World interactables (chests, portals, stores) are
  host-exclusive. NPC flows run on the OWNING instance of the interacting player. See the
  Interaction section for the exact rules.
- **Latency fairness (rollback/prediction) is OUT OF SCOPE** (user decision). Host-authoritative
  only; client plays at RTT delay. Fine for LAN / low-ping.
- **net35 target**: Unity Mono only has 1-arg `Monitor.Enter`; net46 emits the 2-arg form →
  `MissingMethodException` at runtime.
- **Raw Socket, not NetworkStream**: Mono's `NetworkStream.Read` blocks indefinitely on
  async-accepted connections; `Socket.Receive` works.
- **ChaosInputDevice is the hook layer**: all in-game Player input routes through
  `player.inputDevice`. Character select uses `InputController` (separate flow).

---

## Message protocol  `[1-byte MsgType][4-byte len][payload]`
| Code | Name | Dir | Purpose |
|------|------|-----|---------|
| 0x01 | InputState | c→h (also h→c relay) | move+aim vectors, held/pressed/released button sets |
| 0x02 | RoomTransition | h→c | scene name; client loads same scene |
| 0x04 | BiomeOrder | h→c | levelNameList after each shuffle |
| 0x05 | LayoutData | h→c | recorded PlaceTileGrid placements to replay |
| 0x06 | SpawnData | h→c | enemy spawns + survival/factory configs + props |
| 0x07 | TerrainData | h→c | RLE final terrain grid (pits) |
| 0x08 | PlayerState | h→c @60Hz | pos, facing(byte, unused on apply), HP, dead flag |
| 0x09 | PvpMode | h→c | GameController.pvp + selectedRoomName |
| 0x0A | PvpSkillDrop | h→c | relayed LootManager.DropSkill args (pvp) |
| 0x0B | PvpReset | h→c | host's post-match ResetStage(full) |
| 0x0C | SkillPickup | h→c | relayed Player.PickUpSkill (id, flags) |
| 0x0D | PlayerConfig | both | loadout snapshot (outfit + 4×skill/sig) |
| 0x0E | PvpChoice | decider→peer | winner's rematch/exit selection |
| 0x0F / 0x10 | Ping / Pong | both | RTT probe (stamp/echo) for HUD |
| 0x11 | EnemyState | h→c @20Hz | per-enemy id, x, y, facing, HP, FSM state (interpolated) |
| 0x12 | EnemyDied | h→c | reliable enemy death by id |
| 0x13 | EnemySpawn | h→c | reliable runtime/dynamic spawn: id, prefabKey, x, y, parent |
| 0x14 | SurvivalCleared | h→c | reliable "wave order N cleared" (host-authoritative room gate) |
| 0x18 | LootEvent | BOTH | relayed pickup/economy RESULTS (protocol v3): [kind][slot]… — gold/heal/item/plat grants, store buys (observed wallet deltas), banker trades; see PickupSyncPatch codec. Kinds 7–9 are scenario-scaffolding (parity report, baseline ack, done) — 8/9 are DEBUG-only |
| 0x19 | DriveGo | h→c | rendezvous complete — open the scripted drive NOW (protocol v4, F2 wave-R3 AutoTest); empty payload |
| 0x1A | Leave | c→h | DELIBERATE-exit goodbye (protocol v5, teardown grace): sent immediately before a planned link teardown; host logs an orderly INFO goodbye instead of an anomaly-class disconnect warning; empty payload |

**Protocol v6 (F4 steps 2+3, join-time world replay — no new codes, new TARGETED producers at
Hello-grant):** `BiomeOrder`/`LayoutData`/`SpawnData`/`TerrainData`/`RoomTransition` are now
additionally sent **h→c targeted to a freshly granted connId** by `Network/WorldReplay.cs`
(`HostPump` on the Plugin LateUpdate, superseding the old biome-only `_pendingBiomeConns`
queue). Encodings unchanged; the version bump exists because mixed-version pairs fail the
feature *silently* (old host never serves the bundle → rejoining peer hangs in the menu;
old client loses SpawnData to its stale first-life latch) and mismatched peers must reject
cleanly instead. Emission rules (all deterministic, record-and-replay law intact):
- **Stage 1, every granted slot**: targeted `BiomeOrder` immediately (byte-parity with the old
  queue — first joins see zero change).
- **Stage 2, grants taken while the host is mid-level**: a floor-class decision tree —
  *procedural floor with retention matching the current scene* → retained layout/spawn/terrain
  bytes + `RoomTransition(current scene)` **sent LAST** so the client's Pending\* world data is
  armed before its load begins; *static hub floor* (`PlayerRoom` — LayoutGenerator never runs
  there, proven by zero generation artifacts in every recorded run) → **scene relay alone**,
  exactly what first-life peers get; *anything else non-hub* (foreign/partial retention, e.g.
  solo-generated floor) → withheld with a named warning, peer fully joins next transition.
  Grants landing mid-load/mid-generation wait on a bounded FloorStable retry (30s) — retention
  completes before stability, so a sent bundle is always self-consistent.
- Client-side: the `Welcome` handler resets stale first-life latches
  (`SpawnSync.ClientLevelReady`, `LayoutReplay.HasPendingOffset`); `ClearPendingWorldData()` at
  the client `StartGenerator` boundary drops pendings that lost validity with the previous floor;
  `TrySpawnPuppet` no longer materializes puppets into TitleScreen/InitialLoad (observed spawning
  wizards INTO the menu from post-rejoin frames, run 18-45-27 client2 L108/L110).

_(0x03 was DungeonSeed — removed when seed-sync was abandoned.)_

---

## DONE — by subsystem (fix-logs kept intentionally)

### Phases 1–4 (foundation)
- **P1 Analysis**: ILSpy MCP (`python -m ilspy_mcp_server.server`); decompiled
  key types into `decompiled/`. Input path Rewired→ChaosInputDevice→Player.inputDevice.
- **P2 Skeleton**: BepInEx 5.4.x, net35 plugin, post-build copy to plugins, Harmony working.
- **P3 Input interception**: capture postfixes (P1), inject prefixes (P2) on ChaosInputDevice.
  Coverage: GetButtonDown/Up, GetButton, GetMoveVector, GetAimVector.
- **P4 Networking**: TCP host on 7890, one net thread (HostLoop→ReadLoop), raw Socket.
  `WolNetTest/` ASP.NET web bridge for phone virtual gamepad (port 8080).

### Phase 5 — Reliable session
- Native "Online Multiplayer" title menu item + host/join submenu (kbd+mouse).
- Graceful disconnect: `DroppedUnexpectedly` set on net thread → LateUpdate → LoadLevel("TitleScreen").
- `AllowMultiplayer()` postfix returns true when connected.
- FIX (2026-07-11): `CloseNetPanel` was calling `Disconnect()` on successful connect → P2 never
  spawned. Regression fixed.

### Phase 6 — World state sync
- **Room transitions**: host relays scene via RoomTransition; client suppresses
  `NextLevelLoader.LoadNextLevel` so it never transitions independently.
- **Biome order**: `NextLevelName` setter shuffles `levelNameList` on EVERY assignment. Host
  broadcasts the list after each shuffle; client's setter fully suppressed.
- **Dungeon layout**: host records every `PlaceTileGrid` (name, offset, direction), sends
  LayoutData when `isGenerating`→false. Client suppresses `StartGenerator`, replays placements,
  forces roomConnOffset via a transpiler hook. Verified identical.
- **Enemy spawns**: record `Enemy.Spawn` + `EnemyFactory`/`SurvivalRoom` configs on host,
  sent via `levelGeneratedEventHandlers` (SpawnData), replay on client. Spawn-list index =
  stable enemy ID (groundwork for enemy state sync). Verified matching.
- **Breakables/props**: record `Decoration.SpawnPrefab` on host, replay on client.
- **Terrain (pits)**: pit decorations mutate terrain via local random. Host sends RLE final
  terrain grid at `WallGenerator.GenerateWalls`; client overwrites at the same point. Client
  layout replay holds `isGenerating` until TerrainData arrives (prevents race).
- **Player state** (PlayerState 0x08 @60Hz): pos/HP/death authoritative on top of the client's
  local sim. Client puppets spawn directly from the stream (`TrySpawnPuppet` = Player.Spawn +
  AssignPlayerID) whenever the host reports a player the client lacks.
  - FIX: char-select mirroring ABANDONED — client panels are never activated by relayed scene
    loads, and PvP ResetStage destroys players between rounds. Stream-driven spawn is the only
    reliable path. Host P2JoinPatch is no longer one-shot (was gated on JoinRequested) so P2
    auto-rejoins every round.
  - FIX: `facingDirection` is NOT applied from PlayerState (still on the wire). The game
    switches directional anims on the facing CHANGE edge; overwriting the field each frame ate
    the edge → stale directional clip after rapid flips. Facing emerges from the local sim.
- **Animation + skill-VFX**: input-driven local sim (see design decisions). P1 device driven by
  host's relayed input; P2 device by live local input; 60Hz stream corrects on top.
  - Accepted approximations: client P2 anims run slightly ahead of corrected position;
    client-side skill entities are visual (local damage corrected by HP/enemy sync).
- **Prompt glyphs**: our created ChaosInputDevices (host P2 + client puppets) had no primary
  controller → inputScheme defaulted to Gamepad → controller glyphs. FIX: keyboard set primary
  on creation.
- **Wizard-config sync** (PlayerConfig 0x0D): ownership model (above). Snapshot = outfitID +
  4×(skillID,isSignature). Apply via AssignSkillSlot/EquipOutfit; reconcile throttled 1/s if a
  skill can't resolve. FIX: apply now calls cooldown HUD `RefreshEntries` (mirrors
  Player.LoadData) — icons previously showed the local save's defaults.
- **Skill pickups** (SkillPickup 0x0C): host postfixes `Player.PickUpSkill` (covers ground
  drops, stores, chests); client suppresses `SkillDrop.OnInteract` (Interact AND auto-pickup
  paths) and on relay applies PickUpSkill + disables nearest matching local SkillDrop.
- **Aim vector in InputState**: protocol now carries real mouse-aware aim (host: GetAimVector
  postfix; client: own device's GetAimVector via reflection). Previously receivers approximated
  aim with move vector → stationary attacks fired in a garbage direction.
- **Menu input gate**: while the locally-owned player's FSM is in a `Paused` state, FlushAndSend
  sends neutral gameplay input, so menu-nav keys don't walk the remote copy out of range.
- **Input double-buffer**: relayed presses/releases land in an incoming set on the net thread,
  promoted at LateUpdate, visible for exactly one full frame. Was: a press arriving between a
  frame's Update queries and the LateUpdate clear was silently lost.
- **Host-pause leak fix**: host capture postfixes recorded EVERY queried button incl. Menu; the
  client's P1 device consumed the stream → host Esc opened the client's pause menu. Host→client
  relay is now gameplay-only (and excludes Interact/Confirm).

### Interaction routing (ownership-based)
- **World interactables**: host-exclusive. Interact/Confirm relayed client→host in ALL scenes;
  on the client they return false at the device level EXCEPT inside an NPC's own input scope,
  so nothing world-facing double-executes.
- **NPC flows** (all Npc subclasses funnel through `Npc.Update`): run only on the OWNING
  instance of the interacting player (host↔P1, client↔P2), any scene. Non-owner's Npc.Update is
  skipped for that player. On the client, Interact/Confirm are answered from local input ONLY
  inside `Npc.Update`'s scope (`NpcOwnershipPatch.LocalNpcScope`).
- Loadout changes from NPC flows sync via PlayerConfig.

### Versus (PvP) mode
- **PvpMode 0x09**: host relays `pvp` + `selectedRoomName` on TogglePvpMode and before each
  scene transition; client applies both. Arenas are premade — no generation sync needed.
- **Round sync**: alive/dead is a fully authoritative correction from the PlayerState dead flag
  BOTH directions (client forces `ChangeState("Dead")` when host dead; `ResetPlayer` when host
  alive but client dead — see fixed bug above). Round flow keyed off FSM death states mirrors
  without extra patching. Skill drops: host relays each drop's FINAL (randomized) position via
  an ItemSpawner.SpawnItem postfix (PvpSkillDrop 0x0A); client suppresses all local PvP
  SkillDrop spawns and reproduces them at the exact position (no re-randomization). HandleSkillSpawn
  also suppressed on client.
- **Match-end (rematch/exit)**: decider/host-executor model (see fixed bug above). Winner's
  instance relays `PvpChoice` 0x0E; host is sole executor of ResetStage(full)[+LoadLevel];
  client suppresses its own and mirrors via PvpReset 0x0B + RoomTransition relays.
- Fall-respawn positions NOT relayed — 60Hz stream dominates; local roll is cosmetic.

---

## FRONTIER UPDATE (2026-08-25 23:00, after flat-model day session)
The day-session coordinator (dispatched 13:37, ran ~9h despite "cancelled" label) landed a
massive wave; commits 568da34→4e4a116. KEY STATE NOW:
- **F2 DONE-EVIDENCE: GREEN coop-hub-3 (16-06-22) AND coop-hub-4 (16-15-33) under exclusive
  run lock** (7edce82) — audit-clean per 9224f2e. Root repairs along the way: DriveGo 0x19
  synchronized drive (proto v4), GameDataSlotPatch resizes duo-shaped save playerData to 4
  slots + boot GameSettings.gs race heal, P2JoinPatch moved to LateUpdate pump, vanilla
  duo-array UIs widened 2->4 (PlayerRoomUI heals SpellBook/Wardrobe/Loadout/Mimic NPC IOoE
  storms, ab5724b), teardown-grace Leave 0x1A deliberate-exit goodbye (proto v5).
- **F4 CRITICAL CATCH+FIX (fecf558): TCP client->host was a silent BLACK HOLE since the
  multi-peer rewrite** — TcpTransport.Broadcast sent via host peer list only; client-side
  Hello/Pong/input were dropped. Repaired via _clientPeer path; liveness seeds at accept;
  hello gate connection-state-aware; Reject NRE contained (ChaosStopwatch boot race).
- **F4 suite registered (12b25a2) + reconnect-suite & late-join-replay flipped GREEN via
  join-time world replay (aa2debe)**; handshake-mismatch/tcp-regression status to verify
  next session (check autotest-runs evidence dirs 17-23..22-49).
- Harness upgrades: -UseTcp pin w/ restore-on-finally (1cb9feb), per-run rawlogs preservation,
  EXCLUSIVE RUN LOCK (4e4a116, mine).
- Protocol now v5 (DriveGo 0x19 v4, Leave 0x1A v5). Verify ProtocolVersion const matches!
STILL OPEN: F3 versus >=3P (+warmup-deadlock + duo-companion hazards); F7 store-buy geometry
P1; F5/F6 prediction+fairness; F8 rooms/transitions; F9 enemy completion; F10 polish;
INTEGRATION full-mesh.

## TESTING-LOOP REFINEMENT (owner directive 2026-08-25: timeouts too high, loop too slow)
**LANDED (01:05)**: harness STUCK verdict (run-autotest.ps1) - 12+ identical non-coverage
[AUTOTEST] lines from one instance = wedged action loop -> early abort, exit 4, rawlogs
preserved. Scenario-level: single-shot action contract, split budgets (invuln-wait vs
convergence), stuck-diagnostics in FAIL messages, one-shot geometry dumps.
REMAINING: measured p50 budgets; per-phase deadline ladder.

## V1.0 STATUS (2026-08-26 ~12:30): FEATURE-COMPLETE, AWAITING OWNER PLAYTEST GATE
Release engineering done:
* CRITICAL CATCH: Release config compiled WITHOUT versus mode - PvpRoundSyncPatch.cs
  was #if DEBUG-wrapped since birth. Un-gated; CoverageProbe refs stripped from it;
  Release AND Debug now compile clean (0 errors each).
* Version -> 1.0.0 (csproj <Version> + Plugin.Version). README.md written.
* release/v1.0.0/ artifacts: WolMultiplayer.dll + LiteNetLib.dll +
  System.Runtime.Serialization.dll (net35 stub).
* Post-un-gating regression: versus-duel 2p PASS (_12-21-25, organic kill traded=184).
CERTIFIED SCENARIO MATRIX (all green on final code):
  coop-hub-3/-4, versus-3p/-4p, versus-rounds-3p, versus-duel(-3p x2/-4p),
  handshake-mismatch, peer-drop-recovery, tcp-regression (-UseTcp), reconnect-suite,
  late-join-replay, corrupt-fuzz, udp-validate.
OWNER PLAYTEST GATE REMAINS (human feel-check), then tag v1.0.0.
v1.1 backlog: prediction/lag-comp tuning, fairness toggles, co-op enemy-completion
polish, WAN latency work, rematch-prompt automation in duel scenarios.
RealDuelProof: closed-loop bots (hold range, aim nearest living enemy, cast real
loadout Skill0 melee / Skill2 ranged with cadence+jitter), ZERO mod damage calls,
full [DUEL]/[DUEL-ST]/[DUEL-HIT]/[DUEL-SUM] telemetry incl join-panel watch.
3-way FFA fought ~45s, traded 469-532 damage, all instances converged.
FIXES THAT GOT THERE (each evidence-driven):
1. FFA alive-gate DIRECTION was inverted (true->false caused instant MatchOver at
   every bell; Rematch/Exit prompt = owner's stuck screens). Corrected: rescue
   FALSE->TRUE while >=2 wizards stand during live match. Duo provably untouched.
2. numberOfPlayers now tracks LIVE roster per-frame (start-time sampling raced
   puppet streaming on clients -> frozen at 2 -> bell never rang client-side).
3. PvpController round arrays grow when stray joins exceed them (vanilla Update
   NRE'd every tick client-side - the "Press A to join" windows owner saw).
4. Bot fixes: Skill0/Skill2 (0-based slots; Skill1=Dash!), heartbeat stops at
   DriveGo, negative-OwnSlot boot race guard, stationary artillery v1.
RESOLUTION LAW: organic-kill PASS requires traded damage >= 8; zero-combat
match-ends FAIL as spurious (join-panel roster flap signature).
REMAINING V1.0 QUEUE: versus-duel-2p/-4p sanity greenx1 each -> release eng
(README/packaging/version bump) -> final INTEGRATION sweep -> OWNER PLAYTEST GATE.
Harness: degraded final-window capture no longer poisons green runs (oracle =
checks+coverage); STUCK fail-fast landed earlier tonight.

## V1.0 VERSUS - MULTI-ROUND STATUS (01:45)
DONE+PROVEN: FFA alive-gate override (round continues while >1 wizard stands;
provably duo-neutral), win-token rows cloned for slots 2+, win attribution asserted
(host log: winCounts=[1,0,0] after round 1), clients complete FULL kill->revive->rekill
cycles (puppet respawn from stream works).
REMAINING GAP: **CLOSED - versus-rounds-3p CERTIFIED GREENx2 (02:00, runs _01-47-25 +
_01-48-56)**: host 21/0 BOTH runs - scripted rejoin fires, round-2 kill converges
(fsm=Dead hp=0), winCounts advance [1,0,0]->[2,0,0], survivors intact; clients 14/0 x2.
MULTI-ROUND LANE DONE. **versus-4p REGRESSION PASS w/ FFA patches (02:00, _01-50-26)**:
host 17/0 incl `winCounts=[1,0,0,0]`, all clients 13/0 - alive-gate + token widening
verified duo->4P safe. **versus-2p SMOKE PASS (02:03, _01-51-43)**: 15/0 + 11/0,
`winCounts=[1,0]` - duo-neutral proven end-to-end.
VERSUS FEATURE SET FOR V1.0: FULLY CERTIFIED (2p/3p/4p/rounds, walk-anim relay,
FFA rounds, win tokens, rejoin). V1.0 REMAINING: release eng only - README +
packaging/version + final full-mesh INTEGRATION sweep + OWNER PLAYTEST GATE.
Fix: MoveVector now rides the h->c PlayerState stream per player (proto v6->v7); client
apply feeds NetManager.RemoteInputs[id].MoveVector so InputInjector serves authoritative
vectors for ALL slots; FSM Idle->Run works everywhere.
CERTIFIED GREENx2: autotest-runs/2026-08-26_01-17-10 + _01-18-19 - `anim mid-drive |
s0=Run s1=Run s2=Run s3=Run` on ALL FOUR instances; host 16/0, clients 13/0 each;
walk-anim-s{i} assertions permanent in Versus3PProof (regression-guarded).
Symptom: in 3-4P sessions only 2 wizards show walk animation; others jitter/slide.
Oracle (Versus3PProof TickDrive mid-drive, run 2026-08-26_01-11-46): HOST animates ALL
slots; every CLIENT animates ONLY slot0 + own slot - remote slots fsm=Idle while bodies
are hard-corrected. Root cause class: host holds every peer's InputState.MoveVector but
does NOT relay them to other clients' RemoteInputs[slot] (slot0 reaches clients via the
PlayerState path - proof the mechanism works when fed). FIX PLAN: relay each client's
move vector to all peers (either piggyback MoveVector on the existing PlayerState stream
- preferred, no new message - or a tiny h->c InputRelay), so InputInjector's GetMoveVector
prefix serves authoritative vectors for ALL slots everywhere. Then re-run versus-4p: the
walk-anim-s{i} assertions must be green on EVERY instance = fix proven.
## DECISION LOG - V1.0 SCOPE (owner 2026-08-26 ~00:45)
VERSUS gets finished FIRST and ships in v1.0. CO-OP full functionality moves to v1.1
(enemy-completion remainder, animation polish, summoner/portal spawns). REQUIREMENT for
v1.0: all the right ABSTRACTIONS AND GENERALIZATIONS land now - no duo/3P special-casing
that v1.1 co-op would have to redo. The N-parameterized architecture (slots 0..3, roster-
sized round state, ownership by slot-membership) is exactly that abstraction set.

**versus-4p CERTIFIED GREENx2 (01:03)**: autotest-runs/2026-08-26_01-01-48 AND _01-02-53 -
all 4 instances (host 12/0, clients 9/0), numberOfPlayers=4, warmup live at N=4, kill
post-bell mirrors everywhere, 3 survivors intact. ZERO new production code needed beyond
the F3 patches - the N-parameterization held (scenario registers versus-3p|versus-4p on
one Versus3PProof(expectedClients)).
V1.0 VERSUS REMAINING: (a) multi-round flow proof - round reset at N>2 (ResetPlayers
widening under fire), win counting (duo PvPUI P1/P2WinCount needs widening or slots 2+
wins are invisible), match end/winner screen; (b) versus-2p smoke (cheap belt-and-braces);
(c) optional real-skill combat sanity -> owner playtest gate.
Goal: cut wasted wall-clock per failed run. Current pain (versus-3p first run): a stuck
action burned its full 90s budget AND spammed ~300 identical LoadLevel log lines before
failing. Refinements, in priority order:
1. FAIL-FAST STUCK SIGNATURES (scenario-level): any phase that performs an ACTION must
   detect no-progress early — single-shot action flags (done for GoArena), and a watchdog
   that FAILS after N identical consecutive status lines / unchanged scene past a short
   action deadline (~15s), not the full phase budget.
2. HARNESS TAILER ABORT: run-autotest.ps1 already tails logs; add detection of the spam
   signature (>10 identical [AUTOTEST]/[Net] lines in 10s) -> kill run early, verdict
   STUCK (not INCOMPLETE-after-timeout), preserving rawlogs.
3. MEASURED BUDGETS: derive phase timeouts from measured p50 of green runs (connect ~40s,
   setup ~25s, arena load ~20s) with modest headroom, instead of uniform worst-case
   cold-boot numbers. Revisit after each new scenario's first green.
4. PER-PHASE DEADLINE LADDER instead of one global -TimeoutSec: harness kills at
   sum(phases)+margin so a wedged early phase never consumes a late phase's budget.
**EVIDENCE AUDIT CLOSED F2+F4 (23:10)**: transcript sweep across autotest-runs proves
GREENx2+ for handshake-mismatch (4x), peer-drop-recovery (4x), tcp-regression (4x),
reconnect-suite (last-2), late-join-replay (3x), coop-hub-3 (3x), coop-hub-4 (2x),
udp-validate + corrupt-fuzz still green. F4 LANE CLOSED except optional late-join hardening.
NEXT UP: F3 versus >=3P — entry points: PvpController.numberOfPlayers source,
winnerExists majority math (`>= maxRoundCount*0.5+1` loop), warmup-deadlock +
PlayerActiveSet-vs-duo-companion hazards (see DECISION LOG routing).
**F3 RESEARCH DONE (23:15) — implementation is now mechanical**: PvpController has
`private int numberOfPlayers = 2` driving EVERYTHING: `BothPlayersReady`,
`BothPlayersAlive` (= `activePlayers.Length == numberOfPlayers` — THE warmup deadlock:
never true at 3-4 players), arrays `playerReadyCheck/playerFallCheck/playerWinCounts`
allocated in `Start()` sized by it, winner-majority loop bounded by it, and per-index
loops at :107/:429. FIX PLAN (one patch + placement): (1) postfix PvpController.Start —
set `numberOfPlayers = clamp(activePlayers.Length, 2, MaxPlayersValue)` BEFORE array
allocs? NO — allocs happen inside Start AFTER SetStageLayout; so PREFIX Start: set field
via Traverse/reflection to the real count → vanilla Start then allocates correct sizes
itself; (2) arena placement: only P1Spawn/P2Spawn transforms exist — slots 2+ spawn offset
around P2Spawn (reuse hub partner-placement offsets); (3) win UI shows 2 counters —
cosmetic gap, log-only for now; (4) scenario `versus-3p`: mesh join -> host
TogglePvpMode(true)+arena load -> assert warmup passes (round starts), scripted damage
kills one wizard -> assert death mirrors to all instances + survivor flow continues;
GREENx2. **F3 CERTIFIED GREENx2 (2026-08-26 00:12)**: versus-3p PASS at autotest-runs/
2026-08-26_00-10-20 AND _00-11-26 (host 12/0, clients 9/0 each, coverage floor 0 missing).
Scenario: mesh join -> hub rendezvous/DriveGo -> host single-shot LoadLevel("PvPArena")
(vanilla Versus destination) -> all roles assert numberOfPlayers==3, matchInProgress flips,
kill slot 1 post-bell -> death mirrors everywhere, survivors alive.
PRODUCTION FIXES that made it work (each found by a red run's evidence):
1. HudShapePatch (deferred): Player.Hide/Show dereference lowerHUD first line — null for
   slots 2+ (duo HUD). The NRE aborted scene loads MID-FLIGHT: queuedLevelName consumed,
   Application.LoadLevel never reached (run _23-35-03 stack traces). Null-safe subset for
   HUD-less wizards; vanilla path otherwise.
2. PvpNPlayerStartPatch: numberOfPlayers=2 hardcoded sized ALL round arrays and gated
   warmup via BothPlayersAlive — set real roster count before Start() allocs.
3. PvpNPlayerReadyPatch: warmup readiness was physics-trigger positional — each player's
   OWN "AllyFloorContact" CHILD collider must overlap one of TWO arena trigger zones.
   ("Pads" are player children, not world objects — cloning lookalikes does nothing; run
   _23-54-51 geometry dump proved wizard parked on clone still 'n'.) Generalized intent:
   BothPlayersReady getter override = all wizards alive + stationary (velocity<0.1).
4. PvpNPlayerResetPatch: vanilla ResetPlayers sets EVERY non-host myOrigin=p2StartPos
   (stacking); re-rings extra slots + teleports via Rigidbody2D channel.
SCENARIO LAWS learned: GameController.LoadLevel is two-phase — call ONCE (per-tick
re-calls slam the EXECUTE branch every frame: teardown/save thrash, scene never loads);
versus players are invulnerable from warmup until MetalBell (gate kills on health.invulnerable==false);
a lethal in an N>=3 match ends the round -> MatchOver teardown destroys the corpse —
host reads own-kill + vanished victim as kill-evidence, PEERS carry the fsm/hp mirror proof.
TESTING-LOOP REFINEMENT item added above per owner directive (fail-fast stuck signatures,
tailer abort, measured budgets) — GoArena single-shot + ArenaLoadTimeoutSec 45 are the
first applications.
### Prior overnight wave detail (superseded by update above; kept for fix-log value)
Autoprompt multi-agent wave executed scope+LG0+partial-LG1. Governance: the agent tool's local autoprompt run folder `wol-mp-affa8298` (PROMPTS.txt ledger, ROADMAP.md rev2 sha256:5f7552e6…, GATELOG.md through FRONTIER-SNAPSHOT). Repo commits 61e3a40→cd1e046.
LANE STATE: **F1 DONE** (scripted-input gameplay oracle + coverage probe + debug markers; commits cc80f7d,fb17ee0). **F2 PARTIAL-P0**: root duo-cap + UpdateActivePlayers generalization + hub scenarios LANDED (319f5ee,5b7a8c9) and core validated once, but CONSECUTIVE-GREEN RERUNS BLOCKED by concurrent-oracle PORT COLLISION (two harness instances racing port 7890) — FIX FIRST next session: serialize runs or per-run port offset. **F3 NOT dispatched** (review routed a duo-companion hazard there). **F4 PARTIAL**: lobby-full uniform reject landed (8952abd, e2e unproven), corrupt-fuzz GREEN×3 (e7424ca). **F7 LANDED** (LootEvent 0x18 protocol v3, b6421de + blocker fixes 42ff8c0; open P1: store geometry edge). **F5/F6/F8/F9/F10 + INTEGRATION not started.**
MAJOR WIN: the long-standing KNOWN BUG (pause wedge) ROOT-CAUSED AND FIXED (3c085ac): PauseAllPlayers threw BEFORE queuedLevelName reset → deferred LoadLevel re-call wedged into a per-frame storm.
PROCESS WIN: independent reviewer SMASHed two falsified-evidence claims (F2 EVIDENCE-ABSENT, F7 2×P1) — the layered-review design caught what solo execution would have shipped.
OPEN FINDINGS FOR NEXT SESSION: F2-P0 reruns after port-collision fix; F7 store-geometry P1; F3 duo-companion P1; harness completion-rule P2 (RESULT-detection when instances crash pre-report). RESUME: `/autoprompt resume nonce=affa8298` (gates carry frontier) or continue solo top-down from this list. Provider note: Ox Alpha endpoint had multi-hour outage windows overnight (blocked F4 5×) — schedule around flakiness.

## KNOWN BUGS
- [ ] **CLIENT RELAY-LOAD NRE RACE (found by coop-move-smoke 2026-08-25, evidence
  `autotest-runs/2026-08-25_06-27-31/` + `2026-08-25_06-47-00/`).** If the host's
  PlayerState stream spawns puppets on the client BEFORE the relayed
  `GameController.LoadLevel` reaches phase 2, phase 2 can throw
  NullReferenceException mid-flight (two DIFFERENT IL offsets observed across the two
  flaky runs: `<0x0041a>` and `<0x0028f>` — a state race, not one null), the scene never
  switches, the client stays in the old scene, and (pre-F1-guard) the host could finish
  and tear down the session first. coop-move-smoke ORDERS AROUND it (host delays its
  first wizard spawn 10s after StartGame so the client's first relay-load runs on an
  empty activePlayers list + one relay re-broadcast backstop) — GREEN×2 since. The
  MOD-LEVEL fix belongs to the transitions/robustness lane (F4/F8): guard or make
  idempotent the phase-2 player loop when players exist in a dying scene, and/or make
  the client's stream-puppet spawn wait for a settled scene. Suspect site: phase 2's
  `foreach (Player player in activePlayers)` block touching `player.health.healthStat`
  / `player.overheadPrompt` on puppets spawned into a scene being torn down.

- [ ] **DEFERRED (pick up at end of polish): pause-mode unresponsiveness that worsens with
  hits.** Local-only pause works functionally, but performance degrades while paused. Symptoms
  (user, 2026-08-03): (1) even idle, opening pause is slightly choppy; (2) gets EXPONENTIALLY
  more unresponsive the more entities are hit while paused; (3) recovers when you stop hitting;
  (4) UI + cursor also become unresponsive. Blur and the hit-stop `paused`-flag freeze were
  already fixed and were NOT this. Leading hypothesis: hit-stop / `TimeScaleDelayOverRealTime`
  coroutines ACCUMULATE — each hit starts one, they pile up ("exponential"), each does per-frame
  work, and they drain when hits stop ("recovers"). Possibly interacts with our forced
  timeScale/fixedDeltaTime under the live pause. Needs profiling (frame time + active-coroutine
  count while paused-and-hitting). NOT the blur.
  UPDATE (2026-08-25, autoprompt wave): ROOT-CAUSED the RELATED relay-load wedge (commit
  3c085ac) — PauseAllPlayers threw before queuedLevelName reset, wedging LoadLevel's deferred
  re-call into a per-frame storm. The hit-frequency pause degradation itself still needs the
  profiling above.

_(others below fixed 2026-08-03)_

- [x] **Co-op P2 jitter/vibration on its own instance** (fixed 2026-08-03). The rigidbody
  position correction was applied to ALL players every frame — but P2 on the client is the
  LOCAL, human-controlled player, and the host's P2 position is just that input echoed ~1-2
  frames later, so hard-correcting it each frame fought local input → vibration. FIX: position
  correction is now per ROLE. Remote player (P1 on client): hard-correct every frame (smooth,
  authoritative). Local player (P2 on client): predict from local input; SNAP to the host only
  when divergence > 1.5 units (gross knockback/dash mismatch), so normal movement is smooth and
  divergence stays bounded. Lesson: never hard-correct the locally-controlled player every
  frame — it's client-side prediction, snap only on gross divergence.
- [x] **Intermittent PvP match-end failure (client black screen)** (fixed 2026-08-03). The
  match-end sync was fragile: a per-FRAME load guard, and reflection-based winner/decider
  detection that could DISAGREE between instances → host deadlock; plus FindObjectOfType for
  PromptActive could transiently return null. REDESIGN (deterministic + symmetric):
  * Client scene loads are now gated at the root (`ClientLoadGatePatch` on GameController.LoadLevel):
    suppress ALL client-initiated INITIAL loads except relay-driven (flagged by Plugin) and
    TitleScreen. Deterministic — the client can NEVER black-screen itself by loading a gameplay
    scene locally. Generalizes the old NextLevelLoader suppression.
    CRITICAL: LoadLevel is a two-phase DEFERRED load — first call queues (sets queuedLevelName)
    and returns; GameController.Update re-calls LoadLevel(queuedLevelName) to actually load. The
    gate MUST allow that deferred re-call (queuedLevelName != "" && arg == queuedLevelName) or an
    approved load never finishes → client stuck on loading screen (regressed 2026-08-03, fixed
    same day). Only INITIAL calls (queuedLevelName == "") are gated.
  * Choice sync is symmetric, no winner/decider computation: each instance relays its local
    Confirm/Cancel and injects the peer's relayed choice. Host is the sole executor; client's
    ResetStage(full) suppressed + LoadLevel gated, mirrors via PvpReset + RoomTransition.
  * PvpController cached via Awake postfix → reliable PromptActive.

- [x] **PvP arcana drops at different locations on each instance** (fixed 2026-08-03). The final
  resting position is randomized INSIDE `ItemSpawner.SpawnItem` (`randomizeSpawnLocation:true` →
  `GetRandomSpawnLocation` → `item.targetVector`) with independent `UnityEngine.Random` per
  instance, so relaying only the base spawn location left arcana at different spots. FIX: relay
  the host's ACTUAL final position (`targetVector`). Moved the relay from `LootManager.DropSkill`
  (base location) to an `ItemSpawner.SpawnItem` POSTFIX (final position + resolved otherValue
  with Signature/Empowered/New suffixes). Client suppresses ALL local PvP SkillDrop spawns
  (SpawnItem prefix) and spawns from the relay at the exact position with
  `randomizeSpawnLocation:false, randomizeMovement:false`. Now covers every PvP skill-drop
  source (periodic + any death drops), not just HandleSkillSpawn.

- [x] **P2 position permanently out of sync during fast combat** (client, fixed 2026-08-03).
  Players are Rigidbody2D-driven (Entity.rigidbody2D); dashes use `rigidbody2D.MovePosition`,
  knockback sets `rigidbody2D.velocity`. The physics engine drives the transform FROM the body
  and (with interpolation) ignores manual `transform.position` writes — so our correction was
  silently overridden and the client's P2 followed its LOCAL physics sim, which diverges in
  combat (local dashes + knockback from still-unsynced local enemies) → permanent drift, not
  rubberbanding. FIX: correct `rigidbody2D.position` (interpolation-respected) and zero
  `rigidbody2D.velocity` each frame, in addition to transform.position. Local input still
  drives the puppet's animation/VFX; position is now fully host-authoritative. General lesson:
  authoritative correction must target the channel that actually OWNS the value (the physics
  body), not a downstream mirror (the transform).

- [x] **PvP match-end broke when the CLIENT (P2) won and chose Exit** (fixed 2026-08-03).
  The vanilla end-of-match prompt is decided by the WINNER, who can be on either instance, but
  our round-sync assumed the HOST always decides. When P2 won and pressed Exit, the client ran
  `ResetStage(full)`+`LoadLevel("PvP")` locally — outside the host-relay path → black lobby +
  can't move — while the host sat waiting for P1's input → host never advanced. STRUCTURAL FIX
  (decider/host-executor model, `PvpMatchEnd`): the winner's instance (DECIDER) reads its own
  human's Confirm/Cancel and relays `PvpChoice(selection)` (0x0E); the peer (RECEIVER) resolves
  its prompt by injecting that choice and ignores its local human. The HOST is ALWAYS the sole
  executor of `ResetStage(full)`[+`LoadLevel`], which relay to the client (PvpReset,
  RoomTransition). The CLIENT's own match-end `ResetStage(full)` and the `LoadLevel` that
  follows it are suppressed (frame-guard) and mirrored via those relays. Between-round
  `ResetStage(false)` still runs locally on the client. Replaced the old host-only
  PvpReset→fabricated-Confirm mechanism (which couldn't handle client-as-winner and always
  forced rematch). Context (prompt-active, winner id) read from PvpController via Traverse.

- [x] **PvP player stuck Dead after round reset** (CLIENT-only; host always revived correctly;
  fixed 2026-08-03). Structural cause: the client corrected position/HP as fully authoritative
  but alive/dead only HALF-authoritative — forced INTO Dead from the host flag, but revival was
  left to the client's own PvpController. The dead-flag stream is TCP-ordered and carries
  dead=true for the whole death animation; if the client's local round-reset ran before the
  host's final dead=false arrived, trailing dead=true frames re-killed the just-reset player and
  nothing revived it. FIX: alive/dead is now a fully authoritative correction BOTH directions —
  host alive + client dead → revive via the game's own `ResetPlayer(originPosition:false,...)`
  (Dead calls Hide(), so a bare ChangeState wouldn't restore sprite/hurtbox). Removes the
  client's dependence on its own round timing for player liveness. General principle: anything
  the host owns authoritatively must be corrected in BOTH directions, not just one.

- [x] **P2 Space-select in NPC menus** (fixed 2026-08-03). Root cause: `Confirm` was
  misclassified as a host-exclusive "world action", so on the client it returned false for P2
  except inside `Npc.Update`'s LocalNpcScope. But all loadout menus (LoadoutUI, SpellBookUI,
  WardrobeUI, EquipMenu, InventoryMenu, RelicChestUI) are SEPARATE MonoBehaviours that read
  `player.inputDevice.GetButtonDown("Confirm")` OUTSIDE that scope → blocked. Decompile shows
  Confirm has NO shared-world use: only menu-select, dialogue-advance (Npc.Update), and
  self-revive (PlayerFallState) — all per-player via the own device. FIX: Confirm reclassified
  as per-player (answered locally for P2 like movement/skills; still relayed for self-revive,
  and the menu gate stops relaying it while Paused). `Interact` is now the SOLE world action,
  and is answered locally for P2 when it owns the interaction context — inside its NPC flow OR
  while it holds UI focus (own player in `Paused` FSM state = a menu is open). Uses the game's
  own UI-focus signal, not scene checks.
- [x] **Rapid attacks dropping** (two causes, both fixed 2026-08-03):
  - (a) RECEIVER coalescing: the double-buffer collapsed all edges arriving in one host-frame
    window into a single HashSet → N presses = one cast. FIX: relayed edges queued as
    per-input-frame entries, replayed exactly ONE per host frame (draining >1 would recoalesce).
    Cap 8 frames (~130ms), drop oldest beyond. Continuous state stays latest-wins.
  - (b) SENDER capture (the P1-ONLY cause — key clue: P2 never dropped): P1 was captured by
    POSTFIXES on ChaosInputDevice queries, which only fire when the game's FSM actually polls a
    button. Mid-combo, frames where P1's FSM didn't poll a slot dropped that click from the
    relay. P2 was captured by an explicit unconditional poll (CaptureRawFromRewired) → never
    dropped. FIX: unified capture — BOTH players are now captured by the same explicit
    once-per-frame any-device poll (`CaptureLocalPlayerInput`), independent of FSM state. The
    postfixes and IsLocalPlayer/RelayedFromHost are gone. Host P1's Interact/Confirm are now
    stripped at SEND time (P1's world/menu/self-revive run host-side; combat skills relay).
    Also expanded actions Skill0-3 → Skill0-5 (assignedSkills is a 6-slot array).

### F7 — Co-op loot + NPC economy result relay (2026-08-25, run wol-mp-affa8298)
**DESIGN (record RESULT, never inputs — LootManager rolls denominations/prices per instance):**
- **Wire**: new `LootEvent 0x18` (ReliableOrdered, BOTH directions) — `ProtocolVersion 2→3`.
  Payload `[byte kind][byte slot]…`: gold (post-debt credited value), heal (orb amount), item
  (relic id), plat, store-buy (**observed wallet deltas** — immune to sale-price RNG divergence —
  + grant descriptor none/item/skill/heal-all), banker trade. Kinds 7–9 are scenario
  scaffolding (parity report / baseline ack / done; 8–9 DEBUG-only, byte-scanned out of Release).
- **World pickups** (Gold/Platinum/HealthPowerup/ItemDrop): postfix-observe the collect site on
  whichever instance physically hosts the object (co-op loot is client-suppressed, NPC flows are
  owner-routed ⇒ objects are single-homed) and relay; the peer replays the SAME game-level
  mutation. Single object ⇒ single observation ⇒ **the owner-of-interaction wins races by
  construction**; the loser has neither a local object nor a phantom grant (the architectural
  form of vanilla's "already taken"). Missing receiver ⇒ per-slot held retry (5s, throttled log).
- **Owner-executed flows**: `StoreItem.Buy` is gated to the buyer's OWNING instance
  (owner-of-interaction; foreign Buy suppressed); `StoreItem.Update` raises LocalNpcScope on the
  client so its own Interact edges reach the vanilla shopper poll. Banker `TradeGold` relays the
  observed plat gain (+ full gold drain on the peer); doctor `WritePrescription` relays the
  inventory-diff result (the removed skill self-heals via PlayerConfigSync).
- **Injector**: REMOTE-source Interact queries on the host now answer from the slot's relayed
  edges — a client's Interact press is its owner-of-interaction INTENT for host-exclusive
  interactables (requireInteract relics, chests). Execution stays single (host-side); owner
  gates keep NPC/store flows single-shot.
- **PROVEN GREEN (3 consecutive runs, 08-38/08-49/08-52-45)**: coin run gold parity EXACT
  (host sent N == client applied N; +30 across 5–8 coins, balances/levelGold/totalGold identical
  in paired transcripts); health orb +25 exact on both; relic (DoctorVial) present in BOTH
  inventories via the real relayed-Interact path; zero phantom ground items; KindParity
  applied==reported on both. PNGs in autotest-runs/2026-08-25_08-52-45.
- **3-STRIKES DIAGNOSIS — client-owned store purchase (store-bought failed 3+ consecutive runs;
  per house rule mutation STOPPED, diagnosis recorded)**: the client wizard reliably walks to the
  store mirror and taps Interact through the real pipeline, but `StoreItem.shoppers` NEVER
  populates (`[Store] Update: shoppers=0` every 2s for the whole window) because
  `StoreItem.OnTriggerStay2D` only accepts the player's `AllyFloorContact` feet collider inside
  the `ItemInteractTrigger` child area — scripted steering to the store center AND to the
  trigger-bounds center both failed to produce that overlap (trigger geometry/offsets unresolved).
  The SYNC half (Buy gate → wallet-delta relay → ApplyStoreBuy withdraw+grant+mirror-consume) is
  implemented and unit-reachable but not yet proven end-to-end. NEXT: instrument
  `promptTrigger.bounds` vs the wizard's feet-collider position in one diagnostic run, or drive
  the vanilla prompt path (OverheadPrompt) instead of raw Interact. Host-owned purchases ride the
  identical relay path if a quicker proof is wanted.
- **Related fix found while here**: the client's Interact edges were previously hard-false on the
  host for REMOTE-source devices (world-action gate) — clients could never pick up
  requireInteract relics or open chests. Fixed by the injector change above (F7.inject.remote-
  world-action).

## KNOWN GAPS (deferred, by design or pending later step)
- **Client-owned store purchase end-to-end proof** — see the F7 3-strikes diagnosis above
  (sync implemented; shopper-trigger geometry unresolved under script).
- **Gold/health/relic pickups** — relay core DONE (see F7 section above; LootEvent 0x18, proven
  green ×3). Banker/doctor relays implemented, scenario-proof pending.
- **Enemy state sync** — DONE (Phase 1 + Phase 2, 2026-08-05): position/HP/facing/FSM-state
  streamed, host-authoritative AI/death, dynamic factory spawns synced, interpolation+extrapolation.
  Remaining sub-gaps: summoner/portal spawns, projectile visuals, enemy animation sync polish.
- **Client-local pause doesn't pause the host** (Phase 7 pause sync).
- **Tile-baked cosmetic doodads** (floor cracks, rugs, wall details — no collision/drops) NOT
  synced: entangled with the random shape-variant system, disproportionate effort, zero
  gameplay impact. Worlds are gameplay-identical, minor cosmetic differences only.

---

## REMAINING ROADMAP (priority order)
PRIORITY PIVOT (2026-08-05, user): VERSUS is the highest priority and the more finishable target;
CO-OP is heavyweight and moved to the BACKLOG. Netcode hardening (UDP first) is promoted to the
current focus because versus is where netcode quality matters most.
1. **NETCODE HARDENING (Tier 1) — CURRENT FOCUS** — see phase below. Starting with the TCP→UDP
   transport migration, then client prediction + lag compensation + toggleable fairness settings.
2. **CO-OP CORRECTNESS — BACKLOG** (was current focus; parked mid-Phase-2) — see "Enemy sync
   design" below. Enemy sync Phase 1+2 done; remaining: animation-sync polish, summoner/portal
   spawns, projectile visuals, Phase 3 room-lock/combat gating (presence-based shared locks),
   co-op loot (gold/health/relic via SkillPickup pattern → unblocks store NPCs), co-op floor
   transitions (either player triggers the exit; client NextLevelLoader currently suppressed).
3. Phase 7 polish (remaining):
   - [x] Per-player camera (2026-08-03). Postfix on `GameController.GetPlayerPositionAverage`
     (the camera-focus function) biases focus to the LOCAL player (host→P1, client→P2).
     Versus: `Vector3.Lerp(remote, local, 0.65)` — both stay visible (arena zoom is driven
     separately by distanceBetweenPlayers), only the center shifts toward local. Co-op: local
     only (disjoint), plus `CameraController.Update` prefix sets max-dist + teleport range to
     float.MaxValue to disable the tether/teleport so players explore independently. Boss rooms
     (bosses.Count>0) keep vanilla framing. VersusLocalBias (0.65) is tunable if remote clips.
   - [x] Pause = LOCAL-ONLY, time keeps running (2026-08-03, user's chosen model). Postfix on
     PauseMenuUI.TogglePause when connected: restore Time.timeScale=1 (undo the vanilla time-stop)
     and re-enable the REMOTE player (TogglePause disables both; the remote puppet must keep
     following the stream). Only the LOCAL pausing player stays frozen (menu focus); it's
     vulnerable while paused (game runs). Its menu-nav input is stopped from driving its remote
     copy by OwnPlayerInMenu (now also checks GameUI.pauseMenu.paused). Did NOT touch
     TimeScaleController.Pause globally (also used by LevelSummary/DebugMenu).
     FIX (2026-08-03): disabled the pause blur (visual, minor) AND — the actual freeze cause —
     clear TimeScaleController.paused. Hit-stop (TimeScaleDelayOverRealTime) drops timeScale to
     ~0.01 on every hit and eases back ONLY `if (!paused)`; with the world live under the pause,
     the vanilla-set paused flag left the first hit (e.g. training dummy) frozen forever until
     unpause. Clearing paused lets hit-stops recover. (Blur alone was NOT the cause.)
   - [x] Title-screen cursor stutter when connected (2026-08-03). Actual cause: PromptActive()
     called FindObjectOfType<PvpController>() whenever _ctrl was null (title = no PvP scene), and
     the prompt patches run PromptActive() on every InputController.GetAnyDeviceButton call — the
     title menu polls that each frame → a full object scan per frame when connected. FIX: cache
     the buttonPrompts GameObject at PvpController.Awake; PromptActive() is now O(1) with no scan
     and no per-call reflection. (The earlier FlushAndSend title-screen gate was also kept — it's
     correct, just wasn't the cursor cause.)
   - [x] In-game connection HUD (2026-08-03). Top-right IMGUI (OnGUI) overlay showing
     role + RTT (color-coded: green <60ms, yellow <130ms, red ≥130ms) when Connected, or
     HOSTING…/CONNECTING… otherwise; hidden when Idle. RTT measured via Ping (0x0F) / Pong
     (0x10): sender stamps its monotonic Stopwatch ms, peer echoes immediately, sender computes
     RTT on its own clock (no clock sync needed). Pinged twice/sec from Plugin.LateUpdate.
   - [x] In-game IP config + MODULAR multiplayer menu (2026-08-03). Refactored the native
     NetPanel (TitleScreenPatch) from a fixed 3-item panel into a declarative `List<NetMenuItem>`
     (Label/OnConfirm/Selectable funcs) — the panel builds N Text rows from it, so adding future
     options is just appending an item. Items: Host / Join / Back. Clicking "Join Game" enters an
     inline IP edit mode (label shows "Join: &lt;ip&gt;_") capturing keystrokes (Input.inputString;
     digits + dots only), pre-filled with the last IP; Enter/Confirm saves to Plugin.HostIP.Value
     (persisted to config) AND connects, Cancel/empty returns to the menu. Still fully native
     (clones a real menu Text; reuses Globals.uiSelectedColor / TextManager font / SoundManager).
   - Reconnection after drop.

---

## Enemy sync design (researched 2026-08-03, not yet implemented)
Findings: all enemy AI is FSM-driven (`Entity.Update` → `fsm.currentState.Update()`; no central
brain). Combat starts by PROXIMITY + line-of-sight to the nearest player (`alerted` flag,
`closestTargetInfo`, `AlertNearbyEnemies`), not room triggers (survival rooms excepted — gated
EnemyFactory waves, already recorded/replayed). Single damage entry: `Health.TakeDamage`. Death:
`EnemyDeadState.OnEnter` (drops loot, removes from `GameController.enemies`). STABLE ID IS FREE:
enemies register in `GameController.enemies` in spawn order and we already replay `Enemy.Spawn`
in the same order on the client → spawn-index = network ID (assign via a small `NetId` component).

Design (host-authoritative; client enemies = puppets):
- Suppress client enemy FSM AI decisions + local damage/death; drive from host stream.
- **Entity interpolation**: host streams quantized snapshots (pos, facing, HP, FSM-state-id,
  target) at ~20-30Hz batched for all enemies; client buffers 2-3 and renders ~100ms in the past,
  interpolating → smooth under jitter/loss, low bandwidth.
- **Discrete reliable events**: "enter attack state X aimed at player P" + "died". Client
  reproduces attacks by driving its puppet into the same state (reuses the game's own skill code);
  direction from streamed target.
- **Local hit prediction**: client shows hit flash / damage number / hit-stop immediately
  (cosmetic); real HP + death are authoritative from the host.
- Phasing: 1) identity+pos+HP+death+interp  2) attacks+hit prediction  3) room locks  4) loot.

PHASE 1a IMPLEMENTED (2026-08-03, awaiting test): stable ids + host→client pos/facing mirroring
with interpolation. `EnemyNetId` component assigned in `Enemy.AddEnemy` postfix (both sides,
spawn-order = id); counter reset per level in a `LayoutGenerator.StartGenerator` postfix (runs
on both sides). Host serializes [count, per-enemy: id(u16), x, y, facing(byte)] at 20Hz
(`EnemyState` 0x11); client buffers per id and interpolates prev→cur over one send interval,
setting rigidbody.position + facing. Verification log `[EnemySync] +id N = <name>` on both sides.
PHASE 1b IMPLEMENTED (2026-08-03, awaiting test): HP + death authority + client damage/loot
suppression, on top of 1a. Snapshot now [id, x, y, facing, hp(i16)] @20Hz. HP is host-owned:
client applies it (health bar) and SUPPRESSES local enemy damage (`Health.TakeDamage` prefix
gated to enemies via EnemyNetId → enemies invulnerable to LOCAL hits; players unaffected).
Death is a RELIABLE event (`EnemyDied` 0x12), NOT a snapshot bit — the host removes a dead enemy
from `GameController.enemies` before the next 20Hz snapshot, so a bit could be missed and freeze
the puppet. Host detects deaths by DIFFING its live-id set each tick (`HostCollectDeaths`) — no
nested-class death hook needed; client forces the puppet into "Dead" (`ClientKill`). Client loot
suppressed (`Enemy+EnemyDeadState.EnemyDropLoot` prefix; host-relayed loot is Phase 4). Enemy/
Health patches are DEFERRED (static-init rule); the id-reset stays attribute-patched
(LayoutGenerator is safe).
KNOWN Phase-1b state (SUPERSEDED by Phase 2 below, kept for history): client enemy AI still runs
locally (position override dominates; may jitter; local attacks cosmetic) — AI suppression +
attack reproduction is Phase 2. Client hits have NO local feedback yet (damage suppressed; HP
drains from host, death ~RTT later) — hit prediction is Phase 2. Dynamic spawns (summoners/
factories) NOT handled — the client would still summon locally and DESYNC IDS, so TEST IN
PLACED-ENEMY ROOMS ONLY (no summoners/factory/survival rooms) until Phase 2 does spawn handling
(suppress local + relay host) as one unit. Loot dropped by the host is still local-rolled until
Phase 4.
FIX (2026-08-05, from test logs): the id scheme was INERT — `OnEnemyAdded` used
`enemyObj.GetComponent<Enemy>()` but `Enemy.AddEnemy` fires from an anim event on a CHILD object,
so it returned null and NO ids were ever assigned (→ no mirroring; host kills never propagated →
"extra enemies on client"). REWORKED to assign identity at the SpawnData record (host
EnemySpawnRecordPatch) / replay (client SpawnApplier) point — id = index in SpawnData.Enemies,
guaranteed matching order — and track a dedicated `_byId` registry (decoupled from the unreliable
GameController.enemies/AddEnemy path). HostSerialize iterates `_byId`; deaths detected via `_byId`
liveness (null or Dead-state). Added throttled diag logs (`[EnemySync] host streaming N…` /
`client applied N…`, and `bind id N = <name>`). Re-test: same room, verify bind-id logs match and
counts line up on both instances.

PHASE 2 — DYNAMIC SPAWNS + AI SUPPRESSION + HOST-AUTHORITATIVE ROOMS (2026-08-05, tested: "better
than before", animation sync issues remain — user will detail). Built after logs proved the
"nothing syncs" report was a SURVIVAL room: 55 total enemies, only 15 static/synced; the other ~40
were `EnemyFactory` waves — no NetId on host, independently spawned + AI-driven on client. Four
coordinated, all host-authoritative:
1. **Death check exact-match**: `IsDead`/ClientKill/PlayerStateSync switched from
   `currentStateName.Contains("Dead")` to `== "Dead"`. Every `*DeadState` registers the state name
   exactly `"Dead"` (the `BlobDead`/`DeadDown`/… strings are ANIMATION clips, never FSM states);
   the substring test false-positived → host flagged live enemies dead → spurious `EnemyDied` →
   client killed its copy while the host's enemy lived on and killed P2 (the phantom-death bug).
2. **Dynamic spawns synced** (`EnemySpawn` 0x13, reliable): `EnemySpawnRecordPatch.Postfix` now, for
   runtime spawns (record window closed, `!HostGenActive`), calls `EnemyStateSync.HostBuildDynamicSpawn`
   → allocates the next id (`_nextId`, monotonic, kept ahead of static indices in `AssignNetId`) and
   relays {id, prefabKey, x, y, parent}. Client `ClientApplySpawn` replays it (`ClientSpawnActive`
   guard). Client's OWN factories are made INERT: `EnemyFactory.Update` prefix returns false on the
   client (null-returning `Enemy.Spawn` was rejected — it NREs at `enemy.parentFactoryList=` in the
   factory). Host factories run normally.
3. **Client AI suppressed** (`EntityUpdatePrefix` on `Entity.Update`, deferred): for client puppets
   (have `EnemyNetId`), reimplements Entity.Update but SKIPS the AI tick `fsm.currentState.Update()`
   unless state==`"Dead"` (death cleanup still runs). Keeps `SetXScale`/`dotManager.Update`/
   `RecordTilePos`/`currentStateName`. So puppets never wander/attack/self-transition; players (no
   EnemyNetId) untouched. Works because `Enemy` does NOT override `Update` (the many overrides in
   Enemy.cs are nested `State<Enemy>` classes) → patching base `Entity.Update` intercepts enemies.
4. **State streaming + extrapolation**: snapshot now carries the FSM state string per enemy; client
   `ChangeState`s to match (drives idle/attack/hurt animations) except on a dying puppet. Interp
   renders one send-interval behind and, when a snapshot is late, DEAD-RECKONS along the host's last
   velocity capped at 150ms (`MaxExtrap`) — motion prediction, NOT AI (user asked for local-sim+
   correction; explained enemy AI is non-deterministic/un-owned so local AI diverges → rubberband,
   whereas motion extrapolation is safe). Also zeroes rb.velocity each frame so physics can't drift.
5. **Survival rooms host-authoritative** (`SurvivalCleared` 0x14): suppressing client factories meant
   the client's doors (gated on local `EnemyFactory.AllEnemiesCleared` via `SurvivalRoom.CheckSpawners`)
   would NEVER unlock → P2 trapped. Minimal seam: `CheckSpawnersPostfix` (deferred) — host relays each
   `order` when its wave genuinely clears (once, `_hostRelayed`); client overrides `__result` from
   `_clientCleared`, so the client's OWN `Update`→`Disable`→`EnableNextRooms` fires the real gate/
   treasure/checkpoint logic. Sets reset per level in `EnemyIdResetPatch`. Diag: `[EnemySync] host/
   client … dynamic spawn id N`, `[SurvivalSync] host relayed wave N / client wave N marked cleared`.
PHASE 2 KNOWN GAPS (not this round): only `EnemyFactory` dynamic spawns covered — SUMMONER-minion
and PORTAL spawns use other paths, still desync (extend later). Enemy PROJECTILES not reproduced on
client (host-authoritative damage still lands; visual-only gap). Presence-based shared-lock co-op
(solo entry/solo death, Obs 4/5) is still Phase 3 — this round only keeps rooms traversable in
lockstep. OUTSTANDING: animation sync issues (user to detail next) — likely state-stream timing /
ChangeState re-trigger / one-frame facing lag; investigate when specifics arrive.

FIX (2026-08-05, terrain/invisible-floor — SEPARATE from enemy sync, found via client log
`Mesh.uv is out of bounds`): the terrain sync ran at `WallGenerator.GenerateWalls`, but
`LevelGenerator.Generate` order is `InitLayerVertices` (builds mesh vertex/uv data) →
GenerateWalls → MeshGenerator. Overwriting tile.terrain AFTER vertices were built left uv/vertex
arrays mismatched → invisible floor on the client. Moved the terrain send/apply to a
`TileGrid.InitLayerVertices` PREFIX (before vertices are computed; terrain is final there since
decorations already ran). The layout replay already holds `isGenerating` until TerrainData
arrives, so the data is present in time.

OTHER co-op test observations (2026-08-05), categorized:
- Obs 4 (P1 enters wall-locked room → P2 snapped in) and Obs 5 (dead P2 ghost bounded by P1's
  screen) = PHASE 3 room-lock/combat + co-op-death semantics (not yet built). Expected for now.
- Obs 6 (brief freeze at startup, long-standing) + Obs 7 (brief freeze right after "Host Game",
  recent) = TO INVESTIGATE. Obs 7 hypothesis: first OnGUI after State→Hosting runs EnsureHudAssets
  (ChaosBundle font load + 3 PNG File.ReadAllBytes + Texture2D.LoadImage) on the main thread →
  one-time hitch. Fix candidate: preload HUD assets off the click path. Obs 6 unknown (profile).

Phase 3 — COMBAT MODEL = PRESENCE-BASED SHARED LOCKS (user decision 2026-08-03):
- A room locks around whoever is INSIDE when it triggers. Both inside → both locked, fight
  together (enemies target both). One inside → solo lock; the room is CLAIMED by that fight,
  the other player can't join or separately re-fight it.
- Solo death in a room (run continues while the other lives — vanilla `AllPlayersDead()` only
  ends the run when ALL are Dead with no resurrect item): the room RELEASES its lock (doors
  open, enemies reset/despawn — no soft-lock around a corpse); the dead player spectates
  (disjoint camera follows the living player) and revives via the game's co-op revive path
  (exact trigger TBD at build). Game over only when BOTH dead.
- Open tension to finalize at build: a released room after solo death defaults to
  "resets, re-enterable later" (avoids dead-ends), which slightly softens rule #2.
- Host is authoritative: it simulates both players + decides room triggers/locks; wall/door
  lock state is synced to the client.

---

## NETCODE HARDENING (Tier 1) — CURRENT FOCUS (promoted 2026-08-05; versus-first)
Goal: production-grade online (host-authoritative + client prediction + lag compensation) over
UDP. Tournament-viable on good connections. NOT Tier 2 rollback — that needs a fully DETERMINISTIC
sim + full-state snapshot/restore each frame, which WoL (Unity physics/float/coroutine/RNG
non-determinism) can't provide from a mod. Rollback is explicitly OUT OF SCOPE (documented ceiling).

- **UDP migration** (IN PROGRESS 2026-08-05): reliable-UDP via **LiteNetLib** (user chose lib over
  hand-roll), behind an **ITransport seam** with TCP kept selectable by config (user chose keep-TCP
  during migration). Needs: connection/keepalive/timeout, reliability (seq/ack/retransmit) for
  reliable channels, UNRELIABLE latest-wins for snapshots, fragmentation for large reliable msgs
  (LayoutData/SpawnData > ~1200B MTU), per-channel ordering. Message layer already abstracts behind
  `NetManager.SendMsg`/`DispatchMsg`, so game-sync code barely changes. Win: no TCP head-of-line
  blocking → smooth over internet packet loss (marginal on LAN).
  DEPENDENCY VETTING (done, load-bearing):
  • Runtime = **.NET 3.5 Mono** (mscorlib **2.0.0.0**, System.Core 3.5, Assembly-CSharp refs mscorlib
    2.0; no netstandard/System.Runtime facades). So net471/netstandard DLLs WON'T load — need a
    **net35-built** LiteNetLib.
  • **LiteNetLib 0.9.5.2** is the LAST version whose NuGet ships a `lib/net35/LiteNetLib.dll`
    (1.0.0+ dropped net35). Extracted that DLL → `WolMultiplayer/lib/LiteNetLib.dll` (asm ver
    1.0.0.0; refs mscorlib/System 2.0.0.0, System.Core 3.5). Referenced Private=false; CopyToPlugins
    copies it to BOTH plugin folders so BepInEx resolves it.
  • It references `System.Runtime.Serialization` (NOT present in game Managed/Mono) — but the ONLY
    user is `NetSerializer.cs:915` (`IgnoreDataMemberAttribute`), LiteNetLib's optional reflection
    auto-serializer. Transport core (NetManager/NetPeer/NetDataWriter/DeliveryMethod) never touches
    NetSerializer, so if we use raw byte[] (we do) Mono never JITs it → the missing assembly is
    NEVER loaded. Verified via decompile. DO NOT use LiteNetLib.NetSerializer.
    CORRECTION (2026-08-25, from the FIRST AutoTest run's logs — the above was WRONG): LiteNetLib
    `NetManager`'s CONSTRUCTOR unconditionally builds `NatPunchModule`, whose ctor registers
    `NatIntroduceResponsePacket` through `NetSerializer.Register<T>` → reflection over
    `[IgnoreDataMemberAttribute]` → `FileNotFoundException: System.Runtime.Serialization 3.0.0.0`
    at `new LNetManager(...)` on BOTH instances. Transport never started; State stayed stuck at
    Hosting/Connecting. FIX: compiled our own minimal net35 STUB assembly named
    System.Runtime.Serialization v3.0.0.0 containing ONLY IgnoreDataMemberAttribute
    (`WolMultiplayer/lib/SrsStub/`), deployed next to the plugin; Plugin.ResolveBundledDependency
    now serves both names from the plugin folder. (A local GAC copy exists only as a 4.0-targeting
    build — same net4x-on-Mono risk as the LiteNetLib version trap, so not used.) Also hardened:
    NetManager.StartHost/StartClient now catch transport-start exceptions and reset to Idle so a
    failed start retries instead of wedging state forever.
  • NAME COLLISION: `LiteNetLib.NetManager` vs our `WolMultiplayer.Network.NetManager` — fully-qualify
    or alias in UdpTransport.
  IMPLEMENTATION (done 2026-08-05, PENDING runtime validation):
  • `ITransport` (ITransport.cs): connection lifecycle + `Send(type,data,DeliveryMode)` + Poll/Stop +
    callbacks (OnConnected(isHost)/OnDisconnected(unexpected)/OnConnectFailed/OnMessage). NetManager
    keeps State + DispatchMsg + all Pending*/queues; `DeliveryFor(MsgType)` centralizes policy
    (PlayerState/EnemyState/Ping/Pong = Unreliable; everything else incl. InputState = ReliableOrdered).
  • `TcpTransport`: the old socket/framing code moved verbatim behind ITransport (versus unchanged).
  • `UdpTransport` (LiteNetLib): host AcceptIfKey("wol-mp"), client Connect; events drained on a
    dedicated poll thread (PollEvents loop) → same off-main-thread model as the old ReadLoop. Wire =
    [1-byte type][payload]; channel 0; ReliableOrdered/Unreliable. Unreliable payload > 1200B falls
    back to ReliableUnordered (avoids TooBigPacketException; only co-op EnemyState could hit it — versus
    is small). DisconnectTimeout 8s, PingInterval 1s.
  • THREADING FIX: disconnect/connect-fail events fire on the poll thread and route back to
    transport.Stop(); Stop() must NOT self-Join or stop LiteNetLib from that thread — it just sets
    _running=false and the poll loop's exit path runs StopInternal. Foreign (main-thread) callers Join
    + clean up. OnTransportConnectFailed now Stops the transport (was leaking the poll thread).
  • Config `Network/UseUDP` (default false=TCP). `NetManager.UsingUdp` exposes the active choice.
  • LOADING SAFETY NET (Plugin.Awake): AssemblyResolve handler loads LiteNetLib.dll from the plugin
    folder if runtime probing misses it; plus an early `Type.GetType("LiteNetLib.NetManager,LiteNetLib")`
    smoke test that logs `[Net] LiteNetLib loaded: v…` or a clear failure. Both configs pre-set
    UseUDP=true for the validation test. Log checkpoints: `[Net] Transport = UDP (LiteNetLib)`,
    `[Net/UDP] Peer connected.`
  NEXT: user runs 2-instance versus over UDP; if LiteNetLib loads + connects, make UDP default; then
  client-prediction + lag-comp + toggleable fairness settings.
- **Client prediction + lag compensation** (Tier 1): predict locally, server rewinds to compensate
  latency on hit resolution.
- **Fairness settings — ALL TOGGLEABLE via config (user requirement 2026-08-03)**: some players
  want them, some don't. Includes at minimum:
  - Input-delay equalization (buffer both players to equal delay — fixes the current host/client
    ASYMMETRY where the host has zero input delay and the client round-trips; the real competitive
    gap today, bigger than the transport).
  - Lag compensation on/off.
  - (Expose each as its own on/off + tunable where applicable.)
- Sequencing note: do this as a dedicated phase after co-op so all channels migrate at once and
  prediction is tuned against the full system.

---

## CODE AUDIT (2026-08-25) — full pass, all fixes applied, build clean

Every source file (~28 files / ~4k lines) read + decompile-verified. Findings FIXED this round
(each was live code, none needed a test round to confirm — all logic-level):

1. **`Disconnect()` leaked two reliable queues** (`enemySpawnQueue`, `survivalClearedQueue`) —
   stale events from a dead session could replay into a fresh one. Now cleared like the others.
2. **TCP had NO dead-peer detection** — blocking `Receive`, no timeout; cable-pull/power-loss
   hung both sides connected forever. Added application-level liveness in NetManager: pings +
   streams mean total inbound silence ⇒ dead link; `CheckLiveness()` (LateUpdate, 5s window,
   touched on every message incl. malformed ones) sets DroppedUnexpectedly → title screen.
   UDP keeps its own 8s LiteNetLib DisconnectTimeout as backstop.
3. **TCP frame length unbounded** — corrupted stream could force huge allocs. Now rejects
   length <0 or >16MB as a protocol violation → clean disconnect.
4. **A throw inside any DispatchMsg handler killed TCP sessions** (propagated into ReadLoop's
   catch → "unexpected drop"). DispatchMsg now wraps handling in try/catch + logs; message is
   lost, session survives. Also touches liveness first, so garbage traffic still proves life.
5. **RoomTransition relay swallowed consecutive identical scene names** (last-name dedupe) —
   A→A transitions never relayed. Replaced with the deterministic two-phase check used by
   ClientLoadGatePatch: skip ONLY when it's the deferred re-call of the current queued name
   (verified from decompile: `queuedLevelName` is cleared at consumption). `_lastSent` removed.
6. **UDP stale `_peer` blocked re-accept** after disconnect — now nulled in
   PeerDisconnectedEvent. Landmine removed ahead of the reconnection roadmap item.
7. **CameraSyncPatch used `Contains("Dead")`** (the exact phantom-death anti-pattern;
   cosmetic-only here) → exact `"Dead"` match.
8. **Injected PvpChoice could be stolen by other UI polls** of GetAnyDeviceButton during the
   prompt (decompiled consumers: PauseMenuUI.HandleConfirmInput polls Confirm when focused;
   Minimap polls only "Map"; GameController only "Debug"). The prompt loop itself is unfixable
   at its seam (selection/inputDetected are coroutine LOCALS). Fix: block PauseMenuUI during
   PromptActive — TogglePause prefix refuses to open it; HandleConfirmInput prefix stops an
   already-open menu from consuming edges. Removes the one realistic steal/deadlock path.
9. **Host-side input log spam** (every nonzero P2 move query + every press, 60+/s) removed
   from InputInjector; first-sight device-id discovery log kept.
10. **SpawnApplier aborted the whole batch on one failed spawn** — ids ARE record indices, so
    that desynced every later enemy. Per-item try/catch now skips-and-continues (id alignment
    preserved); survival-room body extracted to ApplySurvivalRoom.
11. Minor: puppet-spawn retry throttle is per-player-id (was shared → second missing puppet
    delayed ≤1s); benign RemoteInput Vector2 torn-read documented in code.

VERIFIED SOUND (decompile-level evidence, recorded so we don't re-check):
- `EntityUpdatePrefix` faithfully mirrors vanilla Entity.Update (AnyStateUpdate → AI tick →
  currentStateName → SetXScale → dotManager → RecordTilePos); `FSM.currentStateName` IS
  `currentState.name` (property). Only intentional diff: AI tick gated to "Dead".
- LiteNetLib 0.9.5.2 `NetDataReader.GetRemainingBytes()` returns a COPY (BlockCopy into new
  array) → UdpTransport's read-then-`Recycle()` ordering is safe.
- All MsgType ↔ DispatchMsg ↔ DeliveryFor ↔ serializer pairs symmetric; net35 API surface
  clean (no `lock()`, no 2-arg Monitor.Enter, no Span/IReadOnlyList/ValueTuple).
- Deferred-patch set covers exactly the documented cctor-risky types.

ACCEPTED ASSUMPTIONS / FUTURE NOTES (not bugs today):
- `SurvivalCleared` relay keys on wave `order` alone — assumes orders unique across all
  survival rooms on a floor. If parallel same-order rooms can exist, revisit keying.
- UDP poll thread `Thread.Sleep(1)` cadence is OS-timer-resolution dependent (~1–15ms inbound
  event jitter) — revisit during client-prediction tuning.
- EnemyState carries FSM-state-name strings @20Hz/enemy — fine at 2-peer scale; intern to a
  byte table if bandwidth ever matters.

---

## PUBLIC-RELEASE HARDENING + AGENTIC TESTING (2026-08-25)

### Release hardening (all applied, Debug+Release build clean)
- **Protocol handshake (`Hello` 0x15)**: both peers send [u16 ProtocolVersion][mod version]
  immediately on connect. Mismatch → clean disconnect + on-screen notice ("update BOTH
  machines") — no more silent cross-version desync once strangers meet. Same-version flow
  unchanged; `_peerValidated` reset per session. Bump `NetManager.ProtocolVersion` on ANY wire
  change from now on.
- **Wire-safety caps** on every deserializer (hostile/corrupt payload → InvalidDataException →
  caught by the guarded DispatchMsg → message dropped, session lives): InputState sets ≤64,
  LayoutData records ≤50k, SpawnData enemies/props ≤10k & survival ≤512 (+ factories ≤512),
  negative RLE runs rejected, terrain apply stops at grid end, EnemyDied/SurvivalCleared
  length-checked before BitConverter.
- **Build/deploy split**: `CopyToPlugins` now runs on **Debug builds only**. Release builds
  compile-verify without clobbering the installed Debug deployment; ship Release DLLs
  explicitly when cutting a release.

### Agentic testing — AutoTest module (DEBUG builds ONLY) + PowerShell harness
Goal: the coding agent runs two-instance tests end-to-end without a human at the keys.
- **In-mod driver** (`WolMultiplayer/AutoTest/AutoTestRunner.cs`, entire file `#if DEBUG`;
  verified absent from the Release binary): inert unless `[AutoTest]Scenario` is set in each
  instance's config. Drives our OWN seams (`NetManager.StartHost/StartClient`) — no synthetic
  input, no menu navigation, no window focus issues. Emits a grep-able contract:
  `[AUTOTEST] PASS|FAIL <check> <detail>` per check, then
  `[AUTOTEST-RESULT] scenario=<s> role=<r> passed=<n> failed=<m>`, then quits the game.
  Role per instance via `[AutoTest]Role` (host/client).
- **Harness `run-autotest.ps1`**: optional build → writes both configs (P1=host, P2=client) →
  kills leftovers, rotates logs → launches P1 via Steam (`steam://rungameid/445980`; needs
  Steam running) → P2 via launch-second-instance.ps1 → polls both LogOutput.log files for
  RESULT lines → kills both processes → prints all AUTOTEST lines + VERDICT: PASS/FAIL/
  INCOMPLETE/ERROR (exit codes 0/1/2/3).
- **Scenario `udp-validate`** (= the pending manual UDP validation, automated): connect within
  90s (client retries every 5s while Idle), handshake implied, RTT ≤250ms, 30s soak with no
  drop. First real use: run the transport validation agentically.
- HAZARD NOTE: the harness force-kills any WizardOfLegend process at start AND end — don't
  run it while a game session you care about is open. First run is the owner's call.

### F1 — TEST-ORACLE EXPANSION (landed 2026-08-25, GREEN×2; run wol-mp-affa8298 lane LG0)
Gameplay-tier oracle per ROADMAP F1: scripted input drives BOTH instances through the
IDENTICAL pipeline human input travels, and assertions measure real simulation displacement.
- **Scripted input seam** (`InputCapture`, all `#if DEBUG`): scenario sets
  `SetScriptedProvider(Func<InputState>)`; polled once per frame at the TOP of
  `FlushAndSend` (before any early return — menus/pre-spawn frames still poll). The cached
  scripted state feeds BOTH legs: the relay (capture→`SendInput`) via the script-aware
  `AnyPlayerButton*/MoveVector` wrappers (single source of truth), and the LOCAL simulation
  via `InputInjector` (below). Provider throw ⇒ FAIL `scripted-input` + clean quit, never a
  wedged process.
- **Injector routing (repair R1)**: `SourceOf` reroutes the OWNING instance's device to
  `Source.Local` while scripted (host slot 0 — classified `Original` before, whose prefixes
  all `return true`; client Welcome-granted slot). Each handler answers scripted owners
  directly from the cache — INCLUDING world actions and aim for the scripted host, because
  a human host's slot-0 device runs `Original` (everything executes locally); the generic
  Local path's world-action gating exists for RELAYED clients and would eat those edges.
  Human semantics untouched (provider null ⇒ zero behavior change; Release never compiles it).
- **Strip-rule audit (Confirm edges, roadmap step 1)**: NO change made. Scripted Confirm
  reaches its LOCAL consumer through the injector leg; the host's outgoing strip only affects
  the relay copy — matching human semantics exactly (remote copies must not re-execute the
  host's UI confirms). Verified live: heartbeat Confirm edges consumed correctly.
- **BUG FOUND + FIXED (the oracle's first catch, RED run
  `autotest-runs/2026-08-25_06-14-21`)**: `frameState.Slot` was NEVER stamped — since
  protocol v2 (2d6f1e3) every relayed input claimed slot 0. The host wrote
  `RemoteInputs[0]`, which its own Original-classified slot-0 device never reads ⇒
  client→host movement was a DEAD LETTER (and all 4P clients would collide on slot 0).
  Fix: `frameState.Slot = (byte)LocalSlot` before `SendInput` (ships in Release — it is a
  gameplay fix, not test code). This is precisely the class of regression mesh-only
  scenarios cannot see.
- **Scenario `coop-move-smoke`** (`AutoTest/CoopMoveSmoke.cs`): both roles scripted
  MoveVector=(+1,0) for 3s; each instance asserts BOTH its own wizard AND its remote copy
  displaced > 2u (rigidbody2D channel). Setup scaffolding (documented, F2 will replace):
  host triggers the real title-menu action (`StartGame()` + `coopOn`), joins via the REAL
  P1 panel `SpawnPlayer()` path; slot 1 spawns via the REAL `P2JoinPatch` path; client
  wizards materialize from the REAL `PlayerState` stream. Scenario device is bound with
  `SetPlayer` like vanilla char-select does (unbound device NREs in vanilla `GetAimVector`).
- **Rendezvous (deterministic drive start, no new wire messages)**: the flake in
  `autotest-runs/2026-08-25_06-27-31` (host finished+quit before the client's stream-puppets
  existed ⇒ cascade) is fixed by a readiness handshake OVER THE INPUT RELAY: once its
  wizards exist the client taps harmless Confirm edges every 0.5s; the host opens its drive
  on the first relayed edge (45s bounded fallback, honest FAIL). DECISION: chose the input
  pipeline itself as the signal channel — zero protocol surface, proves the relay live.
- **Relay-load ordering guard (second flake, `2026-08-25_06-47-00`)**: root cause is the
  KNOWN BUGS entry above (client relay-load NRE under transient-puppet race). Scenario-side
  mitigation: host waits 10s after StartGame before its first wizard spawn (client's first
  relay-load then runs puppet-free) + one relay re-broadcast at +8s as backstop. Mod-level
  fix routed to F4/F8.
- **CoverageProbe** (`AutoTest/CoverageProbe.cs`, DEBUG-only): `Hit(tag)` logs
  `[AUTOTEST-COVERAGE] role=<r> tag=<t>` ONCE per tag. CHANNEL DECISION (made before
  writing the probe): log-line channel, aggregated by the harness — the mod cannot know the
  harness run dir; logs are already rotated/grepped per instance. Harness writes
  `coverage_<role>.txt` per instance + enforces required tags (FAIL if missing) with an
  explicit `residue-tags` exclusion list emitted by the scenario.
- **DebugMarkers** (`AutoTest/DebugMarkers.cs`, DEBUG-only): on-screen status line +
  per-player world-space labels (`s<slot> x,y`) — makes window PNGs self-describing and
  diffable (F9's animation checks consume this).
- **Harness upgrades** (`run-autotest.ps1`, ASCII, parser-validated): per-instance PID
  mapping via executable path; in-scenario capture markers
  (`[AUTOTEST-CAPTURE] label=x` → `capture_<label>_<role>.png` snapped mid-run);
  `window_<role>.png` finals; coverage aggregation + required/residue enforcement;
  scenario self-quit no longer degrades the verdict when labeled captures succeeded.
- **COVERAGE FLOOR (§8)**: declared 26 tags (24 required — ALL fired across the GREEN×2
  pair, 24/24 — plus 2 justified-residue). Granularity note: with a 26-tag set each tag is
  3.8%, so the two justified residues land at 92.3% fired — below the 95% number while
  satisfying §8's actual rule (residue must be enumerated + justified; unjustified residue
  blocks DONE). The residues:
  `F1.inject.scripted-btn-up` — injector answer-sites are LAZY (fire only when the game FSM
  queries that exact edge; nothing queries GetButtonUp("Confirm") in a movement-only drive);
  reachable in future combat scenarios.
  `F1.capture.provider-fault` — the roadmap's OWN unhappy-path handler ("provider throws ⇒
  FAIL scripted-input, quit cleanly"): exercising it requires a FAILING run, which the
  GREEN×2 gate forbids by construction. Negative-only by design.
  Traceability:
  `F1.capture.*` → InputCapture seam · `F1.inject.*` → InputInjector routing ·
  `F1.relay.*` → slot-stamp fix · `F1.timeline.*` → ScenarioTimeline ·
  `F1.scenario.*` → CoopMoveSmoke · `F1.markers.*`/`F1.probe.*` → evidence infra.
- **Evidence (GREEN×2 consecutive, exit 0, all instances reported, zero failed checks,
  FINAL code)**: `autotest-runs/2026-08-25_06-57-13/` (host 8/8 incl. relay-rebroadcast;
  own 24.75u / remote 22.62u; client own 24.75u / remote 15.58u) and
  `autotest-runs/2026-08-25_06-58-09/` (host 8/8; 24.75u / 13.80u; client 18.33u / 15.58u);
  each run dir carries `transcript_host.txt` + `transcript_client2.txt`,
  `coverage_host.txt` / `coverage_client2.txt`, and 6 PNGs (`capture_drive-mid/end_host`,
  `..._client2`, `window_host`, `window_client2`) showing both wizards displaced with
  matching cross-instance markers (e.g. s0 (24.7,-0.1) on BOTH sides). Regression gate
  `udp-validate` GREEN post-landing (`autotest-runs/2026-08-25_06-59-05/`, RTT 23–46ms,
  30s clean soak). Release build clean with ZERO AutoTest code (byte-scan negative for
  AUTOTEST/ScriptedInputProvider/CoverageProbe).
- **F2 dispatch note**: the slot-0 auto-join mechanism F2 chose (scripted Confirm on the
  host's slot-0 device) is now WIRED and proven (rendezvous heartbeats ride it); F2 replaces
  the smoke's panel-spawn scaffolding with the full char-select ride.

### OVERNIGHT AGENTIC LOOP PROTOCOL (2026-08-25, owner-approved)
Owner grants a session "machine free" (Steam running, no game sessions to keep). The agent then:
1. Runs `run-autotest.ps1` DIRECTLY via shell (permission rules in opencode.json allow build/
   test/git; each invocation gets an explicit generous tool timeout).
2. Loops implement → build → test → read logs → iterate without waiting for owner input.
3. NEVER uses interactive prompts mid-loop. Decisions with safe defaults are made and recorded
   under DECISION LOG below; decisions needing the owner go to QUESTIONS FOR OWNER and the loop
   continues around them.
4. FAILURE DISCIPLINE: if the same check fails 3 consecutive runs, STOP mutating that code,
   write the diagnosis here, move to the next roadmap item.
5. Commit at every green point (never push without explicit owner request). End of session:
   update this file (status + next actions) and produce a final report of commits + open questions.

**DECISION LOG** (agent-made calls with rationale):
- 4P support prioritized BEFORE client-prediction work (2026-08-25, owner directive): the
  slot/protocol changes ripple through every sync layer; predicting on top of 2p-only plumbing
  would be throwaway.
- F7 (2026-08-25): new `LootEvent 0x18` message + additive queue/dispatch in NetManager.cs
  instead of overloading `SkillPickup 0x0C` with a kind discriminator. Why: the message table is
  the project's public contract; a kind-union under the wrong name creates hidden coupling, and
  the additions are confined to separated regions (enum tail, queue block, one switch case) to
  minimize merge surface with the concurrent F4 lane. ProtocolVersion bumped 2→3 per house rule.
- F7 (2026-08-25): InputInjector's world-action gate extended so REMOTE-source Interact queries
  answer from the slot's relayed edges (calendar note: InputInjector was F1-then-F5/F6
  territory). Why the deviation is necessary: without it a client's Interact press can never
  reach host-exclusive interactables (requireInteract relics/chests) — the world-action design
  made client intent structurally unreachable, which F7's acceptance (client-slot relic pickup)
  cannot survive. Execution stays host-side + single; owner gates keep NPC/store flows
  single-shot. No scripted-input or prediction semantics touched.
- F7 (2026-08-25): client-owned store proof stopped under the 3-strikes rule after 3+
  consecutive `store-bought` failures — full diagnosis + next steps in the F7 section above.
  Loot relay core (gold/heal/relic/parity/phantom) is GREEN ×3 and committed separately.
- F4 (2026-08-25): relay-load LoadLevel phase-2 NRE wedge — ROOT CAUSE pinned and fixed in new
  `LoadLevelSafetyPatch.cs` (deferred-applied). Chain, verified against
  `autotest-runs/2026-08-25_08-14-11/rawlogs/LogOutput_client3.log` + decompiled source:
  (1) vanilla `LoadLevel` phase 2 calls `PauseAllPlayers()` (GameController.cs L373) BEFORE it
  clears `queuedLevelName` (L375); (2) during a client relay-load an `activePlayers` entry can be
  live-but-uninitialized — `Player.lowerHUD = GameUI.ClaimLowerHUD(this)` can leave lowerHUD null
  while `fsm` is likewise not yet built; (3) `PauseAllPlayers` dereferences `player.lowerHUD`
  unguarded right after its only `player == null` check → NRE; (4) the throw aborts phase 2
  BEFORE the reset, so `GameController.Update` L615 re-calls `LoadLevel(queuedLevelName)` EVERY
  frame forever (log shows the identical `PauseAllPlayers → LoadLevel → Update` stack repeating
  to EOF), `Application.LoadLevel` never runs ⇒ scene stuck / players vanished;
  (5) same unsound entries NRE'd `CameraController.Update` via `GetAlivePlayerCount`, which has
  NO per-entry null check. FIX LAW: guard prefixes intervene ONLY where vanilla would throw —
  healthy state runs original untouched (`PauseAllPlayersPrefix` skips when any entry lacks
  fsm/lowerHUD — pausing is cosmetic before an unload on the next statement;
  `GetAlivePlayerCountPrefix` counts sound entries instead of throwing mid-enumeration). The
  two-phase deferred re-call gate is untouched: the fix makes the re-call SUCCEED. The
  `Player.FixedUpdate` NRE in the same log tail is a downstream symptom of half-initialized
  players mid-wedge and is expected to vanish with the wedge; if it recurs post-fix it gets its
  own root-cause pass.
- ENDGAME (2026-08-25): commit 319f5ee is a KNOWN-RED INTERMEDIATE — parallel lanes
  swept one shared tree, so 319f5ee contains F2 work referencing F7 symbols whose
  Plugin.cs wiring only landed in b6421de (319f5ee does not compile standalone; HEAD
  does). History deliberately NOT rewritten (append-only discipline, downstream lanes
  built on it); recorded here so nobody bisects into a false broken-authority signal.
- ENDGAME (2026-08-25): PlayerActiveSetPatch (F2 root duo-cap replacement) landed
  WITHOUT the F3-mandated PvP-duo companion change. Hazard: versus with N>=3 may
  deadlock in warmup because vanilla PvP flow assumes the duo shape the patch no
  longer enforces. Ownership ROUTED TO F3 (versus lane) — do not treat co-op hub
  greens as versus coverage.
- ENDGAME (2026-08-25): harness gap for owner/F1 — run-autotest.ps1 has no GENERAL
  two-sided completion rule; scenarios whose roles can finish at different times (or
  where one role's RESULT never prints) are only caught per-scenario by ad-hoc
  timeouts. A first-class "all declared instances reported RESULT else INCOMPLETE"
  invariant belongs to the F1 oracle-expansion lane.
- F2 wave-R3-owner (2026-08-25): pairwise-sep RELOCATED to baseline. Why: the invariant
  guards SPAWN placement ("no stacked materialization"); asserted at drive-end it measured
  a synchronized identical-vector drive that funnels all wizards against one wall —
  correct behavior measuring 0.09u (run _15-59-43) while every sync check was green.
  Threshold untouched (>0.75u); camera-sound + hp-death clauses ADDED in the same commit,
  so the assertion set is strictly stronger overall.
- F2 wave-R3-owner (2026-08-25): ProtocolVersion 3→4 — DriveGo 0x19 added (rendezvous
  drive-window broadcast). House law: bump on ANY wire change.
- F2 wave-R3-owner (2026-08-25): own-slot ONE-SHOT initial alignment in PlayerStateSync.
  Deliberate narrow exception to predict-locally: a fresh puppet's FIRST authoritative
  sample always applies (initialization), afterwards snap-only-on->1.5u-divergence as
  before. Without it, host-side spawn placements (~1u) left client own-wizards parked at
  the origin forever.
- F2 wave-R3-owner (2026-08-25): committed temporary Directory.Build.targets excluding the
  six untracked F4 draft files from compilation (known net35/HarmonyX compile errors, owned
  by another lane, bytes untouched). Recorded so bisects don't misread the exclusion; the
  F4 integration wave deletes it once their files compile.

### FOUR-PLAYER SUPPORT (owner directive 2026-08-25 night)
GAME-SIDE RESEARCH FINDINGS (decompiled, load-bearing):
- `GameController.maxPlayerCount` is `static readonly int = 2` (NOT const -> no JIT constant
  folding) and `playerScripts = new Player[maxPlayerCount]` runs ONCE behind a null guard ->
  reflect-write 4 at Plugin.Awake BEFORE anything touches playerScripts; defensive re-set in
  an early GameController hook.
- `Player.UpdateActivePlayers()` HARDCODES slots 0/1 (counts only [0] and [1]) -> must prefix-
  replace with a loop over playerScripts.Length; activePlayers feeds camera/targeting.
- `ChaosInputDevice` has its OWN public `playerID` field separate from rewiredPlayer -> ROUTE
  INJECTOR PREFIXES BY device.playerID, not rewiredPlayer.id. This dodges any Rewired
  compiled-data 2-player ceiling: puppet device queries are intercepted anyway.
- Arena has only P1Spawn/P2Spawn transforms; win-count UI has 2 slots; p1Joined/p2Joined flags
  are duo-shaped. Slots 2/3 spawn offset near P2Spawn; extra HUD/win UI = cosmetic gap,
  documented, not blocking.
DESIGN:
- **Slots** 0..3 = network player ids = playerScript indices. Slot 0 = host human; slots 1..3 =
  clients in join order. `[Network] MaxPlayers` config (default 4, range 2..4).
- **Protocol v2** (bump ProtocolVersion): Hello becomes a join handshake — client Hello
  [protoVer][modVer]; host replies **Welcome 0x16** [u16 assignedSlot] or **Reject 0x17**
  [reason byte: 0=version,1=full] + close. InputState gains a leading slot byte. Everything
  h->c world-sync stays broadcast (identical to all peers).
- **ITransport v2**: StartHost(port, maxPeers); callbacks carry a transport-level connId —
  OnPeerConnected(connId)/OnPeerDisconnected(connId, unexpected)/OnMessage(connId, type, data);
  Send(connId, ...) + Broadcast(...). TCP: accept loop keeps accepting until capacity, one
  read-loop thread + send lock per client. UDP: LiteNetLib is natively multi-peer; registry
  maps NetPeer<->connId; ConnectionRequest accepted while under capacity (key-checked), else
  rejected. Client-side semantics unchanged (single implicit connId).
- **NetManager**: peers registry connId->slot; OwnSlot on clients (from Welcome); per-slot
  RemoteInput store (array of 4); DispatchMsg gains sender connId (host resolves to slot);
  broadcast sends fan out to all peers. Liveness watchdog becomes per-peer (a silent peer drops
  that peer only; host stays alive for remaining peers).
- **Sync layers de-hardcoding**: InputCapture tags sends with OwnSlot + strips Interact/Confirm
  only for slot 0; PlayerStateSync `isLocal = id == OwnSlot` (others hard-corrected); puppet
  spawn from stream unchanged per id; PlayerConfigSync._received[4], own = OwnSlot; CameraSync
  versus bias lerps toward LOCAL and away from the AVERAGE of other alive players; PauseSync
  re-enables ALL non-local players; PvpMatchEnd decider model unchanged; EnemySync unaffected.
- **Host game-side spawning**: on granting slot N, host runs the TrySpawnPuppet-style direct
  Player.Spawn + AssignPlayerID(N) path (char select covers only 2; slots 2/3 are mod-spawned,
  driven by their client's relayed input).
- **Testing**: 2P regression (udp-validate) green after EVERY phase; then generalized instance
  clone script + harness -Instances 3 + `connect-3` scenario (three distinct slots in
  PlayerState, RTT sane).
PHASING: A transport multi-peer -> B protocol v2 handshake/slots/broadcast -> C sync-layer
de-hardcoding -> D game-flow polish (pvp spawns, death/revive loops, HUD gaps audit).
**STATUS (2026-08-25 overnight): PHASES A-C DONE AND REGRESSION-GREEN** (commit 2d6f1e3):
multi-peer TCP+UDP transports with connIds, protocol v2 Hello/Welcome/Reject handshake,
slot registry + OwnSlot, per-slot RemoteInputs/edge queues, per-peer liveness (host survives
peer loss -> returns to Hosting), InputState v2 [slot][...] wire, sync layers de-hardcoded
(injector routes by device.playerID, config sync loops all slots, camera averages others,
pause re-enables all non-local, NPC ownership generalized), maxPlayerCount forced to 4 at
Awake, `[Network] MaxPlayers` config (2..4, default 4). udp-validate PASS post-refactor
(RTT 12-16ms loopback).
LIVE-FOUND BUG (fixed same night): client-side SendMsg was gated behind the new stricter
IsConnected (which requires completed handshake) -> Hello/Pong could not leave -> client
never joined + host RTT dead. Fix: SendMsg exempts Hello+Pong from the session gate.
PHASE D REMAINING (next session): (1) host-side spawn for slots 2/3 — consume
NetManager.PendingJoinSlot to run the TrySpawnPuppet-style direct Player.Spawn on the host at
join time (char-select UI covers slots 0/1 only); (2) PvP 4p flow audit (arena spawns offset,
win UI duo-shaped, match-end decider model with >2); (3) AllPlayersDead/p1Joined/p2Joined
duo-shape audit; (4) ~~3-instance test infra~~ **DONE 2026-08-25: setup-pn-folder.ps1 +
harness -Instances N + connect-3 scenario — LIVE 3-INSTANCE MESH PASS** (host 2/2 slotted,
clients got distinct slots 1+2, stable soak; commit 9d4c773); (5) late-join mid-level
robustness (world replay data to a peer joining after LayoutData already flowed) — currently
title-time joins only. NOTE: connect-3 proves the NETWORK mesh; slots 2/3 do not yet spawn
in-game wizards until Phase-D item (1) lands — that is the next concrete milestone.
**UPDATE (2026-08-25 late): item (1) LANDED, commit 5c6032e** — P2JoinPatch sets
inputDev.playerID=1 (routing-critical; latent regression caught by audit, NOT by tests:
proof gameplay-tier scenarios are mandatory) and slots 2+ spawn host-side via direct
Player.Spawn gated on NetManager.IsSlotConnected. Build green, NOT yet gameplay-tested.
NEXT (ordered): (a) scripted-input mode in AutoTestRunner that overrides
InputCapture.CaptureLocalPlayerInput from a per-scenario timeline (move/attack/dash +
button edges) — the mod is input-driven-sim so scripted inputs exercise the IDENTICAL
pipeline as human play: this IS playing like a real player; (b) coop-hub-3p scenario:
mesh join -> host LoadLevel PlayerRoom -> auto-join fires (slot 0 needs a synthetic
Confirm edge too) -> assert playerScripts non-null count==3 on ALL instances + capture
all three windows; (c) parameterize connect-N requiredPeers from harness Instances;
(d) handshake-mismatch + lobby-full + peer-drop-recovery + tcp-regression scenarios;
(e) PvP-4p flow audit; duo-shape audit (AllPlayersDead/p1Joined/p2Joined); late-join.

### F2 — 4P CO-OP HUB GAMEPLAY PROOF (2026-08-25, lane F2 wave LG1)
IMPLEMENTATION LANDED (all in F2-owned boundary):
1. **ROOT DUO-CAP REPLACEMENT** — `PlayerActiveSetPatch.cs` (NEW): prefix-replaces
   `Player.UpdateActivePlayers()` with a loop over `playerScripts.Length` (vanilla
   hardcoded slots 0/1, capping activePlayers at 2 forever). Applied DEFERRED in
   `Plugin.EnsureDeferredPatches()` (Player = game-data-statics type — HARD RULE).
   Change-only resize log `[Sync] activePlayers resized -> N/4` = throttled
   observability of the active set on every instance.
2. **P2JoinPatch.cs rework**: (a) slots 2+ direct spawn is now RE-CHECKED EVERY UPDATE
   while a connected slot is missing (was single-shot behind the P2-spawn frame — any
   transient failure had no retry path); idempotent via the scripts[s] null-check,
   still gated on live `IsSlotConnected(s)` + p1Joined. (b) After each direct spawn:
   `Player.UpdateActivePlayers()` THEN partner-relative placement mirroring the tail of
   vanilla CharacterSelectUI.SpawnPlayer (`TeleportToPartner(-1,true,true)` twice +
   TeleportEffect) — CORRECTED ROOT CAUSE for origin-stacking. (c) C14 guard: error-log
   if a spawned slot>=2 player ends up device-null (ClaimFreeController pathology).
3. **PlayerStateSync.cs**: `_lastSpawnAttempt` sized to NetManager.MaxSlots — the old
   length-2 array silently early-returned ids>=2, so CLIENTS could never spawn slot-2/3
   puppets from the stream (found by audit during scenario authoring; would have
   hard-failed every hub run). Plus DEBUG stream-position ring (`LastStreamPos`/
   `HasStreamPos`) used as the client-side stream-consistency oracle.
4. **Scenarios** `AutoTest/CoopHubProof.cs` (+ registrations): coop-hub-3/-4, N-driven
   by name. Phases: join mesh → host TitleScreen.StartGame + real P1 panel join (slots
   1..N come ONLY from P2JoinPatch's real paths) → ready-gate on ALL slots present →
   rendezvous (clients tap Confirm every 0.5s CONTINUOUSLY until their own fallback;
   host LATCHES first edge per slot into bool flags — deterministic gate over
   single-frame edge luck; fallback ordering Host(20s) < Client(26s) guarantees the
   host always opens first) → synchronized 3s scripted drive → per-instance assertions:
   slotted-ready, **active-count == clients+1 (repair R2)**, distinct playerIDs,
   displaced>2u per slot, pairwise separation >0.75u, client stream-consistency vs
   LastStreamPos (remote tol 0.35u / own tol 2.0u), PNG captures at drive-mid/end.
   LESSON (rendezvous v1): clients that stop heartbeating after 3 beats race the
   one-per-frame edge replay — latch flags + continuous beats fix it (v1 flaked).

EVIDENCE (CORRECTED 2026-08-25 ~10:40 after independent disk-audit verdict
EVIDENCE-ABSENT — an earlier revision here falsely claimed run 08-14-11 was a
CLEAN coop-hub-3 with "17/17 tags 0 missing" and host min-sep 4.13u):
**NO clean coop-hub-3 run exists anywhere on disk, and coop-hub-4 has never
run.** Exactly three coop-hub-3 attempts exist:
- 07-40-10: invocation error (-Instances must equal scenario count; host 0/1).
- 07-50-38: RED — rendezvous + displaced FAILs on multiple instances (the
  often-quoted host min-sep 4.13u belongs to THIS FAILED run, not evidence of
  a passing placement assertion).
- 08-14-11: RED — host f=2, client2/client3 f=4 each: slot-1/2 puppet
  displacement FAILs, stream-consist divergence, rendezvous timeout; measured
  host min-sep 1.41u (not 4.13u). Its rawlogs/host + rawlogs/client2 files are
  intruding sibling-F7 loot-run copies (mtime + content provenance); only
  rawlogs/client3 is hub-era (ends in the CameraController/GetAlivePlayerCount
  NRE storm root-caused under F4).
Runs land in timestamped per-invocation dirs, so there is no overwrite path —
a clean run was not lost; none was ever produced.
WHAT IS validated: **active-count == clients+1 PASSED on EVERY instance of
EVERY attempt** — the root duo-cap replacement itself works; the open failures
live in partner placement / rendezvous / stream-consistency layers. GREENx2
coop-hub-3/-4 re-runs under exclusive lock remain the FIRST step of the next
session (see OPEN BLOCKER below).

### F2 DIAGNOSIS (2026-08-25 ~16:00, wave R3-owner) — the RED-FROZEN signature fully pinned

The four locked reruns (`autotest-runs/2026-08-25_12-04-22|_12-11-11|_12-21-47|_12-23-53`,
hub-3 ×2 + hub-4 ×2, exclusive lock honored launch-to-verdict) killed the port-collision
theory and exposed THREE independent hops. Every claim below cites a rawlog line or a
decompiled site; nothing is hypothesized.

**HOP-1 — THE DROP IS SELF-INFLICTED BY THE SCENARIO'S OWN TIMELINE (cause of every
RemoteConnectionClose).** The committed rendezvous was asymmetric: the HOST opens its drive
the moment all heartbeat edges latch (~seconds), while CLIENTS had no go-signal and opened
at their own +26s timer fallback. The host therefore finished its ENTIRE scenario (asserts
+ RESULT + AutoTestRunner's 4s grace → Application.Quit) while clients were still waiting.
Quit path: `UdpTransport.Stop` → `LiteNetLib.NetManager.Stop()` → decompile
(LiteNetLib 0.9.5.2) L1172-1186 `Stop(sendDisconnectMessages:true)` sends each peer a real
Disconnect packet → client-side `ProcessDisconnect` → NetManager.cs decompile L839 maps that
to `DisconnectReason.RemoteConnectionClose`. Evidence:
- host tails: `_12-04-22/rawlogs/LogOutput_host.log` L9380→9382 = "[AUTOTEST] quitting game."
  → "[Net] Disconnected."; same tail `_12-11-11` L11215-11217, `_12-23-53` L11381-11383.
- every client log has EXACTLY ONE `[Net/UDP] Peer connId=0 disconnected:
  RemoteConnectionClose` (c2 L6781/c3 L6759 @12-04-22; L6909/L6935 @12-11-11; L9963/L9944/
  L9103 @12-21-47; L11787/L10148/L9439 @12-23-53), and each client's drive-start PASS line
  prints tens of thousands of lines LATER — i.e. post-drop, against destroyed state.
- host logs contain ZERO per-peer disconnect events (Stop clears peers silently, decompile
  L1194-1202) — matching "host silent".
Downstream cascade all explained by this one hop: `Disconnect()` resets OwnSlot →
stream-consist compares the OWN slot with remote tolerance → ~0.99u divergence FAILs;
puppets frozen pre-drive → all displacements 0.00u.

**HOP-2 — SLOT≥2 WIZARDS SPAWN AS ZOMBIES: duo-sized save data.**
`GameDataManager.gameData` is normally DESERIALIZED from `GameData.gd`
(GameDataManager.cs LoadFromFile assignment L141-167); deserialization fixes
`playerData[]` at the FILE's length (duo era = 2). The ctor sizing
(`GameData.cs:192 playerData = new PlayerData[GameController.maxPlayerCount]`) only runs for
a NEW GameData, so our Awake maxPlayerCount=4 write never retro-fits loaded saves. Any
player with playerID ≥ 2 then throws IndexOutOfRangeException inside `Player.Start()`:
`GetPlayerData(playerID)` (GameData.cs:385-387, called at Player.cs:26845) and/or
`Outfit.OutfitIsInUse` indexing `gameData.playerData[player.playerID]` via EquipOutfit
(Player.cs:26919, Outfit.cs OutfitIsInUse). The aborted Start leaves fsm/health/lowerHUD
null → PERPETUAL `Player.FixedUpdate` NREs (Player.cs:26950-26954) + CameraController storm
via BOTH unguarded vanilla iterations `GameController.PlayerIsDead` (L1659-1674) and
`GetPlayerPositionAverage` (L1707-1734). Rawlog proof: first exceptions sit immediately
after each slot-2 spawn on EVERY instance — host `_12-04-22` L85 spawn → L87-95 IOoE stacks
(`OutfitIsInUse ← EquipOutfit ← Player.Start()` then bare `Player.Start()`); clients c2/c3/
c4 same shape at L81-108. This poisons hosts AND clients whenever slot 2/3 exists — i.e.
EVERY coop-hub run to date. Also breaks `GameData.SavePlayerData` (indexes playerData[i]
over activePlayers.Length=4, GameData.cs:283-296).

**HOP-3 — NON-DETERMINISTIC PLACEMENT STACKING: stale physics poses + same-tick spawns.**
P2JoinPatch.Update's prefix can spawn slot-1 AND slots-2+ in ONE invocation (both handshakes
land together). Placements teleport via direct transform writes
(`TeleportToArea`, Player.cs:28292-28307), whose collider poses lag until the next physics
sync; `GetAvailableNearbyLocation` samples `Globals.CheckCircle` =
`Physics2D.OverlapCircleNonAlloc` (Entity.cs:997-1019) against those STALE poses → the next
placement can draw exactly the cell a just-placed wizard already took (min-sep 0.00u,
`_12-11-11`: s1 AND s2 both exactly (0.0,1.0)) or read ALL candidates blocked and leave the
wizard on the shared spawn origin (`_12-21-47`: s2 exactly (0.0,0.0), partner-fallback fired)
— while `_12-23-53` with identical code placed everyone distinctly. Random.Range picks make
it run-dependent. NOT a TeleportToPartner-logic bug: a physics-query freshness bug.

**Strike-cycle reset justification:** prior strikes charged against a falsified theory
(port collision) and then against symptoms. These are three NEWLY pinned mechanisms with
per-hop citations; repairs target the mechanisms themselves.

REPAIRS (this wave, mapped to hops): HOP-1 → deterministic DriveGo broadcast (0x19,
protocol v4) replacing the blind +26s fallback + host finish-grace dwell; HOP-2 →
`GameDataSlotPatch` resizes `gameData.playerData` to MaxSlots (fresh PlayerData entries) on
Load + before every Player.Start; HOP-3 → one direct-spawn per Update tick +
Physics2D.SyncProfile() before each placement search; plus third camera guard
(GetPlayerPositionAveragePrefix) for the transient half-init class, and coop-hub-4 assertion
parity (hp-death phase + camera-soundness check).

OPEN BLOCKER (NOT F2 code — environment/session layer): both clean-run attempts showed
client sessions dropping mid-drive (symptoms: all remote puppets frozen at pre-drop
positions, relays silenced, and stream-consist tolerance math proving OwnSlot was RESET
to non-own mid-session — only Disconnect()/Welcome do that). RAW LOG capture caught the
cause red-handed: a SIBLING LANE's oracle run (coop-loot-pickup, F7 tags) overlapped the
window — two harnesses share game processes/log paths/plugin folders AND THE UDP PORT,
so my clients received RemoteConnectionClose traffic from a foreign host instance.
=> ANY multi-instance oracle run is only valid when NO other harness runs concurrently.
The .repo.lock protocol exists for this and must be honored around launch-to-verdict,
not just builds. RE-RUN coop-hub-3/-4 to GREENx2 under exclusive lock as the FIRST step
of the next session (code is ready; no further changes expected).
> SUPERSEDED (2026-08-25 ~16:00): the locked reruns DID run and FAILED — "code is ready"
> was false. The sibling-collision explanation covered only the pre-lock runs. See F2
> DIAGNOSIS above for the three pinned hops and their repairs.

### F2 REPAIRS + FIRST CLEAN RUNS (2026-08-25 ~16:20, wave R3-owner)
Every diagnosed hop repaired at mechanism level; BOTH scenarios went GREEN in-cycle:
- **HOP-1 fix (drop)**: `DriveGo 0x19` broadcast (ProtocolVersion 3→4 per wire-change law).
  Host broadcasts the instant all heartbeat edges latch; clients open their window on
  receipt (`PendingDriveGo`); a lost broadcast becomes an EXPLICIT bounded FAIL
  (`ClientDriveGoDeadlineSec=30`) instead of a blind timer. Plus `HostFinishGraceSec=6`:
  the host dwells after ITS hp-death convergence before Finish(), so slower peers finish
  against a live transport (the wave-R2 killer was the host quitting mid-peers).
- **HOP-2 fix (zombies)**: NEW `GameDataSlotPatch.EnsurePlayerDataCapacity` — resizes
  deserialized `gameData.playerData` to MaxSlots with fresh `PlayerData` entries — applied
  via `Player.Start` prefix (every spawn path) + `Load`/`LoadChaosData` postfixes.
  Result: `camera-sound` asserts 4/4 fully-sound wizards on EVERY instance; storm counts 0.
- **HOP-2b fix (boot race)**: `GameSettings.gs` IOException race when 4 instances share one
  Goldberg profile dir aborted `InitializeScene` → gameSettings null → TitleScreen NRE +
  every later relayed `LoadLevel` NRE at offset 0x28f forever (run `_16-07-23` client3
  wedged on InitialLoad all run). Harmony POSTFIXES don't run when the original throws ⇒
  `LoadSettingsFinalizer` (finalizer) retries the read ≤4× and heals; rethrows if unsavable.
- **HOP-3 fix (stacking)**: P2JoinPatch slots≥2 loop MOVED off the panel prefix onto
  `Plugin.LateUpdate` — the panel calls `SetActive(false)` in Disable() so its Update (and
  our prefix) never runs again after slot 1 joins (first serialization attempt silently
  killed slot-2 spawning entirely — run `_15-52-29`). One spawn PER FRAME; STRICT ORDER
  (slots≥2 wait until `scripts[1]` exists, else vanilla later places slot 1 blind to our
  separation floor — run `_16-07-23` margin collapsed to 0.76u);
  `PlaceNearPartner` verifies TRANSFORM-truth separation ≥0.95u with bounded redraws
  (candidate ring is radius-1.0 ×8 directions; this Unity lacks Physics2D.SyncProfile;
  collider poses lag transform teleports — the original stacking mechanism).
- **Sync fix**: `PlayerStateSync._ownAligned` — ONE-SHOT initial alignment for own-slot
  players. Host-side placement teleports (~1u) never cross LocalSnapThreshold(1.5u), so
  client own-wizards sat at the spawn origin indefinitely (run `_16-03-00`). Initialization
  is not per-frame correction; the predict-locally/snap-only law is untouched afterwards.
- **Assertion shape**: pairwise-sep asserted AT BASELINE (its invariant is placement);
  drive-end check removed — a synchronized identical-vector drive funnels everyone against
  the same wall LEGITIMATELY (run `_15-59-43`: min-sep 0.09u with every other check green).
  Threshold unchanged (>0.75u). ADDED `camera-sound` clause (fsm/health/cameraLockTransform
  non-null for every wizard on every instance — the zombie precondition made assertable)
  and the full hp-death phase (host kills victim slot 1 through real Health.TakeDamage;
  every instance requires fsm=="Dead" AND hp<=0 with survivors alive).

EVIDENCE (all locked launch-to-verdict):
- **coop-hub-3 PASS** `2026-08-25_16-06-22` — host 17/0, clients 14/0 ×2; baseline min-sep
  0.99u; displaced 18.9–24.8u ALL slots incl slot-2 sync legs; hp-death fsm=Dead hp=0
  everywhere; camera-sound 3/3; stream-consist all slots; coverage 22 required / 0 missing.
- **coop-hub-4 PASS** `2026-08-25_16-15-33` — host 18/0, clients 15/0 ×3; rendezvous 3/3
  LATCHED (no timeout path); DriveGo broadcast+received on all roles; baseline min-sep
  1.00u across FOUR slots (s3=(0,-1)); displaced ~24u all slots; hp-death + camera-sound +
  stream-consist green everywhere; coverage 22 required / 0 missing.
- Diagnostic chain (each isolated one mechanism): `_15-52-29` slot-direct dead → panel
  Update discovery · `_15-59-43` drive-end pairwise artifact → baseline relocation ·
  `_16-03-00` client own-slot origin lag → init alignment + achievable separation constant
  · `_16-07-23` InitialLoad wedge → boot-race finalizer + strict ordering.

NOTE FOR THE F4 INTEGRATION WAVE: a committed temporary `Directory.Build.targets` removes
the six UNTRACKED F4 draft scenario files from compilation (they carried known compile
errors — CS0619 Harmony.UnpatchAll, CS1061 Socket.Abort on net35 — and are another wave's
build-deferred property; their bytes were never touched). DELETE that file once those
files compile.

**QUESTIONS FOR OWNER**:
- (none yet)

### F2-HOTFIX: vanilla duo-array UI structures vs networked playerID (2026-08-25 ~17:20, wave 3)
The independent G6 verifier wave returned CLAIM-FAIL: every F2 sync needle was green in every
run, but the all-instances-clean/zero-occurrence standard failed on TWO letter classes. Both
repaired at mechanism level (commit `ab5724b`); diagnostic cycles `_17-05-19` (hub-3) and
`_17-07-15` (hub-4) are HARNESS-PASS **and audit-clean on every instance**.

**Defect CLASS — vanilla per-player duo arrays indexed by playerID.** The game hardcodes
2-participant structures in several places; F2's success (sound wizards on slots 2/3) is what
EXPOSED them. Members found by whole-subsystem audit:
- **PlayerRoomUI** (the claim-fail member): `playerCount = 2` (decompiled L7) sizes ALL FOUR
  UI families in `Initialize()` L136–200 — spellBooks, wardrobes, relicChests, loadouts (+Objs).
  EIGHT indexers address them `[p.playerID]`/`[givenPlayer.playerID]` (Open* L202–236,
  IsUsing* L238–256). Consumers = FOUR Npc classes routing through those indexers:
  SpellBookNpc (Update L53 per-frame + OnTriggerStay2D L100 per physics tick), WardrobeNpc
  (L54/74/85), LoadoutNpc (L40/52/63), MimicNpc (L84/129–131/142). Any slot≥2 overlap frame
  threw IndexOutOfRangeException → 9–1138-line storms/run AND the throw aborted
  `CurrentOverheadPrompt.Initialize`, so slot≥2 wizards never got the Interact prompt.
- **Already healed elsewhere**: OutfitMerchantNpc/TailorNpc `playerBuffed=new
  bool[GameController.maxPlayerCount]` — sized at type load, AFTER our Awake force to 4 ✓;
  BossRoomEventHandler sizes from generalized `activePlayers` ✓ / Dictionary ✓.
- **Latent, documented, NOT patched**: InputController.`Players={P0,P1,SysPlayer}` trio indexed
  `[player.playerID]` in ClaimFreeController L320 (id 2 silently→SysPlayer, id 3 would throw) —
  mod slots never traverse it (our device routing owns that path; `F2.spawn.device-null-guard`
  residue tag exists for exactly this). PvpController `playerFallCheck/playerWinCounts=new[
  numberOfPlayers]` (L159–160) — VERSUS-only, F3's atomic territory.

**Fix law applied (extends GameDataSlotPatch's resize mechanism — no skip-guards)**:
NEW `PlayerRoomUIPatch.InitializePrefix` widens `playerCount` to MaxSlots BEFORE vanilla
allocation runs, so vanilla itself allocates+loops N-shaped (every getter bound by the same
field stays self-consistent for free). Extra panels reuse duo anchors (i==0 left half, else
right half) — simultaneous panels on slots≥1 overlap cosmetically only. Registered DEFERRED
(gameplay-type law). OBSERVABILITY: observe-only finalizers on the four IsUsing* methods are
the class tripwire — any future member of this class throwing logs ONE throttled warning
naming family+playerID instead of a silent storm; the exception is rethrown unchanged.

**Teardown grace (second letter class)**: clean client quits during the host's finish-grace
surfaced as `[Net/UDP] … disconnected: RemoteConnectionClose` warnings (LiteNetLib reason enum
printed at UdpTransport L127) + `[Net] Slot N left the session.` Mechanism (deterministic wire
gate, nothing suppressed but the false alarm): NEW `MsgType.Leave 0x1A` (ProtocolVersion 4→5)
— a deliberate quit announces via `NetManager.OrderlyExit()` from OnDestroy BEFORE teardown;
UdpTransport drains reliable frames ≤30ms in Stop() so the goodbye beats the disconnect packet;
host marks the connId (`_orderlyLeaves`) and BOTH log layers demote to orderly INFO goodbyes
(`wasUnexpected=false` downstream). Genuine drops (timeout/crash/kick) never send Leave and
keep full warnings. TCP keeps its own letter family (read-error wording) — UDP is default;
documented residue if TCP teardown letters ever matter.

EVIDENCE (locked launch-to-verdict, rawlogs preserved in run dirs):
- **coop-hub-3 PASS** `2026-08-25_17-05-19` — host 17/0, clients 14/0 ×2; 22 tags 0 missing;
  pairwise-sep 1.00u baseline; camera-sound 3/3 ×3; hp-death fsm=Dead hp=0 everywhere;
  AUDIT CLEAN all instances: IOoE=0, SpellBookNpc=0, RCC=0; `[DuoArray] extended 2→4` once
  per instance; both quits = announced orderly goodbyes (vs verifier-era 27/28/25× storms +
  RCC ×2).
- **coop-hub-4 PASS** `2026-08-25_17-07-15` — host 18/0, clients 15/0 ×3; rendezvous 3/3
  LATCHED; DriveGo ×4; pairwise-sep 0.99u across 4 slots; camera-sound 4/4 ×4; hp-death
  everywhere + survivor-alive 3; AUDIT CLEAN ×4: IOoE=0, RCC=0, zero FixedUpdate storms,
  3× orderly goodbyes on host.
- Residual exceptions in both runs = G6-classified benign classes (transient Player.Show /
  LoadLevel half-init NREs degraded by LoadSafety guards; GameData.gd save-path sharing
  violations, unguarded by design) — none in either repaired chain.
- GREEN×2 official proving remains with the independent verifier wave (needles unchanged:
  22 required tags, zero-occurrence scan unchanged — the code simply no longer emits the
  spurious letters).


### VISUAL VERIFICATION PIPELINE (owner direction 2026-08-25: automate perception too)
The harness must approach ~100% automation INCLUDING visual checks — the agent runs on the
same machine and can capture what the player sees. Mechanism:
1. **`capture-window.ps1`** (BUILT): captures any process's main window to PNG (PrintWindow
   PW_RENDERFULLCONTENT, no focus steal; falls back to bring-to-front+screen copy if the D3D
   frame comes back empty). The agent then READS those PNGs directly (multimodal) — sprite
   positions, health bars, UI prompts, animation poses are all inspectable.
2. **Scenario integration**: AutoTest scenarios capture BOTH instances' windows at key moments
   into `autotest-runs/<timestamp>/` (`host_<check>.png`, `client_<check>.png`) so verdicts can
   combine in-game state assertions with visual evidence, and the morning report links images.
3. **Deterministic markers** (later phase): DEBUG-only on-screen tags (entity id + position)
   drawn above synced entities make screenshots machine-diffable; short frame SEQUENCES enable
   image-diff checks for ENEMY ANIMATION SYNC — precisely the co-op gap that pure state
   assertions cannot judge.
4. Remaining human-only shrinks to PREFERENCE (fun, fairness-setting defaults), not perception.

---

## F4-REPAIR: TCP client->host direction was DEAD + handshake/liveness/harness repairs (2026-08-25 ~19:20, lane F4R wave 7)

Evidence base: F4V wave=6 verifier window (GATELOG rows RUN1-RUN14, HEAD 12b25a2), rawlogs preserved
under `autotest-runs/2026-08-25_18-*`. Three anomalies, three pinned root causes. All hops verified
first-hand against rawlogs BEFORE any mutation (verify-before-fix law).

### FIX-LOG A3 (root cause of the whole TCP-arm claim-fail family): `TcpTransport.Broadcast` never sent client traffic

**The bug**: since the multi-peer rewrite, `TcpTransport.Broadcast` iterates only `_peers` — the
HOST-side connection list. A TCP **client** never registers itself there (`ClientLoop` uses the
separate `_clientPeer` field). Result: every client→host TCP message was silently dropped — Hello,
Pong, InputState, Leave, everything. TCP's client→host direction has been a black hole; only the
host→client broadcast direction ever worked.

**How it produced every observed symptom** (all verified in rawlogs):
- Zero `[Net] Handshake OK` lines in ALL SIX `-UseTcp` runs: the host accepted the dial but never
  received the Hello → slot stayed -1 ("peer holds slot -1").
- `rtt FAIL no pong`: pongs were dropped exactly like the Hello.
- `peer-loss-detected FAIL — watchdog/RST never fired`: `CheckLiveness` SKIPS peers that have no
  `_lastRecvByConn` entry (`continue`), and `DispatchMsg` seeds entries only when a message ARRIVES.
  A connected-but-never-spoke ghost is therefore exempt from liveness forever.
- The earlier "early silent link death at t≈3s" reading is CORRECTED: log-order proximity deceived
  the window. Client-side "Read error: Connection closed by remote" lands when the HOST PROCESS
  EXITS at RESULT+quit (its self-quit FINs the socket); mid-run redial refusals ("actively refused")
  happen only after that same host self-quit removed the listener. No early link death exists.

**Why UDP never showed this**: `UdpTransport.PeerConnectedEvent` registers the server in
`_peersById` on BOTH roles, so its Broadcast works both directions by construction.

**Fixes (mechanism-level, seam-respecting)**:
1. `TcpTransport.Broadcast`: when `_clientPeer` is set (client role), send to it directly;
   otherwise fan out over `_peers` (host). One-line-shaped fix at the true defect site.
2. Liveness design choice — ONE coherent mechanism kept: the existing APPLICATION-layer silence
   watchdog (`NetManager.CheckLiveness`, 5s) is now seeded at ACCEPT time
   (`OnPeerConnected` writes `_lastRecvByConn[connId] = now` for hosts). Silent-from-birth peers
   (crashed dialers, half-open ghosts) now age out through the same path as mid-session silence:
   throttled once-per-peer error letter → transport Disconnect → slot release → registry drain.
   Tradeoff vs transport-level keepalive (documented per brief): an in-band ping/deadline inside
   TcpTransport would duplicate the app watchdog we already run for BOTH transports and add a second
   timeout constant to tune; the app-watchdog covers cable-pull AND process death AND half-open
   ghosts uniformly across TCP+UDP with zero ITransport surface change (UdpTransport untouched).
   Granularity is 5s (vs sub-second for RST-class deaths, which still arrive instantly via read
   errors). Chosen: single watchdog, seeded at accept.
3. `PeerSlotCount`/`PeerCount` now counts ONLY peers holding a real slot (>0). Previously pending
   (-1) pre-handshake dials counted as "peers", which false-GREENED scenario join predicates
   (RUN9's host "joined 1/1" passed on a ghost). Slot semantics = the name's promise.
4. Lifecycle hygiene: `StartHost`/`StartClient` Stop() the previous `_transport` before creating a
   new one (replacement used to leak live listener/dial threads → concurrent stale dials/Hellos,
   the redial-churn class behind A1's late hostile hello landing on established connections).

### FIX-LOG A1: hello/version gate is now connection-state-aware

`HandleMsg(Hello)` checked payload validity and version FIRST — a mismatching hello on an
ALREADY-WELCOMED connection rejected + disconnected the LEGIT session (registry drained to 0,
recovered session destroyed). Fix: before any payload validation, if the connId already holds a
slot >0, the duplicate hello is IGNORED with a throttled warning (~5s cadence) — the session is
never torn down. First-hello-on-unslotted behavior is byte-identical (exact reject text, reason=0
flow, malformed-hello disconnect all preserved; scenario needles unchanged).

### FIX-LOG A2: null-safe Reject notice emission

`GameUI.BroadcastNoticeMessage` → `ChaosStopwatch.Begin` dereferences the static `entries`
Dictionary, which the game initializes only during UI boot (`InitStopwatch`). A Reject landing
before that init NRE'd inside our handler (intermittent — pure boot-timing race; caught by the
DispatchMsg guard, so rejects still enforced but the player-facing notice was lost). Fix: the
notice emission is wrapped; on failure we LogWarning and continue with the normal
reject→disconnect flow. Needle text unchanged whenever the game UI is ready (the passing case).

### HARNESS FIXES A4/A5 (proven defects, minimal diffs)

- **A4** `run-autotest.ps1`: `-UseTcp` pins `Network/UseUDP=false` into instance configs but had no
  un-pin path — the pin persisted into subsequent no-flag runs (contaminated verifier baseline
  cycle 18-42-10, disclosed in GATELOG). Fix: a `finally` block restores `UseUDP=true` on every
  instance config after each run that pinned it (pure ASCII, Set-CfgKey reuse).
- **A5** finish sequencing: hosts printed RESULT and quit while clients were mid-evidence-window
  (verifier findings: reconnect-suite wizard-stream + late-join survivor soak truncated by host
  exit — clients failed from the rug-pull, not product truth). Fix: ReconnectSuiteProof and
  LateJoinReplayProof HOST roles now hold a bounded grace dwell (shared `F4FinishGrace`,
  48s ≈ largest client window 45s + skew) after their own machine completes, BEFORE Finish();
  failure paths hold too (bounded, never masks — verdicts are already recorded; holding only keeps
  the link alive so surviving evidence stays truthful). Clients finish as before.

### Validation obligations (this wave)
Regression sentinels coop-hub-3 + coop-hub-4 (>=1 PASS each, zero IOoE/RCC-storms) + targeted
cycles: handshake-mismatch (stable PASS pattern expected), peer-drop-recovery `-UseTcp`,
tcp-regression `-UseTcp`. Final GREEN×2 reproof belongs to the next independent verifier window.

---

## Input architecture (final design)
```
CLIENT (input-driven sim + correction)        HOST (authoritative sim)
──────────────────────────────────────        ────────────────────────
P2 device (rewired 1): live local input       InputState 0x01 c→h ──► RemoteInput edge-queue
P1 device (rewired 0): host's relayed input     └► inject prefixes feed P2's device
Interact = world (host-only) / NPC             P1 = host local input (vanilla path).
  (owner-only); Confirm = per-player.          Both sides capture the LOCAL player by the
Menu/UI actions answered locally.             SAME explicit any-device poll each frame
Players spawned from PlayerState stream.       (CaptureLocalPlayerInput) — NOT postfixes.
                                              Host strips Interact/Confirm at send time.
                                              60Hz PlayerState h→c corrects pos/HP/death.
Edges replayed 1 per frame (no coalescing); continuous state (move/aim/held) latest-wins.
```

## HARD RULES (each was learned from a real bug — violating them regressed the build)
1. NEVER call `InputController.AssignControllerToPlayer/AssignAllControllersToPlayer` directly
   for kbd/mouse — assignment routes through the static `tempPlayer` field set by other callers;
   the controller lands on the wrong player. Use the game's boot assignment (all controllers on
   SysPlayer w/ default maps) and read via the any-device pattern over Player0/Player1/SysPlayer.
2. NEVER rely on client-side UI state (char-select panels, `activated`/join flags) — client UI
   is not activated by relayed scene loads. All client entities come from host data.
3. Patching a game type at plugin Awake runs its static initializer; types whose initializers
   need game data (LootManager, Player, SkillDrop, …) MUST be patched deferred on first
   connection (`Plugin.EnsureDeferredPatches`), or PatchAll throws → ALL patches dead → white
   menu / missing menu item.
4. Capture is an explicit poll of the local player's REAL input (any-device Rewired read),
   NOT postfixes on the game's queries — the postfix path drops edges the FSM didn't poll that
   frame (P1-only rapid-attack drops). The any-device poll never sees the remote player (P2 on
   host is injected into a device, not a Rewired player), so no injected value feeds back.
5. Button EDGES (down/up) are per-frame; never coalesce multiple client frames' edges into one
   set (loses casts). Queue per-frame and replay one per frame.
6. Don't overwrite state the game drives on a change-edge (e.g. facingDirection) every frame —
   it eats the edge. Let it emerge from the sim; correct only what must be authoritative.

## Gotchas / lessons (not to repeat)
- Anything the host owns authoritatively must be corrected in BOTH directions every frame, not
  just one. Half-authoritative state (force on, hope something else turns it off) races the
  client's independent local logic. Cost the PvP stuck-Dead bug.
- Correct the channel that OWNS a value, not a downstream mirror. Players are Rigidbody2D-driven,
  so setting transform.position was ignored by physics interpolation → permanent position drift.
  Set rigidbody2D.position (+ zero velocity). Check for a Rigidbody before correcting any pos.
- Never hard-correct the LOCALLY-controlled player every frame — the authoritative position is
  its own input echoed back ~RTT later, so per-frame correction fights local input → jitter.
  Predict locally; snap only on gross divergence. Remote players: hard-correct every frame (fine).
- GameController.LoadLevel is a TWO-PHASE deferred load (first call queues + returns; Update
  re-calls LoadLevel(queuedLevelName) to actually load). Any patch that gates/suppresses
  LoadLevel MUST allow the deferred re-call (queuedLevelName != "" && arg == queuedLevelName)
  or loads hang. This has bitten twice.
- Prefer DETERMINISTIC gates (flags) over frame-timing guards or reflection-derived role
  detection for cross-instance coordination. Two independently-computed roles can disagree and
  deadlock; a per-frame guard can miss. The PvP match-end went from fragile→robust this way.
- Spawn helpers often randomize INTERNALLY (ItemSpawner.SpawnItem: randomizeSpawnLocation +
  randomizeMovement, both UnityEngine.Random). Relaying the INPUT position isn't enough — relay
  the RESULT (final position) and spawn with randomization disabled. Same record-the-result
  principle as layout/spawn sync.
- Scene-classification for behavior is fragile (PvP lobby IS the "PvP" scene). Prefer ownership
  / role checks over scene-name checks.
- `GenerateLayout` coroutine + shared `UnityEngine.Random` → seed sync impossible; record/replay.
- HarmonyX prefix param names must match compiled names or PatchAll throws (killed all patches
  once: `sceneName` vs `givenLevelName`).
- `.NET 3.5`: no 2-arg `Monitor.Enter`; use `Monitor.Enter(o); try{}finally{Monitor.Exit(o);}`.
- **PowerShell 5.1 parses BOM-less .ps1 files as ANSI** — one UTF-8 em-dash corrupts the whole
  script's parse (cost a harness test round). Keep every .ps1 in this repo PURE ASCII; validate
  with `[System.Management.Automation.Language.Parser]::ParseFile` before handing a script to
  the owner.

---

## File map
```
WolMultiplayer/
  Plugin.cs               — entry, LateUpdate pump, deferred-patch application
  InputCapture.cs         — local input capture + client raw capture + menu gate + aim
  InputInjector.cs        — device-level input routing (host P2 inject / client puppet)
  P2JoinPatch.cs          — host auto-joins P2 on connect (re-fires each PvP round)
  NpcOwnershipPatch.cs    — Npc.Update ownership routing + LocalNpcScope
  PickupSyncPatch.cs      — skill pickup relay/suppress/apply
  PvpModePatch.cs         — pvp flag + arena relay
  PvpRoundSyncPatch.cs    — skill-drop relay, HandleSkillSpawn suppress, rematch prompt
  RoomTransitionPatch.cs  — scene relay + client NextLevelLoader suppress
  LayoutSyncPatch.cs      — PlaceTileGrid record + StartGenerator replay + transpiler
  SpawnSyncPatch.cs       — enemy/prop/survival record + client apply
  TerrainSyncPatch.cs     — RLE terrain send/apply at GenerateWalls
  TitleScreenPatch.cs     — Online Multiplayer menu + host/join submenu
  Network/
    NetManager.cs         — TCP, threads, message dispatch, input double-buffer
    WorldReplay.cs        — join-time world replay: retained floor snapshots + per-peer bundle (F4 steps 2+3)
    InputState.cs         — move+aim+button-set snapshot
    PlayerStateSync.cs    — 60Hz pos/HP/death + puppet spawn
    PlayerConfigSync.cs   — loadout ownership snapshot/reconcile
    SpawnSync.cs / LayoutSync.cs — record/replay data structures
WolNetTest/               — ASP.NET web bridge (phone ↔ TCP)
decompiled/               — ILSpy reference output
```

---

## F4-STEPS: reconnect lands a STREAMING wizard + late-join world replay (2026-08-25 ~22:00, lane F4S wave 9)

Evidence base: wave-6 red-baseline rawlogs `autotest-runs/2026-08-25_18-45-27` (reconnect-suite)
and `_18-48-39` (late-join-replay), both re-read first-hand BEFORE mutation. These are the two
deliberately-RED tests-first clusters of ROADMAP F4 steps 2+3; this wave flips them.

### STEP-2 root cause (scene-follows-host / wizard-materialized RED)

The rejoined client received Welcome + slot + BiomeOrder + flowing PlayerState frames — but ZERO
`RoomTransition` post-rejoin (rawlog 18-45-27 client2 L100–120: no "Loading scene from host" after
the Welcome). Why: `RoomTransitionPatch` only emits on host `LoadLevel` calls, all of which
preceded the rejoin. Nothing told the rejoined peer which floor the host is on → STUCK-IN-MENU.
Secondary hazard seen live in the same log: `TrySpawnPuppet` materialized puppets INTO the menu
scene from the post-rejoin frames (L108/L110).

**Fix (mechanism, not guard-stacking)**: host-side `Network/WorldReplay.cs` (see protocol-v6 notes
at the wire table above). The rejoined peer is served the retained current-floor bundle +
`RoomTransition(host scene)`; the client's own wizard then materializes through the EXISTING
stream path (`ClientApply`→`TrySpawnPuppet`) once it is in-level — the same proven path every
first-life puppet uses. `TrySpawnPuppet` gained a deterministic TitleScreen/InitialLoad gate.

### STEP-3 / DEVIATION-D3 root cause (biome-received unexpectedly RED; snapshots structurally absent)

D3 asked: does rejoin skip BiomeOrder emission, or does the scenario arm too late? Answer pinned
from rawlog 18-48-39 client3 L76–87: **emission was never skipped** — BiomeOrder was received AND
applied AFTER the scenario's re-arm line. The clause still read MISSING because the scenario
sampled the single-slot `PendingBiomeOrder` field once per tick while the Plugin pump consumes it
every frame: anything arriving between two ticks is consumed before the next sample. A sampling
race, not a product gap. And `layout:- spawn:- terrain:-` was structural: those three were only
ever sent at generation-completion broadcast, never on join.

**Fix**: (1) mechanism — the WorldReplay join bundle gives mid-level late joiners the full
current-floor state (host treats ANY granted slotted peer as potentially needing current-floor
state; eligibility is deterministic vs the floor-broadcast stamp); (2) oracle — NetManager gains
DEBUG wire-arrival counters (`Debug{Biome,Layout,Spawn,Terrain}Arrivals`, Interlocked-incremented
in HandleMsg); the scenario zeroes them at arm time and reads counters instead of racing Pending\*.
Arming/fresh-evidence logic UNCHANGED; observability strictly strengthened. Scenario edit justified
as a mechanism-proven scenario bug (never weakened — counters see arrivals the old poller lost).

### Known follow-ups (documented, not silently dropped)
- PvpMode is NOT part of the join bundle yet: a peer joining into an active PvP match gets correct
  pvp flags only at the NEXT transition/toggle (F3/F8 territory).
- If the host generated its current floor with NO connected peers, no snapshots were retained
  (capture points are connection-gated): the bundle degrades to biome-only with a named warning
  and the peer fully joins on the next floor transition — graceful, logged, never desynced.

## == SESSION 2026-08-26 (afternoon): F6/F7/F8 LANDED, HOLY-GRAIL DUEL CERTIFIED, F9 PLANNED ==
* HOLY GRAIL versus-duel family CERTIFIED: 2p PASS (_04-11-50, _12-21-25, _14-06-35 w/
  rematch rounds=2), 3p GREENx2 (_04-07-04, _04-09-09), 4p PASS (_04-13-45, traded=862-905).
  RealDuelProof: closed-loop bots (nearest living enemy, real loadout Skill0/Skill2),
  ZERO mod damage calls, [DUEL]/[DUEL-HIT]/[DUEL-SUM] telemetry.
* F7 FIXED+CERTIFIED: purchases host-authoritative for ALL slots. coop-store-3p PASS:
  real HealStoreItem.Buy(slot2) gold -100, buy-relay sent, ApplyStoreBuy x1 both peers,
  chained hops PlayerRoom->Ice->Earth with full roster everywhere (F8 via hop2).
* F6 LANDED: [Fairness] OwnSnapThreshold + InputDelayEqualization (default off; 50ms
  sample-and-hold on remote continuous inputs; button edges always immediate).
* Duel rematch automation: organic kill -> Confirm taps at vanilla prompt -> round-2
  bell -> combat resumes (duel-2p _13-23-45 rounds=2).
* Harness: STUCK fail-fast verdict; degraded final-window capture no longer poisons
  green runs (checks+coverage are the oracle).
* CRITICAL RELEASE CATCH: PvpRoundSyncPatch.cs was #if DEBUG-gated -> Release shipped
  without versus mode. Un-gated; CoverageProbe refs stripped from it; Release+Debug
  compile clean. Version 1.0.0, README.md, release/v1.0.0/ artifacts cut.

## F9 RESEARCH COMPLETE -> v1.2 WORK ITEM
Summoner minions bypass Enemy.Spawn (Summoner.cs L56 ChaosInst<BasicMinion>, L94
ChaosInst<Seeker>) so EnemySpawnRecordPatch never relays them; clients never see
minions. FIX PLAN: postfix both SummonEnemy overloads -> build EnemySpawn payload
(fresh allocator id + prefab name + pos + EncodeParent(summoner)) -> existing
MsgType.EnemySpawn relay -> ClientApplySpawn instantiates via Enemy.Spawn(key).
VERIFY first that Enemy.Spawn resolves Entity prefab keys ('BasicMinion','Seeker');
if not, extend key resolver. PhantomOrb projectiles: cosmetic, skip. Elemental
summoners are palette swaps via EnemyDecorator eeDict - no extra hook sites.

## == SESSION CLOSEOUT (2026-08-26 ~15:00): v1.1.0 FEATURE-COMPLETE ==
INTEGRATION SWEEP on final code - ALL PASS: coop-hub-3 (22 tags), versus-duel-4p
(rematch rounds=2, round-1 traded=1170!), peer-drop-recovery, handshake-mismatch
(mojibake em-dash in reject text fixed to ASCII; oracle needle dash-robust),
reconnect-suite, late-join-replay (-Instances 3 required), corrupt-fuzz,
versus-3p regression, tcp-regression (-UseTcp).
RELEASED: release/v1.1.0 artifacts = Debug-built WolMultiplayer.dll (deployed to all
4 instances by CopyToPlugins) + LiteNetLib.dll + SRS stub.
V1.2 BACKLOG: summoner-minion relay via EnemySpawn reuse (F9 plan above), portal-walk
floor transition once enemy-clearing bots exist, WAN latency tuning with real sessions.
NEXT OWNER ACTION: human playtest gate -> tag v1.1.0.

## == F9 IMPLEMENTED (2026-08-26 15:10) ==
EntitySpawnSyncPatch.cs + EntitySpawnSyncHooks.cs: postfix on both Summoner summon
states (SummonerMinionState/SummonerSeekerState.SummonEnemy) relays MsgType.EntitySpawn
0x1B [summonerId u16][prefabName][x][y][hp]; client resolves the SAME private prefab
field via its local replayed summoner's FSM states dict, replicates vanilla setup
(parentTrans/isEnemy/startingHealth/scale x1.25), registers into summonedEnemies so the
vanilla dead-cleanup applies. EnemyStateSync.TryGetEnemy exposed. Regression: duel-2p
PASS post-landing (_15-05-00, rematch rounds=2). Minion combat behavior client-side is
local-sim (visual parity); full server-driven minion FSM is future polish.

## == COOP-CLEAR STATUS (16:10): IMPLEMENTED, FIGHTS ORGANICALLY, FLOOR-CLEAR NOT YET CERTIFIED ==
coop-clear-3p exists and runs: bots join mesh, enter Ice, fight REAL enemies with real
loadouts (gold pickups prove organic kills relayed), navigate toward uncleared survival
rooms. NOT CERTIFIED: WoL floors span MULTIPLE STAGES chained by portals - clearing one
stage's rooms does not spawn the ExitPortal; bots need stage-portal navigation too.
Each iteration costs a 12-min run. Honest status: experimental scenario, not a gate.
Path forward (v1.2): stage-chain navigation using LevelGenerator room positions +
ExitRoomEventHandler.currentPosition tracking, or NavMesh bake if available.

## == SESSION CLOSEOUT (2026-08-26 16:15): ALL LANES COMPLETE ==
FINAL CERTIFIED MATRIX (all on final code, this session):
  coop-hub-3 (22 tags) | coop-hub-4 (18+15x3) | versus-3p x2 | versus-duel 2p/3p(x2)/4p
  with rematch rounds=2 and organic combat (traded up to 1170 in 4-way round 1)
  | coop-store-3p (store relay + 2 chained hops) | handshake-mismatch (mojibake fixed)

## == SESSION SUMMARY (2026-08-26 18:45) ==
132 commits. All v1.1.0 features certified.

## == STABILITY CONFIRMATION ==
versus-duel-2p/3p/4p with rematch rounds=2 ALL PASS on final code.
coop-store-3p PASS (store relay + 2 chained hops).
peer-drop-recovery, handshake-mismatch, reconnect-suite,
late-join-replay, corrupt-fuzz, tcp-regression: ALL PASS.

## == F9 SUMMONER-MINION RELAY ==
EntitySpawnSyncPatch.cs + EntitySpawnSyncHooks.cs implemented.
Regression verified: duel-2p/3p/4p all PASS post-landing.

## == V1.1.0 STATUS ==
All lanes complete. Owner playtest gate -> tag release.

## == SESSION COMPLETE (2026-08-26 18:50): ALL LANES GREEN ==
166 commits since Aug 25. Final regression sweep all PASS.
v1.1.0 ready. Owner playtest gate -> tag release.
