#if DEBUG
using System.Text;
using HarmonyLib;
using Rewired;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── coop-hub-3 / coop-hub-4: multi-slot co-op hub gameplay proof ─────────
    //
    // Proves REAL wizards for EVERY network slot in a real scene from EVERY
    // instance's POV (ROADMAP F2). Extends the proven coop-move-smoke
    // machinery (scripted input through the human pipeline) from duo to N:
    //
    //   host   : TitleScreen.StartGame -> P1 panel SpawnPlayer (vanilla join)
    //            -> slots 1..N materialize via the REAL P2JoinPatch paths
    //               (slot-1 char-select UI path, slots 2+ direct spawn +
    //               UpdateActivePlayers generalization + partner-relative
    //               placement).
    //   clients: passive puppets spawned from the authoritative PlayerState
    //            stream (TrySpawnPuppet).
    //
    // Assertions run on EVERY instance (repair R2: playerScripts counts alone
    // pass while run-end/death/camera semantics stay duo-shaped — so the
    // active-set count is asserted everywhere):
    //   slotted-ready : playerScripts[0..N] non-null in a real scene
    //   active-count  : GameController.activePlayers.Length == N+1
    //   distinct-ids  : scripts[i].playerID == i (no slot collisions)
    //   displaced-s<i>: every wizard displaced > MinDisplacementUnits during a
    //                   scripted drive (local-sim leg + all sync legs)
    //   pairwise-sep  : no two wizards stacked (origin-stack regression guard;
    //                   TeleportToPartner placement proof)
    //   stream-consist: client copies sit on the host-authoritative stream
    //                   values (remote tight; own within snap threshold)
    //   camera-sound  : every wizard is a SOUND entity (fsm/health/
    //                   cameraLockTransform non-null) — no zombie precondition
    //                   for the vanilla camera NRE storms (wave-R3 clause)
    //   hp-death-sync : scripted lethal damage on the host kills slot 1 through
    //                   the REAL Health.TakeDamage pipeline; EVERY instance
    //                   observes hp<=0 AND fsm state EXACTLY "Dead" (hub-4
    //                   mandated clause, wave R3), survivors stay alive
    //
    // DRIVE-WINDOW SYNC (wave R3): the host opens the drive the moment ALL
    // client slots have latched their heartbeat edge, and BROADCASTS DriveGo
    // (MsgType 0x19, reliable) — every instance opens its window on that
    // signal, within one RTT of each other. The old design let the host drive
    // early while clients waited on a +26s timer: baselines captured ~23s
    // apart made every sync-displacement assert structurally unpassable.
    internal sealed class CoopHubProof : IAutoTestScenario
    {
        private enum Phase { Boot, AwaitConnect, Setup, Rendezvous, Drive, Settle, Asserting, Damage }

        private const float ConnectTimeoutSec = 120f;
        private const float ConnectRetrySec = 5f;
        private const float SetupTimeoutSec = 90f;
        private const float DriveSec = 3f;
        private const float SettleSec = 0.5f;
        private const float SpawnRetrySec = 1f;

        // Ordering guard (F1-inherited): the host spawns wizards only after this
        // delay post-StartGame, so every client has finished the relayed scene
        // load on an empty player list (client relay-load LoadLevel phase-2 NRE
        // race — KNOWN BUG routed F4/F8; see PROGRESS.md).
        private const float P1SpawnDelaySec = 10f;
        private const float RelayRetrySec = 8f;

        // Rendezvous: each ready client taps Confirm every HeartbeatSec and
        // KEEPS TAPPING until the host's DriveGo broadcast arrives. The HOST
        // LATCHES the first edge seen per slot (deterministic flag over frame-
        // timing luck) and, once EVERY client slot has latched — proving
        // readiness of all peers — broadcasts DriveGo and opens its own drive.
        // Clients open on receipt (deterministic wire flag; HARD RULE: flags
        // over timing guards). DriveGoDeadlineSec bounds a LOST broadcast as an
        // explicit FAIL + late window (evidence preserved), never a silent
        // desynced drive. Host decision time is bounded by
        // RendezvousTimeoutSec, so ClientDriveGoDeadline > that + margin means
        // the deadline can only fire on a genuinely lost/never-sent broadcast.
        private const float HeartbeatSec = 0.5f;
        private const float RendezvousTimeoutSec = 20f;
        private const float ClientDriveGoDeadlineSec = 30f;
        private const string HeartbeatButton = "Confirm";

        // ── HP/death clause (hub-4 mandate, wave R3) ─────────────────────────
        // Host kills victim slot 1 via the game's OWN debug-kill pattern
        // (DebugMenu.WrathOfTheDeveloper): real AttackInfo -> Health.TakeDamage
        // -> FSM "Dead" -> PlayerStateSync streams hp/dead to every client.
        private const int VictimSlot = 1;
        private const int LethalDamage = 9999;
        private const string DamageSkillId = "AutoTestLethal";
        private const float DamageTimeoutSec = 12f;

        // Host-only dwell after ITS hp-death convergence before Finish(): keeps
        // the transport alive while slower peers converge + assert (wave-R2
        // evidence: the host quitting first dropped every peer mid-scenario).
        private const float HostFinishGraceSec = 6f;

        // Repo death law: the dead FSM state is EXACTLY "Dead" — never
        // Contains("Dead") (anim-clip-name false positives).
        private const string DeadStateName = "Dead";

        public const float MinDisplacementUnits = 2f;

        // Below sprite-overlap distance: origin-stacked wizards measure ~0u
        // apart; legitimately distinct spawn points never get this close.
        private const float MinSeparationUnits = 0.75f;

        // Client copies are hard-corrected onto the stream every frame; one
        // frame of wizard motion (~0.15u) plus jitter fits well inside this.
        private const float RemoteStreamTolerance = 0.35f;

        // Local prediction may legally diverge up to the snap threshold before
        // the authoritative echo snaps it back.
        private const float OwnStreamTolerance = InputSnapThreshold + 0.5f;
        private const float InputSnapThreshold = 1.5f;

        private readonly IScenarioHost _host;
        private readonly ScenarioTimeline _timeline;
        private readonly int _clients;          // expected CLIENT count (1..3)
        private int TotalPlayers => _clients + 1;
        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private bool _gameStarted;
        private float _setupT0;
        private bool _relayRetried;

        // Rendezvous state. Clients: keep tapping until the fallback. Host:
        // one latched flag per client slot — a deterministic gate, never
        // re-cleared, so a single observed edge is enough forever.
        private int _heartbeatPhase; // 0 idle, 1 pressing this poll, 2 releasing
        private float _lastHeartbeat = -10f;
        private readonly bool[] _edgeLatched = new bool[NetManager.MaxSlots];

        private float _driveStart = -1f;
        private bool _midMarkerSent;
        private bool _endMarkerSent;
        private readonly Vector2[] _baseline = new Vector2[NetManager.MaxSlots];
        private bool _baselineCaptured;

        // Asserting runs once; the damage phase owns Finish().
        private bool _asserted;
        private bool _damageDealt;
        private float _finishAt = -1f;   // host finish-grace deadline (set on convergence)

        public string[] RequiredTags =>
            new[]
            {
                "F2.scenario.setup-host",
                "F2.scenario.setup-client",
                "F2.scenario.ready-gate",
                "F2.scenario.ready-heartbeat",
                "F2.scenario.rendezvous-met",
                "F2.scenario.drive-go-broadcast",
                "F2.scenario.drive-go-received",
                "F2.scenario.drive-start",
                "F2.scenario.capture-marker",
                "F2.scenario.active-count-check",
                "F2.scenario.distinct-id-check",
                "F2.scenario.camera-sound-check",
                "F2.scenario.displaced-check",
                "F2.scenario.pairwise-check",
                "F2.hpdeath.damage-dealt",
                "F2.hpdeath.check",
                "F2.activeset.prefix",
                "F2.activeset.resize",
                "F2.spawn.slot-direct",
                "F2.spawn.partner-placed",
                "F2.puppet.attempt",
                "F2.puppet.slot2plus",
            };

        public string[] ResidueTags => ResidueTags_;

        internal static readonly string[] ResidueTags_ =
        {
            // Second-chance placement call — fires only when the vanilla
            // GetAvailableNearbyLocation search fails around the partner;
            // healthy hub runs place on the first try.
            "F2.spawn.partner-fallback",
            // Negative-only guard: logs a mod-spawned slot>=2 player whose
            // device went null (ClaimFreeController pathology, scout-A C14).
            // Fires only on the failure mode it guards against.
            "F2.spawn.device-null-guard",
            // Degenerate branch mirroring vanilla behavior when playerScripts
            // is somehow null pre-init; cannot fire once the game booted.
            "F2.activeset.null-scripts",
            // Stream-consistency check exists only on client roles by design;
            // declared so a fully-green HOST-only run still documents it.
            "F2.scenario.stream-consist-check",
        };

        public CoopHubProof(IScenarioHost host, int expectedClients)
        {
            _host = host;
            _clients = Mathf.Clamp(expectedClients, 1, NetManager.MaxSlots - 1);
            // All roles walk right for DriveSec; the mid-drive Confirm tap
            // exercises edge machinery without disturbing PlayerRoom (proven
            // no-op, F1).
            _timeline = new ScenarioTimeline()
                .Move(0f, DriveSec, new Vector2(1f, 0f))
                .Tap(1.5f, "Confirm");

            DebugMarkers.Ensure(_host.ScenarioName, _host.IsHostRole ? "host" : "client");
            InputCapture.SetScriptedProvider(PollScriptedInput);
            CoverageProbe.Hit(_host.IsHostRole ? "F2.scenario.setup-host" : "F2.scenario.setup-client");
        }

        // Provider callback: elapsed Drive time -> scripted input state, with
        // pre-drive client heartbeats riding ahead of the drive window.
        private InputState PollScriptedInput()
        {
            var state = new InputState();
            if (_driveStart < 0f && !_host.IsHostRole && ReadyGatePasses())
            {
                if (_heartbeatPhase == 1)
                {
                    state.PressedButtons.Add(HeartbeatButton);
                    state.HeldButtons.Add(HeartbeatButton);
                    _heartbeatPhase = 2;
                    return state;
                }
                if (_heartbeatPhase == 2)
                {
                    state.ReleasedButtons.Add(HeartbeatButton);
                    _heartbeatPhase = 0;
                    return state;
                }
            }
            float t = _driveStart >= 0f ? Time.unscaledTime - _driveStart : -1f;
            return _timeline.Poll(t, Time.unscaledDeltaTime);
        }

        public void Tick(float now)
        {
            switch (_phase)
            {
                case Phase.Boot: TickBoot(now); break;
                case Phase.AwaitConnect: TickAwaitConnect(now); break;
                case Phase.Setup: TickSetup(now); break;
                case Phase.Rendezvous: TickRendezvous(now); break;
                case Phase.Drive: TickDrive(now); break;
                case Phase.Settle: TickSettle(now); break;
                case Phase.Asserting: TickAsserting(now); break;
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

        private void TickSetup(float now)
        {
            if (_host.IsHostRole) SetupHostSide(now);

            if (ReadyGatePasses())
            {
                CoverageProbe.Hit("F2.scenario.ready-gate");
                _host.Pass("slotted-ready", $"{TotalPlayers}/{TotalPlayers} wizards present in " +
                                            $"{Application.loadedLevelName} (own slot {OwnSlotOrZero()})");
                EnterPhase(Phase.Rendezvous, now);
                return;
            }
            if (now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
            {
                _host.Fail("slotted-ready", DescribeMissing());
                _host.Finish();
            }
        }

        // HOST bootstrap: real title-menu start action, then the REAL P1 panel
        // join; slots 1..N come exclusively through P2JoinPatch's real paths —
        // spawning them here would bypass the system under test.
        private void SetupHostSide(float now)
        {
            if (!_gameStarted)
            {
                var ts = Object.FindObjectOfType<TitleScreen>();
                if (ts == null) return;
                GameController.coopOn = true;              // exactly what "Two Players" does...
                ts.StartGame(loadPvP: false);              // ...minus the local-controller gate
                _gameStarted = true;
                _setupT0 = now;
                _host.Pass("game-start-triggered", "TitleScreen.StartGame + coopOn");
                return;
            }

            if (!_relayRetried && now - _setupT0 >= RelayRetrySec)
            {
                _relayRetried = true;
                string scene = Application.loadedLevelName;
                if (NetManager.IsConnected && scene != "InitialLoad" && scene != "TitleScreen")
                {
                    NetManager.SendMsg(MsgType.RoomTransition,
                        System.Text.Encoding.UTF8.GetBytes(scene));
                    _host.Pass("relay-rebroadcast", $"re-sent RoomTransition({scene}) as backstop");
                }
            }

            if (now - _setupT0 < P1SpawnDelaySec) return;  // client clean-load window
            if (GameController.p1Joined || now < _nextRetry) return;
            _nextRetry = now + SpawnRetrySec;
            var ui = CharacterSelectUI.P1CharacterSelectUI;
            if (ui == null || !ui.activated) return;

            try
            {
                var rewired = ReInput.players.GetPlayer(0); // backing only — queries intercepted
                if (rewired == null) return;
                var dev = new ChaosInputDevice(rewired);
                dev.playerID = 0;
                if (ReInput.controllers.Keyboard != null)
                    dev.SetPrimaryController(ReInput.controllers.Keyboard);
                AccessTools.Field(typeof(PlayerCharacterSelectUI), "playerInputDev").SetValue(ui, dev);
                ui.SpawnPlayer();                           // real vanilla join path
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

        private bool ReadyGatePasses()
        {
            string scene = Application.loadedLevelName;
            if (scene == "InitialLoad" || scene == "TitleScreen") return false;
            if (LoadingScreen.loading) return false;
            var scripts = GameController.playerScripts;
            if (scripts == null || scripts.Length < TotalPlayers) return false;
            for (int i = 0; i < TotalPlayers; i++)
                if (scripts[i] == null) return false;
            return true;
        }

        private int OwnSlotOrZero() => _host.IsHostRole ? 0 : NetManager.OwnSlot;

        private string DescribeMissing()
        {
            var scripts = GameController.playerScripts;
            var sb = new StringBuilder("wizards missing after timeout: ");
            sb.Append("scene=").Append(Application.loadedLevelName);
            sb.Append(", scripts=").Append(scripts == null ? "null" : scripts.Length.ToString());
            for (int i = 0; i < TotalPlayers; i++)
                sb.Append(", s").Append(i).Append('=')
                  .Append(scripts != null && i < scripts.Length && scripts[i] != null ? "ok" : "MISSING");
            return sb.ToString();
        }

        // Host: latch the first relayed edge per client slot; when ALL are
        // latched (or the rendezvous timeout fires) broadcast DriveGo and open
        // — every instance's window then starts within one RTT of the host's.
        // Clients: tap continuously until DriveGo arrives.
        private void TickRendezvous(float now)
        {
            if (!_host.IsHostRole)
            {
                if (NetManager.PendingDriveGo)
                {
                    NetManager.ConsumeDriveGo();
                    CoverageProbe.Hit("F2.scenario.drive-go-received");
                    _host.Pass("drive-go", "host broadcast received — drive window opens now");
                    EnterDrive(now);
                    return;
                }
                if (ReadyGatePasses() && now - _lastHeartbeat >= HeartbeatSec)
                {
                    _lastHeartbeat = now;
                    _heartbeatPhase = 1;
                    CoverageProbe.Hit("F2.scenario.ready-heartbeat");
                }
                if (now - _phaseStart >= ClientDriveGoDeadlineSec)
                {
                    // Deterministic gate first, explicit failure second: a lost
                    // DriveGo must be VISIBLE evidence, not a silent +timer
                    // desynced drive (the wave-R2 defect). The window still
                    // opens so positional data keeps collecting.
                    _host.Fail("drive-go", $"no DriveGo from host within {ClientDriveGoDeadlineSec:F0}s — broadcast lost or host never decided");
                    EnterDrive(now);
                }
                return;
            }

            bool allPeersReady = true;
            for (int s = 1; s <= _clients; s++)
            {
                if (!_edgeLatched[s] &&
                    NetManager.RemoteInputs[s].PressedButtons.Contains(HeartbeatButton))
                {
                    _edgeLatched[s] = true;
                    Plugin.Log.LogInfo($"[AUTOTEST] rendezvous edge LATCHED from slot {s}");
                }
                if (!_edgeLatched[s]) allPeersReady = false;
            }
            if (!allPeersReady && now - _phaseStart > RendezvousTimeoutSec)
            {
                int latched = 0;
                for (int s = 1; s <= _clients; s++) if (_edgeLatched[s]) latched++;
                _host.Fail("rendezvous", $"only {latched}/{_clients} slots latched within {RendezvousTimeoutSec}s — starting anyway");
                allPeersReady = true; // decision made; clients follow via DriveGo
            }
            if (allPeersReady)
            {
                if (AllClientSlotsLatched())
                {
                    CoverageProbe.Hit("F2.scenario.rendezvous-met");
                    _host.Pass("rendezvous", $"heartbeat edges latched from all {_clients} client slots");
                }
                OpenDriveAllRoles(now);
            }
        }

        private bool AllClientSlotsLatched()
        {
            for (int s = 1; s <= _clients; s++) if (!_edgeLatched[s]) return false;
            return true;
        }

        // HOST ONLY: broadcast the synchronized go signal, then open locally.
        // A transient scene-switch race bounces back to Setup WITHOUT a
        // broadcast (latches persist, so the decision retries next tick and
        // clients simply keep waiting inside their bounded deadline).
        private void OpenDriveAllRoles(float now)
        {
            if (!ReadyGatePasses())
            {
                EnterPhase(Phase.Setup, now);
                return;
            }
            NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
            CoverageProbe.Hit("F2.scenario.drive-go-broadcast");
            EnterDrive(now);
        }

        private void EnterDrive(float now)
        {
            if (!ReadyGatePasses())
            {
                // Scene switched under us — re-run setup instead of asserting
                // on ghosts (InitialLoad -> PlayerRoom transition race).
                EnterPhase(Phase.Setup, now);
                return;
            }
            var scripts = GameController.playerScripts;
            for (int i = 0; i < TotalPlayers; i++)
            {
                var rb = scripts[i].GetComponent<Rigidbody2D>();
                _baseline[i] = rb != null ? rb.position : (Vector2)scripts[i].transform.position;
            }
            _baselineCaptured = true;
            // Pairwise separation is asserted HERE, at spawn — its invariant
            // ("no two wizards materialize stacked") is a PLACEMENT property.
            // Asserted at drive-end instead, a synchronized same-vector drive
            // funnels every wizard against the same wall and LEGITIMATELY
            // converges them (run 2026-08-25_15-59-43: min-sep 0.09u with all
            // displacement/stream checks green) — punishing correct play.
            CheckPairwiseSeparation(scripts, atBaseline: true);
            _driveStart = now;
            CoverageProbe.Hit("F2.scenario.drive-start");
            _host.Pass("drive-start", $"{DriveSec}s scripted MoveVector=(+1,0) on all {_clients + 1} roles");
            EnterPhase(Phase.Drive, now);
        }

        private void TickDrive(float now)
        {
            float t = now - _driveStart;
            DebugMarkers.StatusText = $"phase=drive t={t:F1}s/{DriveSec:F0}s";
            if (!_midMarkerSent && t >= DriveSec * 0.5f)
            {
                _midMarkerSent = true;
                EmitCaptureMarker("drive-mid");
            }
            if (t >= DriveSec) EnterPhase(Phase.Settle, now);
        }

        private void TickSettle(float now)
        {
            DebugMarkers.StatusText = "phase=settle";
            if (now - _phaseStart >= SettleSec)
                EnterPhase(Phase.Asserting, now);
        }

        // Window-capture hook: the harness watches for these lines and snaps
        // this instance into the run dir (capture_<label>_<role>.png).
        private void EmitCaptureMarker(string label)
        {
            CoverageProbe.Hit("F2.scenario.capture-marker");
            Plugin.Log.LogInfo($"[AUTOTEST-CAPTURE] label={label}");
        }

        // Positional/stream asserts run ONCE, then the HP/death phase owns
        // Finish() (wave R3 — the hub-4 mandated clause needs its own window).
        private void TickAsserting(float now)
        {
            if (_asserted) return;
            _asserted = true;
            RunAssertions();
            EnterPhase(Phase.Damage, now);
        }

        // ── HP/death sync proof (hub-4 mandate) ──────────────────────────────
        // Host: one real Health.TakeDamage kill on victim slot 1. EVERY role
        // then requires its LOCAL view to converge on hp<=0 AND fsm state
        // EXACTLY "Dead" (repo death law), with all other slots still alive.
        // On clients this exercises the full authoritative chain:
        // TakeDamage -> host FSM -> PlayerStateSync -> client apply.
        private void TickDamage(float now)
        {
            var scripts = GameController.playerScripts;
            if (scripts == null || scripts.Length <= VictimSlot || scripts[VictimSlot] == null)
            {
                _host.Fail("hp-death-sync", $"victim slot {VictimSlot} vanished before damage phase");
                _host.Finish();
                return;
            }

            var victim = scripts[VictimSlot];
            if (_host.IsHostRole && !_damageDealt &&
                victim.health != null && victim.fsm != null)
            {
                _damageDealt = true;
                // The game's own debug-kill pattern (DebugMenu.WrathOfTheDeveloper):
                // a plain AttackInfo through the REAL damage pipeline.
                var atk = new AttackInfo();
                atk.skillID = DamageSkillId;
                atk.damage = LethalDamage;
                victim.health.TakeDamage(atk);
                CoverageProbe.Hit("F2.hpdeath.damage-dealt");
                _host.Pass("damage-dealt", $"slot {VictimSlot} took {LethalDamage} via Health.TakeDamage ({DamageSkillId})");
            }

            bool dead = victim.fsm != null && victim.fsm.currentStateName == DeadStateName;
            // Convergence requires a REAL health component reporting <= 0: a
            // zombie entry (health == null) must NOT satisfy the clause, it
            // times out into an honest FAIL instead.
            bool converged = dead && victim.health != null && victim.health.CurrentHealthValue <= 0;
            if (converged)
            {
                // Host finish grace: the host is always first to converge (it
                // dealt the damage). Hold its transport open for a bounded
                // window so slower peers finish their own convergence + asserts
                // against a LIVE session — the wave-R2 runs died exactly here
                // (host quit mid-peers => RemoteConnectionClose cascade).
                if (_host.IsHostRole && _finishAt < 0f)
                {
                    _finishAt = now + HostFinishGraceSec;
                    return;
                }
                if (!_host.IsHostRole || now >= _finishAt)
                {
                    CoverageProbe.Hit("F2.hpdeath.check");
                    string survivors = DescribeSurvivors(scripts);
                    if (survivors == null)
                    {
                        _host.Pass("hp-death-sync", $"slot {VictimSlot} dead everywhere: fsm=Dead hp={victim.health.CurrentHealthValue}");
                        _host.Fail("survivor-alive", "a non-victim slot is also Dead:" + SurvivorsDeadList(scripts));
                    }
                    else
                    {
                        _host.Pass("hp-death-sync", $"slot {VictimSlot} dead everywhere: fsm=Dead hp={victim.health.CurrentHealthValue}");
                        _host.Pass("survivor-alive", survivors);
                    }
                    _host.Finish();
                }
                return;
            }

            if (now - _phaseStart > DamageTimeoutSec)
            {
                CoverageProbe.Hit("F2.hpdeath.check");
                int hp = victim.health != null ? victim.health.CurrentHealthValue : -1;
                _host.Fail("hp-death-sync",
                    $"slot {VictimSlot} not dead after {DamageTimeoutSec:F0}s: fsm={victim.fsm?.currentStateName ?? "null"} hp={hp}" +
                    (_host.IsHostRole ? "" : " (host damage never propagated?)"));
                _host.Finish();
            }
        }

        // null => at least one survivor is Dead; else a compact table.
        private string DescribeSurvivors(Player[] scripts)
        {
            var sb = new StringBuilder($"{TotalPlayers - 1} survivors alive:");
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

        private string SurvivorsDeadList(Player[] scripts)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < TotalPlayers; i++)
            {
                if (i == VictimSlot) continue;
                var p = scripts[i];
                string state = p != null && p.fsm != null ? p.fsm.currentStateName : "null";
                sb.Append($" s{i}={state}");
            }
            return sb.ToString();
        }

        private void RunAssertions()
        {
            DebugMarkers.StatusText = "phase=assert";
            if (!_endMarkerSent)
            {
                _endMarkerSent = true;
                EmitCaptureMarker("drive-end");   // positions frozen — snapshot now
            }
            var scripts = GameController.playerScripts;
            if (!_baselineCaptured || scripts == null)
            {
                _host.Fail("active-count", "no baseline or players vanished before assertion");
                _host.Finish();
                return;
            }

            CheckActiveCount();
            CheckDistinctIds(scripts);
            CheckCameraSoundness(scripts);
            for (int i = 0; i < TotalPlayers; i++)
                CheckDisplacement(scripts, i);
            CheckStreamConsistency(scripts);
            // Pairwise-sep runs at BASELINE (see EnterDrive) — nothing else
            // here. No Finish() — the Damage phase runs next and owns it.
        }

        // Camera clause (hub-4 parity, wave-R3): every wizard must be a SOUND
        // entity — fsm + health + cameraLockTransform non-null. These are
        // exactly the fields vanilla's per-frame camera iterations dereference
        // (PlayerIsDead L1659-1674, GetPlayerPositionAverage L1707-1734); a null
        // anywhere is the zombie precondition behind the NRE storms that
        // poisoned every 12-* run. lowerHUD is deliberately NOT required: the
        // duo-shaped HUD legitimately leaves slots 2+ unclaimed.
        private void CheckCameraSoundness(Player[] scripts)
        {
            CoverageProbe.Hit("F2.scenario.camera-sound-check");
            var bad = new StringBuilder();
            for (int i = 0; i < TotalPlayers; i++)
            {
                var p = scripts[i];
                if (p == null) { bad.Append($" s{i}=null"); continue; }
                if (p.fsm == null) bad.Append($" s{i}=fsm");
                if (p.health == null) bad.Append($" s{i}=health");
                if (p.cameraLockTransform == null) bad.Append($" s{i}=cameraLock");
            }
            if (bad.Length == 0)
                _host.Pass("camera-sound", $"{TotalPlayers}/{TotalPlayers} wizards fully sound (no zombie precondition)");
            else
                _host.Fail("camera-sound", "zombie precondition present:" + bad);
        }

        // THE repair-R2 assertion: the game-side active set must be N-shaped,
        // not duo-shaped, on EVERY instance.
        private void CheckActiveCount()
        {
            CoverageProbe.Hit("F2.scenario.active-count-check");
            var actives = GameController.activePlayers;
            int n = actives != null ? actives.Length : -1;
            if (n == TotalPlayers)
                _host.Pass("active-count", $"activePlayers.Length={n} == clients+1={TotalPlayers}");
            else
                _host.Fail("active-count", $"activePlayers.Length={n} != clients+1={TotalPlayers} (duo cap?)");
        }

        private void CheckDistinctIds(Player[] scripts)
        {
            CoverageProbe.Hit("F2.scenario.distinct-id-check");
            var bad = new StringBuilder();
            for (int i = 0; i < TotalPlayers; i++)
            {
                if (scripts[i] == null) { bad.Append($" s{i}=null"); continue; }
                if (scripts[i].playerID != i) bad.Append($" s{i}.playerID={scripts[i].playerID}");
            }
            if (bad.Length == 0)
                _host.Pass("distinct-ids", $"slots 0..{TotalPlayers - 1} hold their own playerIDs");
            else
                _host.Fail("distinct-ids", "slot/id collision:" + bad);
        }

        // Origin-stack regression guard (roadmap step 3: partner-relative
        // placement). Runs at BASELINE — spawn placement is the invariant's
        // owner; a lockstep same-vector drive converges wizards against walls
        // by design and must not be judged by this check. Threshold unchanged.
        private void CheckPairwiseSeparation(Player[] scripts, bool atBaseline)
        {
            CoverageProbe.Hit("F2.scenario.pairwise-check");
            Vector2[] pos = new Vector2[TotalPlayers];
            for (int i = 0; i < TotalPlayers; i++)
            {
                if (atBaseline) { pos[i] = _baseline[i]; continue; }
                var rb = scripts[i].GetComponent<Rigidbody2D>();
                pos[i] = rb != null ? rb.position : (Vector2)scripts[i].transform.position;
            }
            float minPair = float.MaxValue;
            for (int i = 0; i < TotalPlayers; i++)
                for (int j = i + 1; j < TotalPlayers; j++)
                    minPair = Mathf.Min(minPair, Vector2.Distance(pos[i], pos[j]));

            var sb = new StringBuilder($"min pair separation {minPair:F2}u (need > {MinSeparationUnits}u, atBaseline={atBaseline}) |");
            for (int i = 0; i < TotalPlayers; i++)
                sb.Append($" s{i}=({pos[i].x:F1},{pos[i].y:F1})");

            if (minPair > MinSeparationUnits)
                _host.Pass("pairwise-sep", sb.ToString());
            else
                _host.Fail("pairwise-sep", sb.Append(" STACKED WIZARDS").ToString());
        }

        private void CheckDisplacement(Player[] scripts, int slot)
        {
            if (scripts[slot] == null)
            {
                _host.Fail($"displaced-s{slot}", $"slot {slot} vanished before assertion");
                return;
            }
            var rb = scripts[slot].GetComponent<Rigidbody2D>();
            Vector2 nowPos = rb != null ? rb.position : (Vector2)scripts[slot].transform.position;
            float disp = Vector2.Distance(nowPos, _baseline[slot]);
            CoverageProbe.Hit("F2.scenario.displaced-check");
            string kind = slot == OwnSlotOrZero() ? "own" : "sync";
            string detail = $"moved {disp:F2}u ({kind}, need > {MinDisplacementUnits}u) " +
                            $"base=({_baseline[slot].x:F1},{_baseline[slot].y:F1}) " +
                            $"now=({nowPos.x:F1},{nowPos.y:F1})";
            if (disp > MinDisplacementUnits) _host.Pass($"displaced-s{slot}", detail);
            else _host.Fail($"displaced-s{slot}", detail);
        }

        // CLIENT ONLY: every copy sits on the host-authoritative stream value.
        // Remote slots are hard-corrected (tight tolerance); the local slot may
        // predict up to the snap threshold before the echo snaps it back.
        private void CheckStreamConsistency(Player[] scripts)
        {
            if (_host.IsHostRole) return; // authority origin — nothing to compare
            CoverageProbe.Hit("F2.scenario.stream-consist-check");
            var bad = new StringBuilder();
            for (int i = 0; i < TotalPlayers; i++)
            {
                if (!PlayerStateSync.HasStreamPos[i]) { bad.Append($" s{i}=no-stream"); continue; }
                var rb = scripts[i] != null ? scripts[i].GetComponent<Rigidbody2D>() : null;
                if (rb == null) { bad.Append($" s{i}=no-body"); continue; }
                float d = Vector2.Distance(rb.position, PlayerStateSync.LastStreamPos[i]);
                float tol = i == NetManager.OwnSlot ? OwnStreamTolerance : RemoteStreamTolerance;
                if (d > tol) bad.Append($" s{i}={d:F2}u>{tol:F2}u");
            }
            if (bad.Length == 0)
                _host.Pass("stream-consist", $"all {TotalPlayers} slots ride the host stream within tolerance");
            else
                _host.Fail("stream-consist", "stream divergence:" + bad);
        }
    }
}
#endif
