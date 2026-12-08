using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;

namespace WolMultiplayer.Network
{
    // Whitelisted fields only. Network peers never supply a BinaryFormatter object graph.
    internal static class ProgressCodec
    {
        private static readonly System.Reflection.FieldInfo StatField = AccessTools.Field(typeof(GameData.GameStats), "intStatsDictionary");
        internal static byte[] Encode(GameData data)
        {
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            {
                w.Write((byte)1); w.Write(data.tutorialCleared); w.Write(data.chaosSpellsAvailable);
                w.Write(data.platinumWallet.balance); w.Write(data.platinumWallet.maxBalance);
                w.Write(data.gameStats.totalPlayTime);
                var stats = (Dictionary<int, int>)StatField.GetValue(data.gameStats);
                w.Write(stats.Count); foreach (var pair in stats) { w.Write(pair.Key); w.Write(pair.Value); }
                WriteAmounts(w, data.gameStats.enemiesDefeatedDictionary);
                w.Write(data.elementUsage.Count); foreach (var pair in data.elementUsage) { w.Write((int)pair.Key); w.Write(pair.Value); }
                WriteFlags(w, data.outfitDataDictionary); WriteFlags(w, data.npcDataDictionary);
                w.Write(data.skillDataDictionary.Count);
                foreach (var pair in data.skillDataDictionary)
                {
                    PacketIO.Text(w, pair.Key); w.Write(pair.Value.isUnlocked); w.Write(pair.Value.signatureUnlocked);
                    w.Write(pair.Value.useCount); w.Write(pair.Value.overdriveCount);
                }
                w.Write(data.ItemDataDict.Count);
                foreach (var pair in data.ItemDataDict) { PacketIO.Text(w, pair.Key); w.Write(pair.Value.isUnlocked); }
                w.Write(data.playerData.Length);
                foreach (var player in data.playerData)
                {
                    PacketIO.Text(w, player.name); PacketIO.Text(w, player.outfitName); PacketIO.Text(w, player.designatedItemName);
                    w.Write(player.signatureSkillIndex);
                    for (int i = 0; i < 6; i++) PacketIO.Text(w, i < player.skills.Length ? player.skills[i] : "");
                }
                if (stream.Length > 512 * 1024) throw new InvalidDataException("Progress exceeds protocol budget");
                return stream.ToArray();
            }
        }
        internal static GameData Decode(byte[] bytes)
        {
            if (bytes.Length > 512 * 1024) throw new InvalidDataException("Progress exceeds protocol budget");
            using (var stream = new MemoryStream(bytes)) using (var r = new BinaryReader(stream))
            {
                if (r.ReadByte() != 1) throw new InvalidDataException("Unknown progress schema");
                bool tutorial = r.ReadBoolean(), chaos = r.ReadBoolean();
                int platinum = PacketIO.Number(r), maximum = PacketIO.Number(r);
                if (platinum > maximum) throw new InvalidDataException("Invalid wallet");
                float played = r.ReadSingle();
                if (float.IsNaN(played) || float.IsInfinity(played) || played < 0 || played > 1e10f) throw new InvalidDataException("Invalid play time");
                var stats = new Dictionary<int, int>();
                int count = PacketIO.Number(r, 64);
                for (int i = 0; i < count; i++) stats.Add(PacketIO.Number(r, 255), PacketIO.Number(r));
                var enemies = ReadAmounts(r);
                var elements = new Dictionary<ElementType, int>(); count = PacketIO.Number(r, 64);
                for (int i = 0; i < count; i++) elements.Add((ElementType)PacketIO.Number(r, 255), PacketIO.Number(r));
                var outfits = ReadFlags(r); var npcs = ReadFlags(r);
                var skills = new Dictionary<string, GameData.StoredSkillData>(); count = PacketIO.Number(r, 4096);
                for (int i = 0; i < count; i++)
                {
                    string id = PacketIO.Text(r);
                    skills.Add(id, new GameData.StoredSkillData { isUnlocked = r.ReadBoolean(), signatureUnlocked = r.ReadBoolean(),
                        useCount = PacketIO.Number(r), overdriveCount = PacketIO.Number(r) });
                }
                var items = new Dictionary<string, GameData.StoredItemData>(); count = PacketIO.Number(r, 4096);
                for (int i = 0; i < count; i++) items.Add(PacketIO.Text(r), new GameData.StoredItemData { isUnlocked = r.ReadBoolean() });
                count = PacketIO.Number(r, NetManager.MaxSlots);
                if (count < 2) throw new InvalidDataException("Missing shared player profiles");
                var players = new PlayerData[count];
                for (int i = 0; i < count; i++)
                {
                    var player = new PlayerData { name = PacketIO.Text(r), outfitName = PacketIO.Text(r), designatedItemName = PacketIO.Text(r),
                        signatureSkillIndex = r.ReadInt32(), skills = new string[6] };
                    if (player.signatureSkillIndex < -1 || player.signatureSkillIndex > 5) throw new InvalidDataException("Invalid signature slot");
                    for (int n = 0; n < 6; n++) player.skills[n] = PacketIO.Text(r);
                    players[i] = player;
                }
                PacketIO.End(r);
                // Construct game objects only after the entire untrusted packet is validated.
                // GameData's constructor calls ResetPlatinumBalance, replacing the
                // live static wallet with zero even when decoding a temporary copy.
                var liveWallet = Player.platWallet;
                GameData result;
                try
                {
                    result = new GameData { tutorialCleared = tutorial, chaosSpellsAvailable = chaos, playerData = players,
                        elementUsage = elements, outfitDataDictionary = outfits, npcDataDictionary = npcs, skillDataDictionary = skills,
                        platinumWallet = new Wallet(platinum, maximum) };
                }
                finally { Player.platWallet = liveWallet; }
                result.ItemDataDict.Clear(); foreach (var pair in items) result.ItemDataDict.Add(pair.Key, pair.Value);
                StatField.SetValue(result.gameStats, stats); result.gameStats.enemiesDefeatedDictionary = enemies; result.gameStats.totalPlayTime = played;
                return result;
            }
        }
        private static void WriteFlags(BinaryWriter w, Dictionary<string, bool> values)
        { w.Write(values.Count); foreach (var pair in values) { PacketIO.Text(w, pair.Key); w.Write(pair.Value); } }
        private static Dictionary<string, bool> ReadFlags(BinaryReader r)
        {
            var result = new Dictionary<string, bool>(); int count = PacketIO.Number(r, 4096);
            for (int i = 0; i < count; i++) result.Add(PacketIO.Text(r), r.ReadBoolean());
            return result;
        }
        private static void WriteAmounts(BinaryWriter w, Dictionary<string, int> values)
        { w.Write(values.Count); foreach (var pair in values) { PacketIO.Text(w, pair.Key); w.Write(pair.Value); } }
        private static Dictionary<string, int> ReadAmounts(BinaryReader r)
        {
            var result = new Dictionary<string, int>(); int count = PacketIO.Number(r, 4096);
            for (int i = 0; i < count; i++) result.Add(PacketIO.Text(r), PacketIO.Number(r));
            return result;
        }
    }
}
