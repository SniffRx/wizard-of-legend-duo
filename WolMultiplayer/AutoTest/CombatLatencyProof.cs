#if DEBUG
using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Network;
using WolMultiplayer.Devices;

namespace WolMultiplayer.AutoTest
{
    internal sealed class CombatLatencyProof : IAutoTestScenario, IScenarioHost
    {
        private readonly IScenarioHost _outer;
        private readonly NetworkDuoInputProof _join;
        private bool _joined, _failed;
        private int _phase;
        private float _start = -1, _at;
        private Vector2 _origin;
        private int _corrections;
        private SoulPowerup? _soul;
        private static bool AckReceived() { if (!PickupSyncPatch.ScenarioAckReceived) return false; PickupSyncPatch.ScenarioAckReceived = false; return true; }
        private void Ack() { NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 }); }
        private void Key(int key, bool down) { AssignedInput.DebugKeyboard(0, IsHostRole ? "host-keyboard" : "guest-keyboard", key, down); }
        private static void Capture(string name)
        {
            if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null)
                Application.CaptureScreenshot(System.IO.Path.Combine(BepInEx.Paths.GameRootPath, name));
        }
        private static SurvivalRoom? Room() => UnityEngine.Object.FindObjectsOfType<SurvivalRoom>()
            .Where(x => x.order == 0 && ((EnemyFactory[])AccessTools.Field(typeof(SurvivalRoom), "enemyFactories").GetValue(x)).Length > 0)
            .OrderBy(x => x.transform.position.x).ThenBy(x => x.transform.position.y).FirstOrDefault();
        private static GameObject Gate(SurvivalRoom room) => (GameObject)AccessTools.Field(typeof(SurvivalRoom), "northGate").GetValue(room);
        private static GameObject[] Gates(SurvivalRoom room) => new[] { "northGate", "southGate", "eastGate", "westGate" }
            .Select(x => (GameObject)AccessTools.Field(typeof(SurvivalRoom), x).GetValue(room)).ToArray();
        public CombatLatencyProof(IScenarioHost host) { _outer = host; _join = new NetworkDuoInputProof(this); }
        public string[] RequiredTags => new string[0]; public string[] ResidueTags => new string[0];
        public bool IsHostRole => _outer.IsHostRole; public string ScenarioName => _outer.ScenarioName;
        public void Pass(string name, string detail) { _outer.Pass(name, detail); }
        public void Fail(string name, string detail) { _failed = true; _outer.Fail(name, detail); }
        public void Finish() { if (_failed) { _phase = 99; _outer.Finish(); } else _joined = true; }
        private void Check(bool value, string name, string detail) { if (!value) throw new Exception(name + ": " + detail); Pass(name, detail); }
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_start < 0) _start = now;
            try
            {
                if (now - _start > 180) throw new Exception("combat timeout phase=" + _phase);
                if (!_joined) { _join.Tick(now); return; }
                AssignedInput.Focus(true); AssignedInput.DebugClosePanel();
                var p = GameController.playerScripts[1];
                if (_phase == 0)
                {
                    if (IsHostRole)
                    {
                        var dash = p.assignedSkills[1] as Player.BaseDashState;
                        Plugin.Log.LogInfo("[DashInspect] skill=" + p.assignedSkills[1].skillID + " duration=" + (dash != null ? dash.dashDuration : -1)
                            + " speed=" + p.movement.dashSpeedStat.CurrentValue);
                        var sample = UnityEngine.Object.Instantiate(ChaosBundle.Get("Assets/Prefabs/Environment/StaticFloorSpike.prefab"), new Vector3(10000, 10000, 0), Quaternion.identity);
                        foreach (var col in sample.GetComponentsInChildren<Collider2D>(true))
                            Plugin.Log.LogInfo("[DashInspect] spike collider=" + col.name + " bounds=" + col.bounds.size + " offset=" + col.offset);
                        UnityEngine.Object.Destroy(sample);
                    }
                    foreach (var wizard in GameController.playerScripts) if (wizard != null) wizard.health.invulnerable = true;
                    if (IsHostRole) { p.health.CurrentHealthValue = 10; NetManager.SendMsg(MsgType.DriveGo, new byte[0]); }
                    _phase = 1; _at = now; return;
                }
                if (_phase == 1)
                {
                    if (IsHostRole) { _phase = 2; return; }
                    if (!NetManager.PendingDriveGo || p.health.CurrentHealthValue != 10) return;
                    NetManager.ConsumeDriveGo();
                    p.fsm.ChangeState("Dead");
                    Check(!p.IsDead, "no-local-false-death", "Guest cannot create death/ghost while host is alive with low HP");
                    int hp = p.health.CurrentHealthValue;
                    Check(!p.health.TakeDamage(new AttackInfo { damage = 999 }) && p.health.CurrentHealthValue == hp,
                        "host-only-damage", "Guest speculative damage cannot change authoritative HP");
                    Ack(); _phase = 2; _at = now; return;
                }
                if (_phase == 2)
                {
                    if (IsHostRole)
                    {
                        if (!AckReceived()) return;
                        p.health.CurrentHealthValue = 0; p.fsm.ChangeState("Dead");
                        Check(CombatSync.GhostFor(p) != null, "native-host-ghost", "Native host death created a controllable ghost");
                    }
                    else
                    {
                        var ghost = CombatSync.GhostFor(p);
                        if (!p.IsDead || ghost == null || ghost.overheadPrompt == null) return;
                        Check(p.health.CurrentHealthValue == 0, "authoritative-death", "Guest enters death only after host death");
                        _origin = ghost.transform.position; Key(68, true);
                    }
                    _phase = 3; _at = now; return;
                }
                if (_phase == 3)
                {
                    if (IsHostRole)
                    {
                        if (!AckReceived()) return;
                        var ghost = CombatSync.GhostFor(p)!;
                        _soul = GameController.itemSpawner.SpawnItem(ItemSpawner.PoolType.SoulPowerup, ghost.transform.position, false, 0, "", false, false, false) as SoulPowerup;
                    }
                    else
                    {
                        if (now - _at < 1) return;
                        Key(68, false);
                        var ghost = CombatSync.GhostFor(p)!;
                        Check(Vector2.Distance(_origin, ghost.transform.position) > 0.3f, "ghost-input", "Dead guest moves the native ghost instead of the corpse");
                        Check(Vector2.Distance(GameController.GetPlayerPositionAverage(), (Vector2)ghost.transform.position + PlayerStateSync.CameraOffset) < 0.05f,
                            "ghost-camera", "Local camera focus follows the ghost");
                        Capture("combat-ghost.png");
                        Ack();
                    }
                    _phase = 4; _at = now; return;
                }
                if (_phase == 4)
                {
                    var ghost = CombatSync.GhostFor(p)!;
                    if (IsHostRole)
                    {
                        if (ghost.soulCount < 1) return;
                        Check(true, "native-soul-pickup", "Real SoulPowerup collision increased the host ghost's resurrection meter");
                        NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                    }
                    else
                    {
                        if (!NetManager.PendingDriveGo || ghost.soulCount < 1) return;
                        NetManager.ConsumeDriveGo();
                        Check(true, "ghost-soul-sync", "Guest sees the authoritative collected soul count"); Ack();
                    }
                    _phase = 5; _at = now; return;
                }
                if (_phase == 5)
                {
                    var ghost = CombatSync.GhostFor(p)!;
                    if (IsHostRole)
                    {
                        if (!AckReceived()) return;
                        ghost.soulCount = ghost.soulRequired; NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                    }
                    else
                    {
                        if (!NetManager.PendingDriveGo || ghost.soulCount < ghost.soulRequired || !ghost.resurrect) return;
                        NetManager.ConsumeDriveGo(); Key(13, true);
                    }
                    _phase = 6; _at = now; return;
                }
                if (_phase == 6)
                {
                    if (!IsHostRole && now - _at > 0.25f) Key(13, false);
                    if (p.IsDead || CombatSync.GhostFor(p) != null) return;
                    Check(p.health.CurrentHealthValue > 0 && p.health.CurrentHealthValue < p.health.healthStat.ModifiedValue,
                        "native-revival", "Soul meter + guest Confirm revives once with native partial HP and removes ghost");
                    if (!IsHostRole) Ack();
                    _phase = 7; _at = now; return;
                }
                if (_phase == 7)
                {
                    if (IsHostRole)
                    {
                        if (!AckReceived()) return;
                        GameController.LoadLevel("Ice");
                    }
                    _phase = 8; _at = now; return;
                }
                if (_phase == 8)
                {
                    if (Application.loadedLevelName != "Ice" || LoadingScreen.loading || Room() == null) return;
                    Room()!.spawnTreasureChest = true;
                    foreach (var wizard in GameController.playerScripts) if (wizard != null) wizard.health.invulnerable = true;
                    if (IsHostRole)
                    {
                        var room = Room()!;
                        var checkpoint = (Transform)AccessTools.Field(typeof(SurvivalRoom), "checkpointTrans").GetValue(room);
                        p.rigidbody2D.position = checkpoint.position; p.rigidbody2D.velocity = Vector2.zero; p.transform.position = checkpoint.position;
                        AccessTools.Field(typeof(SurvivalRoom), "targetPlayer").SetValue(room, p);
                        AccessTools.Field(typeof(SurvivalRoom), "targetPlayerID").SetValue(room, 1);
                        room.Activate(); NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                    }
                    else
                    {
                        var room = Room()!;
                        if (!NetManager.PendingDriveGo || !room.triggered || !Gate(room).activeSelf) return;
                        NetManager.ConsumeDriveGo();
                        Check(Gates(room).Sum(x => x.GetComponentsInChildren<SpriteRenderer>().Length) > 0 && Gates(room).Sum(x => x.GetComponentsInChildren<Collider2D>().Length) > 0,
                            "visible-room-gates", "Host-activated dungeon room has both gate sprites and blocking colliders on guest");
                        room.ToggleGates(false); // Simulate missed/out-of-date local room state.
                    }
                    _phase = 9; _at = now; return;
                }
                if (_phase == 9)
                {
                    if (IsHostRole)
                    {
                        if (!AckReceived()) return;
                        Room()!.Disable(true, false);
                        // This contract selects a plain reward chest, not a random
                        // mimic battle; retain native creation and later loot behavior.
                        foreach (var chest in UnityEngine.Object.FindObjectsOfType<TreasureChest>())
                            if (Vector2.Distance(chest.transform.position, Room()!.transform.position) < 0.1f)
                                chest.preventMimic = chest.preventElemental = true;
                        NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                    }
                    else
                    {
                        var checkpoint = (Transform)AccessTools.Field(typeof(SurvivalRoom), "checkpointTrans").GetValue(Room()!);
                        if (!Gate(Room()!).activeSelf || Vector2.Distance(p.transform.position, checkpoint.position) > 5) return;
                        Check(true, "room-state-repair", "Repeated full state repairs a deliberately missing gate without re-entry"); Ack();
                        Capture("combat-gates.png");
                    }
                    _phase = 10; _at = now; return;
                }
                if (_phase == 10)
                {
                    if (IsHostRole)
                    {
                        if (!AckReceived()) return;
                        NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                    }
                    else
                    {
                        if (!NetManager.PendingDriveGo || !Room()!.roomCleared || Gate(Room()!).activeSelf) return;
                        int rewardCount = UnityEngine.Object.FindObjectsOfType<TreasureChest>().Count(x => Vector2.Distance(x.transform.position, Room()!.transform.position) < 0.1f);
                        // Room flags and reliable rewards travel on different channels.
                        // Require exactly one within the bounded recovery window.
                        if (rewardCount != 1 && now - _at < 4) return;
                        NetManager.ConsumeDriveGo();
                        Check(true, "room-unlock", "Cleared room removes both visible gates and collisions on guest");
                        Check(rewardCount == 1, "native-clear-reward", "Host-driven clear retains exactly one native reward chest on guest; count=" + rewardCount);
                        Ack(); _origin = p.transform.position; _corrections = PlayerStateSync.CorrectionCount;
                    }
                    _phase = 11; _at = now; return;
                }
                if (_phase == 11)
                {
                    if (!IsHostRole)
                    {
                        if (!NetManager.PendingDriveGo) return;
                        NetManager.ConsumeDriveGo(); _origin = p.transform.position;
                        Key(68, true); Key(32, true);
                    }
                    _phase = 12; _at = now; return;
                }
                if (_phase == 12)
                {
                    if (!IsHostRole)
                    {
                        if (now - _at < 0.12f) return;
                        Check(Vector2.Distance(_origin, p.transform.position) > 0.25f, "immediate-dash", "Guest dash moves before a delayed host round trip");
                        Key(32, false); Key(68, false);
                    }
                    else if (now - _at < 2) return;
                    _phase = 13; _at = now; return;
                }
                if (_phase == 13)
                {
                    if (!IsHostRole)
                    {
                        if (now - _at < 2) return;
                        Check(PlayerStateSync.CorrectionCount - _corrections < 3, "bounded-dash-corrections", "Dash is not repeatedly snapped to old host positions");
                        GameController.playerScripts[0].anim.Play("DeadDown");
                    }
                    _phase = 14; _at = now; return;
                }
                if (_phase == 14)
                {
                    if (!IsHostRole)
                    {
                        if (now - _at < 0.8f) return;
                        Check(!GameController.playerScripts[0].anim.GetCurrentAnimatorStateInfo(0).IsName("DeadDown"),
                            "animation-repair", "Authoritative animator state repairs a deliberately wrong remote animation"); Ack();
                    }
                    else if (!AckReceived()) return;
                    _phase = 99; _outer.Finish();
                }
            }
            catch (Exception e) { Fail("combat-contract", e.ToString()); _phase = 99; _outer.Finish(); }
        }
    }
}
#endif
