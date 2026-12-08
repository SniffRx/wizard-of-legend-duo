#if DEBUG
using HarmonyLib;
using Rewired;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    internal interface IAutoTestScenario
    {
        void Tick(float now);
        string[] RequiredTags { get; }

        // Declared changed-line tags that may justifiably not fire (ROADMAP §8
        // residue) — enumerated + justified per scenario.
        string[] ResidueTags { get; }
    }

    // Host for scenario callbacks — implemented by AutoTestRunner so scenarios
    // share the exact [AUTOTEST] PASS/FAIL/RESULT log contract.
    internal interface IScenarioHost
    {
        bool IsHostRole { get; }
        string ScenarioName { get; }
        void Pass(string check, string detail);
        void Fail(string check, string detail);
        void Finish();
    }

    // ── coop-move-smoke: gameplay-tier scripted-input oracle (DEBUG ONLY) ────
    //
    // The FIRST scenario that proves GAMEPLAY rather than mesh state. Both
    // instances are driven by scripted device input through the identical
    // pipeline human input travels; the assertions measure real simulation
    // displacement on BOTH sides of the wire:
    //
    //   host  : own slot-0 wizard displaced > MinDisplacementUnits  (local-sim leg)
    //           AND its copy of the client wizard displaced          (relay leg)
    //   client: own-slot wizard displaced                            (local-sim leg)
    //           AND its puppet of the host wizard displaced          (authoritative stream)
    //
    // SETUP SCAFFOLDING NOTE (deliberate, documented in PROGRESS.md): getting
    // both wizards INTO a scene uses the established house spawn pattern (P1
    // panel -> real SpawnPlayer(); slot-1 via the real P2JoinPatch path;
    // client puppets from the real PlayerState stream). The SYSTEM UNDER TEST
    // is the input->sim->sync displacement chain, which is fully input-driven;
    // replacing the bootstrap with the real char-select ride is F2's proof.
    internal sealed class CoopMoveSmoke : IAutoTestScenario
    {
        private enum Phase { Boot, AwaitConnect, Setup, DrivePending, Drive, Settle, Asserting, Finished }

        private const float ConnectTimeoutSec = 120f;
        private const float ConnectRetrySec = 5f;
        private const float SetupTimeoutSec = 90f;
        private const float DriveSec = 3f;
        private const float SettleSec = 0.5f;
        private const float SpawnRetrySec = 1f;

        // Ordering guard constants — see SetupHostSide comment.
        private const float P1SpawnDelaySec = 10f;
        private const float RelayRetrySec = 8f;

        // Rendezvous (deterministic drive start, no new wire messages): once its
        // wizards exist, the CLIENT taps Confirm every HeartbeatSec; those edges
        // ride the REAL input relay (edge queue -> RemoteInputs[1]) and the HOST
        // opens its drive on the first one seen. Proves client readiness BEFORE
        // the host can finish and tear the session down (the race that flaked
        // autotest-runs/2026-08-25_06-27-31).
        private const float HeartbeatSec = 0.5f;
        private const float RendezvousTimeoutSec = 45f;
        private const string HeartbeatButton = "Confirm";

        // Meaningful-but-conservative: far above snap jitter (<1u) and relay
        // noise, far below PlayerRoom's walkable span, so a wall cannot eat it.
        public const float MinDisplacementUnits = 2f;

        private readonly IScenarioHost _host;
        private readonly ScenarioTimeline _timeline;
        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private float _driveStart = -1f;
        private bool _midMarkerSent;
        private bool _endMarkerSent;
        private bool _gameStarted;
        private float _lobbyPreviewAt = -1;
        private float _setupT0;
        private bool _relayRetried;

        // slot -> baseline body position, captured when Drive opens.
        private readonly Vector2[] _baseline = new Vector2[NetManager.MaxSlots];
        private bool _baselineCaptured;

        // Rendezvous state (see HeartbeatSec note).
        private int _heartbeatPhase; // 0 idle, 1 pressing this poll, 2 releasing
        private float _lastHeartbeat = -10f;
        private bool _heartbeatTagged;
        private int _heartbeatsSent;

        // ROADMAP §8: the item's declared changed-line tag set. Everything here
        // MUST fire across the GREEN x2 pair except the enumerated residue tags,
        // whose justifications live in PROGRESS.md's F1 section.
        public string[] RequiredTags =>
            new[]
            {
                "F1.capture.provider-poll",
                "F1.capture.any-down-scripted",
                "F1.capture.any-up-scripted",
                "F1.capture.any-held-scripted",
                "F1.capture.any-move-scripted",
                "F1.relay.slot-stamped",
                "F1.inject.sourceof-scripted",
                "F1.inject.scripted-btn-down",
                "F1.inject.scripted-btn-held",
                "F1.inject.scripted-move",
                "F1.inject.scripted-aim",
                "F1.timeline.move-active",
                "F1.timeline.idle",
                "F1.timeline.tap-edge",
                "F1.probe.summary-dump",
                "F1.markers.spawned",
                "F1.markers.rendered",
                "F1.scenario.setup-host",
                "F1.scenario.setup-client",
                "F1.scenario.ready-heartbeat",
                "F1.scenario.rendezvous-met",
                "F1.scenario.drive-start",
                "F1.scenario.displaced-check",
                "F1.scenario.capture-marker",
            };

        // Declared changed-line sites that CANNOT all fire in this scenario, with
        // reasons (ROADMAP §8 residue: <=5% of the declared set, enumerated).
        public string[] ResidueTags => ResidueTags_;

        internal static readonly string[] ResidueTags_ =
        {
            // Injector answer-sites are LAZY: they fire only when the game FSM
            // queries that exact edge on the owning device. Nothing queries
            // GetButtonUp("Confirm") during a movement-only drive, so the up-site
            // stays cold here (it IS reached whenever a scenario taps a button
            // the FSM releases, e.g. future combat scenarios).
            "F1.inject.scripted-btn-up",
            // Exception path of the provider poll — negative-only by design.
            "F1.capture.provider-fault",
        };

        public CoopMoveSmoke(IScenarioHost host)
        {
            _host = host;
            // Movement right for 3s on BOTH roles; a scripted Confirm tap
            // mid-drive exercises the edge machinery (consumed by nothing in
            // PlayerRoom — deliberate no-op that must not disturb the run).
            _timeline = new ScenarioTimeline()
                .Move(0f, DriveSec, new Vector2(1f, 0f))
                .Tap(1.5f, "Confirm");

            DebugMarkers.Ensure(_host.ScenarioName, _host.IsHostRole ? "host" : "client");
            // Scripted bytes flow through InputCapture from construction; the
            // timeline yields neutral states until the Drive window opens.
            InputCapture.SetScriptedProvider(PollScriptedInput);
            CoverageProbe.Hit(_host.IsHostRole ? "F1.scenario.setup-host" : "F1.scenario.setup-client");
        }

        // Provider callback: elapsed Drive time -> scripted input state.
        private InputState PollScriptedInput()
        {
            var state = new InputState();
            // Client heartbeat edges (pre-drive only): press this poll, release
            // the next — >= 1 sim frame apart, per the edge-spacing rule.
            if (_driveStart < 0f && !_host.IsHostRole)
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
                case Phase.DrivePending: TickDrivePending(now); break;
                case Phase.Drive: TickDrive(now); break;
                case Phase.Settle: TickSettle(now); break;
                case Phase.Asserting: RunAssertions(); break;
            }
        }

        private void EnterPhase(Phase p, float now)
        {
            _phase = p;
            _phaseStart = now;
        }

        private void TickBoot(float now)
        {
            if (_host.ScenarioName == "duo-lobby-flow") TitleScreenPatch.ShowConnectionPanel();
            Plugin.Log.LogInfo($"[AUTOTEST] scenario={_host.ScenarioName} role={(_host.IsHostRole ? "host" : "client")} started");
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
                ? NetManager.PeerSlotCount >= 1
                : NetManager.OwnSlot >= 1 && NetManager.IsConnected;
            if (joined)
            {
                if (_host.ScenarioName == "duo-lobby-flow" && !_host.IsHostRole)
                {
                    TitleScreenPatch.ShowConnectionPanel();
                    if (TitleScreenPatch.TryStartRun()) { _host.Fail("guest-start", "Guest started host run"); _host.Finish(); return; }
                    _host.Pass("guest-waits", "Connected guest cannot start and waits for host scene relay");
                }
                _host.Pass("joined", _host.IsHostRole
                    ? $"{NetManager.PeerSlotCount}/1 clients slotted"
                    : $"slot {NetManager.OwnSlot}");
                EnterPhase(Phase.Setup, now);
                return;
            }
            if (now - _phaseStart > ConnectTimeoutSec)
            {
                _host.Fail("joined", $"no session within {ConnectTimeoutSec}s (state={NetManager.State})");
                _host.Finish();
            }
        }

        private void TickSetup(float now)
        {
            var scripts = GameController.playerScripts;

            if (_host.IsHostRole) SetupHostSide(now);
            else SetupClientSide(now);

            bool ready = BothWizardsReady(scripts) && !LoadingScreen.loading;
            if (ready)
            {
                if (_host.ScenarioName == "duo-lobby-flow" && TitleScreenPatch.PanelActive)
                { _host.Fail("lobby-overlay", "Lobby overlay persisted in the world"); _host.Finish(); return; }
                _host.Pass("puppets-ready", $"slots present in {Application.loadedLevelName}");
                EnterPhase(Phase.DrivePending, now);
                return;
            }
            if (now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
            {
                int own = _host.IsHostRole ? 0 : InputCapture.LocalSlot;
                int other = _host.IsHostRole ? 1 : 0;
                string detail = DescribeSetupState(scripts, own, other);
                _host.Fail("puppets-ready", detail);
                _host.Finish();
            }
        }

        private void TickDrivePending(float now)
        {
            if (!_host.IsHostRole)
            {
                // Client: heartbeat while waiting so the host's rendezvous sees
                // a relayed edge; open the own drive after a few beats so the
                // host has ample edges to catch regardless of load skew.
                var scripts = GameController.playerScripts;
                bool readyNow = BothWizardsReady(scripts);
                if (readyNow && now - _lastHeartbeat >= HeartbeatSec)
                {
                    _lastHeartbeat = now;
                    _heartbeatPhase = 1;
                    _heartbeatsSent++;
                    if (!_heartbeatTagged)
                    {
                        _heartbeatTagged = true;
                        CoverageProbe.Hit("F1.scenario.ready-heartbeat");
                    }
                }
                if (_heartbeatsSent >= 3) EnterDrive(now);
                return;
            }

            // Host: open the drive on the client's first relayed heartbeat edge
            // (visible until this frame's FlushRemoteInput clears it — Tick runs
            // before that). Bounded wait: proceed anyway so BOTH instances still
            // report full results; the displacement assertions stay honest.
            if (NetManager.RemoteInputs[1].PressedButtons.Contains(HeartbeatButton))
            {
                CoverageProbe.Hit("F1.scenario.rendezvous-met");
                EnterDrive(now);
                return;
            }
            if (now - _phaseStart > RendezvousTimeoutSec)
            {
                _host.Fail("rendezvous", $"no relayed heartbeat within {RendezvousTimeoutSec}s — starting anyway");
                EnterDrive(now);
            }
        }

        private bool BothWizardsReady(Player[]? scripts)
        {
            if (scripts == null) return false;
            // The client's stream-puppets can transiently materialize while the
            // scene relay is still in flight (InitialLoad) — those die at the
            // scene switch. Never start a drive on them.
            string scene = Application.loadedLevelName;
            if (scene == "InitialLoad" || scene == "TitleScreen") return false;
            int own = _host.IsHostRole ? 0 : InputCapture.LocalSlot;
            int other = _host.IsHostRole ? 1 : 0;
            if (own < 0 || own >= scripts.Length || other < 0 || other >= scripts.Length) return false;
            return scripts[own] != null && scripts[other] != null;
        }

        private static string DescribeSetupState(Player[]? scripts, int own, int other)
        {
            return "wizards missing after timeout: "
                + $"scene={Application.loadedLevelName}"
                + $", scripts={(scripts == null ? "null" : scripts.Length.ToString())}"
                + $", own[{own}]={(scripts != null && own < scripts.Length && scripts[own] != null)}"
                + $", other[{other}]={(scripts != null && other < scripts.Length && scripts[other] != null)}";
        }

        // HOST bootstrap: real title-menu start action, then the REAL P1 panel
        // join (SpawnPlayer — same method a human Confirm reaches), then wait
        // for the real P2JoinPatch path to materialize slot 1.
        //
        // ORDERING GUARD (flake fix, autotest-runs/2026-08-25_06-27-31 +
        // 2026-08-25_06-47-00): if the host spawns wizards before the client has
        // finished the relayed scene load, the client's stream-puppets
        // materialize in the OLD scene and GameController.LoadLevel phase 2 can
        // NRE mid-flight (intermittent, two distinct IL offsets observed) — the
        // scene never switches and the run cascades. The host therefore waits
        // P1SpawnDelaySec after StartGame before its FIRST wizard spawn, so the
        // client's first relay-load runs on an empty activePlayers list. One
        // relay re-broadcast (RelayRetrySec) backstops a lost/crashed first load.
        private void SetupHostSide(float now)
        {
            if (!_gameStarted)
            {
                var ts = Object.FindObjectOfType<TitleScreen>();
                if (ts == null) return;
                if (_host.ScenarioName == "duo-lobby-flow")
                {
                    TitleScreenPatch.ShowConnectionPanel();
                    if (System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-wol-ui-capture") >= 0)
                    {
                        if (_lobbyPreviewAt < 0)
                        {
                            _lobbyPreviewAt = now;
                            Application.CaptureScreenshot(System.IO.Path.Combine(BepInEx.Paths.GameRootPath, "lobby-connected.png"));
                            return;
                        }
                        if (now - _lobbyPreviewAt < 2) return;
                    }
                    if (!TitleScreenPatch.TryStartRun()) { _host.Fail("lobby-start", "Connected host could not start through lobby action"); _host.Finish(); return; }
                    if (TitleScreenPatch.PanelActive) { _host.Fail("lobby-close", "Host panel remained open after start"); _host.Finish(); return; }
                    _host.Pass("lobby-start", "Connected host started using the lobby Start run action");
                }
                else
                {
                    GameController.coopOn = true;
                    ts.StartGame(loadPvP: false);
                }
                _gameStarted = true;
                _setupT0 = now;
                _host.Pass("game-start-triggered", "TitleScreen.StartGame + coopOn (real title-menu action)");
                return;
            }

            if (!_relayRetried && now - _setupT0 >= RelayRetrySec)
            {
                _relayRetried = true;
                string scene = Application.loadedLevelName;
                if (NetManager.IsConnected && scene != "InitialLoad" && scene != "TitleScreen")
                {
                    // Backstop: re-broadcast the transition so a client whose
                    // first load crashed re-runs it (still wizard-free on both
                    // sides at this point — nothing to disturb).
                    NetManager.SendMsg(MsgType.RoomTransition,
                        System.Text.Encoding.UTF8.GetBytes(scene));
                    _host.Pass("relay-rebroadcast", $"re-sent RoomTransition({scene}) as backstop");
                }
            }

            if (now - _setupT0 < P1SpawnDelaySec) return;  // client clean-load window
            if (GameController.p1Joined) return;
            if (now < _nextRetry) return;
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
                ui.SpawnPlayer();                           // real vanilla join: AssignPlayerID ->
                                                            // UpdateActivePlayers -> TeleportToPartner
                ui.Disable(false);
                // Bind the device to the spawned player exactly as the vanilla
                // char-select Update does — an unbound device NREs inside the
                // vanilla GetAimVector body (attackOriginTrans deref).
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
            // Slot 1 spawns via the REAL P2JoinPatch path once the P2 panel is
            // active and P1 has joined — no mod-side direct spawn here.
        }

        // CLIENT bootstrap is fully passive: the host's LoadLevel relays over,
        // and both wizards materialize from the authoritative PlayerState
        // stream (TrySpawnPuppet). Nothing to drive here — just observe.
        private void SetupClientSide(float now) { }

        private void EnterDrive(float now)
        {
            var scripts = GameController.playerScripts;
            if (scripts == null || !BothWizardsReady(scripts))
            {
                // Scene switched under us (client InitialLoad -> PlayerRoom) —
                // re-run setup observation instead of asserting on ghosts.
                EnterPhase(Phase.Setup, now);
                return;
            }
            for (int i = 0; i < NetManager.MaxSlots && i < scripts.Length; i++)
            {
                if (scripts[i] == null) continue;
                var rb = scripts[i].GetComponent<Rigidbody2D>();
                _baseline[i] = rb != null ? rb.position : (Vector2)scripts[i].transform.position;
            }
            _baselineCaptured = true;
            _driveStart = now;
            CoverageProbe.Hit("F1.scenario.drive-start");
            _host.Pass("drive-start", $"{DriveSec}s scripted MoveVector=(+1,0) on both roles");
            EnterPhase(Phase.Drive, now);
        }

        private void TickDrive(float now)
        {
            float t = now - _driveStart;
            DebugMarkers.StatusText =
                $"phase=drive t={t:F1}s/{DriveSec:F0}s";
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
            CoverageProbe.Hit("F1.scenario.capture-marker");
            Plugin.Log.LogInfo($"[AUTOTEST-CAPTURE] label={label}");
        }

        private void RunAssertions()
        {
            DebugMarkers.StatusText = "phase=assert";
            // Positions are frozen from here on — emit the end-of-drive capture
            // marker NOW so the harness snapshots settled wizards.
            if (!_endMarkerSent)
            {
                _endMarkerSent = true;
                EmitCaptureMarker("drive-end");
            }
            var scripts = GameController.playerScripts;
            if (!_baselineCaptured || scripts == null)
            {
                _host.Fail("displaced", "no baseline or players vanished before assertion");
                _host.Finish();
                return;
            }

            int own = _host.IsHostRole ? 0 : InputCapture.LocalSlot;
            int other = _host.IsHostRole ? 1 : 0;
            CheckDisplacement(scripts, own, "own");
            CheckDisplacement(scripts, other, "remote");
            _host.Finish();
        }

        private void CheckDisplacement(Player[] scripts, int slot, string kind)
        {
            if (slot < 0 || slot >= scripts.Length || scripts[slot] == null)
            {
                _host.Fail($"displaced-{kind}", $"slot {slot} has no player at assertion time");
                return;
            }
            var rb = scripts[slot].GetComponent<Rigidbody2D>();
            Vector2 nowPos = rb != null ? rb.position : (Vector2)scripts[slot].transform.position;
            float disp = Vector2.Distance(nowPos, _baseline[slot]);
            CoverageProbe.Hit("F1.scenario.displaced-check");
            string detail = $"slot {slot} moved {disp:F2}u (need > {MinDisplacementUnits}u) " +
                            $"base=({_baseline[slot].x:F1},{_baseline[slot].y:F1}) " +
                            $"now=({nowPos.x:F1},{nowPos.y:F1})";
            if (disp > MinDisplacementUnits) _host.Pass($"displaced-{kind}", detail);
            else _host.Fail($"displaced-{kind}", detail);
        }
    }
}
#endif
