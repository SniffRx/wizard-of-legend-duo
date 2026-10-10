#if DEBUG
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── handshake-mismatch: protocol-mismatch e2e oracle (DEBUG ONLY) ────────
    //
    // ROADMAP F4 step 1 (tests-first): a peer running a different
    // ProtocolVersion must receive a clean Reject(reason=version), see the
    // player-facing "update BOTH installs" notice, and land in a coherent
    // Idle state — never a hang, crash, or half-join. The recovery arc then
    // proves the state machine is reusable: an honest redial WELCOMES.
    //
    // Mechanism (new-files-only lane — zero product edits): the CLIENT role
    // patches its OWN NetManager.SendHello (DEBUG-only scenario-local Harmony,
    // F4HelloCorruptor) to claim a wrong protocol version. Everything else is
    // untouched production behavior on both ends:
    //   client → corrupt Hello over the real transport
    //   host   → real validation → SendTo(Reject reason=0) → disconnect+release
    //   client → real Reject handler → GameUI notice → NetManager.Disconnect()
    // The host observes the reject through F4RejectSpy (SendTo prefix); the
    // client observes the player-facing feedback through F4Notices
    // (BroadcastNoticeMessage postfix).
    //
    // Deliberate strictness: the Reject MUST be observed as an application
    // message on the rejected end. On UDP this exercises reliable-ordered
    // delivery racing the host's disconnect flush — if it ever proves lossy,
    // that is a REAL transport finding for the robustness suite, not something
    // to assert away.
    //
    // Checks (client / host):
    //   mismatch-rejected-notice : exact player-facing version-mismatch text
    //   rejected-clean-state     : State==Idle, no slot, NOT flagged unexpected
    //   recovered-joined         : post-corruptor-removal honest dial WELCOMES
    //   soak-stable              : recovered session holds
    //   reject-emitted-version   : host sent Reject(reason=0) exactly
    //   no-slot-leak             : host granted NO slot to the mismatched peer
    internal sealed class HandshakeMismatchProof : IAutoTestScenario
    {
        private enum Phase { Boot, MismatchDial, RejectedObserved, RecoverDial, RecoveredSoak, Done }

        private const float ConnectTimeoutSec = 90f;
        private const float ConnectRetrySec = 5f;
        private const float CleanSettleSec = 3f;
        private const float RecoverTimeoutSec = 120f; // client burns its own 90s mismatch window first
        private const float SoakSec = 10f;

        // Exact tail of the host's version-reject text (NetManager.Reject
        // handler) — the F4 "update BOTH machines" acceptance clause.
        private const string VersionMismatchNeedle = "mod version mismatch";

        private readonly IScenarioHost _host;
        private readonly bool _isHost;
        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;

        public string[] RequiredTags =>
            new[]
            {
                "F4.hs.setup-host",
                "F4.hs.setup-client",
                "F4.hs.reject-recorded",
                "F4.hs.no-slot-leak",
                "F4.hs.notice-captured",
                "F4.hs.clean-idle",
                "F4.hs.recovered-join",
                "F4.hs.soak-stable",
                // Negative-only fault path of the corruptor itself — declared
                // justified-residue (fires only when crafting/sending the
                // hostile hello throws).
                "F4.hs.corrupt-send-fault",
            };

        public string[] ResidueTags =>
            new[]
            {
                "F4.hs.corrupt-send-fault",
            };

        public HandshakeMismatchProof(IScenarioHost host)
        {
            _host = host;
            _isHost = host.IsHostRole;
            DebugMarkers.Ensure(_host.ScenarioName, _isHost ? "host" : "client");
            if (_isHost)
            {
                F4RejectSpy.Apply();
                CoverageProbe.Hit("F4.hs.setup-host");
            }
            else
            {
                F4Notices.Apply();
                F4HelloCorruptor.Apply();
                CoverageProbe.Hit("F4.hs.setup-client");
            }
        }

        public void Tick(float now)
        {
            switch (_phase)
            {
                case Phase.Boot: TickBoot(now); break;
                case Phase.MismatchDial: TickMismatchDial(now); break;
                case Phase.RejectedObserved: TickRejectedObserved(now); break;
                case Phase.RecoverDial: TickRecoverDial(now); break;
                case Phase.RecoveredSoak: TickSoak(now); break;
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
            Enter(Phase.MismatchDial, now);
            if (_isHost) Plugin.Log.LogInfo("[AUTOTEST] hosting — awaiting hostile hello");
        }

        // HOST and CLIENT share this phase with role-split logic below.
        private void TickMismatchDial(float now)
        {
            if (_isHost) { TickHostAwaitReject(now); return; }

            // CLIENT: keep dialing while corrupted; every attempt must bounce.
            if (NetManager.State == ConnectionState.Idle && now >= _nextRetry)
            {
                _nextRetry = now + ConnectRetrySec;
                NetManager.StartClient(Plugin.HostIP.Value);
            }

            if (NetManager.OwnSlot >= 1)
            {
                // A Welcome under an active corruptor means the hostile bytes
                // never left or the host validated them — either way the e2e
                // premise is broken and must FAIL loudly.
                _host.Fail("mismatch-not-granted",
                    $"corrupt hello was WELCOMED (slot {NetManager.OwnSlot}) — corruptor ineffective; {F4HelloCorruptor.SentCount} sent");
                FinishRun();
                return;
            }

            if (F4Notices.ContainsSub(VersionMismatchNeedle))
            {
                CoverageProbe.Hit("F4.hs.notice-captured");
                _host.Pass("mismatch-rejected-notice", F4Notices.Describe());
                Enter(Phase.RejectedObserved, now);
                return;
            }

            if (now - _phaseStart > ConnectTimeoutSec)
            {
                _host.Fail("mismatch-rejected-notice",
                    $"no version-mismatch notice within {ConnectTimeoutSec:F0}s " +
                    $"(state={NetManager.State}, hellos={F4HelloCorruptor.SentCount}, {F4Notices.Describe()})");
                FinishRun();
            }
        }

        private void TickHostAwaitReject(float now)
        {
            if (F4RejectSpy.SawReason(0))
            {
                CoverageProbe.Hit("F4.hs.reject-recorded");
                _host.Pass("reject-emitted-version",
                    $"Reject(reason=0 version) emitted, rejects total={F4RejectSpy.Count}");
                if (NetManager.PeerSlotCount == 0)
                {
                    CoverageProbe.Hit("F4.hs.no-slot-leak");
                    _host.Pass("no-slot-leak", "mismatched peer holds no slot");
                }
                else
                {
                    _host.Fail("no-slot-leak", $"{NetManager.PeerSlotCount} slot(s) live during/after mismatch");
                }
                Enter(Phase.RecoverDial, now);
                return;
            }
            if (now - _phaseStart > ConnectTimeoutSec + 15f)
            {
                _host.Fail("reject-emitted-version",
                    $"no Reject observed within window (peers={NetManager.PeerSlotCount}, state={NetManager.State})");
                FinishRun();
            }
        }

        private void TickRejectedObserved(float now)
        {
            // Terminal-state coherence after the clean reject: back to Idle,
            // slotless, and NOT flagged as an unexpected drop (a protocol
            // reject is an ANSWER, not a lost link). Bounded short settle so
            // the Disconnect() initiated by the handler has landed.
            bool idleAgain = NetManager.State == ConnectionState.Idle && NetManager.OwnSlot < 0;
            if (idleAgain)
            {
                if (!NetManager.DroppedUnexpectedly)
                {
                    CoverageProbe.Hit("F4.hs.clean-idle");
                    _host.Pass("rejected-clean-state", "Idle, slotless, no unexpected-drop flag");
                }
                else
                {
                    _host.Fail("rejected-clean-state", "reached Idle via DroppedUnexpectedly — reject misclassified as link death");
                }
                F4HelloCorruptor.Remove();
                Enter(Phase.RecoverDial, now);
                return;
            }
            if (now - _phaseStart > CleanSettleSec)
            {
                _host.Fail("rejected-clean-state",
                    $"state={NetManager.State} slot={NetManager.OwnSlot} after {CleanSettleSec:F0}s settle (expected Idle/-1)");
                FinishRun();
            }
        }

        private void TickRecoverDial(float now)
        {
            if (_isHost)
            {
                // Host: the freed registry must refill from the client's
                // honest redial — same listener, no restart.
                if (NetManager.PeerSlotCount >= 1)
                {
                    CoverageProbe.Hit("F4.hs.recovered-join");
                    _host.Pass("rejoin-welcomed", $"peer re-slotted ({NetManager.PeerSlotCount}/1)");
                    Enter(Phase.RecoveredSoak, now);
                    return;
                }
                if (now - _phaseStart > RecoverTimeoutSec)
                {
                    _host.Fail("rejoin-welcomed", $"no valid rejoin within {RecoverTimeoutSec:F0}s");
                    FinishRun();
                }
                return;
            }

            // Client: first dial after corruptor removal — retry loop like boot.
            if (NetManager.State == ConnectionState.Idle && now >= _nextRetry)
            {
                _nextRetry = now + ConnectRetrySec;
                NetManager.StartClient(Plugin.HostIP.Value);
            }
            if (NetManager.OwnSlot >= 1 && NetManager.IsConnected)
            {
                CoverageProbe.Hit("F4.hs.recovered-join");
                EmitCaptureMarker("recovered");
                _host.Pass("recovered-joined", $"honest redial welcomed into slot {NetManager.OwnSlot}");
                Enter(Phase.RecoveredSoak, now);
                return;
            }
            if (now - _phaseStart > RecoverTimeoutSec)
            {
                _host.Fail("recovered-joined",
                    $"no Welcome within {RecoverTimeoutSec:F0}s (state={NetManager.State}, notices: {F4Notices.Describe()})");
                FinishRun();
            }
        }

        private void TickSoak(float now)
        {
            bool stable = _isHost ? NetManager.PeerSlotCount >= 1 && NetManager.State != ConnectionState.Idle
                                  : NetManager.OwnSlot >= 1 && NetManager.IsConnected && !NetManager.DroppedUnexpectedly;
            if (!stable)
            {
                _host.Fail("soak-stable", $"session regressed during soak (state={NetManager.State}, peers={NetManager.PeerSlotCount})");
                FinishRun();
                return;
            }
            if (now - _phaseStart >= SoakSec)
            {
                CoverageProbe.Hit("F4.hs.soak-stable");
                _host.Pass("soak-stable", $"{SoakSec:F0}s stable after recovery");
                FinishRun();
            }
        }

        private void EmitCaptureMarker(string label)
        {
            Plugin.Log.LogInfo($"[AUTOTEST-CAPTURE] label={label}");
        }

        private void FinishRun()
        {
            if (!_isHost) F4HelloCorruptor.Remove();
            F4Patches.UnpatchAll();
            _host.Finish();
            _phase = Phase.Done;
        }
    }
}
#endif


