#if DEBUG
using System;
using System.IO;
using System.Security.Cryptography;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Devices;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // Two real instances. Join/movement use the existing raw-keyboard ownership oracle.
    // Shop setup is synthetic stock; purchases call the game's real Buy, never ConfigSync.
    internal sealed class SessionContractProof : IAutoTestScenario, IScenarioHost
    {
        private readonly IScenarioHost _outer;
        private readonly NetworkDuoInputProof _join;
        private bool _seeded, _failed, _joined;
        private int _phase;
        private float _at, _start = -1;
        private GameData? _personal;
        private GameVars? _personalVars;
        private string _hash = "";
        private int _expectedGold;
        private SkillStoreItem? _stock;
        private bool _faulted, _replayed;
        private bool _shopDiag;
        private bool ShopMode => ScenarioName == "shop-contract";
        private const string Skill4 = "UseSlicingBarrage", Skill5 = "ShootVacuumShot";
        internal SessionContractProof(IScenarioHost outer) { _outer = outer; _join = new NetworkDuoInputProof(this); }
        public string[] RequiredTags => new string[0];
        public string[] ResidueTags => new string[0];
        public bool IsHostRole => _outer.IsHostRole;
        public string ScenarioName => _outer.ScenarioName;
        public void Pass(string name, string detail) { _outer.Pass(name, detail); }
        public void Fail(string name, string detail) { _failed = true; _outer.Fail(name, detail); }
        public void Finish() { if (_failed) { _phase = 99; _outer.Finish(); } else _joined = true; }
        private void Require(bool ok, string name, string detail)
        { if (!ok) throw new Exception(name + ": " + detail); Pass(name, detail); }
        private string SaveHash()
        {
            string path = Traverse.Create(typeof(GameDataManager)).Property("SavePathStr").GetValue<string>() + "GameData.gd";
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(path)));
        }
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_start < 0) _start = now;
            if (now - _start > 170) { Fail("session-timeout", "phase=" + _phase); _phase = 99; _outer.Finish(); return; }
            try
            {
                if (!_seeded)
                {
                    if (UnityEngine.Object.FindObjectOfType<TitleScreen>() == null || LoadingScreen.loading) return;
                    var data = GameDataManager.gameData;
                    data.npcDataDictionary["session-host-marker"] = IsHostRole;
                    data.npcDataDictionary["session-personal-marker"] = !IsHostRole;
                    if (!IsHostRole)
                    {
                        data.platinumWallet.balance = 777;
                        data.skillDataDictionary[Skill4] = new GameData.StoredSkillData { isUnlocked = true, signatureUnlocked = true };
                        _personal = data; _personalVars = GameDataManager.gameVars; GameDataManager.Save(false); _hash = SaveHash();
                    }
                    else data.skillDataDictionary.Remove(Skill4);
                    _seeded = true;
                }
                if (!_joined) { _join.Tick(now); return; }
                AssignedInput.Focus(true); // Hidden rendered fixtures still model a focused local keyboard.
                AssignedInput.DebugClosePanel();
                if (_phase == 0)
                {
                    if (LoadingScreen.loading) return;
                    Require(UI.SessionPanel.Minimal, "minimal-session-hud", "In-world session UI is only a small latency label");
                    var data = GameDataManager.gameData;
                    if (!IsHostRole)
                    {
                        Require(SessionProgress.Ready && SessionProgress.GuestActive && data != _personal
                            && data.npcDataDictionary["session-host-marker"] && !data.npcDataDictionary["session-personal-marker"],
                            "host-progress", "Different personal progress replaced by host session data");
                        Require(!GameController.playerScripts[1].skillsDict[Skill4].isUnlocked, "host-unlocks", "Guest-only unlocked arcana excluded");
                        GameDataManager.Save(); GameDataManager.SaveGameVars();
                        Require(SaveHash() == _hash, "guest-save-guard", "Native Save calls cannot overwrite personal GameData.gd");
                    }
                    Require(Traverse.Create(typeof(AssignedInput)).Method("NativeBinding", "Skill0").GetValue<KeyCode>() == KeyCode.Mouse0
                        && Traverse.Create(typeof(AssignedInput)).Method("NativeBinding", "Skill2").GetValue<KeyCode>() == KeyCode.Mouse1
                        && Traverse.Create(typeof(AssignedInput)).Method("NativeBinding", "Interact").GetValue<KeyCode>() == KeyCode.F
                        && Traverse.Create(typeof(AssignedInput)).Method("NativeBinding", "Map").GetValue<KeyCode>() == KeyCode.M
                        && Traverse.Create(typeof(AssignedInput)).Method("NativeBinding", "LeftTrigger").GetValue<KeyCode>() == KeyCode.Tab,
                        "native-bindings", "Mouse0/Mouse1/F/M/Tab match game settings and HUD");
                    if (IsHostRole)
                    {
                        Player.goldWallet.balance = 500; Player.platWallet.balance = 123;
                        // Fixture clears only optional slots to exercise both formerly omitted slots.
                        GameController.playerScripts[1].AssignSkillSlot(4, "", true, false);
                        GameController.playerScripts[1].AssignSkillSlot(5, "", true, false);
                    }
                    else { Player.goldWallet.balance = 9; Player.platWallet.balance = 7; }
                    _phase = 1; _at = now; return;
                }
                if (_phase == 1)
                {
                    if (now - _at < 3) return;
                    if (!IsHostRole && (Player.goldWallet.balance != 500 || Player.platWallet.balance != 123) && now - _at < 20) return;
                    Require(Player.goldWallet.balance == 500 && Player.platWallet.balance == 123,
                        "absolute-wallet", "Expected gold500/platinum123; actual=" + Player.goldWallet.balance + "/" + Player.platWallet.balance);
                    if (IsHostRole)
                    {
                        _stock = Globals.ChaosInst<SkillStoreItem>(SkillStoreItem.Prefab, null, GameController.playerScripts[1].transform.position);
                        _stock.disableRange = 0; // Synthetic hub stock must stay visible beside training dummies.
                        _stock.skillID = Skill4; _stock.usePlatinumCost = false; _stock.isEmpowered = true;
                    }
                    _phase = 2; _at = now; return;
                }
                if (_phase == 2)
                {
                    if (now - _at < 1) return;
                    if (IsHostRole)
                    {
                        _stock!.Initialize(); int cost = _stock.Cost;
                        if (!ShopMode) Require(_stock.Buy(GameController.playerScripts[1]), "guest-store-buy4", "Real host SkillStoreItem.Buy for guest, cost=" + cost);
                        _expectedGold = 500 - cost;
                    }
                    else if (ShopMode)
                    {
                        foreach (var store in UnityEngine.Object.FindObjectsOfType<SkillStoreItem>()) if (store.skillID == Skill4) { _stock = store; break; }
                        if (_stock == null) return;
                        // Deliberately corrupt a client's real card and icon, reproducing independent RNG stock.
                        _stock.skillID = "UsePoisonBolas"; _stock.isEmpowered = false; _stock.Initialize();
                        _phase = 20; _at = now; return;
                    }
                    _phase = 3; _at = now; return;
                }
                if (_phase == 20)
                {
                    if (now - _at < 1) return;
                    Require(_stock != null && _stock.skillID == Skill4 && _stock.Cost == 200 && _stock.isEmpowered
                        && _stock.itemSpriteRenderer.sprite == IconManager.GetSkillIcon(Skill4), "stock-parity", "Host repaired conflicting toxic card, icon, empowerment and price");
                    var shoppers = Traverse.Create(_stock).Field("shoppers").GetValue<System.Collections.Generic.List<Player>>();
                    if (!shoppers.Contains(GameController.playerScripts[1])) shoppers.Add(GameController.playerScripts[1]);
                    AssignedInput.DebugKeyboard(0, "guest-keyboard", 70, true);
                    _phase = 3; _at = now; return;
                }
                if (_phase == 3)
                {
                    if (ShopMode && !IsHostRole)
                    {
                        if (!_shopDiag && now - _at > 0.1f)
                        {
                            _shopDiag = true;
                            var player = GameController.playerScripts[1];
                            Plugin.Log.LogInfo("[SHOP-PROBE] state=" + player.fsm.currentStateName + " pause=" + GameUI.pauseMenu.paused
                                + " F=" + AssignedInput.Button(1, "Interact").Held + " shoppers="
                                + (_stock != null ? Traverse.Create(_stock).Field("shoppers").GetValue<System.Collections.Generic.List<Player>>().Count : -1));
                        }
                        if (now - _at > 0.3f) AssignedInput.DebugKeyboard(0, "guest-keyboard", 70, false);
                        if (!_replayed && ShopSync.LastRequest != null)
                        { NetManager.SendMsg(MsgType.ShopBuyRequest, ShopSync.LastRequest); NetManager.SendMsg(MsgType.ShopBuyRequest, ShopSync.LastRequest); _replayed = true; }
                    }
                    if (now - _at < 3) return;
                    var p = GameController.playerScripts[1];
                    if (ShopMode && p.assignedSkills[4] == null && now - _at < 15) return;
                    if (ShopMode && IsHostRole && !PickupSyncPatch.ScenarioAckReceived) return;
                    Require(p.assignedSkills[4] != null && p.assignedSkills[4].skillID == Skill4 && p.assignedSkills[4].IsEmpowered,
                        "six-slot4", "Guest empowered purchase survives repeated host snapshots");
                    if (ShopMode && !IsHostRole)
                    {
                        Require(_replayed && Player.goldWallet.balance == 300 && _stock == null, "exact-stock-purchase", "Native guest F bought the displayed card once; duplicate requests cannot charge twice; exact mirror removed");
                        NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 });
                    }
                    if (ShopMode && IsHostRole) PickupSyncPatch.ScenarioAckReceived = false;
                    if (IsHostRole)
                    {
                        Require(Player.goldWallet.balance == _expectedGold, "single-charge4", "Wallet charged once");
                        _stock = Globals.ChaosInst<SkillStoreItem>(SkillStoreItem.Prefab, null, p.transform.position);
                        _stock.disableRange = 0; // Synthetic hub stock must stay visible beside training dummies.
                        _stock.skillID = Skill5; _stock.usePlatinumCost = false; _stock.isEmpowered = false;
                    }
                    _phase = 4; _at = now; return;
                }
                if (_phase == 4)
                {
                    if (now - _at < 1) return;
                    if (IsHostRole)
                    {
                        _stock!.Initialize(); int cost = _stock.Cost;
                        Require(_stock.Buy(GameController.playerScripts[1]), "guest-store-buy5", "Real host SkillStoreItem.Buy for guest, cost=" + cost);
                        _expectedGold -= cost;
                    }
                    _phase = 5; _at = now; return;
                }
                if (_phase == 5)
                {
                    if (now - _at < 4) return;
                    var p = GameController.playerScripts[1];
                    Require(p.assignedSkills[4] != null && p.assignedSkills[4].skillID == Skill4
                        && p.assignedSkills[5] != null && p.assignedSkills[5].skillID == Skill5,
                        "six-slot45", "Both shop arcana persist on host and guest after four snapshots");
                    if (IsHostRole) Require(Player.goldWallet.balance == _expectedGold, "single-charge5", "Second purchase charged once");
                    else
                    {
                        Require(NpcOwnershipPatch.StoreApplyCount >= 2 && Player.goldWallet.balance > 0 && Player.goldWallet.balance < 500,
                            "shop-results", "Both real purchase results and shared wallet arrived");
                    }
                    if (IsHostRole) p.PickUpSkill("UseVortexOrbital");
                    _phase = 10; _at = now; return;
                }
                if (_phase == 10)
                {
                    if (now - _at < 3) return;
                    if (ShopMode && !IsHostRole) { if (!NetManager.PendingDriveGo) return; NetManager.ConsumeDriveGo(); }
                    var p = GameController.playerScripts[1];
                    Require(p.stockSkill != null && p.stockSkill.skillID == "UseVortexOrbital", "stock-skill", "Overflow pickup synchronized with six full slots");
                    if (ShopMode && IsHostRole) NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                    if (!IsHostRole)
                    {
                        var previous = p.assignedSkills[4];
                        p.AssignSkillSlot(4, p.stockSkill!.skillID, true, false);
                        p.stockSkill = previous;
                    }
                    _phase = 12; _at = now; return;
                }
                if (_phase == 12)
                {
                    if (now - _at < 4) return;
                    var p = GameController.playerScripts[1];
                    Require(p.assignedSkills[4] != null && p.assignedSkills[4].skillID == "UseVortexOrbital"
                        && p.stockSkill != null && p.stockSkill.skillID == Skill4,
                        "guest-stock-swap", "Guest reorder request accepted by host and persists across snapshots");
                    if (ShopMode && !_faulted)
                    {
                        _faulted = true;
                        AssignedInput.DebugKeyboard(0, IsHostRole ? "host-keyboard" : "guest-keyboard", 27, true);
                        _phase = 21; _at = now; return;
                    }
                    if (!IsHostRole)
                    {
                        AssignedInput.DebugKeyboard(0, "guest-keyboard", 70, true);
                    }
                    _phase = 11; _at = now; return;
                }
                if (_phase == 21)
                {
                    if (now - _at < 0.15f) return;
                    int own = IsHostRole ? 0 : 1;
                    Require(AssignedInput.Button(own, "Cancel").Held && AssignedInput.Button(own, "Menu").Held,
                        "escape-alias", "Physical Escape supplies both pause and cancellation actions");
                    Require(GameUI.pauseMenu.paused, "escape-opens-pause", "Native pause menu opened from physical Escape");
                    AssignedInput.DebugKeyboard(0, IsHostRole ? "host-keyboard" : "guest-keyboard", 27, false);
                    _phase = 22; _at = now; return;
                }
                if (_phase == 22)
                {
                    if (now - _at < 0.5f) return;
                    AssignedInput.DebugKeyboard(0, IsHostRole ? "host-keyboard" : "guest-keyboard", 27, true);
                    _phase = 24; _at = now; return;
                }
                if (_phase == 24)
                {
                    if (now - _at < 0.2f) return;
                    AssignedInput.DebugKeyboard(0, IsHostRole ? "host-keyboard" : "guest-keyboard", 27, false);
                    _phase = 25; _at = now; return;
                }
                if (_phase == 25)
                {
                    if (now - _at < 0.5f) return;
                    Require(!GameUI.pauseMenu.paused, "escape-closes-pause", "Second physical Escape closes native pause menu without Backspace");
                    _phase = 12; _at = now - 4; return;
                }
                if (_phase == 11)
                {
                    if (IsHostRole)
                    {
                        var input = NetManager.RemoteInputs[1];
                        if (!input.HeldButtons.Contains("Interact")) return;
                        Require(GameController.playerScripts[1].inputDevice.GetButton("Interact"), "guest-F-world", "Guest physical F reaches host world interaction device");
                        NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                    }
                    else
                    {
                        if (!NetManager.PendingDriveGo) return;
                        NetManager.ConsumeDriveGo();
                        NpcOwnershipPatch.LocalNpcScope = true;
                        try { Require(GameController.playerScripts[1].inputDevice.GetButton("Interact"), "guest-F-npc", "Guest F also reaches local NPC interaction scope"); }
                        finally { NpcOwnershipPatch.LocalNpcScope = false; }
                        AssignedInput.DebugKeyboard(0, "guest-keyboard", 70, false);
                        if (!ShopMode) { NetManager.Disconnect(); GameController.LoadLevel("TitleScreen"); }
                    }
                    _phase = ShopMode ? 23 : 6; _at = now; return;
                }
                if (_phase == 23)
                {
                    if (IsHostRole)
                    {
                        foreach (var p in GameController.playerScripts) if (p != null) p.skillsDict["UseDragonBreath"].isUnlocked = false;
                        GameDataManager.gameData.skillDataDictionary.Remove("UseDragonBreath");
                        _stock = Globals.ChaosInst<SkillStoreItem>(SkillStoreItem.Prefab, null, GameController.playerScripts[1].transform.position);
                        _stock.disableRange = 0; // Synthetic hub stock must stay visible beside training dummies.
                        _stock.skillID = "UseDragonBreath"; _stock.usePlatinumCost = true;
                        Traverse.Create(_stock).Field("lockedSkillSelected").SetValue(true);
                    }
                    _phase = 26; _at = now; return;
                }
                if (_phase == 26)
                {
                    if (now - _at < 1) return;
                    if (IsHostRole) { _stock!.costStat.Initialize(50); _stock.UpdatePrice(); }
                    else
                    {
                        foreach (var item in UnityEngine.Object.FindObjectsOfType<SkillStoreItem>())
                            if (item.skillID == "UseDragonBreath" && item.usePlatinumCost && item.Cost == 50) { _stock = item; break; }
                        if (_stock == null || _stock.skillID != "UseDragonBreath" || !_stock.usePlatinumCost || _stock.Cost != 50) return;
                        Require(_stock.itemSpriteRenderer.sprite == IconManager.GetSkillIcon("UseDragonBreath"), "platinum-stock", "Guest sees host dragon card with the exact platinum price");
                        var shoppers = Traverse.Create(_stock).Field("shoppers").GetValue<System.Collections.Generic.List<Player>>();
                        if (!shoppers.Contains(GameController.playerScripts[1])) shoppers.Add(GameController.playerScripts[1]);
                        AssignedInput.DebugKeyboard(0, "guest-keyboard", 70, true);
                    }
                    _phase = 27; _at = now; return;
                }
                if (_phase == 27)
                {
                    if (!IsHostRole && now - _at > 0.3f) AssignedInput.DebugKeyboard(0, "guest-keyboard", 70, false);
                    if (now - _at < 4) return;
                    if (Player.platWallet.balance != 73 && now - _at < 15) return;
                    Require(Player.platWallet.balance == 73 && GameController.playerScripts[0].skillsDict["UseDragonBreath"].isUnlocked
                        && GameController.playerScripts[1].skillsDict["UseDragonBreath"].isUnlocked
                        && GameDataManager.gameData.CheckSkillDataEntry("UseDragonBreath"), "platinum-unlock", "Exact dragon purchase costs 50 once and unlocks for both players in host progress");
                    if (!IsHostRole) { NetManager.Disconnect(); GameController.LoadLevel("TitleScreen"); _phase = 6; }
                    else
                    {
                        _stock = Globals.ChaosInst<SkillStoreItem>(SkillStoreItem.Prefab, null, new Vector3(10, 10, 0));
                        _stock.disableRange = 0; // Synthetic hub stock must stay visible beside training dummies.
                        _stock.skillID = Skill4; _stock.usePlatinumCost = false; _phase = 28;
                    }
                    _at = now; return;
                }
                if (_phase == 28)
                {
                    if (now - _at < 1) return;
                    _stock!.Initialize(); _phase = 6; _at = now; return;
                }
                if (_phase == 30)
                {
                    // Steam may retain the prior connection until its five-second liveness grace expires.
                    if (NetManager.State == ConnectionState.Idle && !LoadingScreen.loading && now - _at > 3)
                    { NetManager.StartClient(Plugin.HostIP.Value); _at = now; return; }
                    if (!NetManager.IsConnected || LoadingScreen.loading || !SessionProgress.Ready
                        || UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "PlayerRoom") return;
                    SkillStoreItem? stock = null;
                    foreach (var item in UnityEngine.Object.FindObjectsOfType<SkillStoreItem>())
                        if (item.skillID == Skill4 && Vector2.Distance(item.transform.position, new Vector2(10, 10)) < 0.1f) { stock = item; break; }
                    if (stock == null) return;
                    Require(Player.platWallet.balance == 73 && stock.itemSpriteRenderer.sprite == IconManager.GetSkillIcon(Skill4),
                        "shop-reconnect", "Full host stock and wallet restored on real disconnect/reconnect into an existing hub");
                    NetManager.Disconnect(); GameController.LoadLevel("TitleScreen"); _phase = 31; return;
                }
                if (_phase == 31)
                {
                    if (LoadingScreen.loading || SessionProgress.GuestActive) return;
                    Require(GameDataManager.gameData == _personal && SaveHash() == _hash, "reconnect-save-guard", "Personal save remains unchanged after a second session");
                    _phase = 99; _outer.Finish(); return;
                }
                if (_phase == 6)
                {
                    if (IsHostRole) { if (now - _at < (ShopMode ? 35 : 12)) return; }
                    else
                    {
                        if (LoadingScreen.loading || SessionProgress.GuestActive) return;
                        Require(GameDataManager.gameData == _personal && GameDataManager.gameVars == _personalVars && GameDataManager.gameData.npcDataDictionary["session-personal-marker"]
                            && GameDataManager.gameData.platinumWallet.balance == 777 && SaveHash() == _hash,
                            "personal-restored", "Original guest progress and file restored after leaving session");
                        if (ShopMode) { NetManager.StartClient(Plugin.HostIP.Value); _phase = 30; _at = now; return; }
                    }
                    _phase = 99; _outer.Finish();
                }
            }
            catch (Exception e) { Fail("session-contract", e.ToString()); _phase = 99; _outer.Finish(); }
        }
    }
}
#endif
