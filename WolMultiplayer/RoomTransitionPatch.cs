using System.Text;
using HarmonyLib;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // Host side: intercept GameController.LoadLevel to relay scene name to client.
    [HarmonyPatch(typeof(GameController), "LoadLevel")]
    internal static class RoomTransitionPatch
    {
        [HarmonyPrefix]
        static void Prefix(string givenLevelName)
        {
            if (!NetManager.IsHost) return;
            // LoadLevel is a two-phase deferred load — the re-call from
            // GameController.Update repeats the same name, so skip exactly that one.
            // Every INITIAL call relays, including consecutive identical scene names
            // (queuedLevelName is cleared once consumed, so this can't misfire; the
            // old last-name dedupe swallowed A→A transitions entirely).
            if (GameController.queuedLevelName != string.Empty
                && givenLevelName == GameController.queuedLevelName) return;

            // Snapshot pvp flag + arena before every transition so the client has
            // them applied before it loads the relayed scene.
            PvpModePatch.SendPvpMode();
            ShopSync.SceneChanging();
            NetManager.SendMsg(MsgType.RoomTransition, Encoding.UTF8.GetBytes(givenLevelName));
            Plugin.Log.LogInfo($"[Sync] RoomTransition sent: {givenLevelName}");
        }
    }

    // Client side: suppress portal/exit triggers so the client never independently
    // initiates a scene transition. Scene loads only happen via Plugin.LateUpdate relay.
    [HarmonyPatch(typeof(NextLevelLoader), "LoadNextLevel")]
    internal static class ClientSceneLockPatch
    {
        [HarmonyPrefix]
        static bool Prefix()
        {
            if (NetManager.IsConnected && !NetManager.IsHost)
            {
                Plugin.Log.LogInfo("[Sync] Suppressed client NextLevelLoader.LoadNextLevel");
                return false;
            }
            return true;
        }
    }
}
