#if DEBUG
using System.Collections.Generic;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── Agentic test driver (DEBUG BUILDS ONLY) ──────────────────────────────
    //
    // Lets the coding agent run two-instance tests WITHOUT a human at the keys.
    // A Release build contains none of this code (#if DEBUG); in Debug builds it
    // is INERT unless [AutoTest]Scenario is set in dev.wol.multiplayer.cfg — so
    // normal play is unaffected.
    //
    // Model: BOTH instances launch with the same scenario name and complementary
    // Role values (host/client, set per-instance by run-autotest.ps1). The runner
    // drives our own seams directly (NetManager.StartHost/StartClient — no menu
    // navigation, no synthetic input), asserts observable state each frame, emits
    // grep-able verdict lines, quits the game, and lets the PowerShell harness
    // collect the results from both BepInEx logs.
    //
    // Log contract (the harness parses exactly these):
    //   [AUTOTEST] PASS <check> <detail>
    //   [AUTOTEST] FAIL <check> <detail>
    //   [AUTOTEST-RESULT] scenario=<s> role=<r> passed=<n> failed=<m>
    internal sealed class AutoTestRunner : IScenarioHost
    {
        private enum Phase { Boot, AwaitConnect, Soak, Done, Quitting }

        private readonly string _scenario;
        private readonly bool _isHostRole;
        // Pluggable gameplay-tier scenarios (coop-move-smoke and successors).
        // Legacy mesh scenarios stay on the phase machine below.
        private readonly IAutoTestScenario? _scenarioImpl;
        private Phase _phase = Phase.Boot;

        private float _phaseStart;
        private float _nextConnectAttempt;
        private float _quitAt = -1f;
        private float _rttSampledAt = -1f;
        private bool _rttPassed;

        private readonly List<string> _passes = new List<string>();
        private readonly List<string> _fails = new List<string>();

        // Timeouts are generous: two game boots + Steam startup + scene loads all
        // sit inside the connect window on slow machines.
        private const float ConnectTimeoutSec = 90f;
        private const float ConnectRetrySec = 5f;
        private const float SoakSec = 30f;
        private const float RttMaxMs = 250f; // loopback/LAN test — anything higher is a finding

        public AutoTestRunner(string scenario, string role)
        {
            _scenario = scenario;
            _isHostRole = role == "host";
            CoverageProbe.Role = _isHostRole ? "host" : "client";
            switch (scenario)
            {
                case "local-duo-input":
                    _scenarioImpl = new LocalDuoInputProof(this);
                    break;
                case "network-duo-input":
                    _scenarioImpl = new NetworkDuoInputProof(this);
                    break;
                case "session-contract":
                case "shop-contract":
                    _scenarioImpl = new SessionContractProof(this);
                    break;
                case "relic-contract":
                    _scenarioImpl = new RelicContractProof(this);
                    break;
                case "economy-motion":
                    _scenarioImpl = new EconomyMotionProof(this);
                    break;
                case "field-tab":
                case "field-warp":
                case "field-warp-area":
                case "field-rebase":
                case "field-portal":
                    _scenarioImpl = new FieldRegressionProof(this);
                    break;
                case "field-combat":
                    _scenarioImpl = new FieldCombatProof(this);
                    break;
                case "field-boss":
                    _scenarioImpl = new FieldBossProof(this);
                    break;
                case "field-boss-battle":
                case "field-boss-reward":
                case "field-boss-reconnect":
                case "field-boss-duel":
                case "field-boss-pickup":
                    _scenarioImpl = new FieldBossBattleProof(this);
                    break;
                case "combat-latency":
                    _scenarioImpl = new CombatLatencyProof(this);
                    break;
                case "dash-hazard":
                case "dash-native-control":
                case "dash-floor-control":
                case "dash-floor-hazard":
                    _scenarioImpl = new DashHazardProof(this);
                    break;
                case "duo-ui-preview":
                case "duo-ui-online":
                case "duo-ui-join":
                case "duo-ui-host":
                case "duo-ui-navigation":
                case "duo-ui-session":
                case "duo-ui-online-controls":
                    _scenarioImpl = new DuoUiProof(this);
                    break;
                case "coop-move-smoke":
                case "duo-lobby-flow":
                    _scenarioImpl = new CoopMoveSmoke(this);
                    break;
                case "coop-hub-3":
                    // Expected CLIENT count is parsed from the scenario name so
                    // the acceptance can never drift from the harness's
                    // -Instances count.
                    _scenarioImpl = new CoopHubProof(this, 2);
                    break;
                case "coop-hub-4":
                    _scenarioImpl = new CoopHubProof(this, 3);
                    break;
                case "coop-loot-pickup":
                    _scenarioImpl = new CoopLootPickup(this);
                    break;
                case "versus-3p":
                case "versus-4p":
                    // F3: N>=3 versus proof (warmup-deadlock fix under fire).
                    // One N-parameterized choreography; the name's trailing
                    // digit sets expected CLIENT count (3p=2, 4p=3).
                    _scenarioImpl = new Versus3PProof(this,
                        scenario == "versus-4p" ? 3 : 2);
                    break;
                case "versus-rounds-3p":
                    // F3 multi-round: two full rounds (kill -> MatchOver ->
                    // ResetStage -> revival -> next bell) with win-count
                    // advancement asserted on the host.
                    _scenarioImpl = new Versus3PProof(this, 2, 2);
                    break;
                case "versus-2p":
                    // Duo smoke: proves every F3 patch is duo-neutral.
                    _scenarioImpl = new Versus3PProof(this, 1, 1);
                    break;
                case "coop-store-3p":
                    _scenarioImpl = new CoopStoreRelayProof(this);
                    break;
                case "coop-floors-3p":
                    _scenarioImpl = new CoopFloorsProof(this);
                    break;
                case "coop-clear-3p":
                    _scenarioImpl = new CoopClearProof(this);
                    break;
                case "versus-duel":
                    // HOLY GRAIL: organic PvP - closed-loop bots, zero mod
                    // damage calls, full telemetry ([DUEL]/[DUEL-HIT]/[DUEL-SUM]).
                    _scenarioImpl = new RealDuelProof(this, 1);
                    break;
                case "versus-duel-3p":
                case "versus-duel-4p":
                    _scenarioImpl = new RealDuelProof(this,
                        scenario == "versus-duel-4p" ? 3 : 2);
                    break;

                case "corrupt-fuzz":
                    _scenarioImpl = new CoopCorruptFuzz(this);
                    break;

                case "handshake-mismatch":
                    _scenarioImpl = new HandshakeMismatchProof(this);
                    break;
                case "peer-drop-recovery":
                    _scenarioImpl = new PeerDropRecoveryProof(this);
                    break;
                case "tcp-regression":
                    // Needs Network/UseUDP=false on BOTH instances — run the
                    // harness with -UseTcp (the scenario also self-gates).
                    _scenarioImpl = new TcpRegressionProof(this);
                    break;
                case "reconnect-suite":
                    _scenarioImpl = new ReconnectSuiteProof(this);
                    break;
                case "late-join-replay":
                    _scenarioImpl = new LateJoinReplayProof(this);
                    break;
            }
            // A provider throw must FAIL the run and quit cleanly — never leave
            // a game process wedged (ROADMAP F1 unhappy path).
            InputCapture.ScriptedFaultListener = detail =>
            {
                Fail("scripted-input", detail);
                Finish();
            };
            EnterPhase(Phase.Boot);
        }

        public bool IsHostRole => _isHostRole;
        public string ScenarioName => _scenario;

        private void EnterPhase(Phase p)
        {
            _phase = p;
            _phaseStart = Time.unscaledTime;
        }

        // IScenarioHost surface — scenarios share the runner's log contract.
        public void Pass(string check, string detail)
        {
            _passes.Add(check);
            Plugin.Log.LogInfo($"[AUTOTEST] PASS {check} {detail}");
        }

        public void Fail(string check, string detail)
        {
            _fails.Add(check);
            Plugin.Log.LogError($"[AUTOTEST] FAIL {check} {detail}");
        }

        public void Tick()
        {
            // Once a run finishes, Finish() flips us to Quitting and the quit
            // timer below owns everything.
            if (_phase == Phase.Quitting) { TickQuitting(); return; }

            // Pluggable gameplay-tier scenarios own their phase machines
            // end-to-end; they terminate through this.Finish().
            if (_scenarioImpl != null)
            {
                _scenarioImpl.Tick(Time.unscaledTime);
                return;
            }

            float now = Time.unscaledTime;

            switch (_scenario)
            {
                case "udp-validate": TickUdpValidate(now); break;
                case "connect-3": TickConnectN(now, Plugin.AutoTestExpectedClients?.Value ?? 2); break;
                default:
                    Fail("scenario-known", $"unknown scenario '{_scenario}'");
                    Finish();
                    break;
            }
        }

        // ── connect-3: N-client join handshake over the multi-peer transport ──
        // Host PASSes when every expected client has a slot; each client PASSes on
        // its own distinct slot assignment. Short soak proves the mesh is stable.
        private void TickConnectN(float now, int requiredPeers)
        {
            switch (_phase)
            {
                case Phase.Boot:
                    Plugin.Log.LogInfo($"[AUTOTEST] scenario={_scenario} role={(_isHostRole ? "host" : "client")} started");
                    if (NetManager.State == ConnectionState.Idle)
                    {
                        if (_isHostRole) NetManager.StartHost();
                        else NetManager.StartClient(Plugin.HostIP.Value);
                    }
                    EnterPhase(Phase.AwaitConnect);
                    break;

                case Phase.AwaitConnect:
                    if (NetManager.State == ConnectionState.Idle && now >= _nextConnectAttempt)
                    {
                        _nextConnectAttempt = now + ConnectRetrySec;
                        NetManager.StartClient(Plugin.HostIP.Value);
                    }
                    bool joined = _isHostRole
                        ? NetManager.PeerSlotCount >= requiredPeers
                        : NetManager.OwnSlot >= 1;
                    if (joined)
                    {
                        Pass("joined", _isHostRole
                            ? $"{NetManager.PeerSlotCount}/{requiredPeers} clients slotted"
                            : $"slot {NetManager.OwnSlot}");
                        EnterPhase(Phase.Soak);
                        break;
                    }
                    if (now - _phaseStart > 120f)
                    {
                        Fail("joined", _isHostRole
                            ? $"only {NetManager.PeerSlotCount}/{requiredPeers} after 120s"
                            : $"no slot assigned within 120s (state={NetManager.State})");
                        Finish();
                    }
                    break;

                case Phase.Soak:
                    bool stillOk = _isHostRole
                        ? NetManager.PeerSlotCount >= requiredPeers
                        : NetManager.OwnSlot >= 1 && !NetManager.DroppedUnexpectedly;
                    if (!stillOk)
                    {
                        Fail("mesh-stable", "a client or the handshake regressed during soak");
                        Finish();
                        break;
                    }
                    if (now - _phaseStart >= 15f)
                    {
                        Pass("mesh-stable", "15s soak with full mesh");
                        Finish();
                    }
                    break;
            }
        }

        // ── udp-validate: transport bring-up over the configured transport ────
        // Exercises everything the pending manual validation covered: dependency
        // load, transport start, peer connect, handshake, link stability, RTT.
        private void TickUdpValidate(float now)
        {
            switch (_phase)
            {
                case Phase.Boot:
                    Plugin.Log.LogInfo($"[AUTOTEST] scenario={_scenario} role={(_isHostRole ? "host" : "client")} started " +
                                       $"(transport={(Plugin.UseUdp != null && Plugin.UseUdp.Value ? "UDP" : "TCP")})");
                    if (NetManager.State == ConnectionState.Idle)
                    {
                        if (_isHostRole) NetManager.StartHost();
                        else NetManager.StartClient(Plugin.HostIP.Value);
                    }
                    EnterPhase(Phase.AwaitConnect);
                    break;

                case Phase.AwaitConnect:
                    if (NetManager.IsConnected)
                    {
                        Pass("connected", $"after {now - _phaseStart:F1}s (incl. boot)");
                        EnterPhase(Phase.Soak);
                        break;
                    }
                    // Client-side failed dials return to Idle (peer not up yet —
                    // instances race each other to boot). Retry until timeout.
                    if (NetManager.State == ConnectionState.Idle && now >= _nextConnectAttempt)
                    {
                        _nextConnectAttempt = now + ConnectRetrySec;
                        NetManager.StartClient(Plugin.HostIP.Value);
                    }
                    if (now - _phaseStart > ConnectTimeoutSec)
                    {
                        Fail("connected", $"timeout after {ConnectTimeoutSec}s, state={NetManager.State}");
                        Finish();
                    }
                    break;

                case Phase.Soak:
                    if (!NetManager.IsConnected || NetManager.DroppedUnexpectedly)
                    {
                        Fail("link-stable", $"connection dropped {now - _phaseStart:F1}s into soak");
                        Finish();
                        break;
                    }
                    if (!_rttPassed && NetManager.LastRttMs >= 0)
                    {
                        int rtt = NetManager.LastRttMs;
                        _rttSampledAt = now;
                        if (rtt <= RttMaxMs)
                        {
                            _rttPassed = true;
                            Pass("rtt", $"{rtt}ms (<= {RttMaxMs})");
                        }
                        else
                        {
                            Fail("rtt", $"{rtt}ms exceeds {RttMaxMs}ms");
                        }
                    }
                    if (now - _phaseStart >= SoakSec)
                    {
                        if (!_rttPassed && !_fails.Contains("rtt"))
                            Fail("rtt", "no pong resolved within soak window");
                        Pass("link-stable", $"{SoakSec}s soak without drops");
                        Finish();
                    }
                    break;
            }
        }

        public void Finish()
        {
            // Stop feeding scripted bytes before the quit lands.
            InputCapture.SetScriptedProvider(null);

            // ROADMAP §8: declare the item's tag set on the wire so the harness
            // can enforce the >=95% changed-line floor across the GREEN x2 pair.
            if (_scenarioImpl != null && _scenarioImpl.RequiredTags.Length > 0)
            {
                Plugin.Log.LogInfo($"[AUTOTEST] required-tags {string.Join(",", _scenarioImpl.RequiredTags)}");
                if (_scenarioImpl.ResidueTags.Length > 0)
                    Plugin.Log.LogInfo($"[AUTOTEST] residue-tags {string.Join(",", _scenarioImpl.ResidueTags)}");
            }

            CoverageProbe.Hit("F1.probe.summary-dump");
            CoverageProbe.Dump();

            Plugin.Log.LogInfo($"[AUTOTEST-RESULT] scenario={_scenario} role={(_isHostRole ? "host" : "client")} " +
                               $"passed={_passes.Count} failed={_fails.Count}");
            foreach (var f in _fails)
                Plugin.Log.LogError($"[AUTOTEST] summary-failure: {f}");
            // 4s grace (was 1.5s): the harness polls logs on a 3s cadence, so a
            // shorter window races the scenario's final [AUTOTEST-CAPTURE]
            // PNGs — the games die before the harness can snapshot them.
            _quitAt = Time.unscaledTime + 4f;
            EnterPhase(Phase.Quitting);
        }

        private void TickQuitting()
        {
            if (_quitAt > 0f && Time.unscaledTime >= _quitAt)
            {
                Plugin.Log.LogInfo("[AUTOTEST] quitting game.");
                Application.Quit();
                _quitAt = -1f;
            }
        }
    }
}
#endif




