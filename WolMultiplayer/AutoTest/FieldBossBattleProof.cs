#if DEBUG
using System;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Devices;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // Real elemental boss, AI and native player damage. No force-clear, no HP refill.
    internal sealed class FieldBossBattleProof : IAutoTestScenario, IScenarioHost
    {
        private readonly IScenarioHost _outer;
        private readonly FieldBossProof _entry;
        private bool _ready, _failed;
        private int _phase, _edge, _casts;
        private string _skill = "Skill2";
        private string _expectedRewards = "";
        private string _pickupId = "", _hostLoadout = "";
        private static string _observedPickup = "";
        private static readonly int[] Pickups = new int[2];
        private static void AfterPickup(Player __instance, string givenID)
        { if (givenID == _observedPickup && __instance.playerID >= 0 && __instance.playerID < 2) Pickups[__instance.playerID]++; }
        private static string Loadout(Player player)
        {
            var result = "";
            foreach (var skill in player.assignedSkills) result += (skill != null ? skill.skillID + ":" + skill.IsEmpowered : "-") + "|";
            return result + (player.stockSkill != null ? player.stockSkill.skillID + ":" + player.stockSkill.IsEmpowered : "-");
        }
        private bool HasReward()
        {
            var player = GameController.playerScripts[1];
            foreach (var skill in player.assignedSkills) if (skill != null && skill.skillID == _pickupId && skill.IsEmpowered) return true;
            return player.stockSkill != null && player.stockSkill.skillID == _pickupId && player.stockSkill.IsEmpowered;
        }
        private float _start = -1, _at, _lastShot = -10, _lastDash = -10, _nextLog;
        private BossRoomEventHandler? _room;
        private Boss? _boss;
        internal FieldBossBattleProof(IScenarioHost host) { _outer = host; _entry = new FieldBossProof(this); }
        public string[] RequiredTags => new string[0]; public string[] ResidueTags => new string[0];
        public bool IsHostRole => _outer.IsHostRole; public string ScenarioName => _outer.ScenarioName;
        public void Pass(string name, string detail) { _outer.Pass(name, detail); }
        public void Fail(string name, string detail) { _failed = true; _outer.Fail(name, detail); }
        public void Finish() { if (_failed) { _phase = 99; _outer.Finish(); } else _ready = true; }
        private void Check(bool value, string name, string detail) { if (!value) throw new Exception(name + ": " + detail); Pass(name, detail); }
        private InputState Bot()
        {
            var input = new InputState(); if (_phase != 1 || _boss == null || _boss.health.CurrentHealthValue <= 0) return input;
            int own = IsHostRole ? 0 : 1;
            var mine = GameController.playerScripts[own]; if (mine == null || mine.IsDead) return input;
            Vector2 to = (Vector2)_boss.hurtBoxTransform.position - (Vector2)mine.attackOriginTrans.position;
            float distance = to.magnitude; Vector2 direction = distance > 0.01f ? to.normalized : Vector2.right;
            input.AimVector = direction;
            Vector2 tangent = new Vector2(-direction.y, direction.x) * (IsHostRole ? 1 : -1);
            input.MoveVector = distance > 1.4f ? direction : tangent;
            if (_edge == 1) { input.PressedButtons.Add(_skill); input.HeldButtons.Add(_skill); _edge = 2; }
            else if (_edge == 2) { input.ReleasedButtons.Add(_skill); _edge = 0; }
            else if (mine.fsm.currentStateName == "Idle" || mine.fsm.currentStateName == "Run")
            {
                string attackState = _boss.fsm.currentStateName;
                if (Time.unscaledTime - _lastDash > 0.85f && distance < 7 && (attackState.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) >= 0 || distance < 2))
                {
                    _lastDash = Time.unscaledTime; _skill = "Skill1"; _edge = 1;
                    input.MoveVector = tangent; return input;
                }
                if (Time.unscaledTime - _lastShot < 0.25f || distance > 3) return input;
                _lastShot = Time.unscaledTime;
                _skill = (++_casts % 8 == 0) ? "Skill3" : _casts % 5 == 0 ? "Skill2" : "Skill0"; _edge = 1;
            }
            return input;
        }
        private string Rewards()
        {
            var rows = new System.Collections.Generic.List<string>();
            foreach (var item in UnityEngine.Object.FindObjectsOfType<SkillDrop>()) if (item.gameObject.activeInHierarchy)
                rows.Add("skill:" + item.skillID + ":" + item.isEmpowered + ":" + item.isSignature);
            foreach (var item in UnityEngine.Object.FindObjectsOfType<ItemDrop>()) if (item.gameObject.activeInHierarchy) rows.Add("item:" + item.itemID);
            rows.Sort(StringComparer.Ordinal); return string.Join("|", rows.ToArray());
        }
        private string RewardWorld() => Rewards() + "#chests=" + UnityEngine.Object.FindObjectsOfType<TreasureChest>().Length;
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_start < 0) _start = now;
            try
            {
                if (now - _start > 300) throw new Exception("boss battle timeout phase=" + _phase);
                if (!_ready) { _entry.Tick(now); return; }
                AssignedInput.Focus(true); AssignedInput.DebugClosePanel();
                if (_phase == 0)
                {
                    _room = UnityEngine.Object.FindObjectOfType<BossRoomEventHandler>();
                    _boss = Traverse.Create(_room).Field("boss").GetValue<Boss>();
                    if (_boss == null) return;
                    // This native relic selects the co-op reward branch, avoiding
                    // the separate post-boss PvP duel in this particular scenario.
                    if (ScenarioName != "field-boss-duel") GameController.playerScripts[0].inventory.AddItem(BuffWithFriendship.staticID, false, true);
                    else foreach (var wizard in GameController.playerScripts)
                        if (wizard != null && wizard.inventory.ContainsItem(BuffWithFriendship.staticID)) wizard.inventory.RemoveItem(BuffWithFriendship.staticID, true);
                    if (IsHostRole)
                    {
                        FieldCombatProof.Observed = _boss; Array.Clear(FieldCombatProof.Damage, 0, FieldCombatProof.Damage.Length);
                        var sensor = new Harmony("wol.field-boss-damage-observer");
                        sensor.Patch(AccessTools.Method(typeof(Health), "TakeDamage"), new HarmonyMethod(typeof(FieldCombatProof), "BeforeDamage"), new HarmonyMethod(typeof(FieldCombatProof), "AfterDamage"));
                    }
                    if (ScenarioName != "field-boss-battle")
                    {
                        _phase = 10; _at = now; return;
                    }
                    InputCapture.SetScriptedProvider(Bot); _phase = 1; _at = now; return;
                }
                if (_phase == 10)
                {
                    if (now - _at < 1) return;
                    if (IsHostRole)
                    {
                        _boss!.health.CurrentHealthValue = 0; _boss.fsm.ChangeState("Dead");
                        Pass("diagnostic-boss-death", "Explicit host death-state injection tests the reward lifecycle; not an organic victory");
                    }
                    _phase = 11; return;
                }
                if (_phase == 11)
                {
                    if (!Traverse.Create(_room).Field("bossDefeated").GetValue<bool>()) return;
                    _phase = ScenarioName == "field-boss-duel" ? 12 : 2; _at = now; return;
                }
                if (_phase == 12)
                {
                    if (!GameController.pvp || GameController.playerScripts[1].fsm.currentStateName == "Paused") return;
                    if (IsHostRole)
                    {
                        if (!PickupSyncPatch.ScenarioAckReceived) return;
                        PickupSyncPatch.ScenarioAckReceived = false;
                        var loser = GameController.playerScripts[0];
                        loser.health.CurrentHealthValue = 0; loser.fsm.ChangeState("Dead");
                        Pass("diagnostic-duel-resolution", "Native default post-boss duel started; explicit host player death tests its result/revival lifecycle, not PvP combat");
                        _phase = 2; _at = now; return;
                    }
                    Check(true, "native-boss-duel-mode", "Guest observes native post-boss PvP and unpauses without a friendship charm");
                    NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 });
                    _phase = 13; return;
                }
                if (_phase == 13)
                {
                    if (!Traverse.Create(_room).Field("exitSpawned").GetValue<bool>()) return;
                    _phase = 2; _at = now; return;
                }
                if (_phase == 1)
                {
                    bool alive = false;
                    foreach (var player in GameController.playerScripts) if (player != null && !player.IsDead) alive = true;
                    if (!alive) throw new Exception("Both combat bots died; no organic boss victory was achieved");
                    if (now >= _nextLog)
                    {
                        _nextLog = now + 3;
                        var p = GameController.playerScripts[IsHostRole ? 0 : 1];
                        Plugin.Log.LogInfo("[BossBattle] role=" + (IsHostRole ? "host" : "guest") + " player=" + p.rigidbody2D.position + " hp=" + p.health.CurrentHealthValue
                            + " boss=" + (_boss != null ? _boss.transform.position.ToString() : "gone") + " bossHP=" + (_boss != null ? _boss.health.CurrentHealthValue : 0)
                            + " damage0=" + FieldCombatProof.Damage[0] + " damage1=" + FieldCombatProof.Damage[1] + " rtt=" + NetManager.LastRttMs);
                    }
                    if (!Traverse.Create(_room).Field("bossDefeated").GetValue<bool>()) return;
                    InputCapture.SetScriptedProvider(null);
                    Check(_boss == null || _boss.health.CurrentHealthValue <= 0, "native-boss-defeat", "Host boss death propagated without independently clearing guest HP");
                    if (IsHostRole) Check(FieldCombatProof.Damage[0] > 0 && FieldCombatProof.Damage[1] > 0, "both-players-boss-damage", "Both real player skill streams damaged the boss: " + FieldCombatProof.Damage[0] + "/" + FieldCombatProof.Damage[1]);
                    _phase = 2; _at = now; return;
                }
                if (_phase == 2)
                {
                    if (!Traverse.Create(_room).Field("exitSpawned").GetValue<bool>() || now - _at < 6) return;
                    if (ScenarioName == "field-boss-duel")
                        Check(!GameController.pvp && !GameController.playerScripts[0].IsDead && CombatSync.GhostFor(GameController.playerScripts[0]) == null,
                            "native-boss-duel-restore", "Default duel restores loser, ends PvP and leaves no false ghost before the boss reward");
                    var chests = UnityEngine.Object.FindObjectsOfType<TreasureChest>();
                    Check(chests.Length == 1, "boss-reward-chest", "Exactly one native boss reward chest is visible, count=" + chests.Length);
                    // Diagnostic: native Break exercises the actual random boss
                    // loot table. This is a reward contract, not another combat win.
                    if (IsHostRole) chests[0].fsm.ChangeState("Dead");
                    _phase = 3; _at = now; return;
                }
                if (_phase == 3)
                {
                    if (now - _at < 3) return;
                    if (IsHostRole) NetManager.SendMsg(MsgType.DriveGo, Encoding.UTF8.GetBytes(Rewards()));
                    else
                    {
                        if (!NetManager.PendingDriveGo) return; NetManager.ConsumeDriveGo();
                        string expected = Encoding.UTF8.GetString(NetManager.DebugDrivePayload);
                        _expectedRewards = expected;
                        Check(expected.Length > 0 && Rewards() == expected, "boss-reward-parity", "Host boss loot IDs, rarity and count match; host=" + expected + " guest=" + Rewards());
                        NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 });
                    }
                    _phase = 4; return;
                }
                if (_phase == 4)
                {
                    if (IsHostRole && !PickupSyncPatch.ScenarioAckReceived) return;
                    if (ScenarioName == "field-boss-pickup")
                    {
                        if (IsHostRole)
                        {
                            PickupSyncPatch.ScenarioAckReceived = false;
                            var drop = UnityEngine.Object.FindObjectOfType<SkillDrop>();
                            Check(drop != null && drop.isSignature, "native-signature-reward", "The real host boss table produced a signature ground reward");
                            _pickupId = drop!.skillID; _observedPickup = _pickupId; Array.Clear(Pickups, 0, Pickups.Length);
                            _hostLoadout = Loadout(GameController.playerScripts[0]);
                            new Harmony("wol.field-pickup-observer").Patch(AccessTools.Method(typeof(Player), "PickUpSkill"), postfix: new HarmonyMethod(typeof(FieldBossBattleProof), "AfterPickup"));
                            for (int i = 0; i < 2; i++)
                            {
                                var wizard = GameController.playerScripts[i]; Vector2 pos = drop.transform.position;
                                if (i == 0) pos += Vector2.right * 6;
                                wizard.rigidbody2D.position = pos; wizard.transform.position = pos;
                            }
                            NetManager.SendMsg(MsgType.DriveGo, Encoding.UTF8.GetBytes(_pickupId + "\n" + _hostLoadout));
                        }
                        else
                        {
                            if (!NetManager.PendingDriveGo) return;
                            NetManager.ConsumeDriveGo(); var fields = Encoding.UTF8.GetString(NetManager.DebugDrivePayload).Split('\n');
                            _pickupId = fields[0]; _hostLoadout = fields[1];
                            AssignedInput.DebugKeyboard(0, "guest-keyboard", 70, true);
                        }
                        _phase = 30; _at = now; return;
                    }
                    if (ScenarioName == "field-boss-reconnect")
                    {
                        PickupSyncPatch.ScenarioAckReceived = false;
                        if (!IsHostRole) { NetManager.Disconnect(); GameController.LoadLevel("TitleScreen"); }
                        _phase = 20; _at = now; return;
                    }
                    _phase = 99; _outer.Finish();
                }
                if (_phase == 30)
                {
                    if (!IsHostRole && now - _at > 0.6f) AssignedInput.DebugKeyboard(0, "guest-keyboard", 70, false);
                    if (now - _at < 3 || !HasReward()) return;
                    bool stillOnGround = false;
                    foreach (var drop in UnityEngine.Object.FindObjectsOfType<SkillDrop>()) if (drop.skillID == _pickupId && drop.gameObject.activeInHierarchy) stillOnGround = true;
                    if (stillOnGround) return;
                    if (IsHostRole && !PickupSyncPatch.ScenarioAckReceived) return;
                    Check(Loadout(GameController.playerScripts[0]) == _hostLoadout, "boss-reward-recipient", "Guest's actual F acquired the empowered boss reward; host loadout stayed unchanged and ground reward disappeared");
                    if (IsHostRole) Check(Pickups[0] == 0 && Pickups[1] == 1, "boss-pickup-once", "Native host PickUpSkill executed exactly once for guest, count=" + Pickups[1]);
                    else NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 });
                    _phase = 99; _outer.Finish(); return;
                }
                if (_phase == 20)
                {
                    if (IsHostRole)
                    {
                        if (!PickupSyncPatch.ScenarioAckReceived) return;
                        PickupSyncPatch.ScenarioAckReceived = false;
                        _expectedRewards = RewardWorld();
                        Plugin.Log.LogInfo("[BossRejoin] host-world=" + _expectedRewards);
                        NetManager.SendMsg(MsgType.DriveGo, Encoding.UTF8.GetBytes(_expectedRewards));
                        _phase = 22; return;
                    }
                    if (LoadingScreen.loading || now - _at < 3) return;
                    NetManager.StartClient(Plugin.HostIP.Value); _phase = 21; _at = now; return;
                }
                if (_phase == 21)
                {
                    if (!NetManager.IsConnected || LoadingScreen.loading || UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "EarthBossLevel") return;
                    var restoredRoom = UnityEngine.Object.FindObjectOfType<BossRoomEventHandler>();
                    if (restoredRoom == null || !Traverse.Create(restoredRoom).Field("exitSpawned").GetValue<bool>() || Rewards() != _expectedRewards) return;
                    NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 });
                    _phase = 22; return;
                }
                if (_phase == 22)
                {
                    if (IsHostRole)
                    {
                        if (!PickupSyncPatch.ScenarioAckReceived) return;
                        Check(RewardWorld() == _expectedRewards, "boss-rejoin-ack", "Host world stayed consistent while guest verified the completed room");
                        _phase = 99; _outer.Finish(); return;
                    }
                    if (!NetManager.PendingDriveGo) return;
                    NetManager.ConsumeDriveGo(); _expectedRewards = Encoding.UTF8.GetString(NetManager.DebugDrivePayload);
                    _phase = 23; _at = now; return;
                }
                if (_phase == 23)
                {
                    if (RewardWorld() != _expectedRewards && now - _at < 3) return;
                    Check(RewardWorld() == _expectedRewards, "boss-reward-reconnect", "Completed boss exit, exact loot and chest lifecycle match current host state; host=" + _expectedRewards + " guest=" + RewardWorld());
                    NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 });
                    _phase = 99; _outer.Finish();
                }
            }
            catch (Exception e) { InputCapture.SetScriptedProvider(null); Fail("field-boss-battle", e.ToString()); _phase = 99; _outer.Finish(); }
        }
    }
}
#endif
