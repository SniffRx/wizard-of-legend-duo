#if DEBUG
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── reconnect-suite: drop → redial → WELCOMED+WIZARD+STREAM (DEBUG) ──────
    //
    // ROADMAP F4 step 2 (tests-first): after a drop, the dropped CLIENT must
    // be able to re-dial the last host (the primitive a future "Reconnect"
    // title-menu entry calls — NetManager.StartClient(last IP)) and land back
    // in the game as a FULL participant. The roadmap's critical clause is
    // asserted verbatim:
    //
    //   "The reconnect scenario must ASSERT the rejoined peer receives a
    //    wizard whose PlayerState streams gameplay data (not merely
    //    Welcome+slot)."
    //
    // TESTS-FIRST STATUS (deliberate, do not weaken): the Welcome/slot and
    // stream-presence clauses are satisfiable against today's code, but the
    // scene-follow + wizard-materialization clauses define the F4 step-2
    // implementation bar (the P2JoinPatch join window closed at p2Joined; a
    // freed-slot rejoin needs its spawn/scene path fired OUTSIDE that window).
    // Until that lands these clauses FAIL with full diagnostics naming exactly
    // what is missing on which side — that RED is the specification.
    //
    // Checks:
    //   established                 : duo hub live via the REAL bootstrap paths
    //   drop-executed               : hostile local transport kill
    //   peer-loss-detected/host-*   : host survives, retains world, re-Hosts
    //   rejoined-slotted/slot-restored : fresh dial welcomed into the SAME slot
    //   scene-follows-host          : client leaves TitleScreen for the game
    //   rejoined-wizard-materialized: playerScripts[ownSlot] exists again
    //   stream-data-flowing         : PlayerStateSync DEBUG stream oracle shows
    //                                 THIS slot's authoritative frames arriving
    //   host-serving-rejoined-peer  : host registry holds the returned slot
    internal sealed class ReconnectSuiteProof : IAutoTestScenario
    {
        private enum Phase { Boot, AwaitJoin, Establish, Arm, AwaitLoss, Redial, AwaitWizardStream, FinalSoak,
                             HoldForClients, Done }

        private const float ConnectTimeoutSec = 120f;
        private const float ConnectRetrySec = 5f;
        private const float SetupTimeoutSec = 90f;
        // Generous: the host parks here while the client finishes its own
        // establish + arm settle before executing the drop (scene loads and
        // puppet throttles on slow machines must never spuriously fail it).
        private const float LossTimeoutSec = 45f;
        private const float ArmSettleSec = 3f;
        private const float RedialTimeoutSec = 60f;

        // Generous: covers title→level load, puppet spawn throttles (1s per
        // slot), and stream catch-up on slow machines.
        private const float WizardStreamWindowSec = 45f;
        private const float SoakSec = 8f;

        public const string ConnectionLostNeedle = "Connection lost";

        private readonly IScenarioHost _host;
        private readonly bool _isHost;
        private readonly F4HostBootstrapper _bootstrap;

        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private bool _redialResetDone;
        private int _clientSlotAtJoin = -1;
        private int _hostSeenSlot = -1;
        // F4-REPAIR (A5): bounded host hold so client evidence windows close
        // before this process's quit rug-pulls the link under them.
        private float _holdStart;
        private bool _finishRequested;

        public string[] RequiredTags =>
            new[]
            {
                "F4.rec.setup-host",
                "F4.rec.setup-client",
                "F4.rec.joined",
                "F4.rec.drop-executed",
                "F4.rec.peer-loss-detected",
                "F4.rec.host-session-alive",
                "F4.rec.rejoined-slotted",
                "F4.rec.stream-data-flowing",
                "F4.rec.host-serving-rejoined-peer",
                // UDP-silent-end clause — justified-residue (fires only when
                // the dropping endpoint itself observes the production
                // unexpected-drop signature; TCP self-RST).
                "F4.rec.drop-landed-title",
                // Implementation-bar clauses (tests-first RED until F4 step-2
                // lands). Declared justified-residue so the harness reports
                // them as enumerated pending work instead of masking the rest
                // of the floor; they flip to plain REQUIRED-fired the wave the
                // reconnect implementation lands. Never weakened to pass.
                "F4.rec.scene-follows-host",
                "F4.rec.wizard-materialized",
                // Negative-only diagnostic for a despawn regression —
                // justified-residue.
                "F4.rec.wizard-missing-guard",
            };

        public string[] ResidueTags =>
            new[]
            {
                "F4.rec.drop-landed-title",
                "F4.rec.scene-follows-host",
                "F4.rec.wizard-materialized",
                "F4.rec.wizard-missing-guard",
            };

        public ReconnectSuiteProof(IScenarioHost host)
        {
            _host = host;
            _isHost = host.IsHostRole;
            _bootstrap = new F4HostBootstrapper(host, "established");
            DebugMarkers.Ensure(_host.ScenarioName, _isHost ? "host" : "client");
            if (!_isHost) F4Notices.Apply();
            CoverageProbe.Hit(_isHost ? "F4.rec.setup-host" : "F4.rec.setup-client");
        }

        public void Tick(float now)
        {
            switch (_phase)
            {
                case Phase.Boot: TickBoot(now); break;
                case Phase.AwaitJoin: TickAwaitJoin(now); break;
                case Phase.Establish: TickEstablish(now); break;
                case Phase.Arm: TickArm(now); break;
                case Phase.AwaitLoss: TickAwaitLoss(now); break;
                case Phase.Redial: TickRedial(now); break;
                case Phase.AwaitWizardStream: TickWizardStream(now); break;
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
                               $"(transport={(Plugin.UseUdp != null && Plugin.UseUdp.Value ? "UDP" : "TCP")})");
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
            if (F4Mesh.Joined(_isHost, 1))
            {
                CoverageProbe.Hit("F4.rec.joined");
                _host.Pass("joined", _isHost ? $"peer slotted ({NetManager.PeerSlotCount}/1)" : $"slot {NetManager.OwnSlot}");
                if (!_isHost) _clientSlotAtJoin = NetManager.OwnSlot;
                Enter(Phase.Establish, now);
                return;
            }
            if (now - _phaseStart > ConnectTimeoutSec)
            {
                _host.Fail("joined", $"no session within {ConnectTimeoutSec:F0}s (state={NetManager.State})");
                FinishRun();
            }
        }

        private void TickEstablish(float now)
        {
            if (_isHost)
            {
                var st = _bootstrap.Pump(now);
                bool bothWizards = HostDuoReady();
                if (bothWizards)
                {
                    _hostSeenSlot = FirstHeldSlot();
                    _host.Pass("established", $"duo hub live in {Application.loadedLevelName} (peer slot {_hostSeenSlot})");
                    Enter(Phase.Arm, now);
                }
                else if (st == F4HostBootstrapper.Status.Failed ||
                         now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
                {
                    _host.Fail("established", $"bootstrap incomplete: scene={Application.loadedLevelName} status={st}");
                    FinishRun();
                }
                return;
            }

            // CLIENT: established once its own puppet materialized from the
            // authoritative stream in a real scene (same gate shape the proven
            // gameplay scenarios use), then a quiet arm settle.
            if (ClientOwnWizardReady())
            {
                _host.Pass("established", $"own wizard live in {Application.loadedLevelName} (slot {NetManager.OwnSlot})");
                Enter(Phase.Arm, now);
                return;
            }
            if (now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
            {
                _host.Fail("established", DescribeClientSetup());
                FinishRun();
            }
        }

        private void TickArm(float now)
        {
            if (!_isHost)
            {
                if (now - _phaseStart < ArmSettleSec) return;
                string mechanism = F4HardDrop.Execute();
                CoverageProbe.Hit("F4.rec.drop-executed");
                EmitCaptureMarker("pre-drop");
                _host.Pass("drop-executed", $"mechanism={mechanism}");
            }
            Enter(Phase.AwaitLoss, now);
        }

        private void TickAwaitLoss(float now)
        {
            if (_isHost)
            {
                if (NetManager.PeerSlotCount == 0)
                {
                    CoverageProbe.Hit("F4.rec.peer-loss-detected");
                    EmitCaptureMarker("post-drop-host");
                    _host.Pass("peer-loss-detected", $"registry drained after {now - _phaseStart:F1}s");

                    if (NetManager.State == ConnectionState.Hosting)
                    {
                        CoverageProbe.Hit("F4.rec.host-session-alive");
                        _host.Pass("host-session-alive", "State==Hosting — session open for re-join");
                    }
                    else
                    {
                        _host.Fail("host-session-alive", $"State={NetManager.State} (expected Hosting)");
                    }
                    if (HostSlotZeroAlive())
                        _host.Pass("host-world-intact", "host wizard retained across the drop");
                    else
                    {
                        CoverageProbe.Hit("F4.rec.wizard-missing-guard");
                        _host.Fail("host-world-intact", "host wizard vanished with the peer");
                    }
                    Enter(Phase.Redial, now);
                    return;
                }
                if (now - _phaseStart > LossTimeoutSec)
                {
                    _host.Fail("peer-loss-detected", $"still {NetManager.PeerSlotCount} peer(s) after {LossTimeoutSec:F0}s");
                    FinishRun();
                }
                return;
            }

            // CLIENT (TCP-meaningful): production unexpected-drop signature.
            bool noticed = F4Notices.ContainsSub(ConnectionLostNeedle);
            bool landedTitle = Application.loadedLevelName == "TitleScreen";
            if (noticed && landedTitle)
            {
                CoverageProbe.Hit("F4.rec.drop-landed-title");
                EmitCaptureMarker("dropped-title");
                _host.Pass("drop-landed-title", $"{F4Notices.Describe()}; back on {Application.loadedLevelName}");
                Enter(Phase.Redial, now);
                return;
            }
            if (now - _phaseStart > LossTimeoutSec)
            {
                Plugin.Log.LogWarning("[AUTOTEST] client drop signature absent within window (UDP silent end) — proceeding to redial");
                Enter(Phase.Redial, now);
            }
        }

        private void TickRedial(float now)
        {
            if (_isHost)
            {
                if (_hostSeenSlot > 0 && NetManager.IsSlotConnected(_hostSeenSlot))
                {
                    CoverageProbe.Hit("F4.rec.host-serving-rejoined-peer");
                    _host.Pass("rejoin-serving", $"slot {_hostSeenSlot} registered again");
                    Enter(Phase.AwaitWizardStream, now);
                    return;
                }
                if (now - _phaseStart > RedialTimeoutSec)
                {
                    _host.Fail("rejoin-serving", $"slot {_hostSeenSlot} never refilled within {RedialTimeoutSec:F0}s");
                    FinishRun();
                }
                return;
            }

            // CLIENT: re-dial the last host — the exact call a Reconnect menu
            // entry performs (last IP from config; no product state touched).
            // Defensive: a SILENT drop (UDP self-stop) leaves State at its
            // last local value; force a dialable Idle exactly once on entry
            // (idempotent when the TCP path already reached Idle via the
            // production drop handler).
            if (!_redialResetDone)
            {
                _redialResetDone = true;
                if (NetManager.State != ConnectionState.Idle)
                {
                    NetManager.Disconnect();
                    Plugin.Log.LogInfo("[AUTOTEST] stale session state reset before redial");
                }
            }
            if (NetManager.State == ConnectionState.Idle && now >= _nextRetry)
            {
                _nextRetry = now + ConnectRetrySec;
                NetManager.StartClient(Plugin.HostIP.Value);
            }
            if (NetManager.OwnSlot >= 1 && NetManager.IsConnected)
            {
                CoverageProbe.Hit("F4.rec.rejoined-slotted");
                bool restored = _clientSlotAtJoin < 0 || NetManager.OwnSlot == _clientSlotAtJoin;
                if (!restored)
                {
                    // Duo allocator is deterministic (lowest free slot); drift
                    // means the registry did not actually free our slot.
                    _host.Fail("rejoined-slotted",
                        $"Welcome slot {NetManager.OwnSlot} but held {_clientSlotAtJoin} pre-drop — slot not reused");
                    FinishRun();
                    return;
                }
                _host.Pass("rejoined-slotted",
                    $"Welcome slot {NetManager.OwnSlot} (held {_clientSlotAtJoin} pre-drop) — freed slot restored");
                ArmFreshStreamOracle();
                Enter(Phase.AwaitWizardStream, now);
                return;
            }
            if (now - _phaseStart > RedialTimeoutSec)
            {
                _host.Fail("rejoined-slotted",
                    $"no Welcome within {RedialTimeoutSec:F0}s (state={NetManager.State}; notices: {F4Notices.Describe()})");
                FinishRun();
            }
        }

        // THE BAR (roadmap critical clause): not merely Welcome+slot — a
        // wizard in the GAME, fed by the live PlayerState stream.
        private void TickWizardStream(float now)
        {
            if (_isHost)
            {
                // Host side of the bar: keep serving the rejoined slot's
                // authoritative frames (pump does this unconditionally while
                // players exist); assert our half stays coherent.
                if (NetManager.IsSlotConnected(Mathf.Max(1, _hostSeenSlot)) || NetManager.PeerSlotCount >= 1)
                {
                    FinishRun(); // host evidence complete once serving confirmed above
                    return;
                }
                _host.Fail("rejoin-serving", "peer registry emptied during wizard-stream window");
                FinishRun();
                return;
            }

            // CLIENT: three clauses, each with its own diagnosis.
            bool sceneOk = InGameScene();
            var scripts = GameController.playerScripts;
            int own = Mathf.Max(0, NetManager.OwnSlot);
            bool wizardOk = scripts != null && own < scripts.Length && scripts[own] != null;
            bool streamOk = own < PlayerStateSync.HasStreamPos.Length && PlayerStateSync.HasStreamPos[own];

            if (sceneOk && wizardOk && streamOk)
            {
                CoverageProbe.Hit("F4.rec.scene-follows-host");
                CoverageProbe.Hit("F4.rec.wizard-materialized");
                CoverageProbe.Hit("F4.rec.stream-data-flowing");
                EmitCaptureMarker("rejoined-wizard");
                _host.Pass("reconnected-full-participant",
                    $"scene={Application.loadedLevelName}, wizard[{own}] live, stream flowing (pos={PlayerStateSync.LastStreamPos[own]})");
                Enter(Phase.FinalSoak, now);
                return;
            }

            if (sceneOk) CoverageProbe.Hit("F4.rec.scene-follows-host");
            if (wizardOk) CoverageProbe.Hit("F4.rec.wizard-materialized");
            if (streamOk) CoverageProbe.Hit("F4.rec.stream-data-flowing");

            if (now - _phaseStart > WizardStreamWindowSec)
            {
                // Full-spectrum diagnosis: names every unmet clause with the
                // observed values so the implementing wave can pinpoint the
                // failing hop from logs alone.
                _host.Fail("reconnected-full-participant",
                    "reconnect incomplete after " + WizardStreamWindowSec.ToString("F0") + "s -> "
                    + "scene=" + Application.loadedLevelName + (sceneOk ? "(ok)" : "(STILL-MENU: no relayed load for rejoined peer)")
                    + ", wizard[" + own + "]=" + (wizardOk ? "ok" : "MISSING")
                    + ", stream[" + own + "]=" + (streamOk ? "flowing" : "NO-FRAMES")
                    + ", scripts=" + (scripts == null ? "null" : scripts.Length.ToString())
                    + ", slot=" + NetManager.OwnSlot);
                FinishRun();
            }
        }

        private void TickSoak(float now)
        {
            bool stable = !_isHost
                ? NetManager.OwnSlot >= 1 && NetManager.IsConnected && !NetManager.DroppedUnexpectedly
                : NetManager.PeerSlotCount >= 1 && NetManager.State != ConnectionState.Idle;
            if (!stable)
            {
                _host.Fail("soak-stable", "regressed during final soak");
                FinishRun();
                return;
            }
            if (now - _phaseStart >= SoakSec)
            {
                CoverageProbe.Hit("F4.rec.soak-stable");
                _host.Pass("soak-stable", SoakSec.ToString("F0") + "s stable as a fully reconnected participant");
                FinishRun();
            }
        }

        // ── observation helpers ──────────────────────────────────────────────

        // FRESH-EVIDENCE RULE: PlayerStateSync.HasStreamPos persists across the
        // drop within THIS process (first-life frames set it), so a naive read
        // would pass on stale evidence. At Welcome we zero the DEBUG oracle —
        // its documented purpose is exactly this scenario stream-consistency
        // read (PlayerStateSync.cs) — and demand it re-arm from POST-rejoin
        // frames only.
        private static void ArmFreshStreamOracle()
        {
            for (int i = 0; i < PlayerStateSync.HasStreamPos.Length; i++)
                PlayerStateSync.HasStreamPos[i] = false;
            Plugin.Log.LogInfo("[AUTOTEST] stream oracle re-armed: awaiting POST-rejoin frames");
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

        private static bool HostDuoReady()
        {
            if (!InGameScene()) return false;
            var scripts = GameController.playerScripts;
            return scripts != null && scripts.Length >= 2 && scripts[0] != null && scripts[1] != null;
        }

        private static bool HostSlotZeroAlive()
        {
            var scripts = GameController.playerScripts;
            return scripts != null && scripts.Length > 0 && scripts[0] != null && InGameScene();
        }

        private static int FirstHeldSlot()
        {
            for (int s = 1; s < NetManager.MaxSlots; s++)
                if (NetManager.IsSlotConnected(s)) return s;
            return -1;
        }

        private static string DescribeClientSetup()
        {
            var scripts = GameController.playerScripts;
            return "client wizard missing after timeout: scene=" + Application.loadedLevelName
                   + ", scripts=" + (scripts == null ? "null" : scripts.Length.ToString())
                   + ", slot=" + NetManager.OwnSlot;
        }

        private void EmitCaptureMarker(string label)
        {
            Plugin.Log.LogInfo("[AUTOTEST-CAPTURE] label=" + label);
        }

        // F4-REPAIR (A5): the host's own evidence is complete — hold the session
        // open for a bounded grace so every client evidence window closes before
        // this process exits. Verdicts are already recorded; nothing is masked.
        private void TickHold(float now)
        {
            if (!F4FinishGrace.Expired(_holdStart, now)) return;
            F4Patches.UnpatchAll();
            _host.Finish();
            _phase = Phase.Done;
        }

        private void FinishRun()
        {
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
    }
}
#endif
