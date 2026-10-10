using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace WolMultiplayer.Network
{
    // Wizard-config (loadout) sync — PlayerConfig 0x0D.
    //
    // Ownership: each side owns ITS player's loadout choice (host → P1, client → P2);
    // the host stays authoritative for gameplay. Changes are detected by comparing a
    // snapshot string each frame — this catches every mutation path (arcana selector,
    // equip menu, skill pickups) without patching each one. The receiver continuously
    // reconciles the remote player toward the last received config, which also
    // self-heals respawns (PvP rounds destroy and respawn players with default
    // loadouts) without any spawn hooks.
    public static class PlayerConfigSync
    {
        private const int SkillSlots = 4;

        private static string? _lastSentSnapshot;
        // Last received config per slot, plus its snapshot for cheap comparison.
        private static readonly byte[]?[] _received = new byte[]?[NetManager.MaxSlots];
        private static readonly string?[] _receivedSnapshot = new string?[NetManager.MaxSlots];
        private static float _lastApplyTime = -10f;

        public static void Reset()
        {
            _lastSentSnapshot = null;
            for (int i = 0; i < _received.Length; i++) { _received[i] = null; _receivedSnapshot[i] = null; }
        }

        private static int OwnPlayerID =>
            NetManager.OwnSlot >= 0 ? NetManager.OwnSlot : (NetManager.IsHost ? 0 : 1);

        public static void OnReceived(byte[] data)
        {
            if (data.Length < 1) return;
            byte id = data[0];
            if (id >= NetManager.MaxSlots) return;
            _received[id] = data;
            _receivedSnapshot[id] = SnapshotOf(data);
        }

        // Called every frame from Plugin.LateUpdate on both sides.
        public static void Update()
        {
            if (!NetManager.IsConnected) return;
            var players = GameController.playerScripts;
            if (players == null) return;

            // 1. Own player: send config when it changes.
            int own = OwnPlayerID;
            if (own >= 0 && own < players.Length && players[own] != null)
            {
                string snapshot = BuildSnapshot(players[own]);
                if (snapshot != _lastSentSnapshot)
                {
                    _lastSentSnapshot = snapshot;
                    NetManager.SendMsg(MsgType.PlayerConfig, Serialize(players[own]));
                    Plugin.Log.LogInfo($"[Config] Sent P{own}: {snapshot}");
                }
            }

            // 2. EVERY remote slot: reconcile toward its last received config.
            for (int remote = 0; remote < NetManager.MaxSlots; remote++)
            {
                if (remote == own) continue;
                var data = _received[remote];
                if (data == null || remote >= players.Length || players[remote] == null) continue;

                if (BuildSnapshot(players[remote]) != _receivedSnapshot[remote]
                    && Time.unscaledTime - _lastApplyTime > 1f) // throttle if a skill can't apply
                {
                    _lastApplyTime = Time.unscaledTime;
                    Apply(players[remote], data);
                }
            }
        }

        private static string BuildSnapshot(Player p)
        {
            var sb = new StringBuilder(p.outfitID ?? "default");
            for (int i = 0; i < SkillSlots; i++)
            {
                var s = (p.assignedSkills != null && i < p.assignedSkills.Length)
                    ? p.assignedSkills[i] : null;
                sb.Append('|').Append(s != null ? s.skillID : string.Empty)
                  .Append(s != null && s.isSignature ? "!" : string.Empty);
            }
            return sb.ToString();
        }

        private static byte[] Serialize(Player p)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)p.playerID);
                w.Write(p.outfitID ?? "default");
                for (int i = 0; i < SkillSlots; i++)
                {
                    var s = (p.assignedSkills != null && i < p.assignedSkills.Length)
                        ? p.assignedSkills[i] : null;
                    w.Write(s != null ? s.skillID : string.Empty);
                    w.Write(s != null && s.isSignature);
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        // Snapshot string equivalent to BuildSnapshot, derived from the wire format.
        private static string SnapshotOf(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                r.ReadByte();
                var sb = new StringBuilder(r.ReadString());
                for (int i = 0; i < SkillSlots; i++)
                {
                    string id = r.ReadString();
                    bool sig = r.ReadBoolean();
                    sb.Append('|').Append(id).Append(sig ? "!" : string.Empty);
                }
                return sb.ToString();
            }
        }

        private static void Apply(Player p, byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                r.ReadByte();
                string outfit = r.ReadString();
                if (p.outfitID != outfit)
                    p.EquipOutfit(outfit);
                for (int i = 0; i < SkillSlots; i++)
                {
                    string id = r.ReadString();
                    bool sig = r.ReadBoolean();
                    var current = (p.assignedSkills != null && i < p.assignedSkills.Length)
                        ? p.assignedSkills[i] : null;
                    string currentID = current != null ? current.skillID : string.Empty;
                    bool currentSig = current != null && current.isSignature;
                    if (currentID != id || currentSig != sig)
                        p.AssignSkillSlot(i, id, setSignature: true, signatureStatus: sig);
                }
            }
            // HUD icons don't follow AssignSkillSlot alone — mirror the game's own
            // bulk-load path (Player.LoadData), which refreshes the cooldown UI after
            // assigning all slots.
            try
            {
                var hud = Traverse.Create(p).Field("lowerHUD").GetValue();
                var cooldownUI = hud != null ? Traverse.Create(hud).Field("cooldownUI").GetValue() : null;
                if (cooldownUI != null)
                    Traverse.Create(cooldownUI).Method("RefreshEntries").GetValue();
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"[Config] HUD refresh failed: {e.Message}");
            }
            Plugin.Log.LogInfo($"[Config] Applied P{p.playerID}: {BuildSnapshot(p)}");
        }
    }
}
