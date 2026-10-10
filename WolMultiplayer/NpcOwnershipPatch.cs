using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // Ownership-based interaction routing (replaces all scene classification).
    //
    // Interactions split into two classes:
    //  - WORLD interactables (chests, portals, ground loot): host-exclusive.
    //    Interact/Confirm are relayed and execute once, on the host; results
    //    propagate via the sync channels. The client never runs them locally.
    //  - NPC flows (dialogues, Tomi/arcana selector, wardrobe, ...): run on the
    //    OWNING instance of the interacting player — host for P1, client for P2 —
    //    in ANY scene (hub, versus lobby, mid-run doctor). Resulting state changes
    //    flow through the ownership sync channels (PlayerConfigSync et al).
    //
    // F7 ADDITIONS — NPC economy sync:
    //  - STORES are owner-executed like NPC flows: StoreItem.Update raises
    //    LocalNpcScope on the client so its OWN Interact edges reach the vanilla
    //    shopper poll, and StoreItem.Buy is gated to the buyer's owning
    //    instance (owner-of-interaction wins; the other instance can never
    //    double-execute). The successful purchase is relayed as OBSERVED WALLET
    //    DELTAS + grant descriptor (PickupSyncPatch.KindStoreBuy) — immune to
    //    sale-price RNG divergence between instances — and the receiver replays
    //    wallet/grant mutations and consumes its mirrored store object.
    //  - BANKER / DOCTOR mid-run flows run owner-side already; their discrete
    //    results (plat trade, prescription items) are diffed/observed here and
    //    relayed through the same LootEvent channel.
    //
    // All NPC subclasses funnel their interaction input reads through Npc.Update
    // (verified: every interactive subclass calls base.Update; NpcWizard's Update
    // overrides are nested FSM-state classes, not the NPC itself).
    //
    // NOT attribute-patched — applied deferred (PROGRESS.md rule 3).
    internal static class NpcOwnershipPatch
    {
        // True while Npc.Update (or an owned StoreItem.Update) is processing
        // this instance's own player. The input injector answers Interact/
        // Confirm from local input ONLY inside this scope; everywhere else on
        // the client they stay relay-only, so world interactables can never
        // double-execute.
        internal static bool LocalNpcScope;

        internal static bool UpdatePrefix(Npc __instance)
        {
            if (!NetManager.IsConnected) return true;
            var p = __instance.player;
            if (p == null) return true;

            int ownSlot = NetManager.OwnSlot >= 0 ? NetManager.OwnSlot : (NetManager.IsHost ? 0 : 1);
            // This NPC flow belongs to whichever instance OWNS that player's slot:
            // slot 0 belongs to the host; every other slot belongs to its client.
            bool remoteOwned = NetManager.IsHost ? p.playerID != 0 : p.playerID != ownSlot;
            if (remoteOwned)
                return false; // this player's NPC flows belong to the other instance

            if (!NetManager.IsHost && p.playerID == ownSlot)
                LocalNpcScope = true;
            return true;
        }

        internal static void UpdatePostfix()
        {
            LocalNpcScope = false;
        }

        // ── Store ownership routing (F7) ─────────────────────────────────────

        // Wallet balances captured at Buy entry — the relay carries the exact
        // observed deltas (final cost AFTER sale mods/pre-buy events). Depth
        // guard: overrides that call base.Buy() run this pair twice; capture
        // is idempotent but only the OUTERMOST postfix may relay.
        private static int _preGoldBalance;
        private static int _prePlatBalance;
        private static int _buyDepth;

        // Client-side store scope: while ANY shopper polls inside
        // StoreItem.Update, the own-slot device may answer Interact locally
        // (the vanilla shopper loop only queries devices of players actually
        // in this store's trigger, so a raised scope cannot leak an edge to
        // anything else). Execution itself stays guarded by the Buy gate.
        private static float _lastShopperDiag;

        internal static bool StoreUpdatePrefix(StoreItem __instance)
        {
            if (!NetManager.IsConnected || NetManager.IsHost) return true;
            LocalNpcScope = true;
            PickupSyncPatch.CoverageHit("F7.store.scope-open");
            // Throttled shopper telemetry — pins "arrived but never a shopper"
            // vs "shopper present but Buy gated" without guessing.
            if (Time.unscaledTime - _lastShopperDiag >= 2f)
            {
                _lastShopperDiag = Time.unscaledTime;
                var shoppers = AccessTools.Field(typeof(StoreItem), "shoppers")
                    ?.GetValue(__instance) as List<Player>;
                int count = shoppers != null ? shoppers.Count : -1;
                string slots = "?";
                if (shoppers != null)
                {
                    var ids = new System.Text.StringBuilder();
                    foreach (var s in shoppers)
                    {
                        if (ids.Length > 0) ids.Append(',');
                        if (s != null) ids.Append(s.playerID); else ids.Append("null");
                    }
                    slots = ids.ToString();
                }
                Plugin.Log.LogInfo($"[Store] Update: shoppers={count} [{slots}] item={__instance.GetType().Name}");
            }
            return true;
        }

        internal static void StoreUpdatePostfix(StoreItem __instance)
        {
            if (!NetManager.IsHost) LocalNpcScope = false;
        }

        // Only the buyer's OWNING instance may execute a purchase (host owns
        // slot 0; each client owns its Welcome-granted slot). __0 positional
        // binding — override parameter names differ from the base's.
        internal static bool StoreBuyPrefix(StoreItem __instance, Player __0)
        {
            if (_buyDepth == 0 && NetManager.IsConnected)
            {
                if (!OwnsPlayer(__0))
                {
                    Plugin.Log.LogInfo($"[Store] Buy suppressed for P{__0?.playerID} — owned by the peer instance");
                    return false;
                }
                _preGoldBalance = Player.goldWallet != null ? Player.goldWallet.balance : 0;
                _prePlatBalance = Player.platWallet != null ? Player.platWallet.balance : 0;
                PickupSyncPatch.CoverageHit("F7.store.buy-owned");
            }
            if (NetManager.IsConnected) _buyDepth++;
            return true;
        }

        internal static void StoreBuyPostfix(StoreItem __instance, Player __0, bool __result)
        {
            if (!NetManager.IsConnected) return;
            _buyDepth--;
            if (_buyDepth > 0 || !__result || __0 == null || !OwnsPlayer(__0)) return;

            int goldOut = _preGoldBalance - (Player.goldWallet != null ? Player.goldWallet.balance : 0);
            int platOut = _prePlatBalance - (Player.platWallet != null ? Player.platWallet.balance : 0);

            byte grant;
            string grantId = string.Empty;
            var itemStore = __instance as ItemStoreItem;
            var skillStore = __instance as SkillStoreItem;
            if (__instance is HealStoreItem)
            {
                grant = PickupSyncPatch.GrantHealAll;
            }
            else if (skillStore != null)
            {
                // Skill grants ride PlayerConfigSync's loadout snapshot diff on
                // both directions; we still relay the wallet impact.
                grant = PickupSyncPatch.GrantSkill;
                grantId = skillStore.skillID ?? string.Empty;
            }
            else if (itemStore != null)
            {
                grant = PickupSyncPatch.GrantItem;
                grantId = itemStore.ID ?? string.Empty;
            }
            else
            {
                grant = PickupSyncPatch.GrantNone; // outfits etc. ride ConfigSync
            }

            byte slot = (byte)__0.playerID;
            PickupSyncPatch.CoverageHit("F7.store.buy-relay");
            Plugin.Log.LogInfo($"[Store] P{slot} bought {__instance.GetType().Name} " +
                $"(gold -{goldOut}, plat -{platOut}, grant={grant} '{grantId}') — relaying");
            PickupSyncPatch.SendEvent(PickupSyncPatch.KindStoreBuy, slot, w =>
            {
                w.Write(goldOut);
                w.Write(platOut);
                w.Write(grant);
                w.Write(grantId ?? string.Empty);
            });
        }

        // Receiver side of KindStoreBuy (called from PickupSyncPatch.ApplyEvent).
        internal static int StoreApplyCount; // AutoTest oracle: relays applied here

        internal static void ApplyStoreBuy(byte slot, Player player, BinaryReader r)
        {
            StoreApplyCount++;
            int goldOut = r.ReadInt32();
            int platOut = r.ReadInt32();
            byte grant = r.ReadByte();
            string grantId = r.ReadString();

            if (goldOut > 0 && Player.goldWallet != null) Player.goldWallet.Withdraw(goldOut);
            if (platOut > 0 && Player.platWallet != null) Player.platWallet.Withdraw(platOut);

            switch (grant)
            {
                case PickupSyncPatch.GrantItem:
                    if (player != null && player.inventory != null)
                        player.inventory.AddItem(grantId, showNotice: true);
                    break;
                case PickupSyncPatch.GrantSkill:
                    Plugin.Log.LogInfo($"[Store] Skill grant '{grantId}' left to PlayerConfigSync reconciliation");
                    break;
                case PickupSyncPatch.GrantHealAll:
                    HealAllPlayers();
                    break;
            }
            ConsumeNearestStoreMirror(player, grantId);
            PickupSyncPatch.CoverageHit("F7.store.buy-apply");
            Plugin.Log.LogInfo($"[Loot] Applied store buy for P{slot} (gold -{goldOut}, plat -{platOut}, grant={grant} '{grantId}')");
        }

        // HealStoreItem heals every active player by max(50, %of max HP scaled
        // by its private per-instance fields — which do not exist on this
        // instance after the buyer destroyed the item). Replay the vanilla
        // FLOOR value (50) per player; the amount is logged on both sides so
        // divergence stays diagnosable.
        private static void HealAllPlayers()
        {
            var players = GameController.activePlayers;
            if (players == null) return;
            foreach (var p in players)
            {
                if (p == null || p.fsm.currentStateName == "Dead") continue;
                if (p.health.CurrentHealthValue <= 0) continue;
                p.health.RestoreHealth(50);
                Plugin.Log.LogInfo($"[Store] HealAll replay: P{p.playerID} hp={p.health.CurrentHealthValue}");
            }
        }

        // The buying instance destroyed its store object inside Buy(); the
        // receiver destroys ITS mirror copy — same id preferred, else nearest
        // to the buyer within a small radius (ids can diverge because each
        // instance rolls its own store stock).
        private static void ConsumeNearestStoreMirror(Player player, string grantId)
        {
            Vector2 origin = player != null ? (Vector2)player.transform.position : Vector2.zero;
            ItemStoreItem best = null;
            float bestDist = float.MaxValue;
            foreach (var s in Object.FindObjectsOfType<ItemStoreItem>())
            {
                if (s == null || s.gameObject == null) continue;
                float d = ((Vector2)s.transform.position - origin).sqrMagnitude;
                bool idMatch = s.ID == grantId && !string.IsNullOrEmpty(grantId);
                if (!idMatch && d > 16f) continue; // outside fallback radius
                if (idMatch) d -= 1000f;           // strong preference for id match
                if (d < bestDist) { bestDist = d; best = s; }
            }
            if (best != null)
            {
                Object.Destroy(best.gameObject);
                Plugin.Log.LogInfo($"[Store] Consumed mirrored store item near P{player?.playerID} (id match: {best.ID == grantId})");
            }
        }

        // ── Banker / doctor owner-flow result relays (F7) ────────────────────

        private static int _preBankerGold;
        private static int _preBankerPlat;

        internal static void BankerTradePrefix(BankerNpc __instance)
        {
            _preBankerGold = Player.goldWallet != null ? Player.goldWallet.balance : 0;
            _preBankerPlat = Player.platWallet != null ? Player.platWallet.balance : 0;
        }

        // BankerNpc.TradeGold converts ALL held gold into plat (rate rolled
        // owner-side) — relay the observed plat gain; the peer mirrors the
        // credit AND the full gold drain.
        internal static void BankerTradePostfix(BankerNpc __instance)
        {
            if (!NetManager.IsConnected || __instance == null || __instance.player == null) return;
            int platGained = (Player.platWallet != null ? Player.platWallet.balance : 0) - _preBankerPlat;
            if (platGained <= 0)
            {
                Plugin.Log.LogInfo("[Doctor] Banker trade produced no plat — nothing to relay");
                return;
            }
            byte slot = (byte)__instance.player.playerID;
            PickupSyncPatch.CoverageHit("F7.npc.banker-relay");
            Plugin.Log.LogInfo($"[Banker] P{slot} traded (gold {_preBankerGold} -> " +
                $"{Player.goldWallet.balance}, plat +{platGained}) — relaying");
            PickupSyncPatch.SendEvent(PickupSyncPatch.KindBanker, slot, w => w.Write(platGained));
        }

        internal static void DoctorPrescriptionPrefix(DoctorNpc __instance)
        {
            _prePrescriptionItems.Clear();
            var player = __instance.player;
            if (player == null || player.inventory == null) return;
            foreach (var key in player.inventory.itemDict.Keys)
                _prePrescriptionItems.Add(key);
        }

        // WritePrescription adds exactly one doctor item (and removes a random
        // skill — that half self-heals through PlayerConfigSync's snapshot).
        // Diffing the inventory captures the RESULT without replaying any of
        // the random selection inputs.
        internal static void DoctorPrescriptionPostfix(DoctorNpc __instance)
        {
            if (!NetManager.IsConnected) return;
            var player = __instance != null ? __instance.player : null;
            if (player == null || player.inventory == null) return;
            foreach (var key in player.inventory.itemDict.Keys)
            {
                if (_prePrescriptionItems.Contains(key)) continue;
                byte slot = (byte)player.playerID;
                PickupSyncPatch.CoverageHit("F7.npc.doctor-relay");
                Plugin.Log.LogInfo($"[Doctor] Prescription granted '{key}' to P{slot} — relaying");
                PickupSyncPatch.SendEvent(PickupSyncPatch.KindItem, slot, w => w.Write(key));
            }
            _prePrescriptionItems.Clear();
        }

        private static readonly HashSet<string> _prePrescriptionItems = new HashSet<string>();

        // Receiver side of KindBanker (called from PickupSyncPatch.ApplyEvent):
        // credit the plat, then drain ALL gold exactly like TradeGold does.
        internal static void ApplyBankerTrade(int platGained)
        {
            if (platGained > 0)
            {
                if (Player.platWallet != null)
                    Player.platWallet.Deposit(Mathf.Clamp(platGained, 1, Player.platWallet.maxBalance));
                GameController.levelPlat += platGained;
                GameController.totalPlat += platGained;
            }
            if (Player.goldWallet != null)
                Player.goldWallet.Withdraw(Player.goldWallet.balance);
            PickupSyncPatch.CoverageHit("F7.npc.banker-apply");
            Plugin.Log.LogInfo($"[Loot] Applied banker trade (+{platGained} plat, gold drained)");
        }

        private static bool OwnsPlayer(Player p)
        {
            if (p == null) return false;
            // Host-authoritative purchases: the host sees every slot's inputs
            // authoritatively, so IT executes every Buy natively (any slot) and
            // relays deltas. Clients suppress native buys entirely and apply
            // relays. The old rule (host==slot0 / client==ownSlot) left slots
            // >=2 owned by nobody: vanilla consumed their press via
            // first-match-break, then suppression ate the execution everywhere
            // -> permanently blocked purchases at 3-4 players.
            return NetManager.IsHost;
        }
    }
}

