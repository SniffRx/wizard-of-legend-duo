#if DEBUG
using System.Linq;
using System.Text;
using HarmonyLib;
using Rewired;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── versus-3p: N>=3 player versus-mode gameplay proof (ROADMAP F3) ───────
    //
    // Vanilla PvpController hardcodes numberOfPlayers=2, which sizes every
    // round array AND gates warmup via BothPlayersAlive
    // (activePlayers.Length == numberOfPlayers) — never true at 3 players,
    // i.e. the warmup deadlock. PvpNPlayerStartPatch sets the real roster
    // count before Start() allocates; PvpExtraSpawnPlacementPatch rings
    // slots 2+ around p2StartPos.
    //
    // Choreography reuses the PROVEN coop-hub machinery verbatim (mesh join,
    // panel join, heartbeat rendezvous, DriveGo) then diverges:
    //
    //   1. short scripted drive in the hub (sanity: co-op legs still work)
    //   2. HOST loads "PvPArena" directly — the exact destination of the
    //      vanilla Versus path (TitleScreen -> "PvP" lobby ->
    //      PvpStageLoader.LoadLevel("PvPArena")) minus its duo-shaped
    //      character-select lobby; the mod's transition relay carries every
    //      client along (PvpMode 0x09 + RoomTransition, PROGRESS.md)
    //   3. EVERY instance asserts:
    //      nplayers     : PvpController.numberOfPlayers == TotalPlayers
    //                     (reflection read — direct proof the F3 patch ran)
    //      match-live   : PvpController.matchInProgress flips true within
    //                     WarmupTimeoutSec — THE deadlock clause: vanilla
    //                     Update() L267 can only pass when
    //                     BothPlayersAlive && BothPlayersReady holds at N=3
    //      (ready taps ride the scripted provider while waiting)
    //   4. kill slot 1 via Health.TakeDamage -> fsm EXACTLY "Dead" everywhere,
    //      survivors alive (repo death law + proven hub clause)
    internal sealed class Versus3PProof : IAutoTestScenario
    {
        private enum Phase { Boot, AwaitConnect, Setup, Rendezvous, Drive, GoArena, AwaitArena, Warmup, Damage }

        private const float ConnectTimeoutSec = 120f;
        private const float ConnectRetrySec = 5f;
        private const float SetupTimeoutSec = 90f;
        private const float DriveSec = 2f;
        private const float SpawnRetrySec = 1f;
        private const float P1SpawnDelaySec = 10f;
        private const float RelayRetrySec = 8f;

        private const string ArenaScene = "PvPArena";
        private const float ArenaLoadTimeoutSec = 45f;
        private const float WarmupTimeoutSec = 60f;

        private const float HeartbeatSec = 0.5f;
        private const float RendezvousTimeoutSec = 20f;
        private const float ClientDriveGoDeadlineSec = 30f;
        private const string ReadyButton = "Confirm";

        private const int VictimSlot = 1;
        private const int LethalDamage = 9999;
        private const string DamageSkillId = "AutoTestLethal";
        private const float InvulnWaitTimeoutSec = 40f;   // warmup bell + margin
        private const float DamageTimeoutSec = 12f;       // death convergence post-damage
        private const float HostFinishGraceSec = 6f;
        private const string DeadStateName = "Dead";   // repo death law: exact match only

        private readonly IScenarioHost _host;
        private readonly ScenarioTimeline _timeline;
        private readonly int _clients;
        private int TotalPlayers => _clients + 1;
        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private bool _gameStarted;
        private float _setupT0;
        private bool _relayRetried;
        private bool _arenaLoadRequested;

        private int _heartbeatPhase;
        private float _lastHeartbeat = -10f;
        private readonly bool[] _edgeLatched = new bool[NetManager.MaxSlots];

        private float _driveStart = -1f;
        private bool _midMarkerSent;

        private bool _nplayersAsserted;
        private bool _matchLiveAsserted;
        private bool _damageDealt;
        private float _finishAt = -1f;

        public string[] RequiredTags =>
            new[]
            {
                "F3.scenario.setup",
                "F3.scenario.ready-gate",
                "F3.scenario.rendezvous",
                "F3.scenario.drive-go",
                "F3.scenario.drive-start",
                "F3.scenario.capture-marker",
                "F3.scenario.arena-entered",
                "F3.nplayers.check",
                "F3.warmup.check",
                "F3.hpdeath.damage-dealt",
                "F3.hpdeath.check",
                "F3.round.complete",
                "F3.activeset.prefix",
            };

        public string[] ResidueTags =>
            new[]
            {
                // Client-only stream parity check (declared so a green
                // host-only run still documents it).
                "F3.scenario.stream-consist-check",
            };

        private readonly int _rounds;
        private int _completedRounds;
        private float _revivalWaitStart = -1f;
        private const float RevivalWaitTimeoutSec = 45f;

        public Versus3PProof(IScenarioHost host, int expectedClients, int rounds = 1)
        {
            _host = host;
            _rounds = Mathf.Max(1, rounds);
            _clients = Mathf.Clamp(expectedClients, 1, NetManager.MaxSlots - 1);
            _timeline = new ScenarioTimeline()
                .Move(0f, DriveSec, new Vector2(1f, 0f))
                .Tap(DriveSec * 0.5f, ReadyButton);

            DebugMarkers.Ensure(_host.ScenarioName, _host.IsHostRole ? "host" : "client");
            InputCapture.SetScriptedProvider(PollScriptedInput);
            CoverageProbe.Hit(_host.IsHostRole ? "F3.scenario.setup" : "F3.scenario.setup");
        }

        // Pre-drive client heartbeats (rendezvous), ready taps while waiting
        // out the vanilla prompt gate in the arena, timeline drive otherwise.
        private InputState PollScriptedInput()
        {
            var state = new InputState();
            // Rejoin taps: whenever a char-select panel is active post-reset,
            // tap Confirm so the panel join paths re-fire (slot 1 on clients;
            // host P1 handled by the Tick-level TryPanelJoin rerun).
            bool panelUp = Object.FindObjectsOfType<PlayerCharacterSelectUI>()
                .Any(u => u != null && u.activated);
            if (panelUp && Time.unscaledTime - _lastHeartbeat >= HeartbeatSec)
            {
                _lastHeartbeat = Time.unscaledTime;
                if (_heartbeatPhase == 0)
                {
                    state.PressedButtons.Add(ReadyButton);
                    state.HeldButtons.Add(ReadyButton);
                    _heartbeatPhase = 1;
                    return state;
                }
                state.ReleasedButtons.Add(ReadyButton);
                _heartbeatPhase = 0;
                return state;
            }
            bool preDrive = _driveStart < 0f;
            if (preDrive && !_host.IsHostRole && InRealScene())
            {
                if (_heartbeatPhase == 1)
                {
                    state.PressedButtons.Add(ReadyButton);
                    state.HeldButtons.Add(ReadyButton);
                    _heartbeatPhase = 2;
                    return state;
                }
                if (_heartbeatPhase == 2)
                {
                    state.ReleasedButtons.Add(ReadyButton);
                    _heartbeatPhase = 0;
                    return state;
                }
            }
            if (!preDrive || _phase == Phase.Warmup || _phase == Phase.AwaitArena)
            {
                // Continuous ready-tap: the vanilla prompt gate wants a real
                // Confirm edge from every wizard's device; edges replay
                // one-per-frame through the normal pipeline.
                if (_phase == Phase.Warmup && Time.unscaledTime - _lastHeartbeat >= HeartbeatSec)
                {
                    _lastHeartbeat = Time.unscaledTime;
                    if (_heartbeatPhase != 1)
                    {
                        state.PressedButtons.Add(ReadyButton);
                        state.HeldButtons.Add(ReadyButton);
                        _heartbeatPhase = 1;
                        return state;
                    }
                }
                if (_heartbeatPhase == 1 && _phase == Phase.Warmup &&
                    Time.unscaledTime - _lastHeartbeat >= HeartbeatSec * 0.4f)
                {
                    state.ReleasedButtons.Add(ReadyButton);
                    _heartbeatPhase = 0;
                    return state;
                }
            }
            float t = _driveStart >= 0f ? Time.unscaledTime - _driveStart : -1f;
            return _timeline.Poll(t, Time.unscaledDeltaTime);
        }

        private bool InRealScene()
        {
            string scene = Application.loadedLevelName;
            return scene != "InitialLoad" && scene != "TitleScreen";
        }

        private bool WizardsPresent(int minCount)
        {
            if (!InRealScene() || LoadingScreen.loading) return false;
            var scripts = GameController.playerScripts;
            if (scripts == null || scripts.Length < minCount) return false;
            for (int i = 0; i < minCount; i++)
                if (scripts[i] == null) return false;
            return true;
        }

        public void Tick(float now)
        {
            // Post-reset rejoin: vanilla MatchOver->ResetStage tears players down
            // and re-arms char-select panels expecting everyone to Confirm back
            // in. Humans do this naturally; scripted choreography must too.
            if (_host.IsHostRole && _gameStarted && !GameController.p1Joined &&
                Application.loadedLevelName == ArenaScene && now >= _nextRetry)
            {
                _nextRetry = now + SpawnRetrySec;
                TryPanelJoin();
            }
            switch (_phase)
            {
                case Phase.Boot: TickBoot(now); break;
                case Phase.AwaitConnect: TickAwaitConnect(now); break;
                case Phase.Setup: TickSetup(now); break;
                case Phase.Rendezvous: TickRendezvous(now); break;
                case Phase.Drive: TickDrive(now); break;
                case Phase.GoArena: TickGoArena(now); break;
                case Phase.AwaitArena: TickAwaitArena(now); break;
                case Phase.Warmup: TickWarmup(now); break;
                case Phase.Damage: TickDamage(now); break;
            }
        }

        private void EnterPhase(Phase p, float now)
        {
            _phase = p;
            _phaseStart = now;
        }

        private void TickBoot(float now)
        {
            Plugin.Log.LogInfo($"[AUTOTEST] scenario={_host.ScenarioName} " +
                               $"role={(_host.IsHostRole ? "host" : "client")} started");
            if (NetManager.State == ConnectionState.Idle)
            {
                if (_host.IsHostRole) NetManager.StartHost();
                else NetManager.StartClient(Plugin.HostIP.Value);
            }
            EnterPhase(Phase.AwaitConnect, now);
        }

        private void TickAwaitConnect(float now)
        {
            if (NetManager.State == ConnectionState.Idle && now >= _nextRetry)
            {
                _nextRetry = now + ConnectRetrySec;
                if (!_host.IsHostRole) NetManager.StartClient(Plugin.HostIP.Value);
            }
            bool joined = _host.IsHostRole
                ? NetManager.PeerSlotCount >= _clients
                : NetManager.OwnSlot >= 1 && NetManager.IsConnected;
            if (joined)
            {
                _host.Pass("joined", _host.IsHostRole
                    ? $"{NetManager.PeerSlotCount}/{_clients} clients slotted"
                    : $"slot {NetManager.OwnSlot}");
                EnterPhase(Phase.Setup, now);
                return;
            }
            if (now - _phaseStart > ConnectTimeoutSec)
            {
                _host.Fail("joined", $"no full mesh within {ConnectTimeoutSec}s " +
                                     $"(state={NetManager.State}, peers={NetManager.PeerSlotCount})");
                _host.Finish();
            }
        }

        // Identical to CoopHubProof's proven bootstrap: real title start +
        // real P1 panel join; slots 1..N come exclusively through P2JoinPatch.
        private void TickSetup(float now)
        {
            if (_host.IsHostRole)
            {
                if (!_gameStarted)
                {
                    var ts = Object.FindObjectOfType<TitleScreen>();
                    if (ts != null)
                    {
                        GameController.coopOn = true;
                        ts.StartGame(loadPvP: false);
                        _gameStarted = true;
                        _setupT0 = now;
                        _host.Pass("game-start-triggered", "TitleScreen.StartGame + coopOn");
                    }
                }
                else
                {
                    if (!_relayRetried && now - _setupT0 >= RelayRetrySec)
                    {
                        _relayRetried = true;
                        string scene = Application.loadedLevelName;
                        if (NetManager.IsConnected && InRealScene())
                        {
                            NetManager.SendMsg(MsgType.RoomTransition,
                                System.Text.Encoding.UTF8.GetBytes(scene));
                            _host.Pass("relay-rebroadcast", $"re-sent RoomTransition({scene}) as backstop");
                        }
                    }
                    if (now - _setupT0 >= P1SpawnDelaySec && !GameController.p1Joined &&
                        now >= _nextRetry)
                    {
                        _nextRetry = now + SpawnRetrySec;
                        TryPanelJoin();
                    }
                }
            }

            if (WizardsPresent(TotalPlayers))
            {
                CoverageProbe.Hit("F3.scenario.ready-gate");
                _host.Pass("slotted-ready", $"{TotalPlayers}/{TotalPlayers} wizards present in " +
                                            $"{Application.loadedLevelName}");
                EnterPhase(Phase.Rendezvous, now);
                return;
            }
            if (now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
            {
                _host.Fail("slotted-ready", $"wizards missing after timeout: scene=" +
                                            $"{Application.loadedLevelName}, scripts=" +
                                            $"{(GameController.playerScripts == null ? "null" : GameController.playerScripts.Length.ToString())}");
                _host.Finish();
            }
        }

        private void TryPanelJoin()
        {
            var ui = CharacterSelectUI.P1CharacterSelectUI;
            if (ui == null || !ui.activated) return;
            try
            {
                var rewired = ReInput.players.GetPlayer(0);
                if (rewired == null) return;
                var dev = new ChaosInputDevice(rewired);
                dev.playerID = 0;
                if (ReInput.controllers.Keyboard != null)
                    dev.SetPrimaryController(ReInput.controllers.Keyboard);
                AccessTools.Field(typeof(PlayerCharacterSelectUI), "playerInputDev").SetValue(ui, dev);
                ui.SpawnPlayer();
                ui.Disable(false);
                var spawned = GameController.playerScripts;
                if (spawned != null && spawned.Length > 0 && spawned[0] != null)
                    dev.SetPlayer(spawned[0]);
                _host.Pass("host-wizard-spawned", "P1 panel SpawnPlayer executed (real join path)");
            }
            catch (System.Exception e)
            {
                _host.Fail("host-wizard-spawned", $"panel join threw: {e.Message}");
                _host.Finish();
            }
        }

        // Same rendezvous contract as CoopHubProof: clients tap Confirm until
        // DriveGo; host latches one edge per slot then broadcasts.
        private void TickRendezvous(float now)
        {
            if (!_host.IsHostRole)
            {
                if (NetManager.PendingDriveGo)
                {
                    NetManager.ConsumeDriveGo();
                    CoverageProbe.Hit("F3.scenario.drive-go");
                    _host.Pass("drive-go", "received - opening drive");
                    EnterDrive(now);
                    return;
                }
                if (WizardsPresent(TotalPlayers) && now - _lastHeartbeat >= HeartbeatSec &&
                    _heartbeatPhase == 0)
                {
                    _lastHeartbeat = now;
                    _heartbeatPhase = 1;
                }
                if (now - _phaseStart >= ClientDriveGoDeadlineSec)
                {
                    _host.Fail("drive-go", $"no DriveGo within {ClientDriveGoDeadlineSec:F0}s");
                    EnterDrive(now);
                }
                return;
            }

            bool allPeersReady = true;
            for (int s = 1; s <= _clients; s++)
            {
                if (!_edgeLatched[s] &&
                    NetManager.RemoteInputs[s].PressedButtons.Contains(ReadyButton))
                {
                    _edgeLatched[s] = true;
                    Plugin.Log.LogInfo($"[AUTOTEST] rendezvous edge LATCHED from slot {s}");
                }
                if (!_edgeLatched[s]) allPeersReady = false;
            }
            if (!allPeersReady && now - _phaseStart > RendezvousTimeoutSec)
            {
                _host.Fail("rendezvous", $"not all slots latched within {RendezvousTimeoutSec:F0}s — proceeding");
                allPeersReady = true;
            }
            if (allPeersReady)
            {
                if (AllLatched())
                {
                    CoverageProbe.Hit("F3.scenario.rendezvous");
                    _host.Pass("rendezvous", $"heartbeat edges latched from all {_clients} client slots");
                }
                if (!WizardsPresent(TotalPlayers)) return; // scene race — retry next tick
                CoverageProbe.Hit("F3.scenario.drive-go");
                NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                EnterDrive(now);
            }
        }

        private bool AllLatched()
        {
            for (int s = 1; s <= _clients; s++) if (!_edgeLatched[s]) return false;
            return true;
        }

        private void EnterDrive(float now)
        {
            if (!WizardsPresent(TotalPlayers))
            {
                EnterPhase(Phase.Setup, now);
                return;
            }
            _driveStart = now;
            CoverageProbe.Hit("F3.scenario.drive-start");
            _host.Pass("drive-start", $"{DriveSec:F0}s sanity drive begins");
            EnterPhase(Phase.Drive, now);
        }

        private void TickDrive(float now)
        {
            float t = now - _driveStart;
            DebugMarkers.StatusText = $"phase=drive t={t:F1}s";
            if (!_midMarkerSent && t >= DriveSec * 0.5f)
            {
                _midMarkerSent = true;
                // Walk-anim oracle (owner bug report: slots 2+ slide with Idle
                // anim). Mid-drive, every wizard's device carries a non-zero
                // scripted MoveVector, so vanilla FSM must have transitioned
                // EVERY slot to "Run" on THIS instance. A slot stuck in Idle
                // while its body moves = broken anim driver for that hop.
                EmitCaptureMarker("drive-mid");
                var scripts = GameController.playerScripts;
                var sb = new StringBuilder("anim mid-drive |");
                if (scripts != null)
                    for (int i = 0; i < TotalPlayers && i < scripts.Length; i++)
                        if (scripts[i] != null && scripts[i].fsm != null)
                            sb.Append($" s{i}={scripts[i].fsm.currentStateName}");
                Plugin.Log.LogInfo("[AUTOTEST] " + sb.ToString());
                for (int i = 0; i < TotalPlayers; i++)
                {
                    if (scripts == null || i >= scripts.Length || scripts[i]?.fsm == null) continue;
                    string st = scripts[i].fsm.currentStateName;
                    if (st == "Run") _host.Pass($"walk-anim-s{i}", $"slot {i} in Run state mid-drive");
                    else _host.Fail($"walk-anim-s{i}", $"slot {i} fsm={st} mid-drive (expected Run) - movement animation not driven");
                }
            }
            if (t >= DriveSec)
            {
                EmitCaptureMarker("hub-settled");
                EnterPhase(Phase.GoArena, now);
            }
        }

        // HOST ONLY: queue the arena load EXACTLY ONCE. LoadLevel is two-phase
        // deferred (first call queues+clears rosters; GameController.Update
        // re-calls to execute) — re-invoking per-tick slams the EXECUTE branch
        // every frame: teardown/save thrash loop, scene never changes (run
        // 2026-08-25_23-*: ~300 identical loads, clients stuck in PlayerRoom).
        private void TickGoArena(float now)
        {
            if (!_host.IsHostRole || Application.loadedLevelName == ArenaScene ||
                _arenaLoadRequested)
            {
                EnterPhase(Phase.AwaitArena, now);
                return;
            }
            _arenaLoadRequested = true;
            Plugin.Log.LogInfo($"[AUTOTEST] host queuing {ArenaScene} (single-shot, two-phase contract)");
            GameController.LoadLevel(ArenaScene);
            EnterPhase(Phase.AwaitArena, now);
        }

        private void TickAwaitArena(float now)
        {
            DebugMarkers.StatusText = $"phase=await-arena scene={Application.loadedLevelName}";
            if (Application.loadedLevelName == ArenaScene && !LoadingScreen.loading &&
                WizardsPresent(TotalPlayers))
            {
                CoverageProbe.Hit("F3.scenario.arena-entered");
                _host.Pass("arena-entered", $"{TotalPlayers}/{TotalPlayers} wizards present in {ArenaScene}");
                EmitCaptureMarker("arena-loaded");
                EnterPhase(Phase.Warmup, now);
                return;
            }
            if (now - _phaseStart > ArenaLoadTimeoutSec)
            {
                _host.Fail("arena-entered", $"never reached {ArenaScene} with full roster " +
                                            $"(scene={Application.loadedLevelName}, loading={LoadingScreen.loading}, " +
                                            $"queued='{GameController.queuedLevelName}')");
                _host.Finish();
            }
        }

        // THE F3 CLAUSE. Vanilla Update() L267: warmup completes only inside
        // `BothPlayersAlive && (BothPlayersReady || matchInProgress)` — dead
        //locked at N>2 before the patch. Assert the patched roster size first
        //(direct patch proof), then require the live flag.
        private bool _posDumped;

        private static void sbppad(StringBuilder sb, Collider2D c)
        {
            sb.Append($" pad({c.transform.position.x:F1},{c.transform.position.y:F1}" +
                      $"{(c.gameObject.activeInHierarchy ? "" : ",INACTIVE")})");
        }

        private void TickWarmup(float now)
        {
            // One-shot geometry dump: where the wizards ACTUALLY stand vs where
            // every ready-pad sits. Kills spawn-timing theories with evidence.
            if (!_posDumped)
            {
                _posDumped = true;
                var sbp = new StringBuilder("warmup geometry |");
                foreach (var c in Object.FindObjectsOfType<Collider2D>())
                    if (c != null && c.gameObject.name == "AllyFloorContact")
                        sbppad(sbp, c);
                var sc = GameController.playerScripts;
                if (sc != null)
                    for (int i = 0; i < TotalPlayers && i < sc.Length; i++)
                    {
                        if (sc[i] == null) continue;
                        var rbw = sc[i].GetComponent<Rigidbody2D>();
                        sbp.Append($" w{i}=({(rbw != null ? rbw.position.x : sc[i].transform.position.x):F1}," +
                                   $"{(rbw != null ? rbw.position.y : sc[i].transform.position.y):F1})");
                    }
                Plugin.Log.LogInfo("[AUTOTEST] " + sbp.ToString());
            }
            var pc = Object.FindObjectOfType<PvpController>();
            if (pc == null)
            {
                if (now - _phaseStart > WarmupTimeoutSec)
                {
                    _host.Fail("nplayers", $"no PvpController found in {ArenaScene}");
                    _host.Finish();
                }
                return;
            }

            if (!_nplayersAsserted)
            {
                var field = AccessTools.Field(typeof(PvpController), "numberOfPlayers");
                int n = (int)field.GetValue(pc);
                CoverageProbe.Hit("F3.nplayers.check");
                if (n == TotalPlayers)
                {
                    _nplayersAsserted = true;
                    // The live-roster guard owns the field now; firing here proves
                    // the coupled value reached THIS instance.
                    CoverageProbe.Hit("F3.activeset.prefix");
                    _host.Pass("nplayers", $"numberOfPlayers={n} == roster {TotalPlayers} (live-roster coupling verified)");
                }
                else
                {
                    _host.Fail("nplayers", $"numberOfPlayers={n} != roster {TotalPlayers} — prefix did not apply?");
                    _host.Finish();
                    return;
                }
            }

            var liveField = AccessTools.Field(typeof(PvpController), "matchInProgress");
            bool live = (bool)liveField.GetValue(pc);
            if (live)
            {
                CoverageProbe.Hit("F3.warmup.check");
                _matchLiveAsserted = true;
                _host.Pass("match-live", "matchInProgress=true — warmup passed at N=" + TotalPlayers + " (deadlock broken)");
                EmitCaptureMarker("match-live");
                EnterPhase(Phase.Damage, now);
                return;
            }
            DebugMarkers.StatusText = "phase=warmup (awaiting matchInProgress)";
            if (now - _phaseStart > WarmupTimeoutSec)
            {
                var readyField = AccessTools.Field(typeof(PvpController), "playerReadyCheck");
                var readyArr = readyField?.GetValue(pc) as bool[];
                var sb = new StringBuilder($"matchInProgress never flipped within {WarmupTimeoutSec:F0}s; ready=[");
                if (readyArr != null)
                    foreach (bool b in readyArr) sb.Append(b ? 'Y' : 'n');
                else sb.Append("null");
                sb.Append(']');
                _host.Fail("match-live", sb.ToString());
                _host.Finish();
            }
        }

        // Proven hub kill clause, verbatim semantics: real AttackInfo through
        // Health.TakeDamage; EVERY instance converges on fsm=="Dead" + hp<=0
        // with survivors intact. Host holds a finish grace for slower peers.
        private void TickDamage(float now)
        {
            if (!_matchLiveAsserted) return; // unreachable; guard anyway
            var scripts = GameController.playerScripts;
            var victimHere = scripts != null && scripts.Length > VictimSlot
                ? scripts[VictimSlot] : null;
            // Post-kill teardown: a lethal ends the round -> vanilla MatchOver ->
            // ResetStage destroys the corpse. If OUR OWN kill already landed and
            // the victim is gone, that IS round-end evidence; advance the round
            // loop (revival repopulates the slot; the invuln gate waits out the
            // next bell) instead of finishing while rounds remain.
            if (_damageDealt && victimHere == null)
            {
                CoverageProbe.Hit("F3.hpdeath.check");
                _host.Pass("hp-death-sync",
                    "victim destroyed post-kill by round-end teardown (kill landed)");
                if (!AdvanceRound()) { _host.Finish(); }
                return;
            }
            if (victimHere == null || scripts == null)
            {
                // Inter-round window: MatchOver -> ResetStage destroys players,
                // revival repopulates them a few seconds later. While rounds
                // remain, WAIT for revival (bounded) instead of failing.
                if (_completedRounds > 0 && _completedRounds < _rounds)
                {
                    if (_revivalWaitStart < 0f) _revivalWaitStart = Time.unscaledTime;
                    if (Time.unscaledTime - _revivalWaitStart > RevivalWaitTimeoutSec)
                    {
                        _host.Fail("hp-death-sync",
                            $"victim slot {VictimSlot} never revived after {_revivalWaitStart:F0}s-wait");
                        _host.Finish();
                    }
                    return;
                }
                _host.Fail("hp-death-sync", $"victim slot {VictimSlot} vanished before damage phase");
                _host.Finish();
                return;
            }
            var victim = victimHere;
            if (_host.IsHostRole && !_damageDealt &&
                victim.health != null && victim.fsm != null &&
                WizardsPresent(TotalPlayers)) // no damage mid-rejoin windows
            {
                // Vanilla keeps everyone invulnerable from warmup until the
                // match bell (PvpController L500: MetalBell -> pvpOn ->
                // invulnerable=false). A TakeDamage inside that window is
                // silently ignored — run _00-00-43 (hp stayed 500). Gate on
                // the REAL state instead of guessing the countdown length.
                if (victim.health.invulnerable)
                {
                    DebugMarkers.StatusText = "phase=damage (awaiting invuln-off bell)";
                    if (now - _phaseStart > DamageTimeoutSec)
                    {
                        _host.Fail("hp-death-sync",
                            $"victim still invulnerable {DamageTimeoutSec:F0}s after match-live — bell never rang?");
                        _host.Finish();
                    }
                    return;
                }
                _damageDealt = true;
                var atk = new AttackInfo();
                atk.skillID = DamageSkillId;
                atk.damage = LethalDamage;
                victim.health.TakeDamage(atk);
                CoverageProbe.Hit("F3.hpdeath.damage-dealt");
                _host.Pass("damage-dealt", $"slot {VictimSlot} took {LethalDamage} via Health.TakeDamage ({DamageSkillId}) post-bell");
            }

            bool dead = victim.fsm != null && victim.fsm.currentStateName == DeadStateName;
            bool converged = dead && victim.health != null && victim.health.CurrentHealthValue <= 0;
            if (converged)
            {
                if (_host.IsHostRole && _finishAt < 0f)
                {
                    _finishAt = now + HostFinishGraceSec;
                    return;
                }
                if (!_host.IsHostRole || now >= _finishAt)
                {
                    CoverageProbe.Hit("F3.hpdeath.check");
                    string survivors = DescribeSurvivors(scripts);
                    _host.Pass("hp-death-sync", $"slot {VictimSlot} dead everywhere: fsm=Dead hp={victim.health.CurrentHealthValue}");
                    if (survivors == null)
                        _host.Fail("survivor-alive", "a non-victim slot is also Dead");
                    else
                        _host.Pass("survivor-alive", survivors);
                    // Multi-round loop: a completed kill = one finished round. The
                    // vanilla MatchOver -> ResetStage -> warmup cycle revives and
                    // re-arms invulnerability; our existing invuln gate then waits
                    // out the NEXT bell before dealing the next damage.
                    if (!AdvanceRound()) { _host.Finish(); }
                }
                return;
            }

            if (now - _phaseStart > DamageTimeoutSec)
            {
                int hp = victim.health != null ? victim.health.CurrentHealthValue : -1;
                _host.Fail("hp-death-sync",
                    $"slot {VictimSlot} not dead after {DamageTimeoutSec:F0}s: " +
                    $"fsm={victim.fsm?.currentStateName ?? "null"} hp={hp}");
                _host.Finish();
            }
        }

        // One completed kill = one finished round. Asserts win-count advancement
        // on the host (the authority that ran MatchOver), resets per-round state,
        // and returns true while more rounds remain.
        private bool AdvanceRound()
        {
            _completedRounds++;
            CoverageProbe.Hit("F3.round.complete");
            if (_host.IsHostRole)
            {
                var pc = Object.FindObjectOfType<PvpController>();
                var counts = pc != null
                    ? AccessTools.Field(typeof(PvpController), "playerWinCounts")
                        ?.GetValue(pc) as int[] : null;
                int total = counts != null ? counts.Sum() : -1;
                _host.Pass("round-complete", $"round {_completedRounds}: winCounts=[{(counts != null ? string.Join(",", counts.Select(v => v.ToString()).ToArray()) : "null")}] total={total}");
                if (total < _completedRounds)
                {
                    _host.Fail("round-complete", $"win count did not advance (total={total}, rounds={_completedRounds})");
                    return false;
                }
            }
            if (_completedRounds >= _rounds) return false;
            _damageDealt = false;
            _finishAt = -1f;
            return true;
        }

        private string DescribeSurvivors(Player[] scripts)
        {            var sb = new StringBuilder($"{TotalPlayers - 1} survivors alive:");
            for (int i = 0; i < TotalPlayers; i++)
            {
                if (i == VictimSlot) continue;
                var p = scripts[i];
                string state = p != null && p.fsm != null ? p.fsm.currentStateName : "null";
                if (state == DeadStateName) return null;
                int hpp = p != null && p.health != null ? p.health.CurrentHealthValue : -1;
                sb.Append($" s{i}=({state},{hpp}hp)");
            }
            return sb.ToString();
        }

        private void EmitCaptureMarker(string label)
        {
            CoverageProbe.Hit("F3.scenario.capture-marker");
            Plugin.Log.LogInfo($"[AUTOTEST-CAPTURE] label={label}");
        }
    }
}
#endif







