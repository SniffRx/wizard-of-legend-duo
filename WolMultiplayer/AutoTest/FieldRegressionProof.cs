#if DEBUG
using System;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Devices;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    internal sealed class FieldRegressionProof : IAutoTestScenario, IScenarioHost
    {
        private readonly IScenarioHost _outer;
        private readonly NetworkDuoInputProof _join;
        private bool _joined, _failed;
        private int _phase;
        private float _start = -1, _at, _maxError;
        private Vector2 _target = new Vector2(11, -3);
        public FieldRegressionProof(IScenarioHost host) { _outer = host; _join = new NetworkDuoInputProof(this); }
        public string[] RequiredTags => new string[0]; public string[] ResidueTags => new string[0];
        public bool IsHostRole => _outer.IsHostRole; public string ScenarioName => _outer.ScenarioName;
        public void Pass(string name, string detail) { _outer.Pass(name, detail); }
        public void Fail(string name, string detail) { _failed = true; _outer.Fail(name, detail); }
        public void Finish() { if (_failed) { _phase = 99; _outer.Finish(); } else _joined = true; }
        private void Check(bool value, string name, string detail) { if (!value) throw new Exception(name + ": " + detail); Pass(name, detail); }
        private void Key(int key, bool down) { AssignedInput.DebugKeyboard(0, IsHostRole ? "host-keyboard" : "guest-keyboard", key, down); }
        private void Go() { NetManager.SendMsg(MsgType.DriveGo, new byte[0]); }
        private void Ack() { NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 }); }
        private bool Acknowledged() { if (!PickupSyncPatch.ScenarioAckReceived) return false; PickupSyncPatch.ScenarioAckReceived = false; return true; }
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_start < 0) _start = now;
            try
            {
                if (now - _start > 130) throw new Exception("field regression timeout phase=" + _phase);
                if (!_joined) { _join.Tick(now); return; }
                AssignedInput.Focus(true); AssignedInput.DebugClosePanel();
                var p = GameController.playerScripts[1];
                if (ScenarioName == "field-portal")
                {
                    if (_phase == 0)
                    {
                        if (!IsHostRole) Ack();
                        _phase = 10; return;
                    }
                    if (_phase == 10)
                    {
                        if (IsHostRole) { if (!Acknowledged()) return; Go(); }
                        else { if (!NetManager.PendingDriveGo) return; NetManager.ConsumeDriveGo(); }
                        var portal = UnityEngine.Object.Instantiate(Portal.Prefab, new Vector3(50, 50, 0), Quaternion.identity).GetComponent<Portal>();
                        portal.createReturnPortal = false; portal.targetLocation = _target; portal.targetSpawnOffset = Vector3.up;
                        _target += Vector2.up;
                        // Execute the unmodified native coroutine, including its
                        // transform warp, hide/pause, fade and unpause. Physical
                        // portal entry/navigation is outside this focused check.
                        portal.StartCoroutine((System.Collections.IEnumerator)AccessTools.Method(typeof(Portal), "TeleportPlayer").Invoke(portal, null));
                        _phase = 11; _at = now; return;
                    }
                    if (now - _at < 1.5f) return;
                    float portalError = Vector2.Distance(p.rigidbody2D.position, _target);
                    _maxError = Mathf.Max(_maxError, portalError);
                    if (now - _at < 7) return;
                    if (IsHostRole && !Acknowledged()) return;
                    Check(portalError < 0.3f && _maxError < 1, "native-portal-rebase", "Native portal coroutine does not add another historical offset; error=" + portalError + " peak=" + _maxError + " rtt=" + NetManager.LastRttMs);
                    if (!IsHostRole) Ack();
                    _phase = 99; _outer.Finish(); return;
                }
                if (ScenarioName == "field-rebase")
                {
                    if (IsHostRole)
                    { if (!Acknowledged()) return; _phase = 99; _outer.Finish(); return; }
                    var history = (PredictionHistory)AccessTools.Field(typeof(PlayerStateSync), "History").GetValue(null);
                    Vector2 before = p.rigidbody2D.position, endpoint = before + new Vector2(25, 0);
                    history.Reset(); history.Record(1, before.x, before.y);
                    // Controlled reconciliation contract: the native portal has
                    // already moved this body, but the ack references pre-warp input.
                    p.rigidbody2D.position = endpoint; p.transform.position = endpoint;
                    AccessTools.Method(typeof(PlayerStateSync), "CorrectPredicted").Invoke(null, new object[] { p, (uint)1, endpoint });
                    float error = Vector2.Distance(p.rigidbody2D.position, endpoint);
                    Check(error < 0.001f, "hard-warp-not-additive", "A pre-warp acknowledgement must not apply a second displacement to an already teleported body; error=" + error);
                    p.rigidbody2D.position = before; p.transform.position = before; history.Reset();
                    Ack(); _phase = 99; _outer.Finish(); return;
                }
                if (ScenarioName == "field-tab")
                {
                    if (_phase == 0)
                    {
                        if (IsHostRole) { Go(); }
                        else { if (!NetManager.PendingDriveGo) return; NetManager.ConsumeDriveGo(); Key(9, true); }
                        _phase = 1; _at = now; return;
                    }
                    if (_phase == 1)
                    {
                        if (IsHostRole) { if (!Acknowledged()) return; }
                        else
                        {
                            if (now - _at < 0.2f) return;
                            Key(9, false);
                            Plugin.Log.LogInfo("[FieldTab] LeftTrigger=" + AssignedInput.Button(1, "LeftTrigger").Held + " EquipMenu=" + p.inputDevice.GetButton("EquipMenu") + " state=" + p.fsm.currentStateName);
                            Check(Traverse.Create(p.lowerHUD).Field("equipMenuActive").GetValue<bool>(), "guest-tab-menu", "Native LowerHUD opened its equip/inventory menu after the guest's physical Tab");
                            Ack();
                        }
                        _phase = 2; _at = now; return;
                    }
                    if (!IsHostRole) { if (now - _at < 0.2f) return; Key(9, true); }
                    if (now - _at < 0.5f) return;
                    if (!IsHostRole)
                    {
                        Key(9, false);
                        Check(!Traverse.Create(p.lowerHUD).Field("equipMenuActive").GetValue<bool>(), "guest-tab-close", "A second Tab closes only the guest menu");
                    }
                    _phase = 99; _outer.Finish(); return;
                }
                if (_phase == 0)
                {
                    if (IsHostRole)
                    {
                        var other = GameController.playerScripts[0];
                        other.rigidbody2D.position = new Vector2(-7, 4); other.transform.position = other.rigidbody2D.position;
                        Go();
                        if (ScenarioName == "field-warp-area") Check(p.TeleportToArea(_target, false, false), "host-native-area-warp", "Native area teleport selected a legal destination");
                        else p.RequestTeleportMoveToLocation(_target);
                    }
                    else
                    {
                        if (!NetManager.PendingDriveGo) return;
                        NetManager.ConsumeDriveGo();
                        if (ScenarioName == "field-warp-area") Check(p.TeleportToArea(_target, false, false), "guest-native-area-warp", "Native area teleport selected a legal destination");
                        else p.RequestTeleportMoveToLocation(_target);
                    }
                    _phase = 1; _at = now; return;
                }
                if (_phase == 1)
                {
                    if (now - _at < 0.75f) return;
                    float error = Vector2.Distance(p.rigidbody2D.position, _target);
                    _maxError = Mathf.Max(_maxError, error);
                    if (now - _at < 7) return;
                    if (IsHostRole && !Acknowledged()) return;
                    Check(error < 0.3f && _maxError < 1, "teleport-rebase", "Both native teleport paths converge without repeated extra offsets; error=" + error + " peak=" + _maxError + " rtt=" + NetManager.LastRttMs);
                    if (!IsHostRole) Ack();
                    _phase = 99; _outer.Finish();
                }
            }
            catch (Exception e) { Fail("field-regression", e.ToString()); _phase = 99; _outer.Finish(); }
        }
    }
}
#endif
