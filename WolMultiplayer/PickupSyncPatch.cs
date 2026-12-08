using System.IO;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // ── Loot & economy RESULT relay (LootEvent 0x18, protocol v3) ────────────
    //
    // Generalizes the SkillPickup relay pattern (record the RESULT, never the
    // inputs — LootManager rolls denominations/prices internally per instance,
    // so replaying inputs would desync) across the PickupItem family and the
    // owner-executed economy flows:
    //
    //   WORLD PICKUPS (objects are single-homed on ONE instance — co-op loot
    //   spawning is client-suppressed, NPC flows run owner-side only):
    //     Gold / Platinum / HealthPowerup / ItemDrop collect sites are
    //     postfix-observed on whichever instance physically hosts the object;
    //     the resulting mutation is relayed and the peer replays the SAME
    //     game-level operation on its mirrored state. Single physical object
    //     ⇒ single observation ⇒ the owner-of-interaction wins the race BY
    //     CONSTRUCTION; the loser has neither a local object nor a phantom
    //     grant (the architectural form of the vanilla "already taken" path).
    //
    //   OWNER-FLOW RESULTS (store purchases, banker trade, doctor
    //   prescription): executed on the OWNING instance only (NpcOwnershipPatch)
    //     and relayed as observed WALLET DELTAS + grant descriptors — immune
    //     to sale-price/random-roll divergence between instances.
    //
    // Wire format (after [byte kind][byte slot], little-endian):
    //     KindGold       [int32 value]                  (post-debt credited value)
    //     KindHeal       [int32 healAmount]
    //     KindItem       [string itemID]
    //     KindPlat       [int32 value]
    //     KindStoreBuy   [int32 goldOut][int32 platOut][byte grant][string id]
    //                    grant: 0=None 1=Item 2=Skill(config-synced) 3=HealAll
    //     KindBanker     [int32 platGained]             (+ drains ALL gold)
    //
    // NOT attribute-patched: every patched type sits on game-data static
    // initializers (PROGRESS.md rule 3) — Plugin.EnsureDeferredPatches applies
    // them on first connection.
    internal static class PickupSyncPatch
    {
        internal const byte KindGold = 1;
        internal const byte KindHeal = 2;
        internal const byte KindItem = 3;
        internal const byte KindPlat = 4;
        internal const byte KindStoreBuy = 5;
        internal const byte KindBanker = 6;
        // Host→client summary of its FINAL world-pickup send count; the peer
        // asserts applied == reported at scenario assert time (race-safety:
        // no extra or missing grants). Not counted in the stats itself.
        internal const byte KindParity = 7;

        // Scenario scaffolding (DEBUG-only consumers): a deterministic "client
        // captured its baselines" ack + "client done" signal riding the same
        // reliable channel. Not counted in stats; gameplay code ignores them.
        // Compiled out of Release — never referenced outside AutoTest code.
#if DEBUG
        internal const byte KindScenarioAck = 8;
        internal static bool ScenarioAckReceived;
        internal const byte KindScenarioDone = 9;
        internal static bool ScenarioDoneReceived;
#endif

        internal const byte GrantNone = 0;
        internal const byte GrantItem = 1;
        internal const byte GrantSkill = 2;
        internal const byte GrantHealAll = 3;
        internal const byte GrantSkillUnlock = 4;
        internal const byte GrantRelicUnlock = 5;

        // HealthPowerup.healAmount is private and constant today (25); read it
        // so a game patch that scales it keeps syncing truthfully.
        internal const int FallbackHealAmount = 25;

        // ── Observability + scenario parity counters (per-kind sent/applied) ──
        private static readonly int[] _sentByKind = new int[8];
        private static readonly int[] _appliedByKind = new int[8];
        internal static int StatSentTotal
        {
            get { int t = 0; for (int i = 0; i < _sentByKind.Length; i++) t += _sentByKind[i]; return t; }
        }
        internal static int StatAppliedTotal
        {
            get { int t = 0; for (int i = 0; i < _appliedByKind.Length; i++) t += _appliedByKind[i]; return t; }
        }
        // Heal amount of the most recent heal leg (send OR apply side) so both
        // instances can assert the same expected HP delta.
        internal static int LastRelayedHealAmount;
        // Value carried by the most recent KindParity report (-1 = none yet).
        internal static int LastParitySentTotal = -1;

        // Missing-receiver retry throttle (roadmap unhappy path): a relayed
        // event whose slot has no local player yet is retained per-slot and
        // re-attempted (throttled log) until applied or expired. Bounded: one
        // retained event per slot, hard expiry, cleared on Disconnect.
        private const float RetryHoldSec = 5f;
        private sealed class RetriedEvent
        {
            public byte[] Payload;
            public float ExpiresAt;
        }
        private static readonly RetriedEvent[] _retry = new RetriedEvent[NetManager.MaxSlots];
        private static readonly bool[] _retryWarned = new bool[NetManager.MaxSlots];

        internal static void Reset()
        {
            for (int i = 0; i < _sentByKind.Length; i++) { _sentByKind[i] = 0; _appliedByKind[i] = 0; }
            for (int i = 0; i < _retry.Length; i++) { _retry[i] = null; _retryWarned[i] = false; }
            LastRelayedHealAmount = 0;
            LastParitySentTotal = -1;
#if DEBUG
            ScenarioAckReceived = false;
            ScenarioDoneReceived = false;
#endif
        }

        // ── Send side ────────────────────────────────────────────────────────
        internal static void SendEvent(byte kind, byte slot, System.Action<BinaryWriter> payload)
        {
            if (!NetManager.IsConnected || slot >= NetManager.MaxSlots) return;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(kind);
                w.Write(slot);
                if (payload != null) payload(w);
                w.Flush();
                NetManager.SendMsg(MsgType.LootEvent, ms.ToArray());
            }
            _sentByKind[kind]++;
            if (kind == KindHeal) LogSent("heal", slot);
            else if (kind == KindGold) LogSent("gold", slot);
            else if (kind == KindItem) LogSent("item", slot);
            else if (kind == KindPlat) LogSent("plat", slot);
            else LogSent("kind" + kind, slot);
        }

        private static void LogSent(string what, byte slot) =>
            Plugin.Log.LogInfo($"[Loot] Relayed {what} grant for P{slot} (total sent={StatSentTotal})");

        // Host-side end-of-stream report (see KindParity). Raw send — the
        // report deliberately bypasses the sent/applied counters.
        internal static void SendParityReport()
        {
            if (!NetManager.IsConnected) return;
            int total = StatSentTotal;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(KindParity);
                w.Write((byte)0);
                w.Write(total);
                w.Flush();
                NetManager.SendMsg(MsgType.LootEvent, ms.ToArray());
            }
            Plugin.Log.LogInfo($"[Loot] Parity report sent: {total} world-pickup events");
        }

#if DEBUG
        // Scenario-only ack (KindScenarioAck): raw send, stats untouched.
        internal static void SendScenarioAck()
        {
            if (!NetManager.IsConnected) return;
            SendRawLootEvent(KindScenarioAck);
            Plugin.Log.LogInfo("[Loot] Scenario ack sent");
        }

        // Scenario-only completion signal (KindScenarioDone): raw send.
        internal static void SendScenarioDone()
        {
            if (!NetManager.IsConnected) return;
            SendRawLootEvent(KindScenarioDone);
            Plugin.Log.LogInfo("[Loot] Scenario done sent");
        }

        private static void SendRawLootEvent(byte kind)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(kind);
                w.Write((byte)0);
                w.Flush();
                NetManager.SendMsg(MsgType.LootEvent, ms.ToArray());
            }
        }
#endif

        // ── Observe-and-relay postfix helpers (world pickups) ────────────────

        // Extracts the collecting player from an item trigger collider.
        internal static Player CollectorFromCollider(Collider2D col)
        {
            if (col == null || col.transform.parent == null) return null;
            var p = col.transform.parent.GetComponent<Player>();
            if (p == null && col.transform.parent.parent != null)
                p = col.transform.parent.parent.GetComponent<Player>();
            return p;
        }

        internal static void RelayGoldCollected(Gold gold, Player collector)
        {
            if (gold == null || collector == null) return;
            int slot = collector.playerID;
            int value = gold.value;
            CoverageHit("F7.pickup.gold-relay");
            SendEvent(KindGold, (byte)slot, w => w.Write(value));
        }

        internal static void RelayPlatCollected(Platinum plat, Player collector)
        {
            if (plat == null || collector == null) return;
            CoverageHit("F7.pickup.plat-relay");
            SendEvent(KindPlat, (byte)collector.playerID, w => w.Write(1));
        }

        internal static void RelayHealthUsed(HealthPowerup orb, Player collector)
        {
            if (orb == null || collector == null) return;
            int amount = FallbackHealAmount;
            var f = AccessUtilHealField();
            if (f != null) amount = Mathf.Max(1, (int)f.GetValue(orb));
            LastRelayedHealAmount = amount;
            CoverageHit("F7.pickup.heal-relay");
            SendEvent(KindHeal, (byte)collector.playerID, w => w.Write(amount));
        }

        internal static void RelayItemAcquired(ItemDrop drop, Player collector)
        {
            if (drop == null || collector == null || string.IsNullOrEmpty(drop.itemID)) return;
            CoverageHit("F7.pickup.item-relay");
            string id = drop.itemID;
            SendEvent(KindItem, (byte)collector.playerID, w => w.Write(id));
        }

        private static System.Reflection.FieldInfo _healField;
        private static System.Reflection.FieldInfo AccessUtilHealField()
        {
            if (_healField == null)
                _healField = HarmonyLib.AccessTools.Field(typeof(HealthPowerup), "healAmount");
            return _healField;
        }

        // Called by the Plugin pump (BOTH roles) for each received LootEvent.
        // PRIME law: this sits unguarded in the LateUpdate drain loop, so ANY
        // throw here escapes into the pump. Hostile/corrupt frames (including
        // known kinds with truncated payloads) must degrade to a throttled
        // warn + drop, never an exception.
        internal static void ClientApply(byte[] data)
        {
            if (data == null || data.Length < 2) return;
            try
            {
                ApplyLootEvent(data);
            }
            catch (System.Exception e)
            {
                ThrottledWarn($"[Loot] Malformed LootEvent dropped ({e.GetType().Name}: {e.Message})");
                CoverageHit("F4.apply.malformed-lootevent-dropped");
            }
        }

        private static void ApplyLootEvent(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                byte kind = r.ReadByte();
                byte slot = r.ReadByte();
                // PRIME law: hostile packets NEVER crash. `kind` is wire-
                // controlled and indexes fixed stats arrays — validate BEFORE
                // any indexed access or retry-hold, else ignore + throttled warn.
                if (!IsKnownKind(kind))
                {
                    ThrottledWarn($"[Loot] Unknown LootEvent kind {kind} dropped (hostile/corrupt frame?)");
                    CoverageHit("F7.apply.unknown-kind-dropped");
                    return;
                }
                var player = PlayerForSlot(slot);
                if (player == null && RequiresPlayer(kind))
                {
                    HoldForRetry(slot, data);
                    return;
                }
                ApplyEvent(kind, slot, player, r);
#if DEBUG
                if (kind != KindParity && kind != KindScenarioAck && kind != KindScenarioDone)
                    _appliedByKind[kind]++;
#else
                if (kind != KindParity) _appliedByKind[kind]++;
#endif
            }
        }

        // Every kind this build can legally apply. Explicit switch (not a
        // range check) so out-of-order future kinds can't silently widen it.
        private static bool IsKnownKind(byte k)
        {
            switch (k)
            {
                case KindGold:
                case KindHeal:
                case KindItem:
                case KindPlat:
                case KindStoreBuy:
                case KindBanker:
                case KindParity:
#if DEBUG
                case KindScenarioAck:
                case KindScenarioDone:
#endif
                    return true;
                default:
                    return false;
            }
        }

        private static bool RequiresPlayer(byte kind) =>
            kind == KindHeal || kind == KindItem || kind == KindStoreBuy;

        private static Player PlayerForSlot(int slot)
        {
            var players = GameController.playerScripts;
            if (players == null || slot < 0 || slot >= players.Length) return null;
            return players[slot];
        }

        // Per-event apply — mirrors the exact vanilla mutation of each kind.
        private static void ApplyEvent(byte kind, byte slot, Player player, BinaryReader r)
        {
            switch (kind)
            {
                case KindGold: ApplyGold(r.ReadInt32()); break;
                case KindPlat: ApplyPlat(r.ReadInt32()); break;
                case KindHeal: ApplyHeal(player, r.ReadInt32()); break;
                case KindItem: ApplyItem(player, r.ReadString()); break;
                case KindStoreBuy: NpcOwnershipPatch.ApplyStoreBuy(slot, player, r); break;
                case KindBanker: NpcOwnershipPatch.ApplyBankerTrade(r.ReadInt32()); break;
                case KindParity: LastParitySentTotal = r.ReadInt32(); break;
#if DEBUG
                case KindScenarioAck: ScenarioAckReceived = true; break;
                case KindScenarioDone: ScenarioDoneReceived = true; break;
#endif
                default:
                    Plugin.Log.LogWarning($"[Loot] Unknown LootEvent kind {kind} ignored");
                    break;
            }
        }

        // Vanilla Gold.OnTriggerStay2D mutation block (incl. the debt wallet),
        // minus object/animation/sound channels.
        private static void ApplyGold(int value)
        {
            // WalletState is the sole balance writer on guests. Replayed deltas may
            // arrive after an absolute snapshot and must not credit the pickup twice.
            if (NetManager.IsConnected && !NetManager.IsHost) { CoverageHit("F7.pickup.gold-apply"); return; }
            int debt = Player.goldDebtWallet != null ? Player.goldDebtWallet.balance : 0;
            if (debt > 0)
            {
                if (value >= debt)
                {
                    value -= debt;
                    Player.goldDebtWallet.Withdraw(Player.goldDebtWallet.balance);
                }
                else
                {
                    Player.goldDebtWallet.Withdraw(value);
                    value = 0;
                }
            }
            GameController.levelGold += value;
            GameController.totalGold += value;
            if (value > 0) Player.goldWallet.Deposit(value);
            CoverageHit("F7.pickup.gold-apply");
            Plugin.Log.LogInfo($"[Loot] Applied gold +{value} (balance={Player.goldWallet.balance}, total sent={StatSentTotal}, applied={StatAppliedTotal})");
        }

        private static void ApplyPlat(int value)
        {
            if (NetManager.IsConnected && !NetManager.IsHost) { CoverageHit("F7.pickup.plat-apply"); return; }
            GameController.levelPlat += value;
            GameController.totalPlat += value;
            if (Player.platWallet != null) Player.platWallet.Deposit(value);
            CoverageHit("F7.pickup.plat-apply");
            Plugin.Log.LogInfo($"[Loot] Applied plat +{value}");
        }

        private static void ApplyHeal(Player player, int amount)
        {
            if (player == null || player.health == null) return;
            LastRelayedHealAmount = amount;
            player.health.RestoreHealth(amount);
            CoverageHit("F7.pickup.heal-apply");
            Plugin.Log.LogInfo($"[Loot] Applied heal +{amount} to P{player.playerID} (hp={player.health.CurrentHealthValue})");
        }

        private static void ApplyItem(Player player, string itemID)
        {
            if (player == null || player.inventory == null)
            {
                ThrottledWarn($"[Loot] Item {itemID} arrived with no receiver inventory — dropped");
                return;
            }
            bool added = player.inventory.AddItem(itemID, showNotice: true);
            CoverageHit("F7.pickup.item-apply");
            if (added) Plugin.Log.LogInfo($"[Loot] Applied item {itemID} to P{player.playerID}");
            else ThrottledWarn($"[Loot] Item {itemID} REJECTED for P{player.playerID} (inventory state diverged?)");
        }

        // ── Missing-receiver retry store ─────────────────────────────────────
        private static void HoldForRetry(byte slot, byte[] payload)
        {
            _retry[slot] = new RetriedEvent { Payload = payload, ExpiresAt = Time.unscaledTime + RetryHoldSec };
            if (!_retryWarned[slot])
            {
                _retryWarned[slot] = true;
                CoverageHit("F7.apply.missing-slot-throttled");
                Plugin.Log.LogWarning($"[Loot] Player {slot} missing — event held for retry ({RetryHoldSec}s max)");
            }
        }

        // Pumped every frame from Plugin.LateUpdate (both roles).
        internal static void PumpRetries()
        {
            for (int i = 0; i < _retry.Length; i++)
            {
                var held = _retry[i];
                if (held == null) continue;
                var player = PlayerForSlot(i);
                if (player == null && RequiresPlayer(held.Payload[0]))
                {
                    if (Time.unscaledTime >= held.ExpiresAt)
                    {
                        Plugin.Log.LogError($"[Loot] Held event for P{i} expired unapplied — dropped");
                        _retry[i] = null;
                    }
                    continue;
                }
                _retry[i] = null;
                _retryWarned[i] = false;
                ClientApply(held.Payload);
            }
        }

        private static float _lastWarnTime = -10f;
        private static void ThrottledWarn(string message)
        {
            if (Time.unscaledTime - _lastWarnTime < 2f) return;
            _lastWarnTime = Time.unscaledTime;
            Plugin.Log.LogWarning(message);
        }

        internal static void CoverageHit(string tag)
        {
#if DEBUG
            WolMultiplayer.AutoTest.CoverageProbe.Hit(tag);
#endif
        }

        // ── Harmony bridges (registered deferred from Plugin) ────────────────
        // Observe-and-relay: capture the pre-call state in the prefix, relay in
        // the postfix only when THIS call flipped it (single physical collect).
        // __0 positional binding keeps one bridge per signature family valid
        // across subclasses whose parameter names differ.
        private static bool _wasCollected;
        private static bool _wasActive;

        private static readonly System.Reflection.FieldInfo GoldCollectedField =
            HarmonyLib.AccessTools.Field(typeof(Gold), "isCollected");
        private static readonly System.Reflection.FieldInfo PlatCollectedField =
            HarmonyLib.AccessTools.Field(typeof(Platinum), "isCollected");

        internal static void GoldPrefix(Gold __instance)
        {
            _wasCollected = GoldCollectedField != null && (bool)GoldCollectedField.GetValue(__instance);
        }
        internal static void GoldPostfix(Gold __instance, Collider2D __0)
        {
            if (!NetManager.IsConnected || _wasCollected || GoldCollectedField == null) return;
            if (!(bool)GoldCollectedField.GetValue(__instance)) return;
            RelayGoldCollected(__instance, CollectorFromCollider(__0));
        }
        internal static void PlatinumPrefix(Platinum __instance)
        {
            _wasCollected = PlatCollectedField != null && (bool)PlatCollectedField.GetValue(__instance);
        }
        internal static void PlatinumPostfix(Platinum __instance, Collider2D __0)
        {
            if (!NetManager.IsConnected || _wasCollected || PlatCollectedField == null) return;
            if (!(bool)PlatCollectedField.GetValue(__instance)) return;
            RelayPlatCollected(__instance, CollectorFromCollider(__0));
        }
        // HealthPowerup / ItemDrop disable themselves on a successful
        // collection — the RESULT signal is "was active before this call,
        // inactive after". A failed attempt (full HP, inventory full,
        // prompt-only branch) leaves it active and never relays.
        internal static void HealthOrbPrefix(HealthPowerup __instance) { _wasActive = __instance.gameObject.activeSelf; }
        internal static void HealthOrbPostfix(HealthPowerup __instance, Collider2D __0)
        {
            if (!NetManager.IsConnected || !_wasActive || __instance.gameObject.activeSelf) return;
            RelayHealthUsed(__instance, CollectorFromCollider(__0));
        }
        internal static void ItemDropActivePrefix(ItemDrop __instance) { _wasActive = __instance.gameObject.activeSelf; }
        internal static void ItemDropStayPostfix(ItemDrop __instance, Collider2D __0)
        {
            if (!NetManager.IsConnected || !_wasActive || __instance.gameObject.activeSelf) return;
            RelayItemAcquired(__instance, CollectorFromCollider(__0));
        }
        internal static void ItemDropInteractPostfix(ItemDrop __instance, Player __0)
        {
            if (!NetManager.IsConnected || !_wasActive || __instance.gameObject.activeSelf) return;
            RelayItemAcquired(__instance, __0);
        }

        // ── Legacy skill-pickup sync (SkillPickup 0x0C, unchanged semantics) ──

        // Host → relay every skill acquisition.
        internal static void PickUpSkillPostfix(Player __instance, string givenID,
            bool isSignature, bool isEmpowered)
        {
            if (!NetManager.IsConnected || !NetManager.IsHost) return;
            if (__instance == null) return;

            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)__instance.playerID);
                w.Write(givenID ?? string.Empty);
                w.Write(isSignature);
                w.Write(isEmpowered);
                w.Flush();
                NetManager.SendMsg(MsgType.SkillPickup, ms.ToArray());
            }
            Plugin.Log.LogInfo($"[Pickup] Relayed: P{__instance.playerID} {givenID} sig={isSignature} emp={isEmpowered}");
        }

        // Client → never pick up locally; the host decides.
        internal static bool SkillDropOnInteractPrefix()
        {
            return !(NetManager.IsConnected && !NetManager.IsHost);
        }

        internal static void ApplySkillPickup(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                byte playerID = r.ReadByte();
                string skillID = r.ReadString();
                bool isSignature = r.ReadBoolean();
                bool isEmpowered = r.ReadBoolean();

                var players = GameController.playerScripts;
                if (players == null || playerID >= players.Length || players[playerID] == null)
                {
                    Plugin.Log.LogWarning($"[Pickup] Player {playerID} missing — pickup {skillID} dropped");
                    return;
                }
                var player = players[playerID];
                // ConfigSync owns all six slots and stock. Replaying PickUpSkill after
                // its snapshot can drop an already-owned skill and create phantom loot.

                // Remove the matching local ground item (nearest to the player).
                SkillDrop? best = null;
                float bestDist = float.MaxValue;
                foreach (var sd in Object.FindObjectsOfType<SkillDrop>())
                {
                    if (sd.skillID != skillID) continue;
                    float d = Vector2.Distance(sd.transform.position, player.transform.position);
                    if (d < bestDist) { bestDist = d; best = sd; }
                }
                if (best != null) best.Disable();

                Plugin.Log.LogInfo($"[Pickup] Applied: P{playerID} {skillID} " +
                    $"(ground item {(best != null ? "removed" : "not found")})");
            }
        }
    }
}
