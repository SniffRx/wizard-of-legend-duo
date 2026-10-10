using System.IO;
using System.Text;
using HarmonyLib;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // Versus mode: GameController.pvp flips friendly-fire targeting and
    // PvpController.selectedRoomName picks the arena. Host relays both; client
    // applies them before the relayed "PvP" scene load. Applying on the client
    // calls TogglePvpMode too, but the postfix only sends when hosting, so no echo.
    [HarmonyPatch(typeof(GameController), "TogglePvpMode")]
    internal static class PvpModePatch
    {
        [HarmonyPostfix]
        static void Postfix()
        {
            SendPvpMode();
        }

        public static void SendPvpMode()
        {
            if (!NetManager.IsConnected || !NetManager.IsHost) return;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(GameController.pvp);
                w.Write(PvpController.selectedRoomName ?? string.Empty);
                w.Flush();
                NetManager.SendMsg(MsgType.PvpMode, ms.ToArray());
            }
            Plugin.Log.LogInfo($"[Sync] PvpMode sent: pvp={GameController.pvp} arena='{PvpController.selectedRoomName}'");
        }

        public static void ClientApply(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                bool status = r.ReadBoolean();
                string arena = r.ReadString();
                PvpController.selectedRoomName = arena;
                if (GameController.pvp != status)
                    GameController.TogglePvpMode(status);
                Plugin.Log.LogInfo($"[Sync] PvpMode applied: pvp={status} arena='{arena}'");
            }
        }
    }
}
