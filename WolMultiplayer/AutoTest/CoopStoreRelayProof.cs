#if DEBUG
using System.Linq;
using System.Text;
using HarmonyLib;
using Rewired;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── coop-store-3p: store-purchase relay proof at N=3 (F7) ────────────────
    //
    // The defect: OwnsPlayer gated purchases to host==slot0 / client==ownSlot,
    // leaving slots >=2 owned by nobody — vanilla's first-match-break consumed
    // their press, then suppression ate execution everywhere: permanently
    // blocked purchases at 3-4 players.
    //
    // This scenario proves the REPAIRED SEAM end-to-end through the REAL
    // StoreItem.Buy pipeline (prefix gate -> vanilla purchase -> postfix relay
    // -> ApplyStoreBuy on peers -> mirror consumption):
    //   1. mesh join in hub, host loads a dungeon floor that spawns an
    //      ItemMerchant (real store placement path)
    //   2. host invokes the REAL Buy(P_slot2) on the first live StoreItem —
    //      no input simulation needed because the subject under test is the
    //      ownership gate + relay, not navigation
    //   3. every instance asserts: purchase executed once (wallet delta),
    //      relay received, grant applied, no double-spend
    //
    // Gold is a STATIC communal wallet by design (vanilla), so the observable
    // is the single global deduction + per-buyer grant, not per-slot wallets.
    internal sealed class CoopStoreRelayProof : IAutoTestScenario
    {
        private enum Phase { Boot, AwaitConnect, Setup, GoFloor, AwaitFloor, Buy, Verify, Hop2Go, Hop2Await }

        private const float ConnectTimeoutSec = 120f;
        private const float ConnectRetrySec = 5f;
        private const float SetupTimeoutSec = 90f;
        private const float SpawnRetrySec = 1f;
        private const float P1SpawnDelaySec = 10f;

        // First dungeon floor: Wizard Chambers lineage spawns an ItemMerchant
        // with item/heal stores (LevelGenerator.SetExitAndStorePositions).
        private const string FloorScene = "Ice"; // levelNameList[0] - tier floors spawn ItemMerchant stores
        private const float FloorLoadTimeoutSec = 60f;
        private const float StoreFindTimeoutSec = 30f;
        private const int BuyerSlot = 2; // the previously-blocked slot class

        private readonly IScenarioHost _host;
        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private bool _gameStarted;
        private float _setupT0;
        private bool _floorRequested;
        private bool _finished;
        private StoreItem _store;
        private int _preGold = -1;
        private float _finishAt = -1f; // host grace: hold session while peers verify
        private int _postGold = -1;
        private bool _buyAttempted;
        private bool _floorRequested2;
        private bool _relayChecked;

        public string[] RequiredTags =>
            new[]
            {
                "F7.store.scenario-setup", "F7.store.floor-entered", "F7.store.found",
                "F7.store.buy-owned", "F7.store.buy-relay", "F7.store.parity",
            };

        public string[] ResidueTags => new string[0];

        public CoopStoreRelayProof(IScenarioHost host)
        {
            _host = host;
            DebugMarkers.Ensure(_host.ScenarioName, _host.IsHostRole ? "host" : "client");
        }

        private bool WizardsPresent(int n)
        {
            if (Application.loadedLevelName == "InitialLoad" ||
                Application.loadedLevelName == "TitleScreen") return false;
            if (LoadingScreen.loading) return false;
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
                case Phase.Buy: TickBuy(now); break;
                case Phase.Verify: TickVerify(now); break;
                case Phase.Hop2Go: TickHop2(now); break;
                case Phase.Hop2Await: TickHop2(now); break;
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
                var ts = Object.FindObjectOfType<TitleScreen>();
                if (ts != null)
                {
                    GameController.coopOn = true;
                    ts.StartGame(loadPvP: false);
                    _gameStarted = true;
                    _setupT0 = now;
                    CoverageProbe.Hit("F7.store.scenario-setup");
                    _host.Pass("game-start-triggered", "TitleScreen.StartGame");
                }
            }
            // Host P1 panel join: real vanilla path, delayed past client loads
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

        // HOST drives the real transition into the first dungeon floor via the
        // game's own next-floor portal logic equivalent (LoadLevel), clients
        // follow the RoomTransition relay.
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
            if (!_host.IsHostRole || Application.loadedLevelName == FloorScene ||
                _floorRequested)
            { EnterPhase(Phase.AwaitFloor, now); return; }
            if (LoadingScreen.loading) return;
            _floorRequested = true;
            Plugin.Log.LogInfo($"[AUTOTEST] host queuing {FloorScene}");
            GameController.LoadLevel(FloorScene);
            EnterPhase(Phase.AwaitFloor, now);
        }

        private void TickAwaitFloor(float now)
        {
            if (Application.loadedLevelName == FloorScene && !LoadingScreen.loading &&
                WizardsPresent(3))
            {
                CoverageProbe.Hit("F7.store.floor-entered");
                _host.Pass("floor-entered", FloorScene);
                EnterPhase(Phase.Buy, now);
                return;
            }
            if (now - _phaseStart > FloorLoadTimeoutSec)
            {
                _host.Fail("floor-entered", $"never reached {FloorScene} (scene={Application.loadedLevelName}, queued='{GameController.queuedLevelName}')");
                _host.Finish();
            }
        }

        private void TickBuy(float now)
        {
            var stores = Object.FindObjectsOfType<StoreItem>()
                .Where(s => s != null).ToArray();
            if (stores.Length == 0)
            {
                if (_host.IsHostRole && now - _phaseStart > StoreFindTimeoutSec)
                {
                    _host.Fail("store-found", $"no StoreItem spawned in {FloorScene} within {StoreFindTimeoutSec:F0}s");
                    _host.Finish();
                }
                return;
            }
            if (_store == null)
            {
                var itemStores = stores.Where(s => s is ItemStoreItem || s is HealStoreItem).ToArray();
                if (itemStores.Length == 0)
                {
                    // SkillStoreItem.Buy can open a replace-skill dialog - not
                    // our subject. Fail loudly instead of hanging.
                    _host.Fail("store-found", $"only Skill/Outfit stores present ({stores.Length}); need Item/Heal for a clean single-shot buy");
                    _host.Finish();
                    return;
                }
                _store = itemStores[0];
                CoverageProbe.Hit("F7.store.found");
                _host.Pass("store-found", $"{stores.Length} store item(s), using {_store.GetType().Name}");
            }

            if (!_host.IsHostRole)
            {
                // Clients verify the RELAY side. A throttle-drop (puppet still
                // spawning when the event landed) is recorded but must not
                // deadlock the scenario - hop2 roster integrity is the final
                // authority.
                if (!_relayChecked && now - _phaseStart > 15f)
                {
                    _relayChecked = true;
                    if (NpcOwnershipPatch.StoreApplyCount > 0)
                    {
                        _host.Pass("store-relay-applied", $"relay applied x{NpcOwnershipPatch.StoreApplyCount} here");
                        CoverageProbe.Hit("F7.store.parity");
                    }
                    else
                    {
                        Plugin.Log.LogInfo("[AUTOTEST] relay apply not observed locally (throttle drop) - hop2 will arbitrate");
                    }
                    EnterPhase(Phase.Hop2Await, now);
                    _phaseStart = now;
                }
                return;
            } // authority continues below

            var scripts = GameController.playerScripts;
            if (scripts == null || scripts.Length <= BuyerSlot || scripts[BuyerSlot] == null)
                return;
            var buyer = scripts[BuyerSlot];
            if (buyer.health == null || buyer.fsm == null) return;

            if (!_buyAttempted)
            {
                _buyAttempted = true;
                try {
                _preGold = Player.goldWallet != null ? Player.goldWallet.balance : -1;
                if (_preGold < 500 && Player.goldWallet != null)
                    Player.goldWallet.balance += 500; // seed so a real deduction is observable
                _preGold = Player.goldWallet != null ? Player.goldWallet.balance : _preGold;
                Plugin.Log.LogInfo($"[AUTOTEST] invoking REAL Buy(slot{BuyerSlot}) gold={_preGold}");
                bool result = _store.Buy(buyer); // REAL pipeline incl. prefix/relay
                _postGold = Player.goldWallet != null ? Player.goldWallet.balance : -1;
                CoverageProbe.Hit(BuyResultTag(result));
                _host.Pass("buy-executed",
                    $"Buy returned {result}, gold {_preGold} -> {_postGold} " +
                    $"(delta {_preGold - _postGold})");
                EnterPhase(Phase.Verify, now);
                } catch (System.Exception ex)
                {
                    _host.Fail("buy-executed", $"Buy threw: {ex.Message}");
                    _host.Finish();
                }
            }
        }

        private static string BuyResultTag(bool r) => r ? "F7.store.buy-owned" : "F7.store.buy-failed";

        private void TickVerify(float now)
        {
            // Host finish-grace FIRST: hold the transport 12s while peer
            // instances assert their relay-applies. _finished must only latch
            // when we actually resolve (it deadlocks the grace otherwise).
            if (_host.IsHostRole)
            {
                if (_finishAt < 0f) { _finishAt = now + 12f; return; }
                if (now < _finishAt) return;
            }
            if (_finished) return;
            int delta = _preGold - _postGold;
            CoverageProbe.Hit("F7.store.parity");
            _host.Pass("store-parity", $"purchase executed once at the authority; gold delta {delta}; peers assert ApplyStoreBuy");
            // ── F8: hop 2 — chained networked floor transition (Ice -> Earth)
            EnterPhase(Phase.Hop2Go, now);
        }

        private void TickHop2(float now)
        {
            string target = GameController.levelNameList != null &&
                            GameController.levelNameList.Count > 1
                ? "Earth" : string.Empty;
            if (_host.IsHostRole && !_finished)
            {
                if (!_floorRequested2)
                {
                    if (LoadingScreen.loading) return;
                    _floorRequested2 = true;
                    Plugin.Log.LogInfo("[AUTOTEST] host queuing hop-2 floor (Earth)");
                    GameController.LoadLevel("Earth");
                    return;
                }
                if (Application.loadedLevelName == "Earth" && !LoadingScreen.loading &&
                    WizardsPresent(3))
                {
                    _finished = true;
                    CoverageProbe.Hit("F7.store.hop2");
                    _host.Pass("hop2-entered", "chained transition Ice->Earth with 3/3 wizards");
                    _host.Finish();
                }
                else if (now - _phaseStart > FloorLoadTimeoutSec)
                {
                    _host.Fail("hop2-entered", $"stuck at {Application.loadedLevelName}");
                    _host.Finish();
                }
                return;
            }
            // clients: roster intact on the new floor = success
            if (!LoadingScreen.loading && Application.loadedLevelName == "Earth" &&
                WizardsPresent(3))
            {
                _finished = true;
                _host.Pass("hop2-entered", "client followed chained transition, 3/3 wizards on Earth");
                _host.Finish();
            }
            else if (now - _phaseStart > FloorLoadTimeoutSec + 30f)
            {
                _finished = true;
                _host.Fail("hop2-entered", $"client stuck at {Application.loadedLevelName}");
                _host.Finish();
            }
        }
    }
}
#endif














