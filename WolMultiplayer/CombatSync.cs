using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    internal static class CombatSync
    {
        internal static bool ApplyingLife;
        internal static void Reset() { ApplyingLife = false; }
        internal static bool SpikeCollisionPrefix(Attack __instance, Collider2D col, ref bool __result)
        {
            if (!NetManager.IsConnected || col == null || __instance.GetComponentInParent<FloorSpike>() == null) return true;
            var player = col.GetComponentInParent<Player>();
            // Native dash marks the floor contact airborne, but this build's spike
            // Attack layer still reports that trigger. Respect the native dash state,
            // never a client-supplied invulnerability flag or a ping-sized grace period.
            if (player == null || player.fsm == null || !(player.fsm.currentState is Player.BaseDashState)
                || !player.airborneStat.CurrentValue || col.gameObject != player.floorContact
                || col.gameObject.layer != LayerMask.NameToLayer("IgnoreEnemyAllyFloorContact")) return true;
            __result = false;
            return false;
        }
        internal static Ghost? GhostFor(Player player)
        {
            foreach (var obj in GameController.ghosts)
            {
                if (obj == null) continue;
                var ghost = obj.GetComponent<Ghost>();
                if (ghost != null && ghost.parentPlayer == player) return ghost;
            }
            return null;
        }
        internal static bool DamagePrefix(Health __instance, ref bool __result)
        {
            if (!NetManager.IsConnected || NetManager.IsHost || __instance.GetComponent<Player>() == null) return true;
            __result = false;
            return false;
        }
        internal static bool StatePrefix(FSM __instance, string targetStateName)
        {
            if (!NetManager.IsConnected || NetManager.IsHost || ApplyingLife || targetStateName != "Dead") return true;
            var players = GameController.playerScripts;
            if (players == null) return true;
            foreach (var p in players)
                if (p != null && p.fsm == __instance) return false;
            return true;
        }
        internal static bool GhostMoveOnPrefix() => !NetManager.IsConnected || NetManager.IsHost;
        internal static bool SoulPickupPrefix() => !NetManager.IsConnected || NetManager.IsHost;
        internal static void RemoveGhost(Player player)
        {
            var ghost = GhostFor(player);
            if (ghost == null) return;
            if (AccessTools.Field(typeof(Ghost), "soulBar").GetValue(ghost) != null && ghost.overheadPrompt != null)
                ghost.DestroyGhost();
            else { GameController.ghosts.Remove(ghost.gameObject); Object.Destroy(ghost.gameObject); }
        }
        internal static Ghost? EnsureGhost(Player player)
        {
            var ghost = GhostFor(player);
            if (ghost != null || !player.IsDead) return ghost;
            var prefab = AccessTools.Field(typeof(Player.DeadState), "ghostPrefab").GetValue(player.fsm.GetState("Dead")) as GameObject;
            if (prefab == null) return null;
            ghost = Object.Instantiate(prefab, player.transform.position, Quaternion.identity).GetComponent<Ghost>();
            ghost.parentPlayer = player; ghost.inputDevice = player.inputDevice;
            AccessTools.Field(typeof(Player.DeadState), "currentGhost").SetValue(player.fsm.GetState("Dead"), ghost.gameObject);
            return ghost;
        }
    }
}
