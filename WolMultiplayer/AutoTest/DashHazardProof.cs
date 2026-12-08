#if DEBUG
using System;
using System.IO;
using UnityEngine;
using WolMultiplayer.Network;
using WolMultiplayer.Devices;

namespace WolMultiplayer.AutoTest
{
    internal sealed class DashHazardProof : IAutoTestScenario, IScenarioHost
    {
        private readonly IScenarioHost _outer;
        private readonly NetworkDuoInputProof _join;
        private bool _joined, _failed;
        private int _phase, _hp, _corrections;
        private float _start = -1, _at;
        private Vector2 _anchor;
        private FloorSpike? _spike;
        private float _nextTrace;
        private int _lastHealth = -1;
        public DashHazardProof(IScenarioHost host) { _outer = host; _join = new NetworkDuoInputProof(this); }
        public string[] RequiredTags => new string[0]; public string[] ResidueTags => new string[0];
        public bool IsHostRole => _outer.IsHostRole; public string ScenarioName => _outer.ScenarioName;
        public void Pass(string name, string detail) { _outer.Pass(name, detail); }
        public void Fail(string name, string detail) { _failed = true; _outer.Fail(name, detail); }
        public void Finish() { if (_failed) { _phase = 99; _outer.Finish(); } else _joined = true; }
        private void Check(bool value, string name, string detail) { if (!value) throw new Exception(name + ": " + detail); Pass(name, detail); }
        private void Ack() { NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 }); }
        private bool AckReceived() { if (!PickupSyncPatch.ScenarioAckReceived) return false; PickupSyncPatch.ScenarioAckReceived = false; return true; }
        private void Key(int key, bool down) { AssignedInput.DebugKeyboard(0, IsHostRole ? "host-keyboard" : "guest-keyboard", key, down); }
        private void Go()
        {
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            { w.Write(_anchor.x); w.Write(_anchor.y); NetManager.SendMsg(MsgType.DriveGo, stream.ToArray()); }
        }
        private void MakeSpike()
        {
            bool floor = ScenarioName == "dash-floor-control" || ScenarioName == "dash-floor-hazard";
            _spike = UnityEngine.Object.Instantiate(ChaosBundle.Get(floor ? "Assets/Prefabs/Environment/FloorSpike.prefab" : "Assets/Prefabs/Environment/StaticFloorSpike.prefab"),
                new Vector3(_anchor.x + 2f, _anchor.y, 0), Quaternion.identity).GetComponent<FloorSpike>();
            if (floor) { _spike.activeDuration = 20; _spike.mode = FloorSpike.FloorSpikeMode.Trigger; _spike.currentState = FloorSpike.FloorSpikeState.Activated; }
            foreach (var col in _spike.GetComponentsInChildren<Collider2D>())
                Plugin.Log.LogInfo("[DashControl] collider=" + col.name + " trigger=" + col.isTrigger + " layer=" + LayerMask.LayerToName(col.gameObject.layer)
                    + " ignoreDash=" + Physics2D.GetIgnoreLayerCollision(col.gameObject.layer, LayerMask.NameToLayer("IgnoreEnemyAllyFloorContact")));
        }
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_start < 0) _start = now;
            try
            {
                if (now - _start > 130) throw new Exception("hazard timeout phase=" + _phase);
                if (!_joined) { _join.Tick(now); return; }
                AssignedInput.Focus(true); AssignedInput.DebugClosePanel();
                if (ScenarioName == "dash-native-control" || ScenarioName == "dash-floor-control")
                {
                    if (!IsHostRole)
                    {
                        if (PickupSyncPatch.ScenarioDoneReceived) { _phase = 99; _outer.Finish(); }
                        return;
                    }
                    var local = GameController.playerScripts[0];
                    if (_phase == 0)
                    {
                        _anchor = local.rigidbody2D.position; _hp = local.health.CurrentHealthValue; MakeSpike();
                        _phase = 1; _at = now; return;
                    }
                    if (_phase == 1)
                    {
                        if (now - _at < 0.5f) return;
                        var attack = _spike!.GetComponentInChildren<Attack>();
                        Plugin.Log.LogInfo("[DashControl] targets=" + string.Join(",", attack.atkInfo.targetNames.ToArray()));
                        Key(68, true); Key(32, true); _phase = 2; _at = now; return;
                    }
                    if (_phase == 2)
                    {
                        if (now - _at < 0.2f) return;
                        Key(68, false); Key(32, false); _phase = 3; _at = now; return;
                    }
                    if (now - _at < 2) return;
                    Plugin.Log.LogInfo("[DashControl] native host hp=" + local.health.CurrentHealthValue + " initial=" + _hp + " distance=" + Vector2.Distance(_anchor, local.rigidbody2D.position));
                    Check(local.health.CurrentHealthValue == _hp, "native-control-safe", "Unlagged local host dash across the identical native spike");
                    NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioDone, 0 });
                    _phase = 99; _outer.Finish(); return;
                }
                var player = GameController.playerScripts[1];
                if (_phase >= 1 && _phase <= 6 && (now >= _nextTrace || player.health.CurrentHealthValue != _lastHealth))
                {
                    _nextTrace = now + 0.05f; _lastHealth = player.health.CurrentHealthValue;
                    var attack = HarmonyLib.AccessTools.Field(typeof(Health), "currentAtkInfo").GetValue(player.health) as AttackInfo;
                    Plugin.Log.LogInfo("[DashTrace] phase=" + _phase + " t=" + now + " state=" + player.fsm.currentStateName
                        + " body=" + player.rigidbody2D.position + " hp=" + _lastHealth + " air=" + player.airborneStat.CurrentValue
                        + " move=" + player.inputDevice.GetMoveVector() + " skill1=" + player.inputDevice.GetButtonDown("Skill1")
                        + " scheme=" + player.inputDevice.inputScheme + " atk=" + (attack != null ? attack.skillID : "none")
                        + " timer=" + player.movement.dashTimer + " scale=" + Time.timeScale);
                }
                if (_phase == 0)
                {
                    if (IsHostRole)
                    {
                        _anchor = player.transform.position;
                        var partner = GameController.playerScripts[0];
                        Plugin.Log.LogInfo("[DashControl] initial partner=" + partner.rigidbody2D.position + " tested=" + _anchor);
                        // Keep the other wizard out of the measured reset/dash lane;
                        // native player separation can move both bodies after a reset.
                        Vector2 away = _anchor + new Vector2(-6, 3);
                        partner.rigidbody2D.position = away; partner.rigidbody2D.velocity = Vector2.zero; partner.transform.position = away;
                        MakeSpike(); Go();
                    }
                    else
                    {
                        if (!NetManager.PendingDriveGo || NetManager.DebugDrivePayload.Length != 8) return;
                        NetManager.ConsumeDriveGo();
                        _anchor = new Vector2(BitConverter.ToSingle(NetManager.DebugDrivePayload, 0), BitConverter.ToSingle(NetManager.DebugDrivePayload, 4)); MakeSpike(); Ack();
                    }
                    _phase = 1; _at = now; return;
                }
                if (_phase == 1)
                {
                    if (IsHostRole) { if (!AckReceived()) return; _hp = player.health.CurrentHealthValue; Go(); }
                    else { if (!NetManager.PendingDriveGo) return; NetManager.ConsumeDriveGo(); Key(68, true); }
                    _phase = 2; _at = now; return;
                }
                if (_phase == 2)
                {
                    if (!IsHostRole) { if (now - _at < 0.5f) return; Key(68, false); Ack(); }
                    else
                    {
                        if (!AckReceived()) return;
                        Check(player.health.CurrentHealthValue < _hp, "spike-control-hit", "Walking into the native static spike causes real host damage; hazard is active");
                        player.health.CurrentHealthValue = _hp;
                        player.rigidbody2D.position = _anchor; player.rigidbody2D.velocity = Vector2.zero; player.transform.position = _anchor;
                        player.fsm.ChangeState("Idle"); Go();
                    }
                    _phase = 3; _at = now; return;
                }
                if (_phase == 3)
                {
                    if (IsHostRole) { if (!AckReceived()) return; Go(); }
                    else
                    {
                        if (!NetManager.PendingDriveGo || now - _at < 3) return;
                        NetManager.ConsumeDriveGo();
                        Check(Vector2.Distance(player.transform.position, _anchor) < 0.3f, "authoritative-reset", "Host reset reconciles to the same dash origin");
                        Ack();
                    }
                    _phase = 4; _at = now; return;
                }
                if (_phase == 4)
                {
                    if (!IsHostRole)
                    {
                        if (!NetManager.PendingDriveGo) return;
                        NetManager.ConsumeDriveGo(); _corrections = PlayerStateSync.CorrectionCount;
                        Key(68, true); Key(32, true);
                    }
                    _phase = 5; _at = now; return;
                }
                if (_phase == 5)
                {
                    if (!IsHostRole)
                    {
                        if (now - _at < 0.15f) return;
                        Check(Vector2.Distance(player.transform.position, _anchor) > 0.5f, "predicted-spike-dash", "Dash crosses locally before the network round trip");
                        Key(68, false); Key(32, false);
                    }
                    _phase = 6; _at = now; return;
                }
                if (_phase == 6)
                {
                    if (now - _at < 2) return;
                    if (IsHostRole)
                    {
                        Check(player.health.CurrentHealthValue == _hp, "host-spike-dash-safe", "Native host dash avoids the same spike which damaged the walking control");
                        Go();
                    }
                    else
                    {
                        if (!NetManager.PendingDriveGo) return;
                        NetManager.ConsumeDriveGo();
                        Check(!player.IsDead && Vector2.Distance(player.transform.position, _anchor) > 1.5f
                            && PlayerStateSync.CorrectionCount - _corrections < 3,
                            "guest-spike-dash-safe", "Delayed state does not pull the guest back into the spike; rtt=" + NetManager.LastRttMs); Ack();
                    }
                    _phase = 7; return;
                }
                if (_phase == 7)
                {
                    if (IsHostRole && !AckReceived()) return;
                    _phase = 99; _outer.Finish();
                }
            }
            catch (Exception e) { Fail("dash-hazard", e.ToString()); _phase = 99; _outer.Finish(); }
        }
    }
}
#endif
