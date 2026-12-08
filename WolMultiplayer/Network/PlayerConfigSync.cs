using System;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace WolMultiplayer.Network
{
    // Clients request loadout changes; only host snapshots are authoritative.
    public static class PlayerConfigSync
    {
        private const int SkillSlots = 6;
        private sealed class Config
        {
            internal int Slot;
            internal string Outfit = "", Item = "";
            internal string Stock = "";
            internal bool StockSignature, StockEmpowered;
            internal readonly string[] Skills = new string[SkillSlots];
            internal readonly bool[] Signature = new bool[SkillSlots], Empowered = new bool[SkillSlots];
        }
        private static readonly byte[]?[] Received = new byte[]?[NetManager.MaxSlots];
        private static readonly string?[] Sent = new string?[NetManager.MaxSlots];
        private static string? _ownSent;
        private static float _resend;
        public static void Reset()
        {
            _ownSent = null; _resend = 0;
            for (int i = 0; i < Received.Length; i++) { Received[i] = null; Sent[i] = null; }
        }
        public static void OnReceived(byte[] data)
        {
            if (data.Length > 0 && data.Length <= 16384 && data[0] < Received.Length) Received[data[0]] = data;
        }
        private static bool Ready(Player p) => p != null && p.fsm != null && p.inventory != null && p.skillsDict != null
            && p.assignedSkills != null && p.assignedSkills.Length >= SkillSlots;
        public static void Update()
        {
            if (!NetManager.IsConnected) return;
            var players = GameController.playerScripts;
            if (players == null) return;
            // Capture UI intent before an older periodic host snapshot can overwrite it.
            int local = NetManager.OwnSlot;
            if (!NetManager.IsHost && _ownSent != null && local >= 0 && local < players.Length && Ready(players[local]))
            {
                var request = Capture(players[local]); string fingerprint = Fingerprint(request);
                if (fingerprint != _ownSent) { _ownSent = fingerprint; NetManager.SendMsg(MsgType.PlayerConfig, Encode(request)); }
            }
            for (int i = 0; i < players.Length && i < Received.Length; i++)
            {
                var data = Received[i];
                if (data == null || !Ready(players[i])) continue;
                Received[i] = null;
                try
                {
                    var config = Decode(data);
                    var player = players[i];
                    if (NetManager.IsHost && !AllowedRequest(player, config))
                    {
                        NetManager.SendMsg(MsgType.PlayerConfig, Encode(Capture(player)));
                        Plugin.Log.LogWarning("[Config] Rejected unavailable loadout for slot " + i);
                        continue;
                    }
                    if (Fingerprint(Capture(player)) != Fingerprint(config)) Apply(player, config);
                    if (NetManager.IsHost) Sent[i] = null;
                    else if (i == NetManager.OwnSlot) _ownSent = Fingerprint(Capture(player));
                }
                catch (Exception e) { Plugin.Log.LogWarning("[Config] Invalid loadout dropped: " + e.Message); }
            }
            if (NetManager.IsHost)
            {
                bool refresh = Time.unscaledTime >= _resend;
                if (refresh) _resend = Time.unscaledTime + 1;
                for (int i = 0; i < players.Length && i < Sent.Length; i++)
                {
                    if (!Ready(players[i])) continue;
                    var config = Capture(players[i]); string snapshot = Fingerprint(config);
                    if (!refresh && Sent[i] == snapshot) continue;
                    Sent[i] = snapshot; NetManager.SendMsg(MsgType.PlayerConfig, Encode(config));
                }
            }
            else
            {
                int own = NetManager.OwnSlot;
                if (_ownSent == null || own < 0 || own >= players.Length || !Ready(players[own])) return;
                var config = Capture(players[own]); string snapshot = Fingerprint(config);
                if (snapshot == _ownSent) return;
                _ownSent = snapshot; NetManager.SendMsg(MsgType.PlayerConfig, Encode(config));
            }
        }
        private static Config Capture(Player player)
        {
            var result = new Config { Slot = player.playerID, Outfit = player.outfitID ?? "default", Item = player.designatedItemID ?? "" };
            if (player.stockSkill != null)
            { result.Stock = player.stockSkill.skillID; result.StockSignature = player.stockSkill.isSignature; result.StockEmpowered = player.stockSkill.IsEmpowered; }
            for (int i = 0; i < SkillSlots; i++)
            {
                var skill = player.assignedSkills[i]; result.Skills[i] = skill != null ? skill.skillID : "";
                result.Signature[i] = skill != null && skill.isSignature;
                result.Empowered[i] = skill != null && skill.IsEmpowered;
            }
            return result;
        }
        private static string Fingerprint(Config config)
        {
            var text = new StringBuilder(config.Outfit).Append('|').Append(config.Item);
            text.Append('|').Append(config.Stock).Append(config.StockSignature ? "!" : "").Append(config.StockEmpowered ? "+" : "");
            for (int i = 0; i < SkillSlots; i++)
                text.Append('|').Append(config.Skills[i]).Append(config.Signature[i] ? "!" : "").Append(config.Empowered[i] ? "+" : "");
            return text.ToString();
        }
        private static byte[] Encode(Config config)
        {
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            {
                w.Write((byte)config.Slot); PacketIO.Text(w, config.Outfit); PacketIO.Text(w, config.Item);
                PacketIO.Text(w, config.Stock); w.Write(config.StockSignature); w.Write(config.StockEmpowered);
                for (int i = 0; i < SkillSlots; i++)
                { PacketIO.Text(w, config.Skills[i]); w.Write(config.Signature[i]); w.Write(config.Empowered[i]); }
                return stream.ToArray();
            }
        }
        private static Config Decode(byte[] data)
        {
            using (var r = new BinaryReader(new MemoryStream(data)))
            {
                var config = new Config { Slot = r.ReadByte(), Outfit = PacketIO.Text(r), Item = PacketIO.Text(r) };
                config.Stock = PacketIO.Text(r); config.StockSignature = r.ReadBoolean(); config.StockEmpowered = r.ReadBoolean();
                if (config.Slot >= NetManager.MaxSlots) throw new InvalidDataException("Invalid loadout slot");
                for (int i = 0; i < SkillSlots; i++)
                { config.Skills[i] = PacketIO.Text(r); config.Signature[i] = r.ReadBoolean(); config.Empowered[i] = r.ReadBoolean(); }
                PacketIO.End(r); return config;
            }
        }
        private static bool AllowedRequest(Player player, Config config)
        {
            if (config.Slot <= 0 || config.Slot != player.playerID) return false;
            bool hub = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "PlayerRoom";
            var data = GameDataManager.gameData;
            bool outfit;
            if (config.Outfit != player.outfitID && (!hub || !data.outfitDataDictionary.TryGetValue(config.Outfit, out outfit) || !outfit)) return false;
            if (config.Item != player.designatedItemID)
            {
                GameData.StoredItemData item;
                if (!hub || !LootManager.completeItemDict.ContainsKey(config.Item) || LootManager.completeItemDict[config.Item].isCursed
                    || (config.Item != Globals.startingItemID && (!data.ItemDataDict.TryGetValue(config.Item, out item) || !item.isUnlocked))) return false;
            }
            var current = Capture(player);
            var used = new System.Collections.Generic.HashSet<string>();
            for (int i = 0; i <= SkillSlots; i++)
            {
                string id = i == SkillSlots ? config.Stock : config.Skills[i];
                bool signature = i == SkillSlots ? config.StockSignature : config.Signature[i];
                bool empowered = i == SkillSlots ? config.StockEmpowered : config.Empowered[i];
                if (id.Length == 0) continue;
                if (!player.skillsDict.ContainsKey(id) || !used.Add(id)) return false;
                var definition = player.skillsDict[id];
                if ((i == 0 && !definition.isBasic) || (i == 1 && !definition.isDash) || (i > 1 && (definition.isBasic || definition.isDash))) return false;
                bool granted = false;
                for (int n = 0; n < SkillSlots; n++)
                    if (current.Skills[n] == id && (!signature || current.Signature[n]) && (!empowered || current.Empowered[n])) granted = true;
                if (current.Stock == id && (!signature || current.StockSignature) && (!empowered || current.StockEmpowered)) granted = true;
                if (granted) continue;
                GameData.StoredSkillData skill;
                if (!hub || !data.skillDataDictionary.TryGetValue(id, out skill) || !skill.isUnlocked
                    || (signature && !skill.signatureUnlocked) || (empowered && !signature)) return false;
            }
            return true;
        }
        private static void Apply(Player player, Config config)
        {
            // Validate every identifier before modifying any part of the live loadout.
            for (int i = 0; i < SkillSlots; i++)
                if (config.Skills[i].Length > 0 && !player.skillsDict.ContainsKey(config.Skills[i]))
                    throw new InvalidDataException("Unknown skill " + config.Skills[i]);
            if (!GameDataManager.gameData.outfitDataDictionary.ContainsKey(config.Outfit))
                throw new InvalidDataException("Unknown outfit");
            if (config.Stock.Length > 0 && !player.skillsDict.ContainsKey(config.Stock)) throw new InvalidDataException("Unknown stock skill");
            if (config.Item.Length > 0 && !LootManager.completeItemDict.ContainsKey(config.Item))
                throw new InvalidDataException("Unknown designated relic");
            if (config.Outfit != player.outfitID) player.EquipOutfit(config.Outfit);
            for (int i = 0; i < SkillSlots; i++)
            {
                string id = config.Skills[i];
                if (id.Length > 0 && !player.skillsDict.ContainsKey(id)) throw new InvalidDataException("Unknown skill " + id);
                var skill = player.assignedSkills[i];
                if ((skill != null ? skill.skillID : "") == id && (skill != null && skill.isSignature) == config.Signature[i]
                    && (skill != null && skill.IsEmpowered) == config.Empowered[i]) continue;
                player.AssignSkillSlot(i, id, true, config.Signature[i]);
                skill = player.assignedSkills[i];
                if (skill != null) skill.SetEmpowered(config.Empowered[i], EmpowerStatMods.DefaultEmpowerMod);
            }
            if (player.designatedItemID != config.Item && config.Item.Length > 0 && LootManager.completeItemDict.ContainsKey(config.Item))
            {
                if (player.inventory.ContainsItem(player.designatedItemID)) player.inventory.RemoveItem(player.designatedItemID, true);
                player.GiveDesignatedItem(config.Item);
            }
            player.stockSkill = config.Stock.Length == 0 ? null : player.skillsDict[config.Stock];
            if (player.stockSkill != null)
            { player.stockSkill.isSignature = config.StockSignature; player.stockSkill.SetEmpowered(config.StockEmpowered, EmpowerStatMods.DefaultEmpowerMod); }
            var hud = Traverse.Create(player).Field("lowerHUD").GetValue();
            var cooldown = hud != null ? Traverse.Create(hud).Field("cooldownUI").GetValue() : null;
            if (cooldown != null) Traverse.Create(cooldown).Method("RefreshEntries").GetValue();
            Plugin.Log.LogInfo("[Config] Applied six-slot authoritative loadout for P" + player.playerID);
        }
    }
}
