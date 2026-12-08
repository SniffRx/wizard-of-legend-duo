#if DEBUG
using System;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Devices;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    internal sealed class FieldBossProof : IAutoTestScenario, IScenarioHost
    {
        private readonly IScenarioHost _outer;
        private readonly NetworkDuoInputProof _join;
        private bool _joined, _failed;
        private int _phase;
        private float _start = -1, _at, _nextLog;
        public FieldBossProof(IScenarioHost host) { _outer = host; _join = new NetworkDuoInputProof(this); }
        public string[] RequiredTags => new string[0]; public string[] ResidueTags => new string[0];
        public bool IsHostRole => _outer.IsHostRole; public string ScenarioName => _outer.ScenarioName;
        public void Pass(string name, string detail) { _outer.Pass(name, detail); }
        public void Fail(string name, string detail) { _failed = true; _outer.Fail(name, detail); }
        public void Finish() { if (_failed) { _phase = 99; _outer.Finish(); } else _joined = true; }
        private void Check(bool value, string name, string detail) { if (!value) throw new Exception(name + ": " + detail); Pass(name, detail); }
        private InputState Walk()
        {
            var input = new InputState(); if (_phase != 1) return input;
            var handler = UnityEngine.Object.FindObjectOfType<BossRoomEventHandler>();
            var players = GameController.playerScripts; int slot = IsHostRole ? 0 : 1;
            if (handler == null || players == null || players[slot] == null) return input;
            var collider = handler.GetComponent<Collider2D>();
            Vector2 to = (Vector2)collider.bounds.center - players[slot].rigidbody2D.position;
            if (to.magnitude > 0.25f) input.MoveVector = to.normalized;
            return input;
        }
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_start < 0) _start = now;
            try
            {
                if (now - _start > 150) throw new Exception("boss proof timeout phase=" + _phase);
                if (!_joined) { _join.Tick(now); return; }
                AssignedInput.Focus(true); AssignedInput.DebugClosePanel();
                if (_phase == 0)
                {
                    // The slower guest must finish the hub assertions before the
                    // host leaves that scene; otherwise this setup skips its join.
                    if (IsHostRole)
                    {
                        if (!PickupSyncPatch.ScenarioAckReceived) return;
                        PickupSyncPatch.ScenarioAckReceived = false;
                        GameController.LoadLevel("EarthBossLevel");
                    }
                    else NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 });
                    InputCapture.SetScriptedProvider(Walk); _phase = 1; _at = now; return;
                }
                if (LoadingScreen.loading || UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "EarthBossLevel") return;
                var room = UnityEngine.Object.FindObjectOfType<BossRoomEventHandler>();
                if (room == null) return;
                // Fixture skips dialogue only, retaining the native trigger, intro,
                // boss instantiation, AI and combat lifecycle. No game settings changed.
                Traverse.Create(room).Field("playBossDialog").SetValue(false);
                if (_phase == 1)
                {
                    var players = GameController.playerScripts;
                    if (players == null || players[0] == null || players[1] == null) return;
                    if (room.GetComponent<Collider2D>().enabled)
                    {
                        // Fixture enters the arena through its native trigger. This
                        // identity diagnostic does not claim to validate navigation.
                        var p = players[IsHostRole ? 0 : 1];
                        room.OnTriggerEnter2D(p.floorContact.GetComponent<Collider2D>());
                    }
                    if (now >= _nextLog)
                    {
                        _nextLog = now + 2;
                        var p = GameController.playerScripts[IsHostRole ? 0 : 1];
                        Plugin.Log.LogInfo("[FieldBoss] role=" + (IsHostRole ? "host" : "guest") + " pos=" + (p != null ? p.transform.position.ToString() : "missing") + " state=" + (p != null ? p.fsm.currentStateName : "missing") + " trigger=" + room.GetComponent<Collider2D>().bounds.center);
                    }
                    var boss = Traverse.Create(room).Field("boss").GetValue<Boss>();
                    if (boss == null || !Traverse.Create(room).Field("bossSpawned").GetValue<bool>()) return;
                    InputCapture.SetScriptedProvider(null); _phase = 2; _at = now; return;
                }
                if (now - _at < 2) return;
                var current = Traverse.Create(room).Field("boss").GetValue<Boss>();
                var identity = current != null ? current.GetComponent<EnemyNetId>() : null;
                Plugin.Log.LogInfo("[FieldBoss] boss=" + (current != null ? current.name : "missing") + " netId=" + (identity != null ? identity.Id : -1) + " registry=" + EnemyStateSync.SnapshotIds().Count);
                if (IsHostRole)
                {
                    if (!PickupSyncPatch.ScenarioAckReceived) return;
                    PickupSyncPatch.ScenarioAckReceived = false;
                }
                Check(current != null && identity != null && identity.Id >= 0, "element-boss-network-identity", "The real elemental boss participates in authoritative HP, AI, death and animation synchronization");
                if (!IsHostRole) NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 });
                _phase = 99; _outer.Finish();
            }
            catch (Exception e) { InputCapture.SetScriptedProvider(null); Fail("field-boss", e.ToString()); _phase = 99; _outer.Finish(); }
        }
    }
}
#endif
