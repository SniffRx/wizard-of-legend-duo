using System;
using System.Collections.Generic;
using System.IO;

namespace WolMultiplayer.Bridge
{
    internal sealed class RelayPackets
    {
        internal const int ChunkSize = 48000;
        private byte[]? _pending;
        private int _offset;

        internal static IEnumerable<byte[]> Encode(byte[] data)
        {
            if (data.Length < 1 || data.Length > BridgeWire.MaxPayload) throw new InvalidDataException("Invalid relay payload");
            if (data.Length <= ChunkSize)
            {
                byte[] whole = new byte[data.Length + 1];
                Buffer.BlockCopy(data, 0, whole, 1, data.Length);
                yield return whole;
                yield break;
            }
            for (int offset = 0; offset < data.Length; offset += ChunkSize)
            {
                int size = Math.Min(ChunkSize, data.Length - offset);
                int header = offset == 0 ? 5 : 1;
                byte[] part = new byte[size + header];
                part[0] = offset == 0 ? (byte)1 : offset + size == data.Length ? (byte)3 : (byte)2;
                if (offset == 0)
                {
                    int n = data.Length;
                    part[1] = (byte)n; part[2] = (byte)(n >> 8); part[3] = (byte)(n >> 16); part[4] = (byte)(n >> 24);
                }
                Buffer.BlockCopy(data, offset, part, header, size);
                yield return part;
            }
        }

        internal byte[]? Receive(byte[] part)
        {
            if (part.Length < 2 || part.Length > ChunkSize + 5) throw new InvalidDataException("Invalid relay fragment");
            if (part[0] == 0)
            {
                byte[] whole = new byte[part.Length - 1];
                Buffer.BlockCopy(part, 1, whole, 0, whole.Length);
                return whole;
            }
            int header = 1;
            if (part[0] == 1)
            {
                if (part.Length < 6 || _pending != null) throw new InvalidDataException("Invalid fragment start");
                int total = part[1] | part[2] << 8 | part[3] << 16 | part[4] << 24;
                if (total <= ChunkSize || total > BridgeWire.MaxPayload) throw new InvalidDataException("Invalid fragment total");
                _pending = new byte[total]; _offset = 0; header = 5;
            }
            else if (part[0] != 2 && part[0] != 3) throw new InvalidDataException("Unknown relay fragment");
            if (_pending == null || part.Length - header > _pending.Length - _offset)
                throw new InvalidDataException("Unexpected relay fragment");
            Buffer.BlockCopy(part, header, _pending, _offset, part.Length - header);
            _offset += part.Length - header;
            if (part[0] != 3) return null;
            if (_offset != _pending.Length) throw new InvalidDataException("Incomplete relay packet");
            byte[] result = _pending; _pending = null; _offset = 0;
            return result;
        }
    }
}
