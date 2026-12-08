using System;
using System.IO;

namespace WolMultiplayer.Bridge
{
    internal sealed class WorldEpoch
    {
        private uint _current = 1;
        internal byte[] Encode(bool host, byte type, byte[] payload)
        {
            if (host && type == 0x02) { _current++; if (_current == 0) _current = 1; }
            var data = new byte[payload.Length + 5];
            data[0] = type;
            data[1] = (byte)_current; data[2] = (byte)(_current >> 8);
            data[3] = (byte)(_current >> 16); data[4] = (byte)(_current >> 24);
            Buffer.BlockCopy(payload, 0, data, 5, payload.Length);
            return data;
        }
        internal bool Decode(bool host, byte[] frame, out byte type, out byte[] payload)
        {
            if (frame.Length < 5) throw new InvalidDataException("Invalid world envelope");
            type = frame[0];
            uint epoch = (uint)(frame[1] | frame[2] << 8 | frame[3] << 16 | frame[4] << 24);
            if (epoch == 0) throw new InvalidDataException("Invalid world epoch");
            // Scene transitions and Welcome are reliable+ordered. Snapshots can overtake them.
            if (!host && (type == 0x02 || type == 0x16)) _current = epoch;
            payload = new byte[0];
            if ((type == 0x01 || type == 0x08 || type == 0x11 || type == 0x1D || type == 0x1E || type == 0x1F || type == 0x20 || type == 0x21 || type == 0x22 || type == 0x23) && epoch != _current) return false;
            payload = new byte[frame.Length - 5];
            Buffer.BlockCopy(frame, 5, payload, 0, payload.Length);
            return true;
        }
    }
}
