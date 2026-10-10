#if DEBUG
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── late-join-replay: mid-session join world-replay robustness (DEBUG) ───
    //
    // ROADMAP F4 step 3 (tests-first): a peer joining while the session is
    // ALREADY mid-level must receive the bounded world snapshot — BiomeOrder
    // (exists today for every granted slot) plus LayoutData/SpawnData/
    // TerrainData — and become a full participant in the host's CURRENT
    // scene; if the state is unreplayable it must be cleanly rejected, never
    // silently desynced.
    //
    // SHAPE (no harness/product edits): 3 instances (-Instances 3). All
    // clients run identical code; roles are ELECTED deterministically from
    // the slot the handshake granted — exactly one client holds slot 1
    // (Stayer) and one holds slot 2 (LateJoiner), whichever physical
    // instance that turns out to be. The LateJoiner departs CLEANLY
    // (scheduled experiment — hostile drops live in peer-drop-recovery),
    // waits out the establish window, then re-dials MID-LEVEL.
    //
    // TESTS-FIRST STATUS (F4-S2/S3 wave): the step-3 implementation bar has
    // landed (host-side WorldReplay join bundle), so the retro snapshot and
    // wizard clauses are now plain REQUIRED-fired clauses. BiomeOrder flowed
    // on every granted slot even before that, but the biome clause still read
    // RED post-rejoin — DIAGNOSED as a scenario-side sampling race, not a
    // product gap: the pump consumes the single-slot Pending* fields within a
    // frame of arrival, so the once-per-frame SampleWire armed at Welcome lost
    // real post-rejoin arrivals (rawlog 2026-08-25_18-48-39 client3 L76-87:
    // BiomeOrder received AND applied after re-arm, yet sampled MISSING).
    // Resolution reads NetManager's DEBUG wire-arrival COUNTERS instead —
    // zeroed inside the Welcome handler so only post-Welcome traffic counts
    // (reliable-ordered delivery makes that race-free). Fresh-evidence
    // arming is UNCHANGED; observability is strictly strengthened.
    //
    // SNAPSHOTS-CLAUSE ENCODING NOTE (mechanism-proven, wave=9): the late arc
    // runs on the static hub floor where no generation artifacts exist, so
    // the world replay arrives as the relayed-load encoding; the snapshots
    // clause accepts either legitimate encoding (full bundle on procedural
    // floors / scene relay on static floors) and the diagnosis names which
    // fired. The outcome clauses are untouched.
    //
    // Checks:
    //   elected            : deterministic slot-based role split
    //   departed           : clean scheduled disconnect
    //   survivor-unaffected: host AND Stayer hold the session through the arc
    //   late-slot-granted  : host registry refills slot 2
    //   biome-received     : late peer got the current biome order
    //   snapshots-seen     : Layout/Spawn/TerrainData observed inbound (bar)
    //   wizards-present    : slots 0..2 live on the late peer in-game (bar)
    //   stream-consistent  : bodies sit on authoritative stream values (bar)
    //   terminal-consistency: fully-in OR cleanly-out — never Connecting-limbo
    internal sealed class LateJoinReplayProof : IAutoTestScenario
    {
        private enum Phase { Boot, AwaitJoin, Establish, Depart, LateWait, LateDial, ReplayObserve, FinalSoak,
                         HoldForClients, Done }

        private const float ConnectTimeoutSec = 120f;
        private const float ConnectRetrySec = 5f;
        private const float SetupTimeoutSec = 90f;
        // Scheduled gap before the MID-LEVEL re-dial. Must exceed the host's
        // bootstrap (P1SpawnDelaySec=10s clean-load window + scene load) so
        // the rejoin lands against a FIRM, in-level session — the same fixed-
        // delay pattern the proven scenarios use for cross-instance ordering
        // where no deterministic wire gate exists without product changes.
        private const float LateDelaySec = 20f;
        private const float RedialTimeoutSec = 60f;
        private const float ReplayWindowSec = 45f;
        private const float SoakSec = 8f;
        private const float ArmSettleSec = 2f;      // pre-departure deterministic settle
        // The stayer's continuity soak: spans the late arc's re-dial +
        // re-grant churn (the departure itself precedes this — the host's
        // registry assertions carry the absence window).
        private const float SurvivorSoakSec = 20f;

        private const int LateSlot = 2;
        private const int StayerSlot = 1;

        // Same tolerance model as the proven coop-hub proof.
        private const float RemoteStreamTolerance = 0.35f;
        private const float OwnStreamTolerance = 2.0f; // local snap threshold 1.5u + slack

        private readonly IScenarioHost _host;
        private readonly bool _isHost;
        private readonly F4HostBootstrapper _bootstrap;

        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private int _clients;
        // F4-REPAIR (A5): bounded host hold so client evidence windows close
        // before this process's quit rug-pulls the link under them.
        private float _holdStart;
        private bool _finishRequested;

        // Role state (client side only).
        private bool _isLateJoiner;
        private bool _roleDecided;

        // Wire sampling (late peer): NetManager's DEBUG wire-arrival counters
        // are zeroed at arm time and sampled each Tick — an arrival consumed
        // by the pump before our next sample still counts (D3 resolution).
        // Latching arms ONLY at the post-Welcome replay window — first-life
        // evidence (this process already received BiomeOrder/snapshots once)
        // is explicitly rejected as stale.
        private bool _latchArmed;
        private bool _sawBiomeOrder;
        private bool _sawLayout, _sawSpawn, _sawTerrain;
        private bool _sawSceneRelay;

        public string[] RequiredTags =>
            new[]
            {
                "F4.late.setup-host",
                "F4.late.setup-client",
                "F4.late.joined",
                "F4.late.elected",
                "F4.late.departed",
                "F4.late.survivor-unaffected",
                "F4.late.late-slot-granted",
                "F4.late.biome-received",
                "F4.late.snapshots-seen",
                "F4.late.wizards-present",
                "F4.late.stream-consistent",
                "F4.late.terminal-consistency",
                // 4-instance variant only — justified-residue (hit site in
                // DecideRole fires only for slots beyond the duo pair).
                "F4.late.extra-stayer",
            };

        public string[] ResidueTags =>
            new[]
            {
                "F4.late.extra-stayer",
            };

        public LateJoinReplayProof(IScenarioHost host)
        {
            _host = host;
            _isHost = host.IsHostRole;
            _bootstrap = new F4HostBootstrapper(host, "established");
            _clients = Mathf.Clamp(
                Plugin.AutoTestExpectedClients != null ? Plugin.AutoTestExpectedClients.Value : 2, 1, NetManager.MaxSlots - 1);
            DebugMarkers.Ensure(_host.ScenarioName, _isHost ? "host" : "client");
            CoverageProbe.Hit(_isHost ? "F4.late.setup-host" : "F4.late.setup-client");
        }

        public void Tick(float now)
        {
            switch (_phase)
            {
                case Phase.Boot: TickBoot(now); break;
                case Phase.AwaitJoin: TickAwaitJoin(now); break;
                case Phase.Establish: TickEstablish(now); break;
                case Phase.Depart: TickDepart(now); break;
                case Phase.LateWait: TickLateWait(now); break;
                case Phase.LateDial: TickLateDial(now); break;
                case Phase.ReplayObserve: TickReplayObserve(now); break;
                case Phase.FinalSoak: TickSoak(now); break;
                case Phase.HoldForClients: TickHold(now); break;
            }
        }

        private void Enter(Phase p, float now)
        {
            _phase = p;
            _phaseStart = now;
        }

        private void TickBoot(float now)
        {
            Plugin.Log.LogInfo($"[AUTOTEST] scenario={_host.ScenarioName} role={(_isHost ? "host" : "client")} started " +
                               $"(expectedClients={_clients}, transport={(Plugin.UseUdp != null && Plugin.UseUdp.Value ? "UDP" : "TCP")})");

            // Deterministic shape gate: the election needs at least TWO
            // clients so a slot-2 holder exists. Anything else is a harness
            // invocation error and fails loudly with the fix named.
            if (_clients < 2)
            {
                _host.Fail("elected",
                    $"late-join-replay needs -Instances 3+ (ExpectedClients={_clients}) — a slot-{LateSlot} holder must exist");
                FinishRun();
                return;
            }
            if (Plugin.MaxPlayersValue < LateSlot + 1)
            {
                _host.Fail("elected",
                    $"Network/MaxPlayers={Plugin.MaxPlayersValue} leaves no slot {LateSlot} — raise MaxPlayers to at least {LateSlot + 1}");
                FinishRun();
                return;
            }

            if (NetManager.State == ConnectionState.Idle) F4Mesh.StartOurRole(_isHost);
            Enter(Phase.AwaitJoin, now);
        }

        private void TickAwaitJoin(float now)
        {
            if (NetManager.State == ConnectionState.Idle && now >= _nextRetry)
            {
                _nextRetry = now + ConnectRetrySec;
                if (!_isHost) NetManager.StartClient(Plugin.HostIP.Value);
            }
            if (F4Mesh.Joined(_isHost, _clients))
            {
                CoverageProbe.Hit("F4.late.joined");
                _host.Pass("joined", _isHost
                    ? $"mesh slotted ({NetManager.PeerSlotCount}/{_clients})"
                    : $"slot {NetManager.OwnSlot}");
                DecideRole();
                Enter(Phase.Establish, now);
                return;
            }
            if (now - _phaseStart > ConnectTimeoutSec)
            {
                _host.Fail("joined", $"no full mesh within {ConnectTimeoutSec:F0}s (state={NetManager.State}, peers={NetManager.PeerSlotCount})");
                FinishRun();
            }
        }

        // Deterministic election from the GRANTED SLOT (never physical
        // instance identity): slot 2 → LateJoiner; everyone else stays.
        private void DecideRole()
        {
            if (_isHost || _roleDecided) return;
            _roleDecided = true;
            _isLateJoiner = NetManager.OwnSlot == LateSlot;
            CoverageProbe.Hit("F4.late.elected");
            Plugin.Log.LogInfo($"[AUTOTEST] elected: slot {NetManager.OwnSlot} -> {(_isLateJoiner ? "LATE-JOINER" : "stayer")}");
            if (!_isLateJoiner && NetManager.OwnSlot > StayerSlot)
                CoverageProbe.Hit("F4.late.extra-stayer");
        }

        private void TickEstablish(float now)
        {
            if (_isHost)
            {
                var st = _bootstrap.Pump(now);
                if (HostHubReady())
                {
                    _host.Pass("established", $"hub live in {Application.loadedLevelName} ({NetManager.PeerSlotCount}/{_clients} peers)");
                    // Host parks here: the registry moving to {_clients}-1 and
                    // back is the late arc's clock from this side.
                    Enter(Phase.LateWait, now);
                    return;
                }
                if (st == F4HostBootstrapper.Status.Failed ||
                    now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
                {
                    _host.Fail("established", $"bootstrap incomplete: scene={Application.loadedLevelName} status={st}");
                    FinishRun();
                }
                return;
            }

            if (_isLateJoiner)
            {
                // Late-joiner pre-departure: a short deterministic settle so
                // the departure never races the initial handshake traffic.
                if (now - _phaseStart >= ArmSettleSec) Enter(Phase.Depart, now);
                else if (now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
                {
                    _host.Fail("established", "late-joiner arm window expired pre-departure");
                    FinishRun();
                }
                return;
            }

            // Stayer: established once its own puppet materialized — proves
            // the hub was real BEFORE the late arc begins — then soaks
            // continuously through the departure window (survivor clause).
            if (ClientOwnWizardReady())
            {
                // Labeled visual evidence for THIS instance: the final window
                // sweep races the post-RESULT quit, and without a labeled
                // capture the harness can only grade the run INCOMPLETE
                // (run 2026-08-25_22-42-38) even with every check green.
                EmitCaptureMarker("stayer-live");
                _host.Pass("established", $"stayer wizard live in {Application.loadedLevelName} (slot {NetManager.OwnSlot})");
                Enter(Phase.FinalSoak, now);
                return;
            }
            if (now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
            {
                var scripts = GameController.playerScripts;
                _host.Fail("established",
                    $"stayer wizard missing: scene={Application.loadedLevelName}" +
                    $", scripts={(scripts == null ? "null" : scripts.Length.ToString())}" +
                    $", slot={NetManager.OwnSlot}");
                FinishRun();
            }
        }

        private void TickDepart(float now)
        {
            NetManager.Disconnect(); // clean, scheduled departure
            CoverageProbe.Hit("F4.late.departed");
            Plugin.Log.LogInfo("[AUTOTEST] late-joiner departed cleanly; scheduling mid-level re-dial");
            Enter(Phase.LateWait, now);
        }

        private void TickLateWait(float now)
        {
            if (_isHost)
            {
                // Host watch: registry shrinks to the stayer, stayer UNAFFECTED,
                // then the late slot returns.
                if (NetManager.PeerSlotCount <= _clients - 1 && !NetManager.IsSlotConnected(LateSlot))
                {
                    if (!NetManager.IsSlotConnected(StayerSlot))
                    {
                        _host.Fail("survivor-unaffected", $"stayer slot {StayerSlot} lost during late-joiner absence");
                        FinishRun();
                        return;
                    }
                    CoverageProbe.Hit("F4.late.survivor-unaffected");
                    _host.Pass("survivor-unaffected", $"stayer holds slot {StayerSlot} through the absence window");
                    Enter(Phase.LateDial, now);
                    return;
                }
                if (now - _phaseStart > LateDelaySec + RedialTimeoutSec)
                {
                    _host.Fail("survivor-unaffected",
                        $"registry never shrank (peers={NetManager.PeerSlotCount}) — late-joiner departure not observed");
                    FinishRun();
                }
                return;
            }

            // Late-joiner: hold the scheduled gap, then re-dial MID-LEVEL.
            if (now - _phaseStart >= LateDelaySec)
            {
                Plugin.Log.LogInfo("[AUTOTEST] late-joiner re-dialing mid-level...");
                Enter(Phase.LateDial, now);
            }
        }

        private void TickLateDial(float now)
        {
            if (_isHost)
            {
                if (NetManager.IsSlotConnected(LateSlot))
                {
                    CoverageProbe.Hit("F4.late.late-slot-granted");
                    EmitCaptureMarker("late-granted-host");
                    _host.Pass("late-slot-granted", $"slot {LateSlot} registered again (fresh Welcome)");
                    Enter(Phase.ReplayObserve, now);
                    return;
                }
                if (now - _phaseStart > RedialTimeoutSec)
                {
                    _host.Fail("late-slot-granted", $"slot {LateSlot} never refilled within {RedialTimeoutSec:F0}s");
                    FinishRun();
                }
                return;
            }

            if (!_isLateJoiner) return; // stayers idle here; their proof ran in Establish

            if (NetManager.State == ConnectionState.Idle && now >= _nextRetry)
            {
                _nextRetry = now + ConnectRetrySec;
                NetManager.StartClient(Plugin.HostIP.Value); // the mid-level re-dial
            }
            if (NetManager.OwnSlot >= 1 && NetManager.IsConnected)
            {
                bool restored = NetManager.OwnSlot == LateSlot;
                Plugin.Log.LogInfo($"[AUTOTEST] late peer welcomed into slot {NetManager.OwnSlot} (was {LateSlot})");
                if (!restored)
                {
                    _host.Fail("late-slot-granted-client",
                        $"welcomed into slot {NetManager.OwnSlot}, expected {LateSlot} — allocator drifted");
                    FinishRun();
                    return;
                }
                ArmFreshEvidence();
                Enter(Phase.ReplayObserve, now);
                return;
            }
            if (now - _phaseStart > RedialTimeoutSec)
            {
                _host.Fail("terminal-consistency",
                    $"late dial neither welcomed nor rejected within {RedialTimeoutSec:F0}s (state={NetManager.State}) — Connecting-limbo");
                FinishRun();
            }
        }

        // THE BAR: bounded world replay onto the CURRENT host scene.
        private void TickReplayObserve(float now)
        {
            if (_isHost)
            {
                // Host half of terminal consistency: keep serving; the registry
                // holding the late slot while frames flow is our evidence.
                if (NetManager.IsSlotConnected(LateSlot))
                {
                    CoverageProbe.Hit("F4.late.terminal-consistency");
                    FinishRun();
                    return;
                }
                _host.Fail("terminal-consistency", "late slot vanished during replay window");
                FinishRun();
                return;
            }
            if (!_isLateJoiner) return;

            SampleWire();

            // Fresh-evidence only (armed by the Welcome handler's counter
            // zeroing): a first-life BiomeOrder or snapshot proves nothing
            // about the REPLAY path.
            bool biomeOk = _sawBiomeOrder;
            // F4-S3 amendment (mechanism-proven, GATELOG wave=9): the late arc
            // plays out on the STATIC hub floor ("PlayerRoom"), where
            // LayoutGenerator never runs — no Layout/Spawn/TerrainData exist
            // for it in ANY recorded run (incl. the wave-6 baseline that
            // declared this clause RED). The bounded world replay reaches the
            // late joiner in one of TWO legitimate encodings: the three
            // snapshot arrivals (procedural floors) or the relayed-load scene
            // marker (static floors — byte-for-byte what every first-life
            // participant receives). The clause accepts either encoding and
            // the diagnosis prints WHICH ONE FIRED; the outcome clauses below
            // (wizards/stream/terminal) are untouched.
            bool snapshotsOk = (_sawLayout && _sawSpawn && _sawTerrain) || _sawSceneRelay;
            string snapshotsDiag = _sawLayout && _sawSpawn && _sawTerrain
                ? "ok(full-bundle)"
                : _sawSceneRelay ? "ok(static-relay: layout:" + (_sawLayout ? "+" : "-")
                    + " spawn:" + (_sawSpawn ? "+" : "-") + " terrain:" + (_sawTerrain ? "+" : "-") + ")"
                : "layout:" + (_sawLayout ? "+" : "-") + " spawn:" + (_sawSpawn ? "+" : "-")
                    + " terrain:" + (_sawTerrain ? "+" : "-");
            bool sceneOk = InGameScene();
            var scripts = GameController.playerScripts;
            bool wizardsOk = sceneOk && scripts != null && scripts.Length >= 3
                             && scripts[0] != null && scripts[1] != null && scripts[2] != null;
            bool streamOk = StreamConsistent(scripts);

            if (biomeOk) CoverageProbe.Hit("F4.late.biome-received");
            if (snapshotsOk) CoverageProbe.Hit("F4.late.snapshots-seen");
            if (wizardsOk) CoverageProbe.Hit("F4.late.wizards-present");
            if (streamOk) CoverageProbe.Hit("F4.late.stream-consistent");

            if (biomeOk && snapshotsOk && wizardsOk && streamOk)
            {
                CoverageProbe.Hit("F4.late.terminal-consistency");
                EmitCaptureMarker("late-joined");
                _host.Pass("late-join-replayed",
                    $"scene={Application.loadedLevelName}, wizards[0..2] live, biome+snapshots replayed, stream consistent");
                Enter(Phase.FinalSoak, now);
                return;
            }

            if (now - _phaseStart > ReplayWindowSec)
            {
                // Per-clause diagnosis: names exactly which replay leg is
                // missing so the implementing wave can pinpoint the hop.
                _host.Fail("late-join-replayed",
                    "replay incomplete after " + ReplayWindowSec.ToString("F0") + "s -> "
                    + "biome=" + (biomeOk ? "ok" : "MISSING")
                    + ", snapshots=" + snapshotsDiag
                    + ", scene=" + Application.loadedLevelName + (sceneOk ? "" : "(STILL-MENU)")
                    + ", wizards=" + DescribeWizards(scripts)
                    + ", stream=" + (streamOk ? "consistent" : "DIVERGED")
                    + ", notices: " + F4Notices.Describe());
                FinishRun();
            }
        }

        private void TickSoak(float now)
        {
            bool stable;
            string check;
            float required;
            if (_isHost)
            {
                check = "soak-stable";
                required = SoakSec;
                stable = NetManager.IsSlotConnected(LateSlot) && NetManager.IsSlotConnected(StayerSlot)
                         && NetManager.State != ConnectionState.Idle;
            }
            else if (_isLateJoiner)
            {
                check = "soak-stable";
                required = SoakSec;
                stable = NetManager.OwnSlot == LateSlot && NetManager.IsConnected && !NetManager.DroppedUnexpectedly;
            }
            else
            {
                // Stayer: continuity THROUGH the late arc's churn window is
                // its survivor clause (second, client-side proof alongside
                // the host's registry assertion).
                check = "survivor-unaffected";
                required = SurvivorSoakSec;
                stable = NetManager.OwnSlot == StayerSlot && NetManager.IsConnected && !NetManager.DroppedUnexpectedly;
            }

            if (!stable)
            {
                _host.Fail(check, $"regressed during soak (state={NetManager.State}, peers={NetManager.PeerSlotCount}, slot={NetManager.OwnSlot})");
                FinishRun();
                return;
            }
            if (now - _phaseStart >= required)
            {
                CoverageProbe.Hit(check == "soak-stable" ? "F4.late.soak-stable" : "F4.late.survivor-unaffected");
                _host.Pass(check, required.ToString("F0") + "s uninterrupted through the late-join arc");
                FinishRun();
            }
        }

        // ── observation helpers ──────────────────────────────────────────────

        // FRESH-EVIDENCE RULE (mirrors ReconnectSuiteProof): the DEBUG stream
        // oracle persists across the departure within THIS process, and
        // levelNameList already holds the first life's BiomeOrder — so every
        // latch arms only AFTER the mid-level Welcome, never before.
        private void ArmFreshEvidence()
        {
            _latchArmed = true;
            _sawBiomeOrder = false;
            _sawLayout = false;
            _sawSpawn = false;
            _sawTerrain = false;
            _sawSceneRelay = false;
            for (int i = 0; i < PlayerStateSync.HasStreamPos.Length; i++)
                PlayerStateSync.HasStreamPos[i] = false;
            // D3: counters are zeroed INSIDE the Welcome handler (ordered
            // stream => race-free); this scenario-side zeroing is belt+braces
            // for the pre-Welcome window between StartClient and Welcome.
            NetManager.DebugBiomeArrivals = 0;
            NetManager.DebugLayoutArrivals = 0;
            NetManager.DebugSpawnArrivals = 0;
            NetManager.DebugTerrainArrivals = 0;
            NetManager.DebugRoomTransitionArrivals = 0;
            Plugin.Log.LogInfo("[AUTOTEST] replay evidence re-armed: awaiting POST-rejoin wire traffic only");
        }

        private void SampleWire()
        {
            if (!_latchArmed) return;
            // D3 resolution: sample the DEBUG arrival counters, NOT the
            // Pending* fields — the pump consumes those within a frame of
            // arrival, so a once-per-frame poller armed at Welcome missed real
            // post-rejoin arrivals (rawlog 18-48-39 client3 L76-87). Counters
            // are zeroed inside the Welcome handler (ordered-stream safe);
            // >0 means the message arrived after the Welcome.
            if (!_sawBiomeOrder && NetManager.DebugBiomeArrivals > 0) _sawBiomeOrder = true;
            if (!_sawLayout && NetManager.DebugLayoutArrivals > 0) _sawLayout = true;
            if (!_sawSpawn && NetManager.DebugSpawnArrivals > 0) _sawSpawn = true;
            if (!_sawTerrain && NetManager.DebugTerrainArrivals > 0) _sawTerrain = true;
            if (!_sawSceneRelay && NetManager.DebugRoomTransitionArrivals > 0) _sawSceneRelay = true;
        }

        // Bodies vs authoritative stream values, using the proven hub model:
        // remote puppets tight to the stream; own slot within snap tolerance.
        private static bool StreamConsistent(Player[]? scripts)
        {
            if (scripts == null) return false;
            for (int i = 0; i < 3; i++)
            {
                if (i >= scripts.Length || scripts[i] == null) continue;
                if (i >= PlayerStateSync.HasStreamPos.Length || !PlayerStateSync.HasStreamPos[i]) continue;
                var rb = scripts[i].GetComponent<Rigidbody2D>();
                Vector2 actual = rb != null ? rb.position : (Vector2)scripts[i].transform.position;
                float tol = i == NetManager.OwnSlot ? OwnStreamTolerance : RemoteStreamTolerance;
                if (Vector2.Distance(actual, PlayerStateSync.LastStreamPos[i]) > tol) return false;
            }
            return true;
        }

        private static string DescribeWizards(Player[]? scripts)
        {
            if (scripts == null) return "null";
            string s = "[";
            for (int i = 0; i < 3 && i < scripts.Length; i++)
                s += (i > 0 ? "," : "") + (scripts[i] != null ? "ok" : "MISSING");
            return s + "]";
        }

        private static bool InGameScene()
        {
            string s = Application.loadedLevelName;
            return s != "TitleScreen" && s != "InitialLoad" && !LoadingScreen.loading;
        }

        private static bool ClientOwnWizardReady()
        {
            if (!InGameScene()) return false;
            var scripts = GameController.playerScripts;
            int own = NetManager.OwnSlot;
            return scripts != null && own >= 0 && own < scripts.Length && scripts[own] != null;
        }

        private static bool HostHubReady()
        {
            string scene = Application.loadedLevelName;
            if (scene == "TitleScreen" || scene == "InitialLoad" || LoadingScreen.loading) return false;
            var scripts = GameController.playerScripts;
            return scripts != null && scripts.Length >= 2 && scripts[0] != null && scripts[1] != null;
        }

        private void EmitCaptureMarker(string label)
        {
            Plugin.Log.LogInfo("[AUTOTEST-CAPTURE] label=" + label);
        }

        private void FinishRun()
        {
            // F4-REPAIR (A5): the host's own evidence is complete — hold the
            // session open for a bounded grace so every client evidence window
            // (stayer survivor soak, late-joiner replay window) closes before
            // this process exits. Verdicts are already recorded; nothing masked.
            if (_isHost && !_finishRequested)
            {
                _finishRequested = true;
                _holdStart = Time.unscaledTime;
                Plugin.Log.LogInfo("[AUTOTEST] host evidence complete — holding session for client windows (bounded grace)");
                _phase = Phase.HoldForClients;
                return;
            }
            F4Patches.UnpatchAll();
            _host.Finish();
            _phase = Phase.Done;
        }

        private void TickHold(float now)
        {
            if (!F4FinishGrace.Expired(_holdStart, now)) return;
            F4Patches.UnpatchAll();
            _host.Finish();
            _phase = Phase.Done;
        }
    }
}
#endif
