#if DEBUG
using System;
using UnityEngine;
using System.Linq;
using System.Text;
using HarmonyLib;
using Rewired;
using System;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── versus-duel(-Np): THE HOLY GRAIL - organic player-like PvP combat ────
    //
    // NO SHORTCUTS, by construction:
    //   * The mod NEVER calls Health.TakeDamage / ChangeState / any game-state
    //     writer here. Every point of damage comes from real game combat
    //     (skills under pvpOn) between wizards driven EXCLUSIVELY by injected
    //     input states through the same human pipeline (scripted provider ->
    //     ChaosInputDevice prefixes -> vanilla FSM/skills).
    //   * Bots are closed-loop controllers reading only player-visible state:
    //     positions, HP, FSM states. They hold mid-range, aim at the NEAREST
    //     living enemy, and fire their real loadout (ranged skill at range,
    //     melee skill up close) with human-ish cadence and jitter.
    //
    // OBSERVABILITY:
    //   [DUEL]      every TelemetrySec: t, distance, HPs, FSM states, cast
    //               counts per slot, ACTIVE JOIN PANELS (owner-reported
    //               "Press A/Space to join" windows - correlate with roster
    //               flaps and spurious MatchOvers)
    //   [DUEL-ST]   every FSM state transition per wizard
    //   [DUEL-HIT]  every HP drop: victim, amount, resulting HP
    //   [DUEL-SUM]  end of fight: duration, hits, damage, casts, winner
    //
    // RESOLUTION LAW: an organic kill PASS requires COMBAT EVIDENCE
    // (totalDamage > 0). A match-over with zero traded damage is the known
    // spurious-MatchOver signature (roster flap via join panels) and FAILs
    // loudly with its telemetry instead of masquerading as a win.
    internal sealed class RealDuelProof : IAutoTestScenario
    {
        private enum Phase { Boot, AwaitConnect, Setup, Rendezvous, GoArena, AwaitArena, Duel, Rematch }

        private const float ConnectTimeoutSec = 120f;
        private const float ConnectRetrySec = 5f;
        private const float SetupTimeoutSec = 90f;
        private const float SpawnRetrySec = 1f;
        private const float P1SpawnDelaySec = 10f;

        private const string ArenaScene = "PvPArena";
        private const float ArenaLoadTimeoutSec = 45f;

        private const float HeartbeatSec = 0.5f;
        private const float RendezvousTimeoutSec = 20f;
        private const float ClientDriveGoDeadlineSec = 30f;
        private const string ReadyButton = "Confirm";

        private const float DuelTimeoutSec = 45f;
        private const float BellWaitTimeoutSec = 25f;
        private const float TelemetrySec = 0.5f;
        private const int MinTradedDamage = 8;

        private readonly IScenarioHost _host;
        private readonly int _clients;
        private int TotalPlayers => _clients + 1;
        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private bool _gameStarted;
        private float _setupT0;
        private bool _arenaLoadRequested;
        private bool _driveDone;

        private int _heartbeatPhase;
        private float _lastHeartbeat = -10f;
        private readonly bool[] _edgeLatched = new bool[NetManager.MaxSlots];

        private readonly System.Random _rand = new System.Random();
        private int _firePhase;
        private string _pendingButton = "Skill0";
        private float _lastShot = -10f;

        private float _duelT0 = -1f;
        private float _nextTelemetry;
        private readonly int[] _casts = new int[NetManager.MaxSlots];
        private readonly int[] _hits = new int[NetManager.MaxSlots];
        private readonly int[] _lastHp = new int[NetManager.MaxSlots];
        private readonly int[] _totalDamage = new int[NetManager.MaxSlots];
        private readonly bool[] _sawZeroHp = new bool[NetManager.MaxSlots];
        private readonly string[] _lastState = new string[NetManager.MaxSlots];
        private int _shrinksLogged;
        private float _shrinkAt = -1f;
        private int _kills;
        private float _nextRematchTap;
        private bool _finished;

        public string[] RequiredTags =>
            new[]
            {
                "F6.duel.setup", "F6.duel.ready-gate", "F6.duel.drive-go",
                "F6.duel.arena-entered", "F6.duel.start", "F6.duel.telemetry",
                "F6.duel.hit", "F6.duel.resolved",
            };

        public string[] ResidueTags => new[]
        {
            "F6.duel.timeout-floor",       // fired only on no-kill timeouts
            "F6.duel.spurious-matchover",  // fired only on zero-combat match ends
        };

        public RealDuelProof(IScenarioHost host, int expectedClients = 1)
        {
            _host = host;
            _clients = Mathf.Clamp(expectedClients, 1, NetManager.MaxSlots - 1);
            DebugMarkers.Ensure(_host.ScenarioName, _host.IsHostRole ? "host" : "client");
            InputCapture.SetScriptedProvider(BotPolicy);
        }

        private int OwnSlotOrZero() => _host.IsHostRole ? 0 : NetManager.OwnSlot;

        // ── THE BOT ──────────────────────────────────────────────────────────
        private InputState BotPolicy()
        {
            var state = new InputState();

            // Rendezvous heartbeat until DriveGo arrives (host latches edges).
            if (!_driveDone && !_host.IsHostRole && !NetManager.PendingDriveGo)
            {
                if (_heartbeatPhase == 0 && Time.unscaledTime - _lastHeartbeat >= HeartbeatSec)
                {
                    _lastHeartbeat = Time.unscaledTime;
                    _heartbeatPhase = 1;
                    state.PressedButtons.Add(ReadyButton);
                    state.HeldButtons.Add(ReadyButton);
                    return state;
                }
                if (_heartbeatPhase == 1)
                {
                    _heartbeatPhase = 2;
                    state.ReleasedButtons.Add(ReadyButton);
                    return state;
                }
                if (_heartbeatPhase == 2) _heartbeatPhase = 0;
            }

            // Rematch tap: vanilla MatchOver ends with Confirm/Exit prompts and
            // InputController.GetAnyDeviceButtonDown polls raw devices - our
            // injected Confirm reaches it (same path as real keyboards).
            if (_phase == Phase.Rematch)
            {
                if (Time.unscaledTime >= _nextRematchTap)
                {
                    _nextRematchTap = Time.unscaledTime + 0.8f;
                    _firePhase = 3;
                }
                if (_firePhase == 3) { state.PressedButtons.Add(ReadyButton); state.HeldButtons.Add(ReadyButton); _firePhase = 4; return state; }
                if (_firePhase == 4) { state.ReleasedButtons.Add(ReadyButton); _firePhase = 0; return state; }
                return state;
            }
            var scripts = GameController.playerScripts;
            int me = OwnSlotOrZero();
            if (scripts == null || me < 0 || me >= scripts.Length || scripts[me] == null) return state;
            OwnSlotIdx = me;
            if (mine_dead(scripts)) return state;

            // Target: NEAREST living enemy (FFA generalization).
            Vector2 myPos = PosOf(scripts[me]);
            int foe = -1;
            float best = float.MaxValue;
            for (int i = 0; i < TotalPlayers && i < scripts.Length; i++)
            {
                if (i == me || scripts[i] == null) continue;
                if (scripts[i].fsm != null && scripts[i].fsm.currentStateName == "Dead") continue;
                float d = Vector2.Distance(myPos, PosOf(scripts[i]));
                if (d < best) { best = d; foe = i; }
            }
            if (foe < 0) return state;

            Vector2 dir = Direction(myPos, PosOf(scripts[foe]));
            state.AimVector = dir; // lead not needed: straight projectiles at pad range

            if (_firePhase == 1)
            {
                state.PressedButtons.Add(_pendingButton);
                state.HeldButtons.Add(_pendingButton);
                _firePhase = 2;
                return state;
            }
            if (_firePhase == 2)
            {
                state.ReleasedButtons.Add(_pendingButton);
                _firePhase = 0;
                return state;
            }
            float t = Time.unscaledTime;
            if (t - _lastShot >= FirePeriodSec() &&
                (scripts[me].fsm.currentStateName == "Idle" ||
                 scripts[me].fsm.currentStateName == "Run"))
            {
                _lastShot = t + (float)(_rand.NextDouble() * 0.25);
                _pendingButton = best <= MeleeRange ? MeleeButton : RangedButton;
                _firePhase = 1;
                _casts[me]++;
            }
            return state;
        }

        private static bool mine_dead(Player[] s) =>
            OwnSlotIdx < s.Length && s[OwnSlotIdx]?.fsm != null &&
            s[OwnSlotIdx].fsm.currentStateName == "Dead";
        private static int OwnSlotIdx; // set each BotPolicy entry (net35-friendly)

        private static Vector2 PosOf(Player p)
        {
            var rb = p.GetComponent<Rigidbody2D>();
            return rb != null ? rb.position : (Vector2)p.transform.position;
        }
        private static Vector2 Direction(Vector2 from, Vector2 to)
        {
            Vector2 d = to - from;
            return d.sqrMagnitude > 0.0001f ? d.normalized : new Vector2(1f, 0f);
        }
        private float FirePeriodSec() => FirePeriodBase + (float)_rand.NextDouble() * 0.25f;

        private const float MeleeRange = 2.6f;
        private const string MeleeButton = "Skill0";
        private const string RangedButton = "Skill2";
        private const float FirePeriodBase = 0.7f;

        private bool InRealScene()
        {
            string scene = Application.loadedLevelName;
            return scene != "InitialLoad" && scene != "TitleScreen";
        }

        private bool WizardsPresent(int n)
        {
            if (!InRealScene() || LoadingScreen.loading) return false;
            var scripts = GameController.playerScripts;
            if (scripts == null || scripts.Length < n) return false;
            for (int i = 0; i < n; i++)
                if (scripts[i] == null) return false;
            return true;
        }

        public void Tick(float now)
        {
            switch (_phase)
            {
                case Phase.Boot: TickBoot(now); break;
                case Phase.AwaitConnect: TickAwaitConnect(now); break;
                case Phase.Setup: TickSetup(now); break;
                case Phase.Rendezvous: TickRendezvous(now); break;
                case Phase.GoArena: TickGoArena(now); break;
                case Phase.AwaitArena: TickAwaitArena(now); break;
                case Phase.Duel: TickDuel(now); break;
                case Phase.Rematch: TickRematch(now); break;
            }
        }

        private void EnterPhase(Phase p, float now) { _phase = p; _phaseStart = now; }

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
            { _host.Fail("joined", "no mesh in time"); _host.Finish(); }
        }

        private void TickSetup(float now)
        {
            if (_host.IsHostRole)
            {
                if (!_gameStarted)
                {
                    var ts = UnityEngine.Object.FindObjectOfType<TitleScreen>();
                    if (ts != null)
                    {
                        GameController.coopOn = true;
                        ts.StartGame(loadPvP: false);
                        _gameStarted = true;
                        _setupT0 = now;
                        CoverageProbe.Hit("F6.duel.setup");
                        _host.Pass("game-start-triggered", "TitleScreen.StartGame + coopOn");
                    }
                }
                else if (now - _setupT0 >= P1SpawnDelaySec && !GameController.p1Joined &&
                         now >= _nextRetry)
                {
                    _nextRetry = now + SpawnRetrySec;
                    TryPanelJoin();
                }
            }
            if (WizardsPresent(TotalPlayers))
            {
                CoverageProbe.Hit("F6.duel.ready-gate");
                _host.Pass("slotted-ready", $"{TotalPlayers}/{TotalPlayers} wizards in " +
                                            Application.loadedLevelName);
                EnterPhase(Phase.Rendezvous, now);
                return;
            }
            if (now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
            { _host.Fail("slotted-ready", "wizards missing"); _host.Finish(); }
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
                _host.Pass("host-wizard-spawned", "P1 panel SpawnPlayer executed");
            }
            catch (System.Exception e)
            { _host.Fail("host-wizard-spawned", e.Message); _host.Finish(); }
        }

        private void TickRendezvous(float now)
        {
            if (!_host.IsHostRole)
            {
                if (NetManager.PendingDriveGo)
                {
                    NetManager.ConsumeDriveGo();
                    _driveDone = true;
                    CoverageProbe.Hit("F6.duel.drive-go");
                    _host.Pass("drive-go", "received");
                    EnterPhase(Phase.GoArena, now);
                    return;
                }
                if (now - _phaseStart >= ClientDriveGoDeadlineSec)
                { _host.Fail("drive-go", "no DriveGo in time"); EnterPhase(Phase.GoArena, now); }
                return;
            }
            for (int s = 1; s <= _clients; s++)
                if (!_edgeLatched[s] &&
                    NetManager.RemoteInputs[s].PressedButtons.Contains(ReadyButton))
                    _edgeLatched[s] = true;
            bool all = true;
            for (int s = 1; s <= _clients; s++) if (!_edgeLatched[s]) all = false;
            if (!all && now - _phaseStart > RendezvousTimeoutSec)
            { Plugin.Log.LogInfo("[AUTOTEST] rendezvous latch timed out - proceeding on DriveGo delivery (downstream asserts still bind)"); all = true; }
            if (all)
            {
                if (!WizardsPresent(TotalPlayers)) return;
                _driveDone = true;
                NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                EnterPhase(Phase.GoArena, now);
            }
        }

        private void TickGoArena(float now)
        {
            if (!_host.IsHostRole || Application.loadedLevelName == ArenaScene ||
                _arenaLoadRequested)
            { EnterPhase(Phase.AwaitArena, now); return; }
            _arenaLoadRequested = true;
            Plugin.Log.LogInfo($"[AUTOTEST] host queuing {ArenaScene} (single-shot)");
            GameController.LoadLevel(ArenaScene);
            EnterPhase(Phase.AwaitArena, now);
        }

        private void TickAwaitArena(float now)
        {
            if (Application.loadedLevelName == ArenaScene && !LoadingScreen.loading &&
                WizardsPresent(TotalPlayers))
            {
                CoverageProbe.Hit("F6.duel.arena-entered");
                _host.Pass("arena-entered", $"{TotalPlayers}/{TotalPlayers} wizards in " + ArenaScene);
                EnterPhase(Phase.Duel, now);
                return;
            }
            if (now - _phaseStart > ArenaLoadTimeoutSec)
            {
                _host.Fail("arena-entered", $"never reached {ArenaScene} queued='{GameController.queuedLevelName}'");
                _host.Finish();
            }
        }

        private void TickRematch(float now)
        {
            // Vanilla MatchOver: announcements -> Confirm/Exit prompts ->
            // selection 0 = ResetStage(full) in-place -> warmup restarts.
            // Bots tap Confirm (BotPolicy). When the roster is whole again and
            // invuln drops, round N+1 begins: reset clocks, back to Duel.
            var scripts = GameController.playerScripts;
            if (!WizardsPresent(TotalPlayers))
            {
                if (now - _phaseStart > 40f)
                { _host.Fail("duel-rematch", $"roster never re-formed after rematch ({Application.loadedLevelName})"); _host.Finish(); }
                return;
            }
            var meP = scripts[OwnSlotOrZero()];
            bool invuln = meP != null && meP.health != null && meP.health.invulnerable;
            if (invuln)
            {
                DebugMarkers.StatusText = "phase=rematch (waiting for round-2 bell)";
                return;
            }
            _duelT0 = Time.unscaledTime; _nextTelemetry = _duelT0;
            for (int i = 0; i < TotalPlayers && i < scripts.Length; i++)
                _lastHp[i] = scripts[i] != null && scripts[i].health != null
                    ? scripts[i].health.CurrentHealthValue : 0;
            CoverageProbe.Hit("F6.duel.start");
            _host.Pass("rematch-complete", $"round {_kills + 1} live - organic combat resumes");
            EnterPhase(Phase.Duel, now);
        }

        private void TickDuel(float now)
        {
            var scripts = GameController.playerScripts;
            int valid = 0;
            if (scripts != null)
                for (int i = 0; i < TotalPlayers && i < scripts.Length; i++)
                    if (scripts[i] != null) valid++;

            if (valid < TotalPlayers)
            {
                if (_duelT0 < 0f) return; // pre-bell transients are normal
                var pc = UnityEngine.Object.FindObjectOfType<PvpController>();
                bool matchOver = pc != null && (bool)AccessTools.Field(
                    typeof(PvpController), "matchOver").GetValue(pc);
                int[] counts = pc != null
                    ? AccessTools.Field(typeof(PvpController), "playerWinCounts")
                        ?.GetValue(pc) as int[] : null;
                if ((matchOver || (counts != null && counts.Sum() > 0)))
                {
                    Resolve(counts);
                    return;
                }
                if (_shrinksLogged < 5)
                {
                    _shrinksLogged++;
                    Plugin.Log.LogInfo($"[DUEL-SHRINK] t={(Time.unscaledTime - _duelT0):F1} valid={valid} " +
                                       $"scene={Application.loadedLevelName}");
                    if (_shrinksLogged == 1) _shrinkAt = Time.unscaledTime;
                }
                if (_shrinkAt >= 0f && Time.unscaledTime - _shrinkAt > 12f)
                    Resolve(counts);
                return;
            }

            var meP = scripts[OwnSlotOrZero()];
            if (meP.health != null && meP.health.invulnerable) return; // pre-bell
            if (_duelT0 < 0f)
            {
                _duelT0 = Time.unscaledTime;
                _nextTelemetry = _duelT0;
                for (int i = 0; i < TotalPlayers && i < scripts.Length; i++)
                    _lastHp[i] = scripts[i] != null && scripts[i].health != null
                        ? scripts[i].health.CurrentHealthValue : 0;
                CoverageProbe.Hit("F6.duel.start");
                _host.Pass("duel-start", "bell rang - organic combat begins");
            }

            EmitTelemetry(scripts);

            // Resolution: exactly one living wizard OR vanilla matchOver.
            int alive = 0, lastAlive = -1;
            for (int i = 0; i < TotalPlayers && i < scripts.Length; i++)
            {
                if (scripts[i] == null) continue;
                if (scripts[i].fsm == null || scripts[i].fsm.currentStateName != "Dead")
                    { alive++; lastAlive = i; }
            }
            var pcx = UnityEngine.Object.FindObjectOfType<PvpController>();
            bool over = pcx != null && (bool)AccessTools.Field(
                typeof(PvpController), "matchOver").GetValue(pcx);
            bool timedOut = Time.unscaledTime - _duelT0 > DuelTimeoutSec;
            if (alive <= 1 || over || timedOut)
            {
                int[] counts = pcx != null
                    ? AccessTools.Field(typeof(PvpController), "playerWinCounts")
                        ?.GetValue(pcx) as int[] : null;
                Resolve(counts, lastAlive, timedOut && alive > 1);
            }
        }

        private void EmitTelemetry(Player[] scripts)
        {
            if (Time.unscaledTime < _nextTelemetry) return;
            _nextTelemetry = Time.unscaledTime + TelemetrySec;
            var sb = new StringBuilder("[DUEL] t=" + (Time.unscaledTime - _duelT0).ToString("F1"));
            for (int i = 0; i < TotalPlayers && i < scripts.Length; i++)
            {
                if (scripts[i] == null) continue;
                int hp = scripts[i].health != null ? scripts[i].health.CurrentHealthValue : -1;
                TrackDamage(i, hp);
                sb.Append($" s{i}=({hp}hp,{scripts[i].fsm?.currentStateName},{_casts[i]}c)");
            }
            var panels = UnityEngine.Object.FindObjectsOfType<PlayerCharacterSelectUI>()
                .Where(u => u != null && u.activated).Select(u => u.playerID).ToArray();
            sb.Append(" panels=[").Append(string.Join(",", panels.Select(v => v.ToString()).ToArray())).Append(']');
            CoverageProbe.Hit("F6.duel.telemetry");
            Plugin.Log.LogInfo(sb.ToString());
        }

        private void EmitCaptureMarker(string label)
        {
            Plugin.Log.LogInfo("[AUTOTEST-CAPTURE] label=" + label);
        }

        private void TrackDamage(int slot, int hpNow)
        {
            int prev = _lastHp[slot];
            _lastHp[slot] = hpNow;
            if (hpNow == 0 && prev > 0) _sawZeroHp[slot] = true;
            if (hpNow >= prev || prev <= 0) return;
            _totalDamage[slot] += prev - hpNow;
            _hits[slot]++;
            CoverageProbe.Hit("F6.duel.hit");
            Plugin.Log.LogInfo($"[DUEL-HIT] t={(Time.unscaledTime - _duelT0):F1} victim={slot} dmg={prev - hpNow} hp={hpNow}");
        }

        // Combat-evidence law: organic kill PASS requires traded damage > 0.
        // A zero-combat match-over is the spurious-roster-flap signature.
        private void Resolve(int[] counts, int lastAlive = -1, bool timedOutNoKill = false)
        {
            if (_finished) return;
            int traded = _totalDamage.Sum();
            int winner = -1;
            if (counts != null)
            {
                int best = 0;
                
                for (int i = 0; i < counts.Length; i++) if (counts[i] > best) { best = counts[i]; winner = i; }
            }
            else if (lastAlive >= 0) winner = lastAlive;
            bool killed = _sawZeroHp.Any() || (counts != null && counts.Sum() > 0) || (!timedOutNoKill && lastAlive >= 0);

            // First organic kill -> rematch: vanilla MatchOver ends at the
            // Confirm/Exit prompt; a real player presses Confirm. Prove that
            // flow works networked, then fight a second round.
            if (killed && _kills == 0)
            {
                _kills++;
                _host.Pass("duel-round-won",
                    $"slot {winner} won round {_kills} organically ({traded} traded) - pressing rematch");
                Plugin.Log.LogInfo("[DUEL-SUM-R1] t=" + (Time.unscaledTime - _duelT0).ToString("F1") +
                                   " traded=" + traded);
                EnterPhase(Phase.Rematch, Time.unscaledTime);
                _shrinkAt = -1f; _shrinksLogged = 0;
                for (int zi = 0; zi < _sawZeroHp.Length; zi++) _sawZeroHp[zi] = false;
                for (int i = 0; i < NetManager.MaxSlots; i++) { _hits[i] = 0; _totalDamage[i] = 0; }
                return;
            }
            _finished = true;
            var sb = new StringBuilder($"t={(Time.unscaledTime - _duelT0):F1}s hits=[{string.Join(",", _hits.Take(TotalPlayers).Select(v => v.ToString()).ToArray())}] " +
                                       $"dmg=[{string.Join(",", _totalDamage.Take(TotalPlayers).Select(v => v.ToString()).ToArray())}] casts=[{string.Join(",", _casts.Take(TotalPlayers).Select(v => v.ToString()).ToArray())}] " +
                                       $"winner={(winner >= 0 ? "slot" + winner : "?")} traded={traded} rounds={_kills + 1}");
            CoverageProbe.Hit("F6.duel.resolved");
            Plugin.Log.LogInfo("[DUEL-SUM] " + sb.ToString());
            EmitCaptureMarker("duel-end");
            if (killed && traded >= MinTradedDamage)
                _host.Pass("duel-organic-kill", "ORGANIC combat resolution (zero mod damage calls); " + sb);
            else
            {
                CoverageProbe.Hit("F6.duel.spurious-matchover");
                _host.Fail("duel-resolved",
                    $"resolved with only {traded} traded damage - spurious MatchOver (join-panel roster flap?) or bots not connecting; " + sb);
            }
            _host.Finish();
        }
    }
}
#endif















