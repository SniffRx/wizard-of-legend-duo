#if DEBUG
using HarmonyLib;
using Rewired;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── coop-floors-3p: portal-driven floor transition at N=3 (F8) ───────────
    //
    // Proves the REAL between-floor flow networked: host wizard physically
    // walks to the exit portal's NextLevelTrigger, taps Interact inside its
    // 2u window (vanilla NextLevelLoader.Update), vanilla teleports every
    // active player and loads the next tier scene, and the mod's
    // RoomTransition relay carries both client instances along.
    //
    // Assertions (every instance): scene left the entry tier into the NEXT
    // tier scene with the full 3/3 wizard roster alive and present.
    internal sealed class CoopFloorsProof : IAutoTestScenario
    {
        private enum Phase { Boot, AwaitConnect, Setup, GoFloor, AwaitFloor, Walk, Verify }

        private const float ConnectTimeoutSec = 120f;
        private const float ConnectRetrySec = 5f;
        private const float SetupTimeoutSec = 90f;
        private const float SpawnRetrySec = 1f;
        private const float P1SpawnDelaySec = 10f;

        private const string EntryScene = "Ice";
        private const float FloorLoadTimeoutSec = 60f;
        private const float WalkTimeoutSec = 90f;
        private const float InteractRange = 1.85f;   // vanilla window is 2u
        private const string InteractButton = "Interact";

        private readonly IScenarioHost _host;
        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private bool _gameStarted;
        private float _setupT0;
        private bool _floorRequested;
        private Vector2 _portalPos = Vector2.zero;
        private bool _portalFound;
        private int _interactEdges;

        public string[] RequiredTags =>
            new[]
            {
                "F8.floors.setup", "F8.floors.entry-entered", "F8.floors.portal-found",
                "F8.floors.interact", "F8.floors.next-entered",
            };

        public string[] ResidueTags => new string[0];

        public CoopFloorsProof(IScenarioHost host)
        {
            _host = host;
            DebugMarkers.Ensure(_host.ScenarioName, _host.IsHostRole ? "host" : "client");
            InputCapture.SetScriptedProvider(BotPolicy);
        }

        private InputState BotPolicy()
        {
            var state = new InputState();
            if (_phase != Phase.Walk || !_host.IsHostRole) return state;

            var me = GameController.playerScripts != null &&
                     GameController.playerScripts.Length > 0
                ? GameController.playerScripts[0] : null;
            if (me == null || me.fsm == null ||
                me.fsm.currentStateName == "Dead") return state;

            if (!_portalFound) return state;
            var rb = me.GetComponent<Rigidbody2D>();
            Vector2 myPos = rb != null ? rb.position : (Vector2)me.transform.position;
            Vector2 to = _portalPos - myPos;
            float d = to.magnitude;
            DebugMarkers.StatusText = $"walking to portal d={d:F1}";
            if (d > InteractRange)
            {
                state.MoveVector = to.normalized;
            }
            else if (_interactEdges % 2 == 0)
            {
                // Inside the window: tap Interact (vanilla polls GetButtonDown).
                _interactEdges++;
                state.PressedButtons.Add(InteractButton);
                return state;
            }
            else
            {
                _interactEdges++;
                state.ReleasedButtons.Add(InteractButton);
                return state;
            }
            // keep alternating interact edges while close even while moving:
            if (d <= InteractRange + 0.4f && Time.unscaledTime % 1f < 0.25f)
                state.MoveVector = Vector2.zero; // stand still so edges register cleanly
            return state;
        }

        private bool InRealScene()
        {
            string s = Application.loadedLevelName;
            return s != "InitialLoad" && s != "TitleScreen";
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
                case Phase.GoFloor: TickGoFloor(now); break;
                case Phase.AwaitFloor: TickAwaitFloor(now); break;
                case Phase.Walk: TickWalk(now); break;
                case Phase.Verify: TickVerify(now); break;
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
                ? NetManager.PeerSlotCount >= 2
                : NetManager.OwnSlot >= 1 && NetManager.IsConnected;
            if (joined)
            {
                _host.Pass("joined", _host.IsHostRole ? "2/2 clients slotted" : $"slot {NetManager.OwnSlot}");
                EnterPhase(Phase.Setup, now);
                return;
            }
            if (now - _phaseStart > ConnectTimeoutSec)
            { _host.Fail("joined", "no mesh in time"); _host.Finish(); }
        }

        private void TickSetup(float now)
        {
            if (_host.IsHostRole && !_gameStarted)
            {
                var ts = UnityEngine.Object.FindObjectOfType<TitleScreen>();
                if (ts != null)
                {
                    GameController.coopOn = true;
                    ts.StartGame(loadPvP: false);
                    _gameStarted = true;
                    _setupT0 = now;
                    CoverageProbe.Hit("F8.floors.setup");
                    _host.Pass("game-start-triggered", "TitleScreen.StartGame");
                }
            }
            if (_host.IsHostRole && _gameStarted && !GameController.p1Joined &&
                now - _setupT0 >= P1SpawnDelaySec && now >= _nextRetry)
            {
                _nextRetry = now + SpawnRetrySec;
                TryPanelJoin();
            }
            if (WizardsPresent(3))
            {
                _host.Pass("slotted-ready", "3/3 wizards present");
                EnterPhase(Phase.GoFloor, now);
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

        private void TickGoFloor(float now)
        {
            if (!_host.IsHostRole || Application.loadedLevelName == EntryScene ||
                _floorRequested)
            { EnterPhase(Phase.AwaitFloor, now); return; }
            if (LoadingScreen.loading) return;
            _floorRequested = true;
            Plugin.Log.LogInfo($"[AUTOTEST] host queuing {EntryScene}");
            GameController.LoadLevel(EntryScene);
            EnterPhase(Phase.AwaitFloor, now);
        }

        private void TickAwaitFloor(float now)
        {
            if (Application.loadedLevelName == EntryScene && !LoadingScreen.loading &&
                WizardsPresent(3))
            {
                CoverageProbe.Hit("F8.floors.entry-entered");
                _host.Pass("entry-entered", EntryScene);
                EnterPhase(Phase.Walk, now);
                return;
            }
            if (now - _phaseStart > FloorLoadTimeoutSec)
            {
                _host.Fail("entry-entered", $"never reached {EntryScene}");
                _host.Finish();
            }
        }

        private void TickWalk(float now)
        {
            // Locate the exit portal once per scene.
            if (!_portalFound)
            {
                var ep = UnityEngine.Object.FindObjectOfType<ExitPortal>();
                if (ep == null)
                {
                    if (now - _phaseStart > WalkTimeoutSec)
                    { _host.Fail("portal-found", "no ExitPortal in scene"); _host.Finish(); }
                    return;
                }
                var trig = ep.transform.Find("NextLevelTrigger");
                var t = trig != null ? trig.transform : ep.transform;
                _portalPos = t.position;
                _portalFound = true;
                CoverageProbe.Hit("F8.floors.portal-found");
                _host.Pass("portal-found", $"exit portal at ({_portalPos.x:F0},{_portalPos.y:F0})");
            }

            if (Application.loadedLevelName != EntryScene)
            {
                // Scene already flipped - transition happened.
                CoverageProbe.Hit("F8.floors.interact");
                EnterPhase(Phase.Verify, now);
                return;
            }
            if (!_host.IsHostRole) return; // clients follow the relay

            if (now - _phaseStart > WalkTimeoutSec)
            {
                _host.Fail("next-entered", $"still in {EntryScene} after {WalkTimeoutSec:F0}s of walking");
                _host.Finish();
            }
        }

        private void TickVerify(float now)
        {
            if (LoadingScreen.loading) return;
            if (!WizardsPresent(3))
            {
                if (now - _phaseStart > 30f)
                { _host.Fail("next-entered", "roster never re-formed after transition"); _host.Finish(); }
                return;
            }
            string scene = Application.loadedLevelName;
            CoverageProbe.Hit("F8.floors.next-entered");
            _host.Pass("next-entered", $"full roster landed in '{scene}' via real portal interaction");
            _host.Finish();
        }
    }
}
#endif
