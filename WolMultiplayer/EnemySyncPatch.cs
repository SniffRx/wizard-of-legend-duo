using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // Enemy-sync patches on Enemy/Health are applied DEFERRED (Plugin.EnsureDeferredPatches)
    // — those types' static initializers need game data, so attribute-patching them at
    // plugin Awake risks the PatchAll-kills-everything trap (PROGRESS.md rule 3).
    internal static class EnemySyncPatch
    {
        // (Identity is assigned at the SpawnData record/replay point — see
        // SpawnSyncPatch — not here, because the AddEnemy path is unreliable.)

        // Client: enemies are host-authoritative — suppress ALL local damage so HP and
        // death come only from the host stream/events. (Local hit prediction/feedback
        // is Phase 2.) Gated to enemies via EnemyNetId; players are unaffected.
        internal static bool TakeDamagePrefix(Health __instance, ref bool __result)
        {
            if (NetManager.IsConnected && !NetManager.IsHost
                && __instance.GetComponent<EnemyNetId>() != null)
            {
                __result = false; // no damage applied
                return false;
            }
            return true;
        }

        // Client: puppet enemies don't drop loot locally (host-authoritative loot is
        // Phase 4). Host drops normally.
        internal static bool DropLootPrefix()
        {
            return !(NetManager.IsConnected && !NetManager.IsHost);
        }

        // Client: puppet enemies must not run their own AI, or they wander/attack
        // independently (the bug that made co-op look fully desynced). This
        // reimplements Entity.Update but SKIPS the AI tick (fsm.currentState.Update)
        // so the enemy never moves/attacks/transitions on its own — position, facing
        // and state all come from the host stream. The Dead state is still ticked so
        // the death/cleanup sequence runs. Players (no EnemyNetId) are untouched.
        internal static bool EntityUpdatePrefix(Entity __instance)
        {
            if (!NetManager.IsConnected || NetManager.IsHost) return true;
            if (__instance.GetComponent<EnemyNetId>() == null) return true;

            var fsm = __instance.fsm;
            if (fsm != null)
            {
                // Only the reliable host death enters gameplay FSMs on this puppet.
                // Other queued AI transitions can require a target the client never owns.
                if (fsm.currentStateName == "Dead" || (__instance is Boss && fsm.currentStateName == "Outro"))
                    fsm.currentState.Update();
                else { fsm.queuedState = string.Empty; fsm.queuedAllowSelfTransition = false; }
                __instance.currentStateName = fsm.currentStateName;
            }
            __instance.SetXScale();
            if (__instance.dotManager != null) __instance.dotManager.Update();
            __instance.RecordTilePos();
            return false; // replaced Entity.Update for this puppet
        }

        // Client: the local copy of an EnemyFactory must not spawn its own wave
        // enemies — the host owns dynamic spawns and replays them as EnemySpawn
        // events. The factory is otherwise inert on the client (structure only).
        internal static bool FactoryUpdatePrefix()
        {
            return !(NetManager.IsConnected && !NetManager.IsHost);
        }
    }

    // Reset the id counter once per level (before enemies spawn). Safe to attribute-patch:
    // LayoutGenerator is already attribute-patched elsewhere. Runs on both sides.
    [HarmonyPatch(typeof(LayoutGenerator), "StartGenerator")]
    internal static class EnemyIdResetPatch
    {
        [HarmonyPostfix]
        static void Postfix()
        {
            EnemyStateSync.ResetLevel();
            SurvivalRoomSync.Reset();
        }
    }
}
