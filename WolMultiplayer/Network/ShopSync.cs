using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace WolMultiplayer.Network
{
    // Durable host stock identity. A purchase targets the displayed revision, never nearest/random stock.
    internal static class ShopSync
    {
        private sealed class Stock
        {
            internal int Id, Revision = 1, Price;
            internal Vector3 Position;
            internal float DisableRange;
            internal string Content = "", Key = "";
            internal bool Ready, Platinum, Signature, Empowered, Sale, Consumed, Relic, Cursed;
            internal StoreItem? Item;
        }
        private sealed class Manifest
        {
            internal int Generation;
            internal string Scene = "";
            internal readonly List<Stock> Entries = new List<Stock>();
            internal readonly Dictionary<int, List<string>> Inventories = new Dictionary<int, List<string>>();
        }
        private static readonly Dictionary<StoreItem, Stock> Host = new Dictionary<StoreItem, Stock>();
        private static readonly Dictionary<int, Stock> Copies = new Dictionary<int, Stock>();
        private static readonly HashSet<int> Pending = new HashSet<int>();
        private static readonly HashSet<int> InventoryBaseline = new HashSet<int>();
        private static readonly Queue<byte[]> Requests = new Queue<byte[]>();
        private static readonly object Gate = new object();
        private static readonly System.Reflection.FieldInfo Initialized = AccessTools.Field(typeof(SkillStoreItem), "initialized");
        private static readonly System.Reflection.FieldInfo Locked = AccessTools.Field(typeof(SkillStoreItem), "lockedSkillSelected");
        private static readonly System.Reflection.FieldInfo RelicId = AccessTools.Field(typeof(ItemStoreItem), "itemID");
        internal static bool Supports(StoreItem item) => item is SkillStoreItem || item is ItemStoreItem;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void RelicBaseStart(StoreItem item) { throw new NotSupportedException("Relic base Start reverse patch is missing"); }
        internal static bool RelicStartPrefix(ItemStoreItem __instance)
        {
            if (!NetManager.IsConnected || NetManager.IsHost) return true;
            RelicBaseStart(__instance);
            if (__instance.descText != null && __instance.canvasBG != null)
                __instance.canvasBG.transform.localScale = new Vector3(__instance.descText.transform.localScale.x * 1.12f, __instance.canvasBG.transform.localScale.y, 1);
            return false;
        }
        private static byte[]? _incoming;
        private static Manifest? _manifest;
        private static bool _applyNeeded;
        private static int _nextId, _generation = 1, _appliedGeneration, _minimumGeneration, _waitingHandle;
        private static float _nextSend;
        private static readonly SnapshotGate Outgoing = new SnapshotGate();
#if DEBUG
        internal static byte[]? LastRequest;
#endif
        internal static void Reset()
        {
            Outgoing.Reset();
            Host.Clear(); Copies.Clear(); Pending.Clear(); InventoryBaseline.Clear(); _incoming = null; _manifest = null;
            _nextId = 0; _generation = 1; _appliedGeneration = _minimumGeneration = _waitingHandle = 0; _nextSend = 0;
            Monitor.Enter(Gate); try { Requests.Clear(); } finally { Monitor.Exit(Gate); }
        }
        internal static void SceneChanging()
        {
            _waitingHandle = SceneManager.GetActiveScene().GetHashCode();
            InventoryBaseline.Clear();
            if (NetManager.IsHost) { _generation++; Host.Clear(); }
            else { _minimumGeneration = _appliedGeneration + 1; Copies.Clear(); Pending.Clear(); _manifest = null; }
        }
        internal static void Receive(byte[] data) { if (data.Length <= 256 * 1024) _incoming = data; }
        internal static void ReceiveRequest(byte[] data)
        {
            if (data.Length != 13) return;
            Monitor.Enter(Gate); try { if (Requests.Count < 32) Requests.Enqueue(data); } finally { Monitor.Exit(Gate); }
        }
        internal static bool UpdatePrefix(StoreItem __instance)
        {
            if (!NetManager.IsConnected || NetManager.IsHost || !Supports(__instance)) return true;
            foreach (var copy in Copies.Values) if (copy.Item == __instance && copy.Ready && copy.Key.Length > 0) return true;
            __instance.itemSpriteRenderer.enabled = false;
            if (__instance.priceMarker != null) __instance.priceMarker.gameObject.SetActive(false);
            return false; // No client RNG selection or client-side destruction while awaiting host stock.
        }
        internal static bool CostPrefix(StoreItem __instance, ref int __result)
        {
            if (!NetManager.IsConnected || NetManager.IsHost || !Supports(__instance)) return true;
            foreach (var copy in Copies.Values) if (copy.Item == __instance) { __result = copy.Price; return false; }
            return true;
        }
        internal static void Request(StoreItem item, Player player)
        {
            if (NetManager.IsHost || player == null || player.playerID != NetManager.OwnSlot) return;
            foreach (var pair in Copies)
            {
                var stock = pair.Value;
                if (stock.Item != item || !stock.Ready || !Pending.Add(stock.Id)) continue;
                using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
                {
                    w.Write((byte)player.playerID); w.Write(_appliedGeneration); w.Write(stock.Id); w.Write(stock.Revision);
                    byte[] data = stream.ToArray();
#if DEBUG
                    LastRequest = data;
#endif
                    NetManager.SendMsg(MsgType.ShopBuyRequest, data);
                }
                Plugin.Log.LogInfo("[Shop] Requested stock=" + stock.Id + " rev=" + stock.Revision + " skill=" + stock.Content);
                return;
            }
        }
        internal static void Bought(StoreItem item)
        {
            Stock stock;
            if (NetManager.IsHost && Supports(item) && Host.TryGetValue(item, out stock)) { stock.Consumed = true; _nextSend = 0; }
        }
        private static string Key(Stock stock) => stock.Content + "|" + stock.Relic + "|" + stock.Cursed + "|" + stock.Ready + "|" + stock.Platinum + "|" + stock.Signature + "|" + stock.Empowered + "|" + stock.Sale + "|" + stock.Price + "|" + stock.DisableRange;
        private static void Capture(Stock stock)
        {
            var item = stock.Item!;
            var skill = item as SkillStoreItem; var relic = item as ItemStoreItem;
            stock.Position = item.transform.position; stock.Relic = relic != null; stock.Cursed = relic != null && relic.cursedOnly;
            stock.DisableRange = item.disableRange;
            stock.Ready = skill != null ? (bool)Initialized.GetValue(skill) : relic != null && relic.ID.Length > 0 && relic.priceMarker != null;
            stock.Content = stock.Ready ? (skill != null ? skill.skillID : relic!.ID) : ""; stock.Platinum = item.usePlatinumCost;
            stock.Signature = skill != null && skill.signatureOnly; stock.Empowered = skill != null && skill.isEmpowered; stock.Sale = item.isOnSale;
            stock.Price = item.Cost;
            string key = Key(stock); if (stock.Key != key) { stock.Key = key; stock.Revision++; }
        }
        internal static void Tick()
        {
            if (!NetManager.IsConnected || LoadingScreen.loading) return;
            if (_waitingHandle != 0)
            { if (SceneManager.GetActiveScene().GetHashCode() == _waitingHandle) return; _waitingHandle = 0; }
            if (NetManager.IsHost)
            {
                if (Time.unscaledTime >= _nextSend)
                {
                    foreach (var item in UnityEngine.Object.FindObjectsOfType<StoreItem>())
                        if (Supports(item) && !Host.ContainsKey(item)) Host.Add(item, new Stock { Item = item, Id = ++_nextId });
                    foreach (var stock in Host.Values) if (stock.Item != null && !stock.Consumed) Capture(stock);
                }
                PumpRequests();
                if (Time.unscaledTime < _nextSend) return;
                _nextSend = Time.unscaledTime + 0.35f;
                using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
                {
                    w.Write(_generation); PacketIO.Text(w, SceneManager.GetActiveScene().name);
                    var entries = new List<Stock>(); foreach (var stock in Host.Values) if (stock.Item != null && !stock.Consumed) entries.Add(stock);
                    w.Write(entries.Count);
                    foreach (var stock in entries)
                    {
                        w.Write(stock.Id); w.Write(stock.Revision); w.Write(stock.Position.x); w.Write(stock.Position.y); w.Write(stock.Position.z);
                        PacketIO.Text(w, stock.Content); w.Write(stock.Price); w.Write(stock.Ready); w.Write(stock.Platinum);
                        w.Write(stock.Signature); w.Write(stock.Empowered); w.Write(stock.Sale); w.Write(stock.Relic); w.Write(stock.Cursed);
                        w.Write(stock.DisableRange);
                    }
                    var players = new List<Player>();
                    if (GameController.playerScripts != null) foreach (var player in GameController.playerScripts)
                        if (ReadyPlayer(player)) players.Add(player);
                    w.Write(players.Count);
                    foreach (var player in players)
                    {
                        w.Write(player.playerID); w.Write(player.inventory.itemDict.Count);
                        foreach (string id in player.inventory.itemDict.Keys) PacketIO.Text(w, id);
                    }
                    byte[] snapshot = stream.ToArray();
                    if (Outgoing.Send(snapshot, Time.unscaledTime)) NetManager.SendMsg(MsgType.ShopState, snapshot);
                }
                return;
            }
            var incoming = _incoming; _incoming = null;
            if (incoming != null)
            {
                try { var next = Decode(incoming); if (next.Generation >= _minimumGeneration && next.Generation >= _appliedGeneration) { _manifest = next; _applyNeeded = true; Pending.Clear(); } }
                catch (Exception e) { Plugin.Log.LogWarning("[Shop] Invalid stock snapshot dropped: " + e.Message); }
            }
            if (_manifest == null || _manifest.Scene != SceneManager.GetActiveScene().name) return;
            // Validate against the cached authoritative stock without waiting for
            // another network heartbeat if native code changes a local shelf.
            if (!_applyNeeded)
                foreach (var copy in Copies.Values)
                {
                    if (!copy.Ready) continue;
                    var item = copy.Item;
                    var skill = item as SkillStoreItem; var relic = item as ItemStoreItem;
                    if (item == null || item.priceMarker == null
                        || (skill != null && (skill.skillID != copy.Content || skill.signatureOnly != copy.Signature || skill.isEmpowered != copy.Empowered))
                        || (relic != null && (relic.ID != copy.Content || relic.cursedOnly != copy.Cursed)))
                    { _applyNeeded = true; break; }
                }
            if (!_applyNeeded) return;
            Apply(_manifest);
        }
        private static Manifest Decode(byte[] data)
        {
            using (var r = new BinaryReader(new MemoryStream(data)))
            {
                var result = new Manifest { Generation = PacketIO.Number(r), Scene = PacketIO.Text(r) };
                if (result.Generation == 0) throw new InvalidDataException("Invalid stock generation");
                int count = PacketIO.Number(r, 256); var ids = new HashSet<int>();
                for (int i = 0; i < count; i++)
                {
                    var stock = new Stock { Id = PacketIO.Number(r), Revision = PacketIO.Number(r), Position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), Content = PacketIO.Text(r), Price = PacketIO.Number(r),
                        Ready = r.ReadBoolean(), Platinum = r.ReadBoolean(), Signature = r.ReadBoolean(), Empowered = r.ReadBoolean(), Sale = r.ReadBoolean(), Relic = r.ReadBoolean(), Cursed = r.ReadBoolean(), DisableRange = r.ReadSingle() };
                    if (!Finite(stock.DisableRange) || stock.DisableRange < 0 || stock.DisableRange > 1000) throw new InvalidDataException("Invalid store visibility range");
                    if (stock.Id == 0 || stock.Revision == 0 || !ids.Add(stock.Id) || !Finite(stock.Position.x) || !Finite(stock.Position.y) || !Finite(stock.Position.z)) throw new InvalidDataException("Invalid stock identity or position");
                    if (stock.Ready && stock.Content.Length == 0) throw new InvalidDataException("Missing stock skill");
                    result.Entries.Add(stock);
                }
                count = PacketIO.Number(r, NetManager.MaxSlots);
                for (int i = 0; i < count; i++)
                {
                    int slot = PacketIO.Number(r, NetManager.MaxSlots - 1), items = PacketIO.Number(r, 64);
                    var idsInInventory = new List<string>(); var distinct = new HashSet<string>();
                    for (int n = 0; n < items; n++) { string id = PacketIO.Text(r); if (!distinct.Add(id)) throw new InvalidDataException("Duplicate inventory item"); idsInInventory.Add(id); }
                    result.Inventories.Add(slot, idsInInventory);
                }
                PacketIO.End(r); return result;
            }
        }
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value) && Mathf.Abs(value) < 100000;
        private static void Apply(Manifest manifest)
        {
            var players = GameController.playerScripts;
            if (players == null || players[0] == null || players[0].skillsDict == null) return;
            foreach (var entry in manifest.Entries)
                if (entry.Ready && (entry.Relic ? !LootManager.completeItemDict.ContainsKey(entry.Content) : !players[0].skillsDict.ContainsKey(entry.Content))) return;
            foreach (var row in manifest.Inventories) foreach (string id in row.Value) if (!LootManager.completeItemDict.ContainsKey(id)) return;
            _applyNeeded = false;
            foreach (var row in manifest.Inventories)
            {
                var player = row.Key < players.Length ? players[row.Key] : null;
                if (!ReadyPlayer(player)) { _applyNeeded = true; continue; }
                if (!InventoryBaseline.Add(player.GetInstanceID())) continue;
                // New wizard/reconnect only: preserve existing item instances, never overwrite live UI intent every tick.
                var extras = new List<string>(); foreach (string id in player.inventory.itemDict.Keys) if (!row.Value.Contains(id)) extras.Add(id);
                foreach (string id in extras) player.inventory.RemoveItem(id, true);
                foreach (string id in row.Value) if (!player.inventory.ContainsItem(id)) player.inventory.AddItem(id, false, true);
                Plugin.Log.LogInfo("[Shop] Restored inventory baseline for P" + row.Key + ": " + row.Value.Count + " relics");
            }
            _appliedGeneration = manifest.Generation;
            var ids = new HashSet<int>(); foreach (var entry in manifest.Entries) ids.Add(entry.Id);
            var remove = new List<int>(); var retiring = new HashSet<StoreItem>();
            foreach (var pair in Copies) if (!ids.Contains(pair.Key))
            {
                var copy = pair.Value;
                if (copy.Item != null)
                {
                    retiring.Add(copy.Item); copy.Item.CurrentOverheadPrompt = null;
                    if (copy.Item.priceMarker != null)
                    { if (copy.Platinum) UnityEngine.Object.Destroy(copy.Item.priceMarker.gameObject); else copy.Item.priceMarker.SetText("x"); }
                    UnityEngine.Object.Destroy(copy.Item.gameObject);
                }
                remove.Add(pair.Key);
            }
            foreach (int id in remove) { Copies.Remove(id); Pending.Remove(id); }
            var locals = UnityEngine.Object.FindObjectsOfType<StoreItem>();
            var used = new HashSet<StoreItem>(); foreach (var copy in Copies.Values) if (copy.Item != null) used.Add(copy.Item);
            foreach (var entry in manifest.Entries)
            {
                Stock previous;
                if (Copies.TryGetValue(entry.Id, out previous) && previous.Item != null) entry.Item = previous.Item;
                else
                {
                    foreach (var local in locals)
                        if (Supports(local) && (local is ItemStoreItem) == entry.Relic && !used.Contains(local) && !retiring.Contains(local)
                            && (local.transform.position - entry.Position).sqrMagnitude < 0.16f) { entry.Item = local; break; }
                    if (entry.Item == null) entry.Item = entry.Relic ? (StoreItem)Globals.ChaosInst<ItemStoreItem>(ItemStoreItem.Prefab, null, entry.Position) : Globals.ChaosInst<SkillStoreItem>(SkillStoreItem.Prefab, null, entry.Position);
                }
                used.Add(entry.Item); Copies[entry.Id] = entry;
                var item = entry.Item;
                if (item.priceMarker == null) { _applyNeeded = true; continue; } // Wait for native Start.
                var skill = item as SkillStoreItem; var relic = item as ItemStoreItem;
                bool changed = skill != null ? skill.skillID != entry.Content || skill.isEmpowered != entry.Empowered || skill.signatureOnly != entry.Signature
                    : relic != null && (relic.ID != entry.Content || relic.cursedOnly != entry.Cursed);
                if (entry.Ready && (previous == null || previous.Key != Key(entry) || changed))
                {
                    item.usePlatinumCost = entry.Platinum; item.isOnSale = entry.Sale; item.disableRange = entry.DisableRange;
                    if (skill != null)
                    {
                        skill.skillID = entry.Content; skill.signatureOnly = entry.Signature; skill.isEmpowered = entry.Empowered;
                        Locked.SetValue(skill, entry.Platinum);
                        skill.standardSR.enabled = skill.empoweredSR.enabled = skill.sigSR.enabled = false;
                        while (SkillStoreItem.currentSkills.Remove(skill)) { }
                        skill.Initialize();
                    }
                    else ApplyRelic(relic!, entry);
                    item.priceMarker.PlatinumMarker = entry.Platinum;
                    item.itemSpriteRenderer.enabled = true;
                    item.priceMarker.gameObject.SetActive(!item.disablePriceMarker && !(entry.Relic && entry.Cursed && entry.Price == 0));
                    item.priceMarker.SetText(entry.Price.ToString());
                    entry.Key = Key(entry); Pending.Remove(entry.Id);
                    Plugin.Log.LogInfo("[Shop] Stock=" + entry.Id + " rev=" + entry.Revision + " skill=" + entry.Content + " price=" + entry.Price + (entry.Platinum ? " platinum" : " gold"));
                }
                else entry.Key = previous != null ? previous.Key : "";
            }
            foreach (var local in locals) if (Supports(local) && !used.Contains(local) && !retiring.Contains(local))
            { if (local.priceMarker != null) UnityEngine.Object.Destroy(local.priceMarker.gameObject); UnityEngine.Object.Destroy(local.gameObject); }
        }
        private static bool ReadyPlayer(Player player) => player != null && player.fsm != null && player.inventory != null
            && player.skillsDict != null && player.assignedSkills != null;
        private static void ApplyRelic(ItemStoreItem item, Stock entry)
        {
            RelicId.SetValue(item, entry.Content); item.cursedOnly = entry.Cursed;
            item.itemSpriteRenderer.sprite = IconManager.GetItemIcon(entry.Content);
            item.itemText.text = TextManager.GetItemName(entry.Content);
            if (item.descText != null) item.descText.text = TextManager.GetItemDescription(entry.Content);
            var top = Traverse.Create(item).Field("topText").GetValue<UnityEngine.UI.Text>();
            if (top != null) { top.text = entry.Sale ? TextManager.GetUIText("storeItem-sale") : ""; if (entry.Sale) top.color = new Color(1, 0, 0.3f); }
            item.overheadPromptHeight = 1; item.costStat.Initialize(entry.Price);
            if (!ItemStoreItem.currentItems.Contains(item)) ItemStoreItem.currentItems.Add(item);
            if (entry.Cursed && !ItemStoreItem.cursedItems.Contains(item))
            { ItemStoreItem.cursedItems.Add(item); item.EnableCursedLight(); PoolManager.GetPoolItem<CursedAura>("CursedAura").Play(item.gameObject, new Vector3(0, -0.25f, 0)); }
            item.AnnounceSpawnEvent();
        }
        private static void PumpRequests()
        {
            while (true)
            {
                byte[] request;
                Monitor.Enter(Gate); try { if (Requests.Count == 0) return; request = Requests.Dequeue(); } finally { Monitor.Exit(Gate); }
                using (var r = new BinaryReader(new MemoryStream(request)))
                {
                    int slot = r.ReadByte(), generation = r.ReadInt32(), id = r.ReadInt32(), revision = r.ReadInt32();
                    Stock? found = null; foreach (var stock in Host.Values) if (stock.Id == id) { found = stock; break; }
                    if (found != null && found.Item != null && !found.Consumed) Capture(found);
                    var players = GameController.playerScripts;
                    if (generation != _generation || found == null || found.Consumed || !found.Ready || found.Revision != revision || found.Item == null
                        || players == null || slot <= 0 || slot >= players.Length || players[slot] == null
                        || players[slot].fsm == null || !(players[slot].fsm.currentStateName.Contains("Idle") || players[slot].fsm.currentStateName.Contains("Run"))
                        || ((Vector2)players[slot].hurtBoxTransform.position - (Vector2)found.Position).sqrMagnitude > 10f) { _nextSend = 0; continue; }
                    Plugin.Log.LogInfo("[Shop] Buying stock=" + id + " rev=" + revision + " skill=" + found.Content + " for P" + slot);
                    found.Item.Buy(players[slot]); _nextSend = 0;
                }
            }
        }
    }
}
