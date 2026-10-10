using System.Collections.Generic;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // Survival/factory rooms gate their doors on EnemyFactory.AllEnemiesCleared(). On
    // the client the factories are suppressed (host owns dynamic spawns), so that check
    // would never pass and the client's doors would stay locked forever — trapping P2.
    //
    // Rather than reimplement the room's gate/treasure/checkpoint logic, we make room
    // progression HOST-AUTHORITATIVE at the smallest possible seam: the "are all
    // spawners cleared?" decision. The host relays each wave's clear; the client feeds
    // that answer into its own SurvivalRoom.Update, which then runs the game's real
    // Disable()/EnableNextRooms() gate logic itself. (Full presence-based shared-lock
    // co-op semantics are Phase 3; this is the correctness floor that keeps rooms
    // traversable in lockstep.)
    internal static class SurvivalRoomSync
    {
        // Host: wave orders already relayed this level (so we send each once).
        private static readonly HashSet<int> _hostRelayed = new HashSet<int>();
        // Client: wave orders the host has reported cleared.
        private static readonly HashSet<int> _clientCleared = new HashSet<int>();

        public static void Reset()
        {
            _hostRelayed.Clear();
            _clientCleared.Clear();
        }

        public static void ClientMarkCleared(int order)
        {
            if (_clientCleared.Add(order))
                Plugin.Log.LogInfo($"[SurvivalSync] client wave {order} marked cleared (from host)");
        }

        // Postfix on SurvivalRoom.CheckSpawners:
        //  • Host: when a wave genuinely clears, relay its order once.
        //  • Client: override the result with the host's authoritative answer.
        internal static void CheckSpawnersPostfix(SurvivalRoom __instance, ref bool __result)
        {
            if (!NetManager.IsConnected) return;

            if (NetManager.IsHost)
            {
                if (__result && _hostRelayed.Add(__instance.order))
                {
                    NetManager.SendMsg(MsgType.SurvivalCleared,
                        System.BitConverter.GetBytes(__instance.order));
                    Plugin.Log.LogInfo($"[SurvivalSync] host relayed wave {__instance.order} cleared");
                }
            }
            else
            {
                __result = _clientCleared.Contains(__instance.order);
            }
        }
    }
}
