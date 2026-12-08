using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using WolMultiplayer.Bridge;
using WolSteamBridge.Input;

namespace WolSteamBridge;

internal static class InputHost
{
    internal static void Run(int port, int owner)
    {
        using var parent = Process.GetProcessById(owner);
        using var tcp = new TcpClient();
        tcp.Connect(IPAddress.Loopback, port);
        tcp.NoDelay = true; tcp.SendTimeout = 3000;
        using var stream = tcp.GetStream();
        string token = Environment.GetEnvironmentVariable("WOL_BRIDGE_TOKEN") ?? "";
        if (token.Length != 64) throw new InvalidOperationException("Missing input host token");
        BridgeWire.Write(stream, BridgeKind.Authenticate, Encoding.UTF8.GetBytes(token));
        using var raw = new RawKeyboards((uint)owner);
        bool focused = true;
        while (!parent.HasExited && !tcp.Client.Poll(0, SelectMode.SelectRead))
        {
            if (raw.Error != null) throw new InvalidOperationException(raw.Error);
            bool now = raw.Focused;
            if (focused && !now) BridgeWire.Write(stream, BridgeKind.FocusLost, Array.Empty<byte>());
            focused = now;
            foreach (var e in raw.Drain())
            {
                using var buffer = new MemoryStream();
                using var writer = new BinaryWriter(buffer, Encoding.UTF8);
                writer.Write(e.Device); writer.Write(e.Key); writer.Write(e.Down);
                BridgeWire.Write(stream, BridgeKind.KeyboardEvent, buffer.ToArray());
            }
            Thread.Sleep(2);
        }
    }
}
