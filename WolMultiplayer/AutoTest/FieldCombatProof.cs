#if DEBUG
using System;
using System.IO;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Devices;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // Native AI and real skill input only. No injected damage, forced kills or HP overrides.
    internal sealed class FieldCombatProof : IAutoTestScenario, IScenarioHost
    {
        private readonly IScenarioHost _outer;
        private readonly NetworkDuoInputProof _join;
        private bool _joined, _failed, _fighting;
        private int _phase, _round, _targetId = -1, _edge;
        private float _start = -1, _at, _lastShot = -10, _nextLog;
        private string _button = "Skill0";
        private Enemy? _target;
        internal static Enemy? Observed;
        internal static readonly int[] Damage = new int[2];
        private Harmony? _sensor;
        public FieldCombatProof(IScenarioHost host) { _outer = host; _join = new NetworkDuoInputProof(this); }
        public string[] RequiredTags => new string[0]; public string[] ResidueTags => new string[0];
        public bool IsHostRole => _outer.IsHostRole; public string ScenarioName => _outer.ScenarioName;
        public void Pass(string name, string detail) { _outer.Pass(name, detail); }
        public void Fail(string name, string detail) { _failed = true; _outer.Fail(name, detail); }
        public void Finish() { if (_failed) { _phase = 99; _outer.Finish(); } else _joined = true; }
        private void Check(bool value, string name, string detail) { if (!value) throw new Exception(name + ": " + detail); Pass(name, detail); }
        private int Shooter => _round < 2 ? 1 : 0;
        private Enemy? Target()
        {
            Enemy value; return EnemyStateSync.SnapshotIds().TryGetValue(_targetId, out value) ? value : null;
        }
        private InputState Bot()
        {
            var input = new InputState();
            int own = IsHostRole ? 0 : 1;
            if (!_fighting || own != Shooter) return input;
            var players = GameController.playerScripts; if (players == null || players[own] == null) return input;
            var mine = players[own]; var enemy = Target();
            if (mine.IsDead || enemy == null || enemy.health == null || enemy.health.CurrentHealthValue <= 0) return input;
            Vector2 to = (Vector2)enemy.hurtBoxTransform.position - (Vector2)mine.attackOriginTrans.position;
            float distance = to.magnitude; input.AimVector = distance > 0.01f ? to.normalized : Vector2.right;
            float range = (_round % 2 == 0) ? 1.3f : 4;
            if (distance > range) input.MoveVector = input.AimVector;
            if (_edge == 1) { input.PressedButtons.Add(_button); input.HeldButtons.Add(_button); _edge = 2; }
            else if (_edge == 2) { input.ReleasedButtons.Add(_button); _edge = 0; }
            else if (Time.unscaledTime - _lastShot > (_round % 2 == 0 ? 0.35f : 0.8f)
                     && distance < range + 1 && (mine.fsm.currentStateName == "Idle" || mine.fsm.currentStateName == "Run"))
            { _lastShot = Time.unscaledTime; _button = _round % 2 == 0 ? "Skill0" : "Skill2"; _edge = 1; }
            return input;
        }
        private static void BeforeDamage(Health __instance, out int __state) { __state = __instance.CurrentHealthValue; }
        private static void AfterDamage(Health __instance, AttackInfo givenAttackInfo, Entity attackEntity, int __state)
        {
            if (Observed == null || Observed.health != __instance || __state <= __instance.CurrentHealthValue) return;
            var player = attackEntity as Player ?? givenAttackInfo.entity as Player;
            int amount = __state - __instance.CurrentHealthValue;
            Plugin.Log.LogInfo("[FieldHit] attacker=" + (player != null ? player.playerID.ToString() : "unknown") + " skill=" + givenAttackInfo.skillID + " damage=" + amount);
            if (player != null && player.playerID >= 0 && player.playerID < 2) Damage[player.playerID] += amount;
        }
        private void Signal(bool fighting)
        {
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            { w.Write(_round); w.Write(_targetId); w.Write(fighting); NetManager.SendMsg(MsgType.DriveGo, stream.ToArray()); }
        }
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_start < 0) _start = now;
            try
            {
                if (now - _start > 240) throw new Exception("field combat timeout phase=" + _phase + " round=" + _round);
                if (!_joined) { _join.Tick(now); return; }
                AssignedInput.Focus(true); AssignedInput.DebugClosePanel();
                if (_phase == 0)
                {
                    _sensor = new Harmony("wol.field-combat-observer");
                    if (IsHostRole) _sensor.Patch(AccessTools.Method(typeof(Health), "TakeDamage"), new HarmonyMethod(typeof(FieldCombatProof), "BeforeDamage"), new HarmonyMethod(typeof(FieldCombatProof), "AfterDamage"));
                    InputCapture.SetScriptedProvider(Bot); _phase = 1; _at = now;
                    if (IsHostRole)
                    {
                        for (int i = 0; i < 2; i++)
                        {
                            var p = GameController.playerScripts[i]; Vector2 pos = new Vector2(-4 + i * 2, -5);
                            p.rigidbody2D.position = pos; p.transform.position = pos;
                        }
                    }
                    return;
                }
                if (!IsHostRole)
                {
                    if (NetManager.PendingDriveGo)
                    {
                        NetManager.ConsumeDriveGo();
                        if (NetManager.DebugDrivePayload.Length == 0) { _fighting = false; _phase = 99; InputCapture.SetScriptedProvider(null); _outer.Finish(); return; }
                        using (var r = new BinaryReader(new MemoryStream(NetManager.DebugDrivePayload)))
                        { _round = r.ReadInt32(); _targetId = r.ReadInt32(); _fighting = r.ReadBoolean(); _edge = 0; }
                    }
                }
                else if (_phase == 1 && now - _at > 2)
                {
                    Array.Clear(Damage, 0, Damage.Length);
                    _target = Enemy.Spawn("Ghoul", new Vector3(3, -5, 0), null, dropLoot: true, alerted: true, spawnCard: false);
                    Check(_target != null && _target.GetComponent<EnemyNetId>() != null, "native-combat-spawn-" + _round, "Native enemy is registered and relayed");
                    Observed = _target; _targetId = _target!.GetComponent<EnemyNetId>().Id;
                    _fighting = true; _edge = 0; Signal(true); _phase = 2; _at = now;
                }
                if (now >= _nextLog)
                {
                    _nextLog = now + 2;
                    var p = GameController.playerScripts[IsHostRole ? 0 : 1]; var target = Target();
                    Plugin.Log.LogInfo("[FieldCombat] role=" + (IsHostRole ? "host" : "guest") + " round=" + _round + " shooter=" + Shooter
                        + " state=" + p.fsm.currentStateName + " pos=" + p.rigidbody2D.position + " target=" + (target != null ? target.transform.position.ToString() : "gone")
                        + " hp=" + (target != null ? target.health.CurrentHealthValue : 0) + " rtt=" + NetManager.LastRttMs);
                }
                if (!IsHostRole || _phase != 2) return;
                bool dead = _target == null || _target.health.CurrentHealthValue <= 0 || _target.fsm.currentStateName == "Dead";
                if (!dead && now - _at < 40) return;
                Check(Damage[Shooter] > 0, "native-damage-player-" + Shooter + "-round-" + _round, "Real skill damage from this player reached the host enemy; total=" + Damage[Shooter]);
                Check(dead, "native-kill-round-" + _round, "The enemy died from native attacks without injected damage or forced clear");
                _fighting = false; Signal(false); _round++; _phase = 1; _at = now;
                if (_round < 4) return;
                NetManager.SendMsg(MsgType.DriveGo, new byte[0]); InputCapture.SetScriptedProvider(null); _phase = 99; _outer.Finish();
            }
            catch (Exception e) { InputCapture.SetScriptedProvider(null); Fail("field-combat", e.ToString()); _phase = 99; _outer.Finish(); }
        }
    }
}
#endif
