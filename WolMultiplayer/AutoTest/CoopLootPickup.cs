#if DEBUG
using System.Collections.Generic;
using HarmonyLib;
using Rewired;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── coop-loot-pickup: co-op loot + NPC economy sync oracle (DEBUG ONLY) ──
    //
    // ROADMAP F7 acceptance, driven end-to-end through REAL game objects and
    // the REAL input pipeline (assert resulting state, never absence-of-error):
    //
    //   1. COIN RUN      host drops real gold (LootManager.DropGold) at the
    //                    client wizard's feet → coins home + auto-collect on
    //                    the host (loot objects are host-only in co-op) →
    //                    relayed results must mutate gold identically on BOTH.
    //   2. HEALTH ORB    host pre-damages slot 1 to 50%, drops a real orb →
    //                    heal must land as exactly +healAmount on BOTH. The
    //                    drop is gated on a relayed client edge confirming the
    //                    client baseline snapshot (BaselineHandshake), so the
    //                    heal can never precede either baseline.
    //   3. RELIC         host drops a fixed-ID relic; the scripted wizard
    //                    INTERACTS it through the real relayed-edge path
    //                    (requireInteract = strictest world-interaction case)
    //                    → ContainsItem(id) true on BOTH, object gone on BOTH.
    //   4. RACE SAFETY   single physical object ⇒ single grant; a KindParity
    //                    report carries the host's final send count and the
    //                    client asserts applied == reported.
    //   5. STORE         both instances instantiate the REAL ItemStoreItem
    //                    prefab pinned to the same item id; the CLIENT wizard
    //                    walks there via closed-loop scripted steering and taps
    //                    Interact → purchase executes ONLY on the owning
    //                    instance and reflects on both (wallet delta + grant +
    //                    mirror store consumed).
    //
    // Setup scaffolding reuses the proven coop-move-smoke bootstrap verbatim.
    internal sealed class CoopLootPickup : IAutoTestScenario
    {
        private enum Phase
        {
            Boot, AwaitConnect, Setup, DrivePending,
            Teleport, BaselineHandshake, DropLoot, LootSettle,
            StoreSpawn, StoreWalk, StoreSettle,
            Asserting, Finished
        }

        private const float ConnectTimeoutSec = 120f;
        private const float ConnectRetrySec = 5f;
        private const float SetupTimeoutSec = 90f;
        private const float SpawnRetrySec = 1f;
        private const float P1SpawnDelaySec = 10f;
        private const float RelayRetrySec = 8f;
        private const float HeartbeatSec = 0.5f;
        private const float RendezvousTimeoutSec = 45f;
        private const string HeartbeatButton = "Confirm";

        private const float TeleportSettleSec = 2.5f;   // stream settles post-teleport
        private const float BaselineTimeoutSec = 30f;   // client ack window (host)
        private const float DropDelaySec = 0.8f;
        private const float LootSettleSec = 9f;
        private const float LootTapPeriodSec = 0.8f;    // relic Interact cadence
        private const float StoreStartTimeoutSec = 25f;
        private const float StoreSettleSec = 3f;
        private const float ClientDoneGraceSec = 25f; // host holds session for the client
        private const float StoreTapPeriodSec = 0.9f;

        // Store offset deliberately SOUTH-WEST of the meet point: the
        // PlayerRoom exit portal sits on the opposite (north) side, and a
        // client wizard walking into it fires a client-initiated level
        // transition — the F4-owned relay-load phase-2 race this scenario
        // must not provoke (KNOWN BUG, see PROGRESS.md).
        private const float StoreOffsetX = -3.5f;
        private const float StoreOffsetY = -3.5f;
        private const float StoreArriveDist = 0.8f;
        private const float StoreStopDist = 0.5f;
        private const float StoreTapDist = 1.1f;   // tap while inside trigger range
        private const float DiagPeriodSec = 2f;

        private const float HealBaselineFraction = 0.5f;

        // Fixed real item ids (the game's own static constants): one dropped as
        // ground relic, a DIFFERENT one sold by the store mirror — keeps both
        // inventory assertions simple ContainsItem checks with no counting.
        private static readonly string RelicId = DoctorVial.staticID;
        private static readonly string StoreItemId = CritHealChanceUp.staticID;

        private readonly IScenarioHost _host;
        private readonly ScenarioTimeline _timeline;
        private Phase _phase = Phase.Boot;
        private float _phaseStart;
        private float _nextRetry;
        private float _setupT0;
        private bool _gameStarted;
        private bool _relayRetried;
        private bool _dropped;
        private bool _storeSpawned;
        private bool _endMarkerSent;
        private bool _baselineCaptured;
        private bool _paritySent;
        private bool _lootCaptureSent;
        private float _nextDiag;
        private GameObject _storeMirror;

        // Rendezvous + baseline handshake share the relayed-edge mechanism.
        private int _heartbeatPhase;
        private float _lastHeartbeat = -10f;
        private int _heartbeatsSent;

        // Loot-leg Interact tap state machine (press poll -> release poll).
        private int _lootTapPhase;
        private float _lastLootTap = -10f;

        // Store engagement (provider steers + taps until bought/gone).
        private bool _storeEngaged;
        private int _storeTapPhase;
        private float _lastStoreTap = -10f;

        // Pre-drop baselines — captured on BOTH roles inside the same
        // damage→drop window guaranteed by BaselineHandshake.
        private int _goldBefore;
        private int _levelGoldBefore;
        private int _hpBefore;
        private Vector2 _meetPos;
        private Vector2 _storePos;

        public string[] RequiredTags =>
            new[]
            {
                "F7.pickup.gold-relay",
                "F7.pickup.gold-apply",
                "F7.pickup.heal-relay",
                "F7.pickup.heal-apply",
                "F7.pickup.item-relay",
                "F7.pickup.item-apply",
                "F7.inject.remote-world-action",
                "F7.store.scope-open",
                "F7.store.buy-owned",
                "F7.store.buy-relay",
                "F7.store.buy-apply",
                "F7.scenario.teleported",
                "F7.scenario.baseline-captured",
                "F7.scenario.dropped",
                "F7.scenario.loot-interact",
                "F7.scenario.loot-settled",
                "F7.scenario.store-spawned",
                "F7.scenario.store-walk",
                "F7.scenario.capture-marker",
            };

        public string[] ResidueTags => ResidueTags_;

        internal static readonly string[] ResidueTags_ =
        {
            // Banker trade + doctor prescription relays execute only inside
            // their NPC dialog FSMs (multi-step Confirm sequences) — not
            // reachable from a PlayerRoom scenario without scripting whole
            // dialog trees. They share the LootEvent apply path proven here.
            "F7.npc.banker-relay",
            "F7.npc.banker-apply",
            "F7.npc.doctor-relay",
            "F7.npc.doctor-apply",
            // Platinum pickups spawn from banker bonuses/enemy tables; no plat
            // source exists in this PlayerRoom setup.
            "F7.pickup.plat-relay",
            "F7.pickup.plat-apply",
            // Negative-path site: fires only when a relayed event names a slot
            // whose local player is missing (disconnect races).
            "F7.apply.missing-slot-throttled",
        };

        public CoopLootPickup(IScenarioHost host)
        {
            _host = host;
            _timeline = new ScenarioTimeline();
            DebugMarkers.Ensure(_host.ScenarioName, _host.IsHostRole ? "host" : "client");
            InputCapture.SetScriptedProvider(PollScriptedInput);
            CoverageProbe.Hit(_host.IsHostRole ? "F1.scenario.setup-host" : "F1.scenario.setup-client");
        }

        // ── Scripted provider ────────────────────────────────────────────────
        // Three disjoint legs, each gated on an explicit scenario phase so no
        // leg ever leaks edges into another's window:
        //   heartbeat  (DrivePending, client): rendezvous + baseline ack edges
        //   loot taps  (LootSettle,   client): Interact edges for the relic
        //   store walk (engaged,      client): closed-loop steer + Interact taps
        private InputState PollScriptedInput()
        {
            var state = new InputState();
            if (_host.IsHostRole) return state;
            if (_phase == Phase.DrivePending) PollHeartbeat(state);
            else if (_phase == Phase.LootSettle) PollLootTaps(state);
            if (_storeEngaged) PollStoreEngagement(state);
            return state;
        }

        private void PollHeartbeat(InputState state)
        {
            if (_heartbeatPhase == 1)
            {
                state.PressedButtons.Add(HeartbeatButton);
                state.HeldButtons.Add(HeartbeatButton);
                _heartbeatPhase = 2;
                return;
            }
            if (_heartbeatPhase == 2)
            {
                state.ReleasedButtons.Add(HeartbeatButton);
                _heartbeatPhase = 0;
            }
        }

        // Relic taps: the relic is snapped to the meet point host-side (client
        // cannot see host-only objects to navigate to it), so standing taps
        // reach its interact hitbox through the relayed-edge path.
        private void PollLootTaps(InputState state)
        {
            if (_lootTapPhase == 0 && Time.unscaledTime - _lastLootTap >= LootTapPeriodSec)
            {
                _lootTapPhase = 1;
                _lastLootTap = Time.unscaledTime;
            }
            if (_lootTapPhase == 1)
            {
                state.PressedButtons.Add("Interact");
                state.HeldButtons.Add("Interact");
                _lootTapPhase = 2;
                CoverageProbe.Hit("F7.scenario.loot-interact");
                return;
            }
            if (_lootTapPhase == 2)
            {
                state.ReleasedButtons.Add("Interact");
                _lootTapPhase = 0;
            }
        }

        private void PollStoreEngagement(InputState state)
        {
            var scripts = GameController.playerScripts;
            int own = InputCapture.LocalSlot;
            if (scripts == null || own < 0 || own >= scripts.Length || scripts[own] == null) return;
            var rb = scripts[own].GetComponent<Rigidbody2D>();
            Vector2 pos = rb != null ? rb.position : (Vector2)scripts[own].transform.position;

            // Steer to the store's ACTUAL interact-trigger center (read from
            // our mirror — identical geometry to the peer's copy): the shopper
            // trigger only accepts the wizard's AllyFloorContact feet collider
            // inside that area, so center-distance aiming is not precise enough.
            Vector2 target = _storePos;
            float tapRange = StoreTapDist;
            var mirrorStore = _storeMirror != null ? _storeMirror.GetComponent<ItemStoreItem>() : null;
            var trigger = mirrorStore != null ? mirrorStore.promptTrigger : null;
            if (trigger != null && trigger.enabled)
            {
                Bounds b = trigger.bounds;
                target = new Vector2(b.center.x, b.center.y);
                tapRange = Mathf.Max(0.2f, Mathf.Min(b.extents.x, b.extents.y) * 0.5f);
            }

            float dist = (target - pos).magnitude;
            if (dist > StoreStopDist * 0.6f)
            {
                // Full speed far out, creep when close so we stop inside the
                // store's (tight) ItemInteractTrigger.
                state.MoveVector = (target - pos).normalized *
                    (dist > StoreArriveDist ? 1f : 0.35f);
            }
            if (dist <= tapRange)
            {
                // Stand ground / creep and tap Interact until Buy lands.
                TapInteract(state);
            }
        }

        private void TapInteract(InputState state)
        {
            if (_storeTapPhase == 0 && Time.unscaledTime - _lastStoreTap >= StoreTapPeriodSec)
            {
                _storeTapPhase = 1;
                _lastStoreTap = Time.unscaledTime;
            }
            if (_storeTapPhase == 1)
            {
                state.PressedButtons.Add("Interact");
                state.HeldButtons.Add("Interact");
                _storeTapPhase = 2;
                CoverageProbe.Hit("F7.scenario.store-walk");
                return;
            }
            if (_storeTapPhase == 2)
            {
                state.ReleasedButtons.Add("Interact");
                _storeTapPhase = 0;
            }
        }

        public void Tick(float now)
        {
            switch (_phase)
            {
                case Phase.Boot: TickBoot(now); break;
                case Phase.AwaitConnect: TickAwaitConnect(now); break;
                case Phase.Setup: TickSetup(now); break;
                case Phase.DrivePending: TickDrivePending(now); break;
                case Phase.Teleport: TickTeleport(now); break;
                case Phase.BaselineHandshake: TickBaselineHandshake(now); break;
                case Phase.DropLoot: TickDropLoot(now); break;
                case Phase.LootSettle: TickLootSettle(now); break;
                case Phase.StoreSpawn: TickStoreSpawn(now); break;
                case Phase.StoreWalk: TickStoreWalk(now); break;
                case Phase.StoreSettle: TickStoreSettle(now); break;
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
            bool ready = BothWizardsReady(scripts) && !LoadingScreen.loading;
            if (ready)
            {
                _host.Pass("puppets-ready", $"slots present in {Application.loadedLevelName}");
                EnterPhase(Phase.DrivePending, now);
                return;
            }
            if (now - _phaseStart > SetupTimeoutSec + ConnectTimeoutSec)
            {
                _host.Fail("puppets-ready", DescribeSetupState(scripts));
                _host.Finish();
            }
        }

        private void TickDrivePending(float now)
        {
            if (!_host.IsHostRole)
            {
                var scripts = GameController.playerScripts;
                if (BothWizardsReady(scripts) && now - _lastHeartbeat >= HeartbeatSec)
                {
                    _lastHeartbeat = now;
                    _heartbeatPhase = 1;
                    _heartbeatsSent++;
                    if (_heartbeatsSent == 1) CoverageProbe.Hit("F1.scenario.ready-heartbeat");
                }
                if (_heartbeatsSent >= 3) EnterPhase(Phase.Teleport, now);
                return;
            }
            if (NetManager.RemoteInputs[1].PressedButtons.Contains(HeartbeatButton))
            {
                CoverageProbe.Hit("F1.scenario.rendezvous-met");
                EnterPhase(Phase.Teleport, now);
                return;
            }
            if (now - _phaseStart > RendezvousTimeoutSec)
            {
                _host.Fail("rendezvous", $"no relayed heartbeat within {RendezvousTimeoutSec}s — starting anyway");
                EnterPhase(Phase.Teleport, now);
            }
        }

        // HOST parks its own wizard 14u west (single-collector geometry: only
        // slot 1 stays inside the pickups' homing/interact range), pre-damages
        // slot 1 to a known fraction, then captures ITS baselines and waits for
        // the client's relayed baseline-ack edge before dropping anything.
        // CLIENT mirrors: waits for the stream to settle, derives meet/store
        // positions from its own body, captures the SAME baseline window, then
        // sends one Confirm edge as the ack.
        private void TickTeleport(float now)
        {
            var scripts = GameController.playerScripts;
            int own = _host.IsHostRole ? 1 : InputCapture.LocalSlot;
            if (scripts == null || scripts.Length < 2 || scripts[0] == null || scripts[1] == null) return;

            if (_host.IsHostRole)
            {
                var rb1 = scripts[1].GetComponent<Rigidbody2D>();
                _meetPos = rb1 != null ? rb1.position : (Vector2)scripts[1].transform.position;
                _storePos = _meetPos + new Vector2(0f, StoreOffsetY);

                var rb0 = scripts[0].GetComponent<Rigidbody2D>();
                if (rb0 != null) { rb0.position = _meetPos + new Vector2(-14f, 0f); rb0.velocity = Vector2.zero; }

                int maxHp = Mathf.Max(1, (int)scripts[1].health.healthStat.ModifiedValue);
                scripts[1].health.CurrentHealthValue = Mathf.CeilToInt(maxHp * HealBaselineFraction);
                CaptureBaselines(scripts[own]);
                CoverageProbe.Hit("F7.scenario.teleported");
                _host.Pass("teleported", $"meet=({_meetPos.x:F1},{_meetPos.y:F1}) hp1={_hpBefore} gold={_goldBefore}");
                EnterPhase(Phase.BaselineHandshake, now);
                return;
            }

            if (now - _phaseStart < TeleportSettleSec || _baselineCaptured) return;
            _baselineCaptured = true;
            var rbOwn = scripts[own].GetComponent<Rigidbody2D>();
            _meetPos = rbOwn != null ? rbOwn.position : (Vector2)scripts[own].transform.position;
            _storePos = _meetPos + new Vector2(0f, StoreOffsetY);
            CaptureBaselines(scripts[own]);
            CoverageProbe.Hit("F7.scenario.baseline-captured");
            Plugin.Log.LogInfo($"[AUTOTEST-ECONOMY] baseline role=client hp={_hpBefore} gold={_goldBefore} " +
                $"meet=({_meetPos.x:F1},{_meetPos.y:F1})");
            PickupSyncPatch.SendScenarioAck(); // deterministic: host may drop now
            EnterPhase(Phase.BaselineHandshake, now);
        }

        private void CaptureBaselines(Player collector)
        {
            _hpBefore = collector.health.CurrentHealthValue;
            _goldBefore = Player.goldWallet.balance;
            _levelGoldBefore = GameController.levelGold;
            _baselineCaptured = true;
        }

        // HOST: hold drops until the client's relayed ack edge proves BOTH
        // baselines are captured (the client sent one Confirm on capture).
        private void TickBaselineHandshake(float now)
        {
            if (_host.IsHostRole)
            {
                if (PickupSyncPatch.ScenarioAckReceived)
                {
                    _host.Pass("baseline-handshake", "client baseline ack received (reliable LootEvent) — dropping loot");
                    EnterPhase(Phase.DropLoot, now);
                    return;
                }
                if (now - _phaseStart > BaselineTimeoutSec)
                {
                    _host.Fail("baseline-handshake", $"no client ack within {BaselineTimeoutSec}s — dropping anyway");
                    EnterPhase(Phase.DropLoot, now);
                }
                return;
            }
            // Client: ack is sent — proceed immediately (the host may already
            // be dropping; every second here delays the whole session).
            EnterPhase(Phase.DropLoot, now);
        }

        // HOST drops REAL loot through the game's own spawners. Values roll
        // host-side only; peers learn every grant through LootEvent relays.
        private void TickDropLoot(float now)
        {
            if (!_host.IsHostRole)
            {
                EnterPhase(Phase.LootSettle, now); // client observes via relays
                return;
            }
            if (now - _phaseStart < DropDelaySec) return;
            if (_dropped) return;
            _dropped = true;
            LootManager.DropGold(new Vector3(_meetPos.x, _meetPos.y, 0f), 30);
            LootManager.DropHealth(new Vector3(_meetPos.x, _meetPos.y, 0f), 1);
            LootManager.DropItem(new Vector3(_meetPos.x, _meetPos.y, 0f), 1, RelicId, randomLoc: false);
            // Snap the relic onto the meet point: DropItem scatters <= ~1.5u,
            // outside the interact hitbox of a standing wizard, and the client
            // cannot navigate to it (host-only object). Deterministic geometry
            // keeps the interact test honest.
            foreach (var relic in Object.FindObjectsOfType<ItemDrop>())
            {
                if (relic == null || !relic.gameObject.activeInHierarchy) continue;
                if (((Vector2)relic.transform.position - _meetPos).sqrMagnitude > 9f) continue;
                relic.transform.position = new Vector3(_meetPos.x, _meetPos.y, relic.transform.position.z);
                var rb = relic.GetComponent<Rigidbody2D>();
                if (rb != null) { rb.position = _meetPos; rb.velocity = Vector2.zero; }
            }
            CoverageProbe.Hit("F7.scenario.dropped");
            _host.Pass("loot-dropped", $"gold=30 value, 1 health orb, 1 relic ({RelicId})");
            EnterPhase(Phase.LootSettle, now);
        }

        private void TickLootSettle(float now)
        {
            DebugMarkers.StatusText = $"phase=loot-settle t={now - _phaseStart:F1}s/{LootSettleSec:F0}s";
            if (!_lootCaptureSent && now - _phaseStart >= LootSettleSec * 0.6f)
            {
                _lootCaptureSent = true;
                EmitCaptureMarker("loot-end");
            }
            if (now - _phaseStart >= LootSettleSec)
            {
                CoverageProbe.Hit("F7.scenario.loot-settled");
                LogEconomyState("post-loot");
                EnterPhase(Phase.StoreSpawn, now);
            }
        }

        // BOTH instances instantiate the REAL store prefab pinned to the same
        // fixed item id — the SpawnApplier deterministic-replay pattern.
        private void TickStoreSpawn(float now)
        {
            if (!_storeSpawned)
            {
                _storeSpawned = true;
                try
                {
                    var prefab = ItemStoreItem.Prefab;
                    if (prefab == null) throw new System.InvalidOperationException("ItemStoreItem.Prefab null");
                    _storeMirror = Object.Instantiate(
                        prefab, new Vector3(_storePos.x, _storePos.y, 0f), Quaternion.identity);
                    AccessTools.Field(typeof(ItemStoreItem), "itemID")
                        .SetValue(_storeMirror.GetComponent<ItemStoreItem>(), StoreItemId);
                    CoverageProbe.Hit("F7.scenario.store-spawned");
                    _host.Pass("store-spawned", $"ItemStoreItem({StoreItemId}) at ({_storePos.x:F1},{_storePos.y:F1})");
                }
                catch (System.Exception e)
                {
                    _host.Fail("store-spawned", $"store instantiation threw: {e.Message}");
                    _host.Finish();
                    return;
                }
            }
            if (now - _phaseStart >= 2f)
            {
                if (_host.IsHostRole) EnterPhase(Phase.StoreSettle, now);
                else { _storeEngaged = true; EnterPhase(Phase.StoreWalk, now); }
            }
        }

        private void TickStoreWalk(float now)
        {
            DebugMarkers.StatusText = "phase=store-walk";
            if (now - _phaseStart >= _nextDiag)
            {
                _nextDiag = now + DiagPeriodSec;
                var scripts0 = GameController.playerScripts;
                int own0 = InputCapture.LocalSlot;
                Vector2 pos0 = Vector2.zero;
                if (scripts0 != null && own0 >= 0 && own0 < scripts0.Length && scripts0[own0] != null)
                {
                    var rb0 = scripts0[own0].GetComponent<Rigidbody2D>();
                    pos0 = rb0 != null ? rb0.position : (Vector2)scripts0[own0].transform.position;
                }
                Plugin.Log.LogInfo($"[AUTOTEST-DIAG] store-walk pos=({pos0.x:F1},{pos0.y:F1}) " +
                    $"store=({_storePos.x:F1},{_storePos.y:F1}) dist={Vector2.Distance(pos0, _storePos):F2} " +
                    $"storesNear={CountStoresNear(_storePos, 3f)} scope={NpcOwnershipPatch.LocalNpcScope} " +
                    $"scene={Application.loadedLevelName} " +
                    $"scripts={(scripts0 == null ? "null" : scripts0.Length + "/" + CountNonNull(scripts0))}");
            }
            // Success: the owned purchase landed locally (grant present).
            var scripts = GameController.playerScripts;
            int own = InputCapture.LocalSlot;
            bool bought = scripts != null && own >= 0 && own < scripts.Length && scripts[own] != null
                && scripts[own].inventory.ContainsItem(StoreItemId);
            if (!bought && now - _phaseStart < StoreStartTimeoutSec) return;

            _storeEngaged = false;
            if (bought)
            {
                _host.Pass("store-bought", $"client-owned Buy executed after {now - _phaseStart:F1}s");
                EnterPhase(Phase.StoreSettle, now);
            }
            else
            {
                _host.Fail("store-bought", $"purchase never landed within {StoreStartTimeoutSec}s");
                FinishClientLeg(now);
            }
        }

        private void TickStoreSettle(float now)
        {
            DebugMarkers.StatusText = "phase=store-settle";
            // HOST: all world-pickup sends are done by now — publish parity,
            // then hold the session open until the client finishes its own
            // assertions (tearing down early would destroy its end-state).
            if (_host.IsHostRole && !_paritySent)
            {
                _paritySent = true;
                PickupSyncPatch.SendParityReport();
            }
            bool clientDone = !_host.IsHostRole || PickupSyncPatch.ScenarioDoneReceived;
            float deadline = StoreSettleSec + (clientDone ? 0f : ClientDoneGraceSec);
            if (now - _phaseStart < deadline) return;

            if (!_host.IsHostRole) PickupSyncPatch.SendScenarioDone();
            EmitCaptureMarker("store-end");
            LogEconomyState("post-store");
            EnterPhase(Phase.Asserting, now);
        }

        // Client-side early exit (failed leg): signal done, then assert so the
        // failure evidence still lands in both transcripts.
        private void FinishClientLeg(float now)
        {
            PickupSyncPatch.SendScenarioDone();
            EmitCaptureMarker("store-end");
            LogEconomyState("post-store");
            EnterPhase(Phase.Asserting, now);
        }
        private void RunAssertions()
        {
            DebugMarkers.StatusText = "phase=assert";
            if (!_endMarkerSent)
            {
                _endMarkerSent = true;
                EmitCaptureMarker("assert");
            }
            var scripts = GameController.playerScripts;
            int own = _host.IsHostRole ? 1 : InputCapture.LocalSlot; // the collector slot
            if (scripts == null || own >= scripts.Length || scripts[own] == null)
            {
                _host.Fail("loot-state", $"collector slot {own} has no player at assertion time");
                _host.Finish();
                return;
            }

            // ── 1. GOLD: wallet delta positive and level/total agree. Cross-
            // instance equality is proven from the paired transcript values. ──
            int goldDelta = Player.goldWallet.balance - _goldBefore;
            int levelDelta = GameController.levelGold - _levelGoldBefore;
            if (goldDelta > 0 && levelDelta == goldDelta)
                _host.Pass("gold-state", $"delta={goldDelta} balance={Player.goldWallet.balance}");
            else
                _host.Fail("gold-state", $"delta={goldDelta} levelDelta={levelDelta} (expected positive + equal)");

            // ── 2. HEALTH: exact heal delta on the collector slot. ───────────
            int hpNow = scripts[own].health.CurrentHealthValue;
            int healExpected = PickupSyncPatch.LastRelayedHealAmount;
            int hpDelta = hpNow - _hpBefore;
            if (healExpected > 0 && hpDelta == healExpected)
                _host.Pass("heal-state", $"hp {_hpBefore} -> {hpNow} (+{hpDelta}, relayed amount {healExpected})");
            else
                _host.Fail("heal-state", $"hp {_hpBefore} -> {hpNow} (delta {hpDelta}, expected {healExpected})");

            // ── 3. RELIC: inventory contains the fixed id on BOTH instances. ──
            bool hasRelic = scripts[own].inventory.ContainsItem(RelicId);
            if (hasRelic) _host.Pass("relic-state", $"{RelicId} present in slot {own} inventory");
            else _host.Fail("relic-state", $"{RelicId} MISSING from slot {own} inventory");

            // ── 4. RACE SAFETY: host sent == client applied (parity report),
            // and no phantom ground items remain near the meet point. ────────
            int sent = PickupSyncPatch.StatSentTotal;
            int applied = PickupSyncPatch.StatAppliedTotal;
            if (_host.IsHostRole)
            {
                if (sent >= 3) _host.Pass("event-parity-host", $"relayed {sent} loot events; client must apply exactly {sent}");
                else _host.Fail("event-parity-host", $"only {sent} loot events relayed (expected >= 3)");
            }
            else
            {
                int reported = PickupSyncPatch.LastParitySentTotal;
                if (reported >= 3 && applied == reported)
                    _host.Pass("event-parity-client", $"applied {applied} == host-reported {reported}");
                else
                    _host.Fail("event-parity-client", $"applied {applied} vs host-reported {reported}");
            }
            int leftovers = CountActivePickupsNear(_meetPos, 4f);
            if (leftovers == 0) _host.Pass("no-phantom-items", "zero active pickup objects near the meet point");
            else _host.Fail("no-phantom-items", $"{leftovers} pickup object(s) still active near the meet point");

            // ── 5. STORE: purchased id present on BOTH instances and no store
            // item object survives on EITHER. ────────────────────────────────
            bool storeBought = scripts[own].inventory.ContainsItem(StoreItemId);
            if (storeBought) _host.Pass("store-state", $"{StoreItemId} present in slot {own} inventory after the client-owned purchase");
            else _host.Fail("store-state", $"{StoreItemId} MISSING on this instance after the client-owned purchase");

            int survivingStores = CountStoresNear(_storePos, 3f);
            if (survivingStores == 0) _host.Pass("store-consumed", "no store item object survives on this instance");
            else _host.Fail("store-consumed", $"{survivingStores} store item object(s) survived on this instance");

            _host.Finish();
        }

        private static bool BothWizardsReady(Player[]? scripts)
        {
            if (scripts == null) return false;
            string scene = Application.loadedLevelName;
            if (scene == "InitialLoad" || scene == "TitleScreen") return false;
            int own = InputCapture.LocalSlot;
            if (own < 0 || own >= scripts.Length) return false;
            int other = own == 0 ? 1 : 0;
            if (other >= scripts.Length) return false;
            return scripts[own] != null && scripts[other] != null;
        }

        private static string DescribeSetupState(Player[]? scripts)
        {
            return "wizards missing after timeout: "
                + $"scene={Application.loadedLevelName}"
                + $", scripts={(scripts == null ? "null" : scripts.Length.ToString())}";
        }

        private static int CountNonNull(Player[] scripts)
        {
            int count = 0;
            foreach (var s in scripts) if (s != null) count++;
            return count;
        }

        private static int CountActivePickupsNear(Vector2 center, float radius)
        {
            int count = 0;
            float r2 = radius * radius;
            foreach (var g in Object.FindObjectsOfType<Gold>())
                if (g != null && g.gameObject.activeSelf && ((Vector2)g.transform.position - center).sqrMagnitude <= r2)
                    count++;
            foreach (var h in Object.FindObjectsOfType<HealthPowerup>())
                if (h != null && h.gameObject.activeSelf && ((Vector2)h.transform.position - center).sqrMagnitude <= r2)
                    count++;
            foreach (var i in Object.FindObjectsOfType<ItemDrop>())
                if (i != null && i.gameObject.activeSelf && ((Vector2)i.transform.position - center).sqrMagnitude <= r2)
                    count++;
            return count;
        }

        private static int CountStoresNear(Vector2 center, float radius)
        {
            int count = 0;
            foreach (var s in Object.FindObjectsOfType<ItemStoreItem>())
                if (s != null && s.gameObject != null && ((Vector2)s.transform.position - center).sqrMagnitude <= radius * radius)
                    count++;
            return count;
        }

        // Per-instance economy summary — paired-transcript equality evidence.
        private void LogEconomyState(string tag)
        {
            Plugin.Log.LogInfo(
                $"[AUTOTEST-ECONOMY] {tag} role={(_host.IsHostRole ? "host" : "client")} " +
                $"gold={Player.goldWallet.balance} levelGold={GameController.levelGold} " +
                $"totalGold={GameController.totalGold} sent={PickupSyncPatch.StatSentTotal} " +
                $"applied={PickupSyncPatch.StatAppliedTotal}");
        }

        // HOST bootstrap — verbatim coop-move-smoke ordering guards.
        private void SetupHostSide(float now)
        {
            if (!_gameStarted)
            {
                var ts = Object.FindObjectOfType<TitleScreen>();
                if (ts == null) return;
                GameController.coopOn = true;
                ts.StartGame(loadPvP: false);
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
                    NetManager.SendMsg(MsgType.RoomTransition,
                        System.Text.Encoding.UTF8.GetBytes(scene));
                    _host.Pass("relay-rebroadcast", $"re-sent RoomTransition({scene}) as backstop");
                }
            }
            if (now - _setupT0 < P1SpawnDelaySec) return;
            if (GameController.p1Joined) return;
            if (now < _nextRetry) return;
            _nextRetry = now + SpawnRetrySec;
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
                _host.Pass("host-wizard-spawned", "P1 panel SpawnPlayer executed (real join path)");
            }
            catch (System.Exception e)
            {
                _host.Fail("host-wizard-spawned", $"panel join threw: {e.Message}");
                _host.Finish();
            }
        }

        private void EmitCaptureMarker(string label)
        {
            CoverageProbe.Hit("F7.scenario.capture-marker");
            Plugin.Log.LogInfo($"[AUTOTEST-CAPTURE] label={label}");
        }
    }
}
#endif
