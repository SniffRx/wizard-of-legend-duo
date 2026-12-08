using System;
using System.IO;

namespace WolMultiplayer.Bridge
{
    internal enum BridgeKind : byte
    {
        Authenticate = 1, Reliable = 2, Unreliable = 3, Close = 4, Invite = 5,
        Connected = 10, Disconnected = 11, Failed = 12, Lobby = 13, Status = 14, Game = 15,
        JoinRequested = 16, Heartbeat = 17, Ready = 18, KeyboardEvent = 20, FocusLost = 21
    }

    internal sealed class BridgeFrame
    {
        internal readonly BridgeKind Kind;
        internal readonly byte[] Data;
        internal BridgeFrame(BridgeKind kind, byte[] data) { Kind = kind; Data = data; }
    }

    internal static class BridgeWire
    {
        internal const int MaxPayload = 1024 * 1024;
        internal const int MaxQueuedBytes = 16 * 1024 * 1024;

        internal static BridgeFrame Read(Stream stream)
        {
            byte[] header = ReadExact(stream, 4);
            int size = header[0] | header[1] << 8 | header[2] << 16 | header[3] << 24;
            if (size < 1 || size > MaxPayload + 1) throw new InvalidDataException("Invalid bridge frame size");
            byte[] body = ReadExact(stream, size);
            byte[] payload = new byte[size - 1];
            Buffer.BlockCopy(body, 1, payload, 0, payload.Length);
            return new BridgeFrame((BridgeKind)body[0], payload);
        }

        internal static void Write(Stream stream, BridgeKind kind, byte[] data)
        {
            if (data.Length > MaxPayload) throw new InvalidDataException("Bridge payload too large");
            int size = data.Length + 1;
            byte[] frame = new byte[size + 4];
            frame[0] = (byte)size; frame[1] = (byte)(size >> 8);
            frame[2] = (byte)(size >> 16); frame[3] = (byte)(size >> 24);
            frame[4] = (byte)kind;
            Buffer.BlockCopy(data, 0, frame, 5, data.Length);
            stream.Write(frame, 0, frame.Length);
        }

        private static byte[] ReadExact(Stream stream, int size)
        {
            byte[] data = new byte[size];
            int offset = 0;
            while (offset < size)
            {
                int n = stream.Read(data, offset, size - offset);
                if (n == 0) throw new EndOfStreamException("Bridge closed");
                offset += n;
            }
            return data;
        }
    }
}
