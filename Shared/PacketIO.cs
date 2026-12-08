using System;
using System.IO;
using System.Text;

namespace WolMultiplayer.Network
{
    internal static class PacketIO
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        internal static void Text(BinaryWriter writer, string value)
        {
            byte[] data = Utf8.GetBytes(value ?? "");
            if (data.Length > 1024) throw new InvalidDataException("String too long");
            writer.Write(data.Length); writer.Write(data);
        }
        internal static string Text(BinaryReader reader)
        {
            int size = Number(reader, 1024);
            byte[] data = reader.ReadBytes(size);
            if (data.Length != size) throw new EndOfStreamException();
            return Utf8.GetString(data);
        }
        internal static int Number(BinaryReader reader, int max = 99999999)
        {
            int value = reader.ReadInt32();
            if (value < 0 || value > max) throw new InvalidDataException("Number outside protocol bounds");
            return value;
        }
        internal static void End(BinaryReader reader)
        {
            if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException("Trailing packet bytes");
        }
    }
}
