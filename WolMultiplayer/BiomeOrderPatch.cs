using System.Text;
using HarmonyLib;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // The NextLevelName setter shuffles levelNameList on EVERY assignment (run start,
    // hub reset, etc). Host: broadcast the resulting order after each shuffle.
    // Client: skip the setter entirely — the list is only ever mutated by BiomeOrder
    // messages from the host, applied in Plugin.LateUpdate.
    [HarmonyPatch(typeof(GameController), "NextLevelName", MethodType.Setter)]
    internal static class BiomeOrderPatch
    {
        [HarmonyPrefix]
        static bool Prefix()
        {
            if (NetManager.IsConnected && !NetManager.IsHost)
            {
                Plugin.Log.LogInfo("[Sync] Client NextLevelName setter suppressed (order comes from host)");
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        static void Postfix()
        {
            if (!NetManager.IsConnected || !NetManager.IsHost) return;
            string order = string.Join(",", GameController.levelNameList.ToArray());
            NetManager.SendMsg(MsgType.BiomeOrder, Encoding.UTF8.GetBytes(order));
            Plugin.Log.LogInfo($"[Sync] BiomeOrder sent (after shuffle): {order}");
        }
    }
}
