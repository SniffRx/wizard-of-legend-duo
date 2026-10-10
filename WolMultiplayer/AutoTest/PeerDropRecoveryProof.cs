#if DEBUG
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── peer-drop-recovery: dead-peer survival + freed-slot reuse (DEBUG) ────
    //
    // ROADMAP F4 step 1 (tests-first): kill one client mid-session ⇒ the host
    // survives, keeps its world, returns to Hosting, and the freed slot is
    // REUSABLE by a fresh dial. The drop is as hostile as the medium allows
    // (F4HardDrop): TCP = linger0-close RST (no FIN/bye); UDP = silent stop,
    // so detection rides the production 5s application liveness watchdog.
    //
    // Checks:
    //   joined              : standard mesh join (both)
    //   established         : host wizard live in a real scene via the real
    //                         bootstrap (host); client observes passively
    //   drop-executed       : local transport killed, mechanism recorded
    //   peer-loss-detected  : host registry drains to 0 inside a window that
    //                         comfortably covers both detectors (RST instant;
    //                         watchdog 5s; LiteNetLib timeout 8s backstop)
    //   host-survived       : State==Hosting after loss — never wedged
    //   host-wizard-intact  : the world kept its body ("others play on")
    //   drop-noticed-client : TCP only — own RST surfaces through the
    //                         production unexpected-drop path (notice + title).
    //                         Declared residue: under UDP the dropping END is
    //                         silent BY PROTOCOL DESIGN; the host-side clauses
    //                         carry the detection proof there. Fires whenever
    //                         a TCP run executes, proving the path live.
    //   freed-slot-reused / slot-recovered-host : fresh dial WELCOMED into the
    //                         SAME slot the dead peer held (duo allocator is
    //                         deterministic: lowest free slot)
    //   soak-stable         : recovered session holds on both ends
    internal sealed class PeerDropRecoveryProof : IAutoTestScenario
    {
        private enum Phase { Boot, AwaitJoin, Establish, ClientArm, AwaitLoss, RejoinDial, RecoverySoak, Done }

        private const float ConnectTimeoutSec = 120f;
        private const float ConnectRetrySec = 5f;
        private const float SetupTimeoutSec = 90f;
        // Generous: covers both detectors (RST instant; app watchdog 5s;
        // LiteNetLib 8s backstop) plus establish skew between the roles.
        private const float LossTimeoutSec = 30f;
        private const float RejoinTimeoutSec = 60f;
        private const float SoakSec = 8f;
        // Quiet window AFTER the client's own puppet is live, so the drop
        // lands mid-session on a world that fully exists on BOTH ends (never
        // during the host's clean-load bootstrap window).
        private const float ArmSettleSec = 3f;

        public const string ConnectionLostNeedle = "Connection lost";

        private readonly IScenarioHost _host;
        private readonly bool _isHost;
        private readonly F4HostBootstrapper _bootstrap;

        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private bool _redialResetDone;
        private int _clientSlotAtJoin = -1;   // client view of its first slot
        private int _hostSeenSlot = -1;       // host view of the peer's first slot
        private string _dropMechanism = "";

        public string[] RequiredTags =>
            new[]
            {
                "F4.drop.setup-host",
                "F4.drop.setup-client",
                "F4.drop.joined",
                "F4.drop.executed",
                "F4.drop.loss-detected",
                "F4.drop.host-survived",
                "F4.drop.slot-reused",
                "F4.drop.soak-stable",
                // TCP-only clause (self-RST → own unexpected-drop → notice +
                // title). Under UDP the dropped endpoint is silent by design;
                // justified-residue. Fires on every TCP execution.
                "F4.drop.client-noticed",
                // Negative-only diagnostic for a despawn regression —
                // justified-residue, not part of the healthy-run floor.
                "F4.drop.wizard-missing-guard",
            };

        public string[] ResidueTags =>
            new[]
            {
                "F4.drop.client-noticed",
                "F4.drop.wizard-missing-guard",
            };

        public PeerDropRecoveryProof(IScenarioHost host)
        {
            _host = host;
            _isHost = host.IsHostRole;
            _bootstrap = new F4HostBootstrapper(host, "established");
            DebugMarkers.Ensure(_host.ScenarioName, _isHost ? "host" : "client");
            if (!_isHost) F4Notices.Apply();
            CoverageProbe.Hit(_isHost ? "F4.drop.setup-host" : "F4.drop.setup-client");
        }

        public void Tick(float now)
        {
            switch (_phase)
            {
                case Phase.Boot: TickBoot(now); break;
                case Phase.AwaitJoin: TickAwaitJoin(now); break;
                case Phase.Establish: TickEstablish(now); break;
                case Phase.ClientArm: TickClientArm(now); break;
                case Phase.AwaitLoss: TickAwaitLoss(now); break;
                case Phase.RejoinDial: TickRejoinDial(now); break;
                case Phase.RecoverySoak: TickSoak(now); break;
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
                CoverageProbe.Hit("F4.drop.joined");
                _host.Pass("joined", _isHost
                    ? $"peer slotted ({NetManager.PeerSlotCount}/1)"
                    : $"slot {NetManager.OwnSlot}");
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
                bool wizardLive = HostWizardAlive();
                if (wizardLive)
                {
                    _hostSeenSlot = FirstHeldSlot();
                    _host.Pass("established", $"host wizard live in {Application.loadedLevelName}, peer holds slot {_hostSeenSlot}");
                    Enter(Phase.AwaitLoss, now);
                }
                else if (st == F4HostBootstrapper.Status.Failed ||
                         now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
                {
                    _host.Fail("established", $"host bootstrap incomplete: scene={Application.loadedLevelName} status={st}");
                    FinishRun();
                }
                return;
            }

            // CLIENT: gate the drop on the host world being LIVE on this end
            // (own puppet materialized from the authoritative stream in a real
            // scene) plus an armed settle. Dropping earlier would kill the
            // link during the host's bootstrap window instead of mid-session.
            if (ClientOwnWizardReady() && now - _phaseStart >= ArmSettleSec)
            {
                _host.Pass("established", $"own wizard live in {Application.loadedLevelName} (slot {NetManager.OwnSlot})");
                Enter(Phase.ClientArm, now);
                return;
            }
            if (now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
            {
                var scripts = GameController.playerScripts;
                _host.Fail("established",
                    $"client never observed a live world: scene={Application.loadedLevelName}" +
                    $", scripts={(scripts == null ? "null" : scripts.Length.ToString())}" +
                    $", slot={NetManager.OwnSlot}");
                FinishRun();
            }
        }

        private void TickClientArm(float now)
        {
            _dropMechanism = F4HardDrop.Execute();
            CoverageProbe.Hit("F4.drop.executed");
            EmitCaptureMarker("post-drop");
            _host.Pass("drop-executed", $"mechanism={_dropMechanism}");
            Enter(Phase.AwaitLoss, now);
        }

        // Both roles observe the same physical loss from their side.
        private void TickAwaitLoss(float now)
        {
            if (_isHost)
            {
                if (NetManager.PeerSlotCount == 0)
                {
                    CoverageProbe.Hit("F4.drop.loss-detected");
                    EmitCaptureMarker("post-drop-host");
                    _host.Pass("peer-loss-detected", $"registry drained after {now - _phaseStart:F1}s");

                    if (NetManager.State == ConnectionState.Hosting)
                    {
                        CoverageProbe.Hit("F4.drop.host-survived");
                        _host.Pass("host-survived", $"State==Hosting (session alive, solo play continues)");
                    }
                    else
                    {
                        _host.Fail("host-survived", $"State={NetManager.State} after peer loss (expected Hosting)");
                    }
                    if (HostWizardAlive())
                        _host.Pass("host-wizard-intact", "world retained its wizard across the drop");
                    else
                    {
                        CoverageProbe.Hit("F4.drop.wizard-missing-guard");
                        _host.Fail("host-wizard-intact", "host wizard vanished with the peer — despawn-on-disconnect regression");
                    }
                    Enter(Phase.RejoinDial, now);
                    return;
                }
                if (now - _phaseStart > LossTimeoutSec)
                {
                    _host.Fail("peer-loss-detected",
                        $"still {NetManager.PeerSlotCount} peer(s) after {LossTimeoutSec:F0}s — watchdog/RST never fired");
                    FinishRun();
                }
                return;
            }

            // CLIENT: TCP self-RST routes through the production unexpected-
            // drop path (flag consumed by the pump → notice → title). Under
            // UDP this end is silent by protocol design; bounded wait, then
            // proceed to prove the recovery half regardless. The success gate
            // is the FULL production signature — notice AND title landing —
            // so a half-notice race cannot silently skip the clause.
            bool noticed = F4Notices.ContainsSub(ConnectionLostNeedle);
            bool landedTitle = Application.loadedLevelName == "TitleScreen";
            if (noticed && landedTitle)
            {
                CoverageProbe.Hit("F4.drop.client-noticed");
                _host.Pass("drop-noticed-client", $"{F4Notices.Describe()}; scene={Application.loadedLevelName}");
                Enter(Phase.RejoinDial, now);
                return;
            }
            if (now - _phaseStart > LossTimeoutSec)
            {
                Plugin.Log.LogWarning($"[AUTOTEST] client-side drop notice absent within {LossTimeoutSec:F0}s " +
                                     $"(mechanism={_dropMechanism}) — proceeding to rejoin; host clauses carry detection");
                Enter(Phase.RejoinDial, now);
            }
        }

        private void TickRejoinDial(float now)
        {
            if (_isHost)
            {
                if (NetManager.IsSlotConnected(_hostSeenSlot))
                {
                    _host.Pass("slot-recovered-host", $"slot {_hostSeenSlot} live again (freed-slot reuse)");
                    EmitCaptureMarker("rejoined-host");
                    Enter(Phase.RecoverySoak, now);
                    return;
                }
                if (now - _phaseStart > RejoinTimeoutSec)
                {
                    _host.Fail("slot-recovered-host",
                        $"slot {_hostSeenSlot} never refilled within {RejoinTimeoutSec:F0}s (peers={NetManager.PeerSlotCount})");
                    FinishRun();
                }
                return;
            }

            // CLIENT: fresh honest dial — the exact primitive any reconnect
            // UI would call. The allocator must hand back OUR OLD SLOT (it is
            // the lowest free slot in a duo mesh after release).
            // Defensive first: a SILENT drop (UDP self-stop) leaves State at
            // its last value locally — nothing fired to tear down. Reset to a
            // dialable Idle exactly once on phase entry (idempotent when the
            // TCP path already landed us in Idle).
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
                bool same = _clientSlotAtJoin < 0 || NetManager.OwnSlot == _clientSlotAtJoin;
                if (same)
                {
                    CoverageProbe.Hit("F4.drop.slot-reused");
                    EmitCaptureMarker("rejoined");
                    _host.Pass("freed-slot-reused", $"rejoined into slot {NetManager.OwnSlot} (held {_clientSlotAtJoin} before the drop)");
                }
                else
                {
                    _host.Fail("freed-slot-reused", $"rejoined into slot {NetManager.OwnSlot} but previously held {_clientSlotAtJoin}");
                }
                Enter(Phase.RecoverySoak, now);
                return;
            }
            if (now - _phaseStart > RejoinTimeoutSec)
            {
                _host.Fail("freed-slot-reused",
                    $"no Welcome within {RejoinTimeoutSec:F0}s (state={NetManager.State}; notices: {F4Notices.Describe()})");
                FinishRun();
            }
        }

        private void TickSoak(float now)
        {
            bool stable = _isHost
                ? NetManager.PeerSlotCount >= 1 && NetManager.State != ConnectionState.Idle
                : NetManager.OwnSlot >= 1 && NetManager.IsConnected && !NetManager.DroppedUnexpectedly;
            if (!stable)
            {
                _host.Fail("soak-stable", $"regressed during recovery soak (state={NetManager.State}, peers={NetManager.PeerSlotCount})");
                FinishRun();
                return;
            }
            if (now - _phaseStart >= SoakSec)
            {
                CoverageProbe.Hit("F4.drop.soak-stable");
                _host.Pass("soak-stable", $"{SoakSec:F0}s stable post-recovery");
                FinishRun();
            }
        }

        private static bool HostWizardAlive()
        {
            var scripts = GameController.playerScripts;
            return scripts != null && scripts.Length > 0 && scripts[0] != null
                   && Application.loadedLevelName != "TitleScreen"
                   && Application.loadedLevelName != "InitialLoad";
        }

        // CLIENT-side liveness of the world: own puppet from the stream, in a
        // real scene, loading finished.
        private static bool ClientOwnWizardReady()
        {
            string scene = Application.loadedLevelName;
            if (scene == "TitleScreen" || scene == "InitialLoad" || LoadingScreen.loading) return false;
            var scripts = GameController.playerScripts;
            int own = NetManager.OwnSlot;
            return scripts != null && own >= 0 && own < scripts.Length && scripts[own] != null;
        }

        private static int FirstHeldSlot()
        {
            for (int s = 1; s < NetManager.MaxSlots; s++)
                if (NetManager.IsSlotConnected(s)) return s;
            return -1;
        }

        private void EmitCaptureMarker(string label)
        {
            Plugin.Log.LogInfo($"[AUTOTEST-CAPTURE] label={label}");
        }

        private void FinishRun()
        {
            F4Patches.UnpatchAll();
            _host.Finish();
            _phase = Phase.Done;
        }
    }
}
#endif
