using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace WolMultiplayer.Network
{
    // Chests and their actual host-chosen drops are durable world state, not
    // independently rolled decorations. Inventory grants still happen once at host.
    internal static class WorldRewardSync
    {
        private sealed class Chest
        {
            internal int Id, Kind, Health;
            internal Vector2 Position;
            internal string Loot = "";
            internal bool Gone, Destroyed, Opened;
            internal TreasureChest? Object;
        }
        private sealed class Drop
        {
            internal int Id, Kind;
            internal Vector2 Position;
            internal string Content = "";
            internal bool Signature, Empowered, Locked;
        }
        private static readonly Dictionary<int, Chest> Host = new Dictionary<int, Chest>();
        private static readonly Dictionary<int, TreasureChest> Chests = new Dictionary<int, TreasureChest>();
        private static readonly Dictionary<int, PickupItem> Drops = new Dictionary<int, PickupItem>();
        private static readonly Dictionary<int, string> DropKeys = new Dictionary<int, string>();
        private static readonly SnapshotGate Outgoing = new SnapshotGate(4);
        private static byte[]? _incoming;
        private static List<Chest>? _chests;
        private static List<Drop>? _drops;
        private static uint _serial, _applied;
        private static float _next, _nextLog;
        private static int _scene;
        internal static bool HostOnlyPrefix() => !NetManager.IsConnected || NetManager.IsHost;
        internal static bool ItemStayPrefix(ItemDrop __instance) => HostOnlyPrefix() || __instance.requireInteract;
        internal static void ChestStartPrefix(TreasureChest __instance)
        {
            if (HostOnlyPrefix()) return;
            __instance.preventMimic = __instance.preventElemental = true;
            __instance.dropLoot = false;
        }
        internal static bool ChestDamagePrefix(Health __instance, ref bool __result)
        {
            if (HostOnlyPrefix() || __instance.GetComponent<TreasureChest>() == null) return true;
            __result = false; return false;
        }
        internal static void Receive(byte[] data) { if (data.Length <= 256 * 1024) _incoming = data; }
        internal static void Reset()
        { Host.Clear(); Chests.Clear(); Drops.Clear(); DropKeys.Clear(); Outgoing.Reset(); _incoming = null; _chests = null; _drops = null; _next = 0; _scene = 0; _applied = 0; }
        private static void Position(BinaryWriter w, Vector2 p) { w.Write(p.x); w.Write(p.y); }
        private static Vector2 Position(BinaryReader r)
        {
            float x = r.ReadSingle(), y = r.ReadSingle();
            if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y) || Mathf.Abs(x) > 100000 || Mathf.Abs(y) > 100000) throw new InvalidDataException("Invalid reward position");
            return new Vector2(x, y);
        }
        internal static void Tick()
        {
            if (!NetManager.IsConnected || LoadingScreen.loading || LayoutGenerator.isGenerating || NetManager.PendingSceneName != null) return;
            int scene = SceneManager.GetActiveScene().GetHashCode();
            if (_scene != scene) { Reset(); _scene = scene; }
            if (NetManager.IsHost) { HostTick(); return; }
            var incoming = _incoming; _incoming = null;
            if (incoming != null)
            {
                try { Decode(incoming); }
                catch (Exception e) { if (Time.unscaledTime >= _nextLog) { _nextLog = Time.unscaledTime + 5; Plugin.Log.LogWarning("[Rewards] Dropped snapshot: " + e.Message); } }
            }
            if (_chests == null || _drops == null || GameController.playerScripts == null || GameController.playerScripts[0] == null || GameController.playerScripts[0].skillsDict == null) return;
            foreach (var row in _drops)
                if (row.Kind == 0 ? !GameController.playerScripts[0].skillsDict.ContainsKey(row.Content) : !LootManager.completeItemDict.ContainsKey(row.Content)) return;
            Apply();
        }
        private static void HostTick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.2f;
            foreach (var item in UnityEngine.Object.FindObjectsOfType<TreasureChest>())
            {
                int id = item.GetInstanceID(); Chest row;
                if (!Host.TryGetValue(id, out row)) Host.Add(id, row = new Chest { Id = id });
                row.Object = item; row.Position = item.transform.position; row.Loot = item.lootTableName;
                row.Kind = item is TreasureChestElemental ? 1 : item is TreasureChestParty ? 2 : 0;
                row.Health = item.health != null ? Mathf.Max(0, item.health.CurrentHealthValue) : 1;
                row.Destroyed = item.destroyed; row.Opened = item.opened;
            }
            var drops = new List<Drop>();
            foreach (var item in UnityEngine.Object.FindObjectsOfType<SkillDrop>())
                if (item.gameObject.activeInHierarchy && !string.IsNullOrEmpty(item.skillID)) drops.Add(new Drop { Id = item.GetInstanceID(), Kind = 0, Content = item.skillID,
                    Position = item.finishedMoving ? (Vector2)item.transform.position : item.targetVector, Signature = item.isSignature, Empowered = item.isEmpowered, Locked = item.lockedSkillSelected });
            foreach (var item in UnityEngine.Object.FindObjectsOfType<ItemDrop>())
                if (item.gameObject.activeInHierarchy && !string.IsNullOrEmpty(item.itemID)) drops.Add(new Drop { Id = item.GetInstanceID(), Kind = 1, Content = item.itemID,
                    Position = item.finishedMoving ? (Vector2)item.transform.position : item.targetVector });
            if (Host.Count > 2048 || drops.Count > 2048) return;
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            {
                w.Write(++_serial); PacketIO.Text(w, SceneManager.GetActiveScene().name); w.Write(Host.Count);
                foreach (var row in Host.Values)
                {
                    w.Write(row.Id); w.Write(row.Kind); Position(w, row.Position); PacketIO.Text(w, row.Loot); w.Write(row.Health);
                    w.Write(row.Object == null); w.Write(row.Destroyed); w.Write(row.Opened);
                }
                w.Write(drops.Count);
                foreach (var row in drops)
                { w.Write(row.Id); w.Write(row.Kind); Position(w, row.Position); PacketIO.Text(w, row.Content); w.Write(row.Signature); w.Write(row.Empowered); w.Write(row.Locked); }
                byte[] data = stream.ToArray(); if (Outgoing.Send(data, Time.unscaledTime)) NetManager.SendMsg(MsgType.WorldRewards, data);
            }
        }
        private static void Decode(byte[] data)
        {
            using (var r = new BinaryReader(new MemoryStream(data)))
            {
                uint serial = r.ReadUInt32(); string scene = PacketIO.Text(r); int count = PacketIO.Number(r, 2048);
                var chests = new List<Chest>(); var drops = new List<Drop>(); var ids = new HashSet<int>();
                for (int i = 0; i < count; i++)
                {
                    var row = new Chest { Id = r.ReadInt32(), Kind = PacketIO.Number(r, 2), Position = Position(r), Loot = PacketIO.Text(r), Health = PacketIO.Number(r), Gone = r.ReadBoolean(), Destroyed = r.ReadBoolean(), Opened = r.ReadBoolean() };
                    if (row.Id == 0 || !ids.Add(row.Id)) throw new InvalidDataException("Duplicate chest identity"); chests.Add(row);
                }
                count = PacketIO.Number(r, 2048); ids.Clear();
                for (int i = 0; i < count; i++)
                {
                    var row = new Drop { Id = r.ReadInt32(), Kind = PacketIO.Number(r, 1), Position = Position(r), Content = PacketIO.Text(r), Signature = r.ReadBoolean(), Empowered = r.ReadBoolean(), Locked = r.ReadBoolean() };
                    if (row.Id == 0 || !ids.Add(row.Id)) throw new InvalidDataException("Duplicate drop identity"); drops.Add(row);
                }
                PacketIO.End(r);
                if (scene == SceneManager.GetActiveScene().name && serial > _applied) { _applied = serial; _chests = chests; _drops = drops; }
            }
        }
        private static void Apply()
        {
            var usedChests = new HashSet<TreasureChest>();
            foreach (var row in _chests!)
            {
                TreasureChest item;
                if (row.Gone) { if (Chests.TryGetValue(row.Id, out item) && item != null) UnityEngine.Object.Destroy(item.gameObject); continue; }
                if (!Chests.TryGetValue(row.Id, out item) || item == null)
                {
                    foreach (var candidate in UnityEngine.Object.FindObjectsOfType<TreasureChest>())
                        if (!usedChests.Contains(candidate) && Vector2.Distance(candidate.transform.position, row.Position) < 0.1f) { item = candidate; break; }
                    if (item == null)
                    {
                        var prefab = row.Kind == 1 ? TreasureChestElemental.Prefab : row.Kind == 2 ? TreasureChestParty.Prefab : TreasureChest.Prefab;
                        item = UnityEngine.Object.Instantiate(prefab, row.Position, Quaternion.identity).GetComponent<TreasureChest>();
                    }
                    item.lootTableName = row.Loot; item.preventElemental = item.preventMimic = true; item.dropLoot = false; Chests[row.Id] = item;
                    Plugin.Log.LogInfo("[Rewards] Bound chest=" + row.Id + " loot=" + row.Loot);
                }
                usedChests.Add(item);
                item.transform.position = new Vector3(row.Position.x, row.Position.y, item.transform.position.z);
                if (item.health == null || item.fsm == null) continue;
                item.health.CurrentHealthValue = row.Health;
                if (row.Destroyed && !item.destroyed) item.fsm.ChangeState("Dead");
                if (row.Opened && !item.opened) { item.opened = true; item.anim.Play("OpenIdle" + item.chestType, -1, 0); }
            }
            foreach (var item in UnityEngine.Object.FindObjectsOfType<TreasureChest>()) if (!usedChests.Contains(item)) UnityEngine.Object.Destroy(item.gameObject);
            var usedDrops = new HashSet<PickupItem>();
            foreach (var row in _drops!)
            {
                PickupItem item; string key = row.Kind + "|" + row.Content + "|" + row.Signature + "|" + row.Empowered + "|" + row.Locked;
                bool exists = Drops.TryGetValue(row.Id, out item) && item != null && item.gameObject.activeInHierarchy;
                string old;
                if (!exists || !DropKeys.TryGetValue(row.Id, out old) || old != key)
                {
                    if (exists) item.Disable();
                    item = GameController.itemSpawner.GetCurrentItem(row.Kind == 0 ? ItemSpawner.PoolType.SkillDrop : ItemSpawner.PoolType.ItemDrop);
                    if (item == null) continue;
                    item.Reset(); item.transform.position = row.Position; item.targetVector = row.Position; item.finishedMoving = true; item.useLifeTime = false; item.requireInteract = true;
                    var skill = item as SkillDrop; var relic = item as ItemDrop;
                    if (skill != null) { skill.skillID = row.Content; skill.isSignature = row.Signature; skill.isEmpowered = row.Empowered; skill.lockedSkillSelected = row.Locked; }
                    else if (relic != null) relic.itemID = row.Content;
                    item.Activate(true); Drops[row.Id] = item; DropKeys[row.Id] = key;
                    Plugin.Log.LogInfo("[Rewards] Bound drop=" + row.Id + " content=" + row.Content);
                }
                item.transform.position = row.Position; usedDrops.Add(item);
            }
            foreach (var item in UnityEngine.Object.FindObjectsOfType<SkillDrop>()) if (!usedDrops.Contains(item)) item.Disable();
            foreach (var item in UnityEngine.Object.FindObjectsOfType<ItemDrop>()) if (!usedDrops.Contains(item)) item.Disable();
        }
    }
}
