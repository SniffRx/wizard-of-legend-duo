#if DEBUG
using System;
using System.IO;
using System.Security.Cryptography;
using System.Collections;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Devices;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // Synthetic stock/price setup. Real native Buy -> request -> host Buy -> inventory and progress.
    internal sealed class RelicContractProof : IAutoTestScenario, IScenarioHost
    {
        private readonly IScenarioHost _outer;
        private readonly NetworkDuoInputProof _join;
        private bool _joined, _failed, _seeded;
        private int _phase;
        private float _start = -1, _at;
        private string _hash = "";
        private ItemStoreItem? _target, _other;
        private Vector3 _origin;
        private const string A = "DamageUp", B = "ArmorUp", C = "ArmorUpDamageDown";
        internal RelicContractProof(IScenarioHost host) { _outer = host; _join = new NetworkDuoInputProof(this); }
        public string[] RequiredTags => new string[0]; public string[] ResidueTags => new string[0];
        public bool IsHostRole => _outer.IsHostRole; public string ScenarioName => _outer.ScenarioName;
        public void Pass(string name, string detail) { _outer.Pass(name, detail); }
        public void Fail(string name, string detail) { _failed = true; _outer.Fail(name, detail); }
        public void Finish() { if (_failed) { _phase = 99; _outer.Finish(); } else _joined = true; }
        private void Check(bool value, string name, string detail) { if (!value) throw new Exception(name + ": " + detail); Pass(name, detail); }
        private void Ack() { NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 }); }
        private bool Acknowledged() { if (!PickupSyncPatch.ScenarioAckReceived) return false; PickupSyncPatch.ScenarioAckReceived = false; return true; }
        private string SaveHash()
        {
            string path = Traverse.Create(typeof(GameDataManager)).Property("SavePathStr").GetValue<string>() + "GameData.gd";
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(path)));
        }
        private static void Configure(ItemStoreItem item, string id, int price, bool platinum = false, bool cursed = false)
        {
            Traverse.Create(item).Field("itemID").SetValue(id); item.usePlatinumCost = platinum; item.cursedOnly = cursed;
            item.disableRange = 0; // Synthetic hub stock must not hide beside the training dummies.
            item.isOnSale = !platinum && !cursed; item.costStat.Initialize(price);
            item.itemSpriteRenderer.sprite = IconManager.GetItemIcon(id); item.priceMarker.PlatinumMarker = platinum; item.UpdatePrice();
            item.itemText.text = TextManager.GetItemName(id); if (item.descText != null) item.descText.text = TextManager.GetItemDescription(id);
        }
        private ItemStoreItem? Find(string id, int price, bool platinum, bool near = true)
        {
            foreach (var item in UnityEngine.Object.FindObjectsOfType<ItemStoreItem>())
                if (item.ID == id && item.Cost == price && item.usePlatinumCost == platinum
                    && (!near || Vector2.Distance(item.transform.position, GameController.playerScripts[1].transform.position) < 2)) return item;
            return null;
        }
        private void Purchase(bool duplicate = false)
        {
            ShopSync.LastRequest = null;
            Check(_target != null && !_target.Buy(GameController.playerScripts[1]), "guest-request-only", "Client native Buy submits intent without executing a local purchase");
            Check(ShopSync.LastRequest != null, "stock-identity", "Request includes the displayed relic stock identity and revision");
            if (duplicate) { NetManager.SendMsg(MsgType.ShopBuyRequest, ShopSync.LastRequest!); NetManager.SendMsg(MsgType.ShopBuyRequest, ShopSync.LastRequest!); }
        }
        private static bool Owned(int slot, string id) => GameController.playerScripts[slot].inventory.ContainsItem(id);
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_start < 0) _start = now;
            if (now - _start > 180) { Fail("relic-timeout", "phase=" + _phase); _phase = 99; _outer.Finish(); return; }
            try
            {
                if (!_seeded)
                {
                    if (UnityEngine.Object.FindObjectOfType<TitleScreen>() == null || LoadingScreen.loading) return;
                    if (!IsHostRole) { GameDataManager.Save(false); _hash = SaveHash(); }
                    _seeded = true;
                }
                if (!_joined) { _join.Tick(now); return; }
                AssignedInput.Focus(true); AssignedInput.DebugClosePanel();
                if (_phase == 0)
                {
                    if (LoadingScreen.loading) return;
                    if (IsHostRole)
                    {
                        Player.goldWallet.balance = 500; Player.platWallet.balance = 123;
                        foreach (var player in GameController.playerScripts) if (player != null)
                            foreach (string id in new[] { A, B, C }) if (player.inventory.ContainsItem(id)) player.inventory.RemoveItem(id, true);
                        _origin = GameController.playerScripts[1].transform.position;
                        _target = Globals.ChaosInst<ItemStoreItem>(ItemStoreItem.Prefab, null, _origin);
                        _other = Globals.ChaosInst<ItemStoreItem>(ItemStoreItem.Prefab, null, _origin + Vector3.right * 8);
                    }
                    _phase = 1; _at = now; return;
                }
                if (_phase == 1)
                {
                    if (now - _at < 1) return;
                    if (IsHostRole) { Configure(_target!, A, 100); Configure(_other!, A, 100); }
                    else { _target = Find(A, 100, false); if (_target == null) return; Configure(_target, B, 7); }
                    _phase = 2; _at = now; return;
                }
                if (_phase == 2)
                {
                    if (now - _at < 1) return;
                    if (IsHostRole)
                    {
                        if (!Acknowledged()) return;
                        Check(Player.goldWallet.balance == 500 && !Owned(0, A) && !Owned(1, A), "reject-stale-and-foreign", "Stale revision and another player's slot cannot purchase stock");
                        NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                    }
                    else
                    {
                        Check(_target != null && _target.ID == A && _target.Cost == 100 && _target.isOnSale
                            && _target.itemSpriteRenderer.sprite != null && _target.itemSpriteRenderer.sprite == IconManager.GetItemIcon(A) && _target.itemText.text == TextManager.GetItemName(A), "relic-parity", "Host repaired a conflicting relic ID, name, icon, sale flag and exact price");
                        Plugin.Log.LogInfo("[RELIC-VISUAL] enabled=" + _target!.itemSpriteRenderer.enabled + " alpha=" + _target.itemSpriteRenderer.color.a
                            + " nearEnemies=" + Entity.GetAllTargetsInRange(GameController.enemies, _target.transform.position, _target.disableRange).Count);
                        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-wol-ui-capture") >= 0)
                            Application.CaptureScreenshot(Path.Combine(BepInEx.Paths.GameRootPath, "relic-shelf.png"));
                        var copies = Traverse.Create(typeof(ShopSync)).Field("Copies").GetValue<IDictionary>();
                        foreach (DictionaryEntry copy in copies)
                        {
                            if (Traverse.Create(copy.Value).Field("Item").GetValue<StoreItem>() != _target) continue;
                            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
                            {
                                w.Write((byte)1); w.Write(Traverse.Create(typeof(ShopSync)).Field("_appliedGeneration").GetValue<int>());
                                w.Write(Traverse.Create(copy.Value).Field("Id").GetValue<int>()); w.Write(0);
                                NetManager.SendMsg(MsgType.ShopBuyRequest, stream.ToArray());
                                var foreign = stream.ToArray(); foreign[0] = 0;
                                Array.Copy(BitConverter.GetBytes(Traverse.Create(copy.Value).Field("Revision").GetValue<int>()), 0, foreign, 9, 4);
                                NetManager.SendMsg(MsgType.ShopBuyRequest, foreign);
                            }
                        }
                        Ack();
                    }
                    _phase = 3; _at = now; return;
                }
                if (_phase == 3)
                {
                    if (!IsHostRole) { if (!NetManager.PendingDriveGo) return; NetManager.ConsumeDriveGo(); Purchase(true); }
                    _phase = 4; _at = now; return;
                }
                if (_phase == 4)
                {
                    if (now - _at < 2 || !Owned(1, A)) return;
                    if (IsHostRole && !Acknowledged()) return;
                    Check(Owned(1, A) && !Owned(0, A) && Player.goldWallet.balance == 400, "guest-relic-owner", "Guest alone receives the bought relic on both instances; duplicate requests charge 100 once");
                    if (!IsHostRole)
                    { Check(_target == null && Find(A, 100, false, false) != null, "exact-relic-consumption", "Only the selected stock is consumed; a second identical relic stays on its shelf"); Ack(); }
                    else { _target = Globals.ChaosInst<ItemStoreItem>(ItemStoreItem.Prefab, null, _origin); }
                    _phase = 5; _at = now; return;
                }
                if (_phase == 5)
                {
                    if (now - _at < 1) return;
                    if (IsHostRole) { Configure(_target!, B, 120); Check(_target!.Buy(GameController.playerScripts[0]), "host-native-buy", "Host native relic purchase succeeds"); }
                    _phase = 6; _at = now; return;
                }
                if (_phase == 6)
                {
                    if (now - _at < 2 || !Owned(0, B)) return;
                    if (IsHostRole && !Acknowledged()) return;
                    Check(Owned(0, B) && !Owned(1, B) && Owned(1, A) && !Owned(0, A) && Player.goldWallet.balance == 280,
                        "host-relic-owner", "Host's purchase goes only to host, without replacing guest's relic");
                    if (!IsHostRole) Ack();
                    else { _target = Globals.ChaosInst<ItemStoreItem>(ItemStoreItem.Prefab, null, _origin); }
                    _phase = 7; _at = now; return;
                }
                if (_phase == 7)
                {
                    if (now - _at < 1) return;
                    if (IsHostRole) { Configure(_target!, A, 50, true); GameDataManager.gameData.UpdateItemDataEntry(A, false); }
                    else { _target = Find(A, 50, true); if (_target == null) return; Purchase(); }
                    _phase = 8; _at = now; return;
                }
                if (_phase == 8)
                {
                    if (now - _at < 2 || Player.platWallet.balance != 73) return;
                    if (IsHostRole && !Acknowledged()) return;
                    Check(GameDataManager.gameData.CheckItemDataEntry(A) && !Owned(0, A) && Owned(1, A), "relic-unlock", "Platinum purchase unlocks host progress and does not give a new equipped relic to the wrong player");
                    if (!IsHostRole) Ack();
                    else { _target = Globals.ChaosInst<ItemStoreItem>(ItemStoreItem.Prefab, null, _origin); }
                    _phase = 9; _at = now; return;
                }
                if (_phase == 9)
                {
                    if (now - _at < 1) return;
                    if (IsHostRole) Configure(_target!, C, 25, true, true);
                    else { _target = Find(C, 25, true); if (_target == null) return; Check(_target.cursedOnly, "cursed-stock", "Cursed flag and platinum price match host"); Purchase(true); }
                    _phase = 10; _at = now; return;
                }
                if (_phase == 10)
                {
                    if (now - _at < 2 || !Owned(1, C) || Player.platWallet.balance != 48) return;
                    if (IsHostRole && !Acknowledged()) return;
                    Check(!Owned(0, C) && Owned(1, C) && Owned(0, B) && Owned(1, A) && Player.goldWallet.balance == 280,
                        "cursed-owner", "Platinum cursed relic is granted only to its buyer, with one 25 deduction");
                    if (!IsHostRole) { Ack(); _phase = 14; }
                    else { NetManager.SendMsg(MsgType.DriveGo, new byte[0]); _phase = 11; }
                    _at = now; return;
                }
                if (_phase == 14)
                {
                    if (!NetManager.PendingDriveGo) return;
                    NetManager.ConsumeDriveGo(); NetManager.Disconnect(); GameController.LoadLevel("TitleScreen");
                    _phase = 11; _at = now; return;
                }
                if (_phase == 11)
                {
                    if (IsHostRole) { if (now - _at < 35) return; _phase = 99; _outer.Finish(); return; }
                    if (LoadingScreen.loading || SessionProgress.GuestActive) return;
                    Check(SaveHash() == _hash, "relic-personal-save", "Host progress and purchased relics did not overwrite guest's personal save");
                    NetManager.StartClient(Plugin.HostIP.Value); _phase = 12; _at = now; return;
                }
                if (_phase == 12)
                {
                    if (NetManager.State == ConnectionState.Idle && !LoadingScreen.loading && now - _at > 3) { NetManager.StartClient(Plugin.HostIP.Value); _at = now; return; }
                    if (!NetManager.IsConnected || LoadingScreen.loading || !SessionProgress.Ready || GameController.playerScripts[0] == null || GameController.playerScripts[1] == null) return;
                    if (!Owned(1, A) || !Owned(1, C) || !Owned(0, B) || Player.platWallet.balance != 48) return;
                    // Inventory can be restored before a newly recreated shelf finishes native Start.
                    if (Find(A, 100, false, false) == null) return;
                    Check(!Owned(0, A) && !Owned(0, C) && !Owned(1, B) && Find(A, 100, false, false) != null,
                        "relic-reconnect", "Reconnected guest recovers correct per-player relic inventory, remaining shelf and wallets");
                    NetManager.Disconnect(); GameController.LoadLevel("TitleScreen"); _phase = 13; return;
                }
                if (_phase == 13)
                {
                    if (LoadingScreen.loading || SessionProgress.GuestActive) return;
                    Check(SaveHash() == _hash, "relic-save-after-reconnect", "Personal save remains unchanged after reconnect");
                    _phase = 99; _outer.Finish();
                }
            }
            catch (Exception e) { Fail("relic-contract", "phase=" + _phase + " " + e); _phase = 99; _outer.Finish(); }
        }
    }
}
#endif
