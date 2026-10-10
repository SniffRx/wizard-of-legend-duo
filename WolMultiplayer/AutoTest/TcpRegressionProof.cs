#if DEBUG
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── tcp-regression: TCP-path parity oracle (DEBUG ONLY) ──────────────────
    //
    // ROADMAP F4 step 1: udp-validate parity over Network/UseUDP=false. The
    // UDP transport is the validated default; TCP is the retained fallback —
    // this scenario keeps it honest with the SAME acceptance shape
    // (connect ≤90s incl. boot, RTT ≤250ms, 30s link-stable soak) plus a
    // deterministic transport gate so a mis-configured run fails loudly
    // instead of silently re-proving UDP.
    //
    // Harness note (downstream registration wave): run with
    //   Network/UseUDP=false on BOTH instances.
    // The gate below enforces exactly that and names the fix in its failure
    // detail when the config drifts.
    internal sealed class TcpRegressionProof : IAutoTestScenario
    {
        private enum Phase { Boot, AwaitConnect, Soak, Done }

        private const float ConnectTimeoutSec = 90f;
        private const float ConnectRetrySec = 5f;
        private const float SoakSec = 30f;
        private const float RttMaxMs = 250f; // loopback/LAN test — higher is a finding

        private readonly IScenarioHost _host;
        private readonly bool _isHost;
        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private bool _rttPassed;

        public string[] RequiredTags =>
            new[]
            {
                "F4.tcp.gate-passed",
                "F4.tcp.connected",
                "F4.tcp.rtt-checked",
                "F4.tcp.link-stable",
                // Negative branch only — justified-residue (fires when an RTT
                // sample exceeds the bound; a finding, not a healthy event).
                "F4.tcp.rtt-over-limit",
            };

        public string[] ResidueTags =>
            new[]
            {
                "F4.tcp.rtt-over-limit",
            };

        public TcpRegressionProof(IScenarioHost host)
        {
            _host = host;
            _isHost = host.IsHostRole;
            DebugMarkers.Ensure(_host.ScenarioName, _isHost ? "host" : "client");
        }

        public void Tick(float now)
        {
            switch (_phase)
            {
                case Phase.Boot: TickBoot(now); break;
                case Phase.AwaitConnect: TickAwaitConnect(now); break;
                case Phase.Soak: TickSoak(now); break;
            }
        }

        private void Enter(Phase p, float now)
        {
            _phase = p;
            _phaseStart = now;
        }

        private void TickBoot(float now)
        {
            Plugin.Log.LogInfo($"[AUTOTEST] scenario={_host.ScenarioName} role={(_isHost ? "host" : "client")} started");

            // DETERMINISTIC GATE (config-time): this family exists to exercise
            // TCP. A run with the wrong transport config is a harness/config
            // error and must FAIL with the fix named, never masquerade as
            // coverage.
            if (Plugin.UseUdp != null && Plugin.UseUdp.Value)
            {
                _host.Fail("transport-is-tcp",
                    "config Network/UseUDP=true — set UseUDP=false on BOTH instances for tcp-regression");
                FinishRun();
                return;
            }
            CoverageProbe.Hit("F4.tcp.gate-passed");
            _host.Pass("transport-is-tcp", "UseUDP=false confirmed pre-dial");

            if (NetManager.State == ConnectionState.Idle) F4Mesh.StartOurRole(_isHost);
            Enter(Phase.AwaitConnect, now);
        }

        private void TickAwaitConnect(float now)
        {
            // Post-start re-check once the transport actually exists:
            // UsingUdp is stamped by CreateTransport during StartHost/StartClient.
            if (NetManager.UsingUdp)
            {
                _host.Fail("transport-is-tcp", "transport came up as UDP — expected TCP for tcp-regression");
                FinishRun();
                return;
            }
            if (NetManager.IsConnected)
            {
                CoverageProbe.Hit("F4.tcp.connected");
                EmitCaptureMarker("tcp-connected");
                _host.Pass("connected", $"after {now - _phaseStart:F1}s (incl. boot), transport=TCP");
                Enter(Phase.Soak, now);
                return;
            }
            if (NetManager.State == ConnectionState.Idle && now >= _nextRetry)
            {
                _nextRetry = now + ConnectRetrySec;
                if (!_isHost) NetManager.StartClient(Plugin.HostIP.Value);
            }
            if (now - _phaseStart > ConnectTimeoutSec)
            {
                _host.Fail("connected", $"timeout after {ConnectTimeoutSec:F0}s, state={NetManager.State}");
                FinishRun();
            }
        }

        private void TickSoak(float now)
        {
            if (!NetManager.IsConnected || NetManager.DroppedUnexpectedly)
            {
                _host.Fail("link-stable", $"connection dropped {now - _phaseStart:F1}s into soak");
                FinishRun();
                return;
            }
            SampleRtt();
            if (now - _phaseStart >= SoakSec)
            {
                if (!_rttPassed)
                {
                    _host.Fail("rtt", "no pong resolved within soak window");
                }
                CoverageProbe.Hit("F4.tcp.link-stable");
                EmitCaptureMarker("tcp-soak-end");
                _host.Pass("link-stable", $"{SoakSec:F0}s TCP soak without drops");
                FinishRun();
            }
        }

        // Same RTT contract as udp-validate: one bounded sample, pass/fail,
        // and a hard FAIL at soak end if no pong ever resolved.
        private void SampleRtt()
        {
            if (_rttPassed || NetManager.LastRttMs < 0) return;
            int rtt = NetManager.LastRttMs;
            if (rtt <= RttMaxMs)
            {
                _rttPassed = true;
                CoverageProbe.Hit("F4.tcp.rtt-checked");
                _host.Pass("rtt", $"{rtt}ms (<= {RttMaxMs}) over TCP");
            }
            else
            {
                CoverageProbe.Hit("F4.tcp.rtt-over-limit");
                _host.Fail("rtt", $"{rtt}ms exceeds {RttMaxMs}ms over TCP");
                _rttPassed = true; // judged; do not spam repeats
            }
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
