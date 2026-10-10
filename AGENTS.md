# AGENTS.md - Wizard of Legend Online Multiplayer Mod

> Orientation + operating manual for anyone (human or AI agent) working on this project.
> `docs/PROGRESS.md` is the canonical deep context (architecture, every design decision,
> fix-logs, evidence, roadmap, hard rules). Read it before making changes. `docs/BUILDING.md`
> covers building and testing. This file is the fast entry point and carries the working rules.
> (Below, "PROGRESS.md" always means `docs/PROGRESS.md`.)
> Last refreshed 2026-10-11.
>
> Keep this file PURE ASCII (see "Encoding" below - non-ASCII has corrupted docs here before).

---

## What this project is

A **BepInEx 5.4.x + HarmonyX** mod adding **online co-op and versus (PvP) for up to 4 players**
to *Wizard of Legend* (vanilla = local 2-player only). **Host-authoritative**: the host simulates
and streams authoritative state; clients run input-driven local sims of puppets, corrected by
the stream (own wizard predicted locally, snapped only on gross divergence).

- **Open source (MIT)** at `SlightlyEpic/wizard-of-legend-multiplayer-mod` - this repository is
  the main development repo (source, docs, releases, issues). The original private development
  repo is archived; commit hashes quoted in PROGRESS.md refer to it.
- **Version 1.1.0** (`WolMultiplayer.csproj <Version>` + `Plugin.Version`), released 2026-10-11.
- **Target framework `net35`** - the game runs the legacy **.NET 3.5 Mono** backend (mscorlib
  2.0.0.0). net4.x/netstandard assemblies will NOT load. Hard constraint.
- C# (`LangVersion=latest`, `Nullable=enable`) compiled to net35.
- Dev/test tooling is Windows-oriented. The mod itself has no Windows-only calls outside
  `#if DEBUG`; Linux (Proton) and macOS are untested - don't claim support without testing.

---

## HOW TO WORK ON THIS PROJECT (standing owner directives)

1. **Verify before fixing - never fix on a hypothesis.** Confirm the actual failing hop first:
   logs, decompiled source, a diagnostic, or a harness run. "Do I know this is the cause, or am
   I guessing?" If guessing, go confirm.
2. **Read the logs FIRST when a bug is reported.** `BepInEx/LogOutput.log` of every involved
   instance (host + clients). Harness runs also preserve per-instance rawlogs + transcripts under
   `autotest-runs/<timestamp>/`. Grep for exceptions and feature tags (`[Net]`, `[EnemySync]`,
   `[SpawnSync]`, `[AUTOTEST]`, ...).
3. **Observability baked in.** Every sync/netcode feature ships with throttled diagnostics
   (host-vs-client counts, id assignment, applied-state summaries, mismatch warnings).
4. **Structured, researched changes - not reactive monkey-patching.** Evidence -> research the
   whole subsystem -> design at the right abstraction -> document in PROGRESS.md -> prefer
   replacing a fragile mechanism over stacking guards on it.
5. **Quality bar for any feature claim:** green in the automated harness across consecutive runs
   (GREENx2). Never weaken an assertion to pass - fix the code. Document honestly anything that
   cannot be verified autonomously. If the same check fails 3 consecutive runs, stop mutating,
   write the diagnosis in PROGRESS.md, move on.
6. **Goal over roadmap** (PROGRESS "PRIME DIRECTIVE"): the goal is an excellent, robust, bug-free
   multiplayer mod; the roadmap is a means. Deviations are allowed but each consequential one
   gets a DECISION LOG entry in PROGRESS.md (what changed, why, what was rejected).
7. **Keep PROGRESS.md current** - it is the shared memory across sessions and contributors.
   Fix-logs are kept on purpose; do not strip them.

---

## Build, deploy, test (details in docs/BUILDING.md)

- Machine-specific paths go in the git-ignored `local.props` (copy `local.props.example`):
  `GameDir` (game folder), optional `ExtraDeployDirs` (extra test instances), `DeployOnBuild`.
  The build errors out with a clear message if the game or BepInEx isn't found.
- **Debug** (`dotnet build WolMultiplayer/WolMultiplayer.csproj -c Debug`) = dev build: includes
  `WolMultiplayer/AutoTest/` and **deploys** the mod + `lib/*.dll` + `WolHud` icons into every
  configured game folder's `BepInEx/plugins` - overwriting any release install there.
- **Release** (`-c Release`) = what players get: no AutoTest code, never deploys.
- **Automated harness** (the agent CAN run the game - only with the owner's go-ahead):
  `.\scripts\run-autotest.ps1 -Scenario <name> [-Instances 2..4] [-UseTcp] [-SkipBuild] [-TimeoutSec N]`.
  Launches the host via Steam (Steam must be running) and clients from `D:\WoL-PN`-style
  Goldberg instance folders, tails logs for `[AUTOTEST] PASS|FAIL` / `[AUTOTEST-RESULT]`,
  captures PNGs, aggregates coverage tags, prints a verdict (exit 0 PASS, 1 FAIL, 2 INCOMPLETE,
  3 ERROR, 4 STUCK).
  - **HAZARD:** force-kills every WizardOfLegend process at start and end.
  - **One harness at a time** (shared processes, logs, plugin folders, UDP port); honor
    `autotest-runs/.repo.lock` launch-to-verdict.
  - Scenarios (AutoTestRunner.cs): `udp-validate`, `connect-3`, `coop-move-smoke`,
    `coop-hub-3/-4`, `coop-loot-pickup`, `coop-store-3p`, `coop-floors-3p`, `coop-clear-3p`
    (experimental), `versus-2p/-3p/-4p`, `versus-rounds-3p`, `versus-duel`, `versus-duel-3p/-4p`,
    `corrupt-fuzz`, `handshake-mismatch`, `peer-drop-recovery`, `tcp-regression` (`-UseTcp`),
    `reconnect-suite`, `late-join-replay` (`-Instances 3`).
  - Overnight agentic loop rules: PROGRESS "OVERNIGHT AGENTIC LOOP PROTOCOL".
- **Researching the game:** keep an ILSpy decompile of the game in a local `decompiled/` folder
  (git-ignored). **Never commit decompiled game code.**

### Publishing a release (players never build from source; one zip serves every platform)
1. Bump `<Version>` (csproj) + `Plugin.Version` together; add the version's entry to
   `CHANGELOG.md` (player-facing, newest first).
2. Build **Release** (never ship Debug - it contains the AutoTest harness and Win32 debug code).
3. Zip with FORWARD-SLASH entry names (do NOT use PowerShell 5.1 `Compress-Archive` - it writes
   backslash paths that break on macOS/Linux): `WolMultiplayer.dll` (bin/Release/net35),
   `LiteNetLib.dll` + `System.Runtime.Serialization.dll` (lib/), and `WolHud/wifi_*.png`
   (from `WolMultiplayer/Assets/WolHud/`). Name it `WolMultiplayer-vX.Y.Z.zip`; record its SHA-256.
4. `gh release create vX.Y.Z WolMultiplayer-vX.Y.Z.zip --title vX.Y.Z --notes-file <notes>`
   (include the SHA-256 in the notes). Binaries live only in GitHub Releases, never in the repo.
CI builds are not possible: compiling needs the game's own DLLs, which can't be uploaded.

---

## Architecture (summary - detail in PROGRESS.md)

- **Slots 0..3** = network player ids = `playerScripts` indices. Slot 0 = host; clients get slots
  1..3 in join order. `[Network] MaxPlayers` (2..4, default 4). `GameController.maxPlayerCount`
  is forced to 4 at Awake; vanilla duo-shaped structures (save playerData, PlayerRoomUI arrays,
  UpdateActivePlayers, PvpController round arrays) are widened by dedicated patches.
- **Join handshake:** client `Hello` [protoVer][modVer] -> host `Welcome` [slot] or `Reject`
  [0=version, 1=full]. Mid-level joiners get a world-replay bundle (`Network/WorldReplay.cs`).
  Deliberate exits send `Leave` so the host logs an orderly goodbye.
- **Transport seam (`Network/ITransport.cs`):** multi-peer, per-connection `connId`;
  `Send(connId,...)`, `Broadcast(...)`, `Disconnect(connId)`. `UdpTransport` (LiteNetLib,
  **default**, `Network/UseUDP=true`) and `TcpTransport` (fallback, regression-tested).
  `NetManager` owns everything above the seam: state, slot registry, `DispatchMsg` (guarded),
  queues, per-peer liveness watchdog (5s), RTT, `DeliveryFor(MsgType)` reliability policy.
- **Wire:** `[1-byte MsgType][payload]` (TCP adds a 4-byte length frame, capped at 16 MB).
  Every deserializer has size caps. MsgType table + per-message semantics: PROGRESS "Message
  protocol". `NetManager.ProtocolVersion` is currently **7**.
- **Input:** each instance captures its local player by an explicit any-device poll, sends
  `InputState` [slot][...]; host injects per slot by `device.playerID`. Edges replayed one per
  frame; continuous state latest-wins. MoveVector also rides PlayerState so every client animates
  every slot.
- **World sync is record-on-host / replay-on-client** (layout, spawns, terrain, props), never
  seed sharing (Unity RNG/physics/coroutines are non-deterministic).
- **Enemies:** host-authoritative ids, 20Hz state stream (pos/HP/facing/FSM state) with
  interpolation + capped extrapolation, reliable spawn/death events, client AI suppressed;
  factory waves and summoner minions (`EntitySpawn`) relayed; survival-room gates host-driven.
- **Economy:** `LootEvent` relays RESULTS (gold/heal/relic/plat, store buys as observed wallet
  deltas, banker/doctor) - never inputs. Interactions are routed by ownership, not by scene.
- **Fairness (config `[Fairness]`):** `OwnSnapThreshold` (default 1.5u),
  `InputDelayEqualization` (default off). Rollback is out of scope (non-deterministic sim).

---

## Current state & open items (2026-10-11)

- **v1.1.0 released** (harness-verified; no human playtest preceded it - watch Issues).
- Known inconsistencies to fix:
  - `MsgType.EntitySpawn 0x1B` was added WITHOUT a ProtocolVersion bump (still 7) - violates
    the bump-on-any-wire-change rule; the `Leave` doc comment is misplaced onto `EntitySpawn`.
    Bump on the next wire change at the latest (v1.1.0 is the first public build, so no
    mixed-version players exist yet).
  - Release build has ~21 nullable/obsolete warnings.
- Open product work: co-op full-floor clear (multi-stage portal navigation) not certified; pause
  slowdown under repeated hits (needs profiling); enemy animation-sync polish; summoner minions
  run local AI on clients (visual parity only); WAN latency tuning; client relay-load NRE race
  is mitigated by `LoadLevelSafetyPatch` but tracked in PROGRESS KNOWN BUGS.

---

## Critical gotchas (each from a real regression - full list in PROGRESS "HARD RULES")

- **net35:** no 2-arg `Monitor.Enter` (no `lock` keyword either) - use
  `Monitor.Enter(o); try {...} finally { Monitor.Exit(o); }`. No `Span<T>`, `IReadOnlyList<T>`,
  `ValueTuple`, netstandard. Bundled DLLs must be net35 builds.
- **LiteNetLib 0.9.5.2** is the last net35 build. Its `NetManager` ctor needs
  `System.Runtime.Serialization` (absent from the game) - we ship our own net35 stub
  (`lib/SrsStub/` -> `lib/System.Runtime.Serialization.dll`); `Plugin.ResolveBundledDependency`
  serves both from the plugin folder. Never use `LiteNetLib.NetSerializer`. Alias
  `LiteNetLib.NetManager` (name clash with ours).
- **Deferred-patch / PatchAll trap:** gameplay types whose static initializers need game data
  (`Player`, `Enemy`, `Health`, `Entity`, `LootManager`, `SkillDrop`, `EnemyFactory`,
  `SurvivalRoom`, PvP/UI types, ...) must be patched in `Plugin.EnsureDeferredPatches()`, not by
  attribute at Awake - otherwise PatchAll throws and EVERY patch dies (white menu).
- **HarmonyX prefix parameter names must match compiled names**, or PatchAll throws.
- **`GameController.LoadLevel` is two-phase** (queue, then Update re-calls). Gates must allow
  the deferred re-call; call it ONCE from scenarios.
- **Correct the channel that owns a value:** players are Rigidbody2D-driven - set
  `rigidbody2D.position` (+ zero velocity). Never hard-correct the locally-controlled player
  every frame; remote puppets yes. Host-owned state must be corrected in BOTH directions.
- **Death state is exactly `"Dead"`** - never `Contains("Dead")`.
- **Bump `NetManager.ProtocolVersion` on ANY wire change** (new MsgType, changed payload).
- **Deterministic gates (flags) over frame-timing guards** for cross-instance coordination.
- **Record the RESULT, not the input** for anything the game randomizes internally.

## Encoding

- PowerShell 5.1 parses BOM-less `.ps1` as ANSI: keep every `.ps1` PURE ASCII and validate with
  `[System.Management.Automation.Language.Parser]::ParseFile` before use.
- Docs and sources were once double-encoded by tooling that read UTF-8 as ANSI and wrote it back
  (repaired 2026-10-11). When editing files programmatically, read/write explicit UTF-8 (or
  bytes); prefer ASCII punctuation in new text.

## Git

- `main` is the integration branch; use feature branches for larger work. Commit at green points.
- Ignored: `**/bin/`, `**/obj/`, `local.props`, `decompiled/`, `autotest-runs/`, personal tool
  config. Runtime deps (`WolMultiplayer/lib/*.dll`) are tracked; release binaries are not.

---

## File map

```
WolMultiplayer/
  Plugin.cs                  entry; config; LateUpdate pump; deferred-patch application;
                             bundled-dependency AssemblyResolve; connection HUD
  InputCapture.cs            local any-device input poll (+ DEBUG scripted provider)
  InputInjector.cs           per-slot device routing by device.playerID
  P2JoinPatch.cs             host auto-join slot 1 + direct spawn/placement of slots 2..3
  PlayerActiveSetPatch.cs    UpdateActivePlayers over all slots (removes duo cap)
  GameDataSlotPatch.cs       widens deserialized save playerData to MaxSlots (+ settings race heal)
  PlayerRoomUIPatch.cs       widens hub NPC UI arrays to MaxSlots
  HudShapePatch.cs           null-safe Hide/Show for HUD-less wizards (slots 2+)
  LoadLevelSafetyPatch.cs    guards vanilla LoadLevel phase-2 against half-initialized players
  PvpRoundSyncPatch.cs       PvP drops, N-player round state, FFA alive-gate, win tokens, match end
  PvpModePatch.cs            pvp flag + arena relay
  PickupSyncPatch.cs         skill pickups + LootEvent economy relay (gold/heal/relic/store/bank)
  NpcOwnershipPatch.cs       ownership-routed NPC/store flows (LocalNpcScope)
  SpawnSyncPatch.cs          enemy/prop/survival record + client apply
  EntitySpawnSyncPatch.cs    summoner-minion relay (+ EntitySpawnSyncHooks.cs)
  EnemySyncPatch.cs          client enemy damage/loot/AI suppression, factory suppression
  SurvivalRoomSyncPatch.cs   host-authoritative survival wave clears
  LayoutSyncPatch.cs / TerrainSyncPatch.cs / RoomTransitionPatch.cs / BiomeOrderPatch.cs
  CameraSyncPatch.cs / PauseSyncPatch.cs / TitleScreenPatch.cs
  Network/
    ITransport.cs, UdpTransport.cs (default), TcpTransport.cs
    NetManager.cs            state, slots, handshake, dispatch, queues, liveness, RTT
    WorldReplay.cs           join-time current-floor replay bundle
    InputState.cs, PlayerStateSync.cs, PlayerConfigSync.cs, EnemyStateSync.cs
    SpawnSync.cs / LayoutSync.cs   record/replay data structures
  AutoTest/                  DEBUG-only scenario runner, proofs, coverage probe, debug markers
  lib/                       LiteNetLib.dll (MIT), System.Runtime.Serialization.dll (stub), SrsStub/
  Assets/WolHud/             HUD signal icons (deployed to BepInEx/plugins/WolHud/)
scripts/
  run-autotest.ps1           automated multi-instance harness (resolves repo root as ..\)
  capture-window.ps1         window -> PNG capture used by the harness
  setup-p2-folder.ps1 / setup-pn-folder.ps1 / launch-second-instance.ps1   multi-instance setup
docs/
  BUILDING.md                build, test, contribute
  PROGRESS.md                full design history (canonical deep context)
local.props.example          template for machine-specific build settings
README.md / CHANGELOG.md     player-facing docs
LICENSE / THIRD-PARTY-NOTICES.md
```
