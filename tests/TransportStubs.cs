namespace BepInEx
{
    internal static class Paths { internal static string GameRootPath = ""; }
}
namespace WolMultiplayer
{
    internal static class Plugin
    {
        internal static readonly TestLog Log = new();
        internal static readonly TestConfig SteamLabPort = new(), SteamLabLag = new(), SteamLabLoss = new();
    }
    internal sealed class TestConfig { internal int Value = 0; }
    internal sealed class TestLog
    {
        internal int BridgePid;
        internal void LogInfo(object value)
        {
            var message=value.ToString()!;
            if(message.StartsWith("[Steam] Bridge started pid=")) BridgePid=int.Parse(message.Split('=')[1].Split(' ')[0]);
        }
        internal void LogWarning(object value) { }
        internal void LogError(object value) { }
    }
    internal static class SteamInvites { internal static void Queue(string value) { } }
}
namespace WolMultiplayer.Network
{
    public enum MsgType : byte { RoomTransition = 2, PlayerState = 8 }
    internal static class NetManager { internal static void TouchPeer(int id) { } }
}
