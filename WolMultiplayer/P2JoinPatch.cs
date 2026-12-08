using HarmonyLib;
using Rewired;
using UnityEngine;
using WolMultiplayer.Network;
#if DEBUG
using WolMultiplayer.AutoTest;
#endif

namespace WolMultiplayer
{
    /// <summary>
    /// When a network client connects, automatically triggers P2 to join
    /// by finding Rewired player 1 and setting up a ChaosInputDevice for them,
    /// then calling SpawnPlayer directly.
    /// </summary>
    [HarmonyPatch(typeof(PlayerCharacterSelectUI), "Update")]
    internal static class P2JoinPatch
    {
        static bool Prefix(PlayerCharacterSelectUI __instance)
        {
            bool online = NetManager.State != ConnectionState.Idle;
            if (online && !NetManager.IsHost)
            {
                // Guests receive both wizard objects from the host stream.
                if (__instance.activated) __instance.Disable(false);
                return false;
            }
            bool remotePanel = online && __instance.playerID > 0;
            if (remotePanel && (!NetManager.IsConnected || !NetManager.IsSlotConnected(__instance.playerID))) return false;
            // Assigned devices are logical pairs; a second physical keyboard is not a Rewired controller.
            if (Devices.AssignedInput.Handles(__instance.playerID)
                && (NetManager.State == ConnectionState.Idle || __instance.playerID == 0))
            {
                if (!__instance.activated || LoadingScreen.loading || Devices.AssignedInput.PanelOpen) return false;
                int slot = __instance.playerID;
                // The native join prompt advertises Space, mapped to Skill1 in Duo.
                if (!Devices.AssignedInput.Button(slot, "Confirm").Down && !Devices.AssignedInput.Button(slot, "Skill1").Down) return false;
                var dev = new ChaosInputDevice(ReInput.players.GetPlayer(slot)); dev.playerID = slot;
                if (ReInput.controllers.Keyboard != null) dev.SetPrimaryController(ReInput.controllers.Keyboard);
                AccessTools.Field(typeof(PlayerCharacterSelectUI), "playerInputDev").SetValue(__instance, dev);
                __instance.SpawnPlayer(); __instance.Disable(false);
                Plugin.Log.LogInfo("[Input] Joined assigned local wizard slot=" + slot + " host=" + NetManager.IsHost);
                return false;
            }
            // Host only: spawn joiners whenever the panel is up, P1 has joined,
            // and they haven't. Not gated on JoinRequested — PvP's ResetStage
            // destroys players and clears p2Joined between rounds, so everyone
            // must auto-rejoin every time.
            // (Client puppets spawn from the PlayerState stream, not from this
            // UI — the client's panels are never activated.)
            if (!NetManager.IsConnected || !NetManager.IsHost) return true;

            bool didSpawn = false;

            // ── Slot 1: the REAL char-select UI path ─────────────────────────
            // Wait for P1 to join first so we don't race ahead of them.
            if (__instance.playerID == 1
                && __instance.activated
                && !GameController.p2Joined
                && GameController.p1Joined)
            {
                Rewired.Player rewiredP1 = ReInput.players.GetPlayer(1);
                if (rewiredP1 == null)
                {
                    Plugin.Log.LogWarning("[Net] Rewired player 1 not found.");
                    return true;
                }

                // Do NOT add a physical controller to rewiredP1.
                // Adding the keyboard here marks it as "assigned" in ClaimController,
                // which blocks P1 from claiming it when they press Confirm to join.
                // InputInjector handles all P2 input from the network instead.
                var inputDev = new ChaosInputDevice(rewiredP1);
                // ROUTING-CRITICAL (2026-08-25): the injector keys off device.playerID.
                // Without this the P2 device keeps playerID=0 -> host routes it as
                // vanilla/original -> P2's puppet reads dead unclaimed Rewired maps and
                // freezes in gameplay.
                inputDev.playerID = 1;
                // The remote player uses a keyboard; without a primary controller the
                // inputScheme defaults to Gamepad and P2's prompts render controller glyphs.
                if (ReInput.controllers.Keyboard != null)
                    inputDev.SetPrimaryController(ReInput.controllers.Keyboard);
                AccessTools.Field(typeof(PlayerCharacterSelectUI), "playerInputDev").SetValue(__instance, inputDev);

                // Call SpawnPlayer directly — bypasses the controllerCount > 0 gate in Update
                // that would otherwise require a physical controller to be assigned.
                Plugin.Log.LogInfo("[Net] Auto-joining P2 via network...");
                AccessTools.Method(typeof(PlayerCharacterSelectUI), "SpawnPlayer").Invoke(__instance, null);
                AccessTools.Method(typeof(PlayerCharacterSelectUI), "Disable").Invoke(__instance, new object[] { false });

                NetManager.ConsumeJoinRequest();
                Plugin.Log.LogInfo("[Net] P2 spawned.");
                didSpawn = true;
            }

            // ── SLOTS 2..N live in TickDirectSpawns() — see it for why they
            //    CANNOT ride this panel's Update (Disable() deactivates the
            //    GameObject, killing Unity Update callbacks after slot 1).

            // Skip the panel's normal Update body only on frames we acted.
            // A host's local buttons must never claim a network-owned join panel,
            // including while it waits for P1 to join or for a peer to reconnect.
            return !remotePanel && !didSpawn;
        }

        // Slots 2..N direct-spawn retry loop — HOST ONLY, called once per frame
        // from Plugin.LateUpdate. Spawned EXACTLY like stream puppets:
        // Player.Spawn + AssignPlayerID + device.playerID set. Gated on a live
        // network peer holding the slot so empty slots stay empty. RE-CHECKED
        // EVERY FRAME (F2): a single shot behind the P2-spawn frame lost any
        // slot whose peer handshake landed late or whose spawn threw transiently
        // — with no retry path. Idempotent via the scripts[s] null-check;
        // re-fires after PvP ResetStage destroys players, same as the P2 path.
        //
        // F2 wave-R3 (HOP-3): AT MOST ONE SPAWN PER FRAME. Placement searches
        // sample Physics2D colliders; a transform-only teleport made in the
        // SAME frame still holds its OLD collider pose, so back-to-back
        // placements double-booked one cell (exact 0.00u stacking,
        // autotest-runs/2026-08-25_12-11-11) or read every candidate blocked
        // and left the wizard at the shared origin (_12-21-47). Spacing spawns
        // across frames lets each body settle before the next search. This loop
        // deliberately does NOT live in the P2JoinPatch prefix anymore: that
        // patch rides PlayerCharacterSelectUI.Update, and Disable() calls
        // SetActive(false) (decompile L175-183) — after slot 1 joins the panel
        // never Updates again, which silently killed all slot-2+ retries when
        // the loop was first serialized (run 2026-08-25_15-52-29).
        internal static void TickDirectSpawns()
        {
            if (!NetManager.IsConnected || !NetManager.IsHost) return;
            if (!GameController.p1Joined) return;

            var scripts = GameController.playerScripts;
            if (scripts == null) return;
            // STRICT ORDER (hub-4 evidence, run 2026-08-25_16-07-23): slots >= 2
            // place only AFTER slot 1 exists. Slot 1 is placed by the vanilla
            // SpawnPlayer tail, which knows nothing of our separation floor — if
            // a direct slot lands first, vanilla later drops slot 1 wherever it
            // likes and the baseline pairwise margin collapses to ~0.01u.
            if (scripts.Length < 2 || scripts[1] == null) return;
            for (int s = 2; s < NetManager.MaxSlots && s < Plugin.MaxPlayersValue; s++)
            {
                if (scripts[s] != null) continue;              // already in-game
                if (!NetManager.IsSlotConnected(s)) continue;  // nobody owns this slot
                SpawnDirectSlot(s);
                break;                                         // one spawn per frame (HOP-3)
            }
        }

        // Direct spawn for one network slot >= 2 plus the pieces the UI path
        // gets natively from SpawnPlayer but this path historically skipped:
        // the active-set refresh (root duo cap) and near-partner placement
        // (CORRECTED ROOT CAUSE: without it slots materialize stacked on the
        // shared PlayerSpawnArea origin with a stale active list).
        private static bool SpawnDirectSlot(int s)
        {
#if DEBUG
            CoverageProbe.Hit("F2.spawn.slot-direct");
#endif
            try
            {
                var dev = new ChaosInputDevice(ReInput.players.GetPlayer(0)); // backing only — queries intercepted
                dev.playerID = s;
                if (ReInput.controllers.Keyboard != null)
                    dev.SetPrimaryController(ReInput.controllers.Keyboard);
                var player = Player.Spawn(dev);
                player.AssignPlayerID(s);

                // Refresh the generalized active set BEFORE the placement
                // search — TeleportToPartner walks activePlayers.
                Player.UpdateActivePlayers();
                PlaceNearPartner(player);

                // C14 guard (diagnostic): a null device here would send Awake
                // down ClaimFreeController -> chaosInputs[Players[playerID]],
                // an out-of-range resolution for slots >= 2. Spawn() always
                // binds ours, so hitting this means something released it.
                if (player.inputDevice == null)
                {
#if DEBUG
                    CoverageProbe.Hit("F2.spawn.device-null-guard");
#endif
                    Plugin.Log.LogError($"[Net] Slot {s} spawned with NULL inputDevice — ClaimFreeController risk.");
                }

                var pos = player.transform.position;
                Plugin.Log.LogInfo($"[Net] Slot {s} wizard spawned host-side at ({pos.x:F1},{pos.y:F1}) " +
                                   $"activePlayers={GameController.activePlayers?.Length.ToString() ?? "null"}");
                return true;
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogError($"[Net] Slot {s} spawn failed: {e.Message}");
                return false;
            }
        }

        // Partner-relative placement, mirroring the tail of the vanilla
        // CharacterSelectUI.SpawnPlayer: teleport next to ANY other active
        // wizard (GetAvailableNearbyLocation randomizes so consecutive slots
        // land apart); second chance + portal effect if the first search fails.
        //
        // F2 wave-R3 (HOP-3): the search samples Physics2D colliders
        // (OverlapCircleNonAlloc, Entity.cs:997-1019) whose poses LAG
        // transform-only teleports — back-to-back placements double-booked a
        // cell (exact stacking, autotest-runs/2026-08-25_12-11-11) or read all
        // candidates blocked (_12-21-47). This game's Unity lacks
        // Physics2D.SyncProfile, so we verify against TRANSFORM truth (written
        // synchronously by TeleportToArea) and redraw: TeleportToPartner
        // re-randomizes per call, so bounded retries find a transform-distinct
        // cell or fail loudly through the residue-tagged fallback.
        private const int MaxPlacementAttempts = 8;
        // Comfortably above the scenario's 0.75u pairwise-separation floor, and
        // ACHIEVABLE on vanilla's placement ring (8 candidates at radius 1.0,
        // Globals.Vector2DirectionalArray) — 1.1u demanded in run
        // 2026-08-25_16-03-00 was geometrically unreachable and everything
        // degraded to the fallback.
        private const float MinPlacementSeparation = 0.95f;

        private static void PlaceNearPartner(Player player)
        {
            for (int attempt = 0; attempt < MaxPlacementAttempts; attempt++)
            {
                if (!player.TeleportToPartner(-1, showSpawnPortal: false, excludeOrigin: true))
                    continue;
                if (!PlacementIsDistinct(player)) continue;
                PoolManager.GetPoolItem<AnimEffect>("TeleportEffect").Play(player.transform.position, string.Empty);
#if DEBUG
                CoverageProbe.Hit("F2.spawn.partner-placed");
#endif
                return;
            }
#if DEBUG
            CoverageProbe.Hit("F2.spawn.partner-fallback");
#endif
            Plugin.Log.LogWarning($"[Net] Slot {player.playerID} placement: {MaxPlacementAttempts} attempts did not separate; accepting vanilla fallback.");
            player.TeleportToPartner(-1, showSpawnPortal: true, excludeOrigin: true);
            PoolManager.GetPoolItem<AnimEffect>("TeleportEffect").Play(player.transform.position, string.Empty);
        }

        // Transform positions are the synchronous truth after a teleport (the
        // physics body catches up later); comparing transforms therefore sees
        // every prior placement immediately, stale colliders notwithstanding.
        private static bool PlacementIsDistinct(Player placed)
        {
            var scripts = GameController.playerScripts;
            if (scripts == null) return true;
            Vector2 pos = placed.transform.position;
            foreach (var p in scripts)
            {
                if (p == null || p == placed) continue;
                if (Vector2.Distance(pos, p.transform.position) < MinPlacementSeparation) return false;
            }
            return true;
        }
    }
}
