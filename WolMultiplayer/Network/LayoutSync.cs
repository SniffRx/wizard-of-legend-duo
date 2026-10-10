using System.Collections.Generic;
using System.Text;
using HarmonyLib;

namespace WolMultiplayer.Network
{
    public struct LayoutRecord
    {
        public string Name;
        public int RowOffset;
        public int ColOffset;
        public int Direction;  // MapDirections cast to int
        public bool IsRoom;
    }

    public static class LayoutSerializer
    {
        public static byte[] Serialize(List<LayoutRecord> records)
        {
            int size = 4;
            foreach (var r in records)
            {
                size += 1 + 4 + 4 + 4 + 2 + Encoding.UTF8.GetByteCount(r.Name);
            }

            var buf = new byte[size];
            int pos = 0;

            Write4(buf, ref pos, records.Count);
            foreach (var r in records)
            {
                var nameBytes = Encoding.UTF8.GetBytes(r.Name);
                buf[pos++] = (byte)(r.IsRoom ? 1 : 0);
                Write4(buf, ref pos, r.RowOffset);
                Write4(buf, ref pos, r.ColOffset);
                Write4(buf, ref pos, r.Direction);
                Write2(buf, ref pos, (ushort)nameBytes.Length);
                System.Buffer.BlockCopy(nameBytes, 0, buf, pos, nameBytes.Length);
                pos += nameBytes.Length;
            }

            return buf;
        }

        public static List<LayoutRecord> Deserialize(byte[] data)
        {
            var records = new List<LayoutRecord>();
            int pos = 0;

            int count = Read4(data, ref pos);
            // Wire-safety cap: real dungeons generate hundreds of placements; a
            // hostile/corrupt count would otherwise walk far past the buffer.
            if (count < 0 || count > 50000)
                throw new System.IO.InvalidDataException($"LayoutData record count out of range: {count}");
            for (int i = 0; i < count; i++)
            {
                var r = new LayoutRecord();
                r.IsRoom     = data[pos++] == 1;
                r.RowOffset  = Read4(data, ref pos);
                r.ColOffset  = Read4(data, ref pos);
                r.Direction  = Read4(data, ref pos);
                int nameLen  = Read2(data, ref pos);
                r.Name       = Encoding.UTF8.GetString(data, pos, nameLen);
                pos += nameLen;
                records.Add(r);
            }

            return records;
        }

        static void Write4(byte[] buf, ref int pos, int v)
        {
            var b = System.BitConverter.GetBytes(v);
            System.Buffer.BlockCopy(b, 0, buf, pos, 4);
            pos += 4;
        }

        static void Write2(byte[] buf, ref int pos, ushort v)
        {
            var b = System.BitConverter.GetBytes(v);
            System.Buffer.BlockCopy(b, 0, buf, pos, 2);
            pos += 2;
        }

        static int Read4(byte[] data, ref int pos)
        {
            int v = System.BitConverter.ToInt32(data, pos);
            pos += 4;
            return v;
        }

        static int Read2(byte[] data, ref int pos)
        {
            int v = System.BitConverter.ToUInt16(data, pos);
            pos += 2;
            return v;
        }
    }

    // Shared state for both host-side recording and client-side replay.
    public static class LayoutReplay
    {
        // Host: populated during generation by the PlaceTileGrid postfix.
        private static readonly List<LayoutRecord> _hostRecordings = new List<LayoutRecord>();

        public static void BeginRecording() => _hostRecordings.Clear();

        public static void RecordPlacement(string name, int rowOffset, int colOffset, int direction, bool isRoom)
        {
            _hostRecordings.Add(new LayoutRecord
            {
                Name      = name,
                RowOffset = rowOffset,
                ColOffset = colOffset,
                Direction = direction,
                IsRoom    = isRoom
            });
        }

        public static List<LayoutRecord> GetRecordings() => _hostRecordings;
        public static void ClearRecordings() => _hostRecordings.Clear();

        // Client: set before each replay PlaceRoom/PlaceHallway call; consumed by the transpiler hook.
        public static bool HasPendingOffset;
        public static IntVec2 PendingOffset;

        public static void SetPendingOffset(IntVec2 offset)
        {
            PendingOffset    = offset;
            HasPendingOffset = true;
        }

        // Called by transpiler-injected code immediately after PlaceTileGrid sets roomConnOffset.
        // When in replay mode, overwrites the randomly-computed offset with the host's value.
        public static void OverrideConnOffset()
        {
            if (!HasPendingOffset) return;
            AccessTools.Field(typeof(LayoutGenerator), "roomConnOffset").SetValue(null, PendingOffset);
            HasPendingOffset = false;
        }
    }
}
