using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace WolMultiplayer.Network
{
    // Stable per-enemy network id. Identity is assigned at the SpawnData record
    // (host) / replay (client) point for STATIC enemies, and at the runtime spawn
    // event for DYNAMIC enemies (factory waves, summons). Either way the host owns
    // the id and the client binds the same number, so lookups match on both sides.
    public class EnemyNetId : MonoBehaviour
    {
        public int Id = -1;
    }

    // PHASE 2: stable ids for ALL enemies (static + dynamic) + host→client
    // pos/facing/HP/state mirroring (interpolated, with short extrapolation) +
    // authoritative death + client AI suppression (see EntityUpdatePatch).
    public static class EnemyStateSync
    {
        // Authoritative registry of SYNCED enemies, keyed by network id.
        private static readonly Dictionary<int, Enemy> _byId = new Dictionary<int, Enemy>();
        private static readonly List<int> _tmpDead = new List<int>();

        // Host: monotonic id allocator. Static enemies take ids 0..S-1 (their record
        // index); dynamic enemies take S, S+1, … via HostAllocId. Reset per level.
        private static int _nextId;

        // Client: true only while we are replaying a host-sent spawn, so the
        // Enemy.Spawn client-suppression prefix lets THAT spawn through while still
        // blocking the client's own factories/summoners.
        public static bool ClientSpawnActive;

        private class Buf
        {
            public Vector2 Prev, Cur;
            public float PrevTime, CurTime;
            public float PrevServerTime, CurServerTime;
            public byte Facing;
            public int Hp;
            public string? State;
            public bool HasPrev;
            public int Animation;
            public float AnimationTime, AnimationSpeed;
            public bool Visible;
        }
        private static readonly Dictionary<int, Buf> _buf = new Dictionary<int, Buf>();
        private const float SendInterval = 0.05f;   // 20 Hz host send
        private const float MaxExtrap    = 0.15f;   // cap dead-reckoning to 150 ms

        private const string DeadStateName = "Dead";

        private static float _lastDiag;
        private static uint _serial, _lastSerial;
        private static float _lastServerTime;

        public static void ResetLevel()
        {
            _lastSerial = 0;
            _lastServerTime = 0;
            _byId.Clear();
            _buf.Clear();
            _nextId = 0;
        }

        // Bind an id to a spawned enemy (static: index; dynamic: host-allocated).
        internal static System.Collections.Generic.Dictionary<int, Enemy> SnapshotIds() => new System.Collections.Generic.Dictionary<int, Enemy>(_byId);
        // F9: summoner-minion relay needs the host/client enemy registry.
        public static bool TryGetEnemy(int id, out Enemy enemy)
        {
            return _byId.TryGetValue(id, out enemy) && enemy != null;
        }

        public static void AssignNetId(Enemy enemy, int id)
        {
            if (enemy == null || id < 0) return;
            var netId = enemy.GetComponent<EnemyNetId>() ?? enemy.gameObject.AddComponent<EnemyNetId>();
            netId.Id = id;
            _byId[id] = enemy;
            if (id >= _nextId) _nextId = id + 1; // keep the dynamic allocator ahead
            Plugin.Log.LogInfo($"[EnemySync] bind id {id} = {enemy.gameObject.name.Replace("(Clone)", "")}");
        }

        // ── Host: dynamic spawn ───────────────────────────────────────────────
        // Called from the Enemy.Spawn postfix for a RUNTIME spawn (record window
        // closed). Allocates the next id, binds it, and returns the wire payload the
        // client replays. Returns null if not applicable.
        public static byte[]? HostBuildDynamicSpawn(Enemy enemy, Transform parentTrans)
        {
            if (enemy == null) return null;
            int id = _nextId++;
            AssignNetId(enemy, id); // AssignNetId won't advance _nextId past id here
            string key = enemy.gameObject.name.Replace("(Clone)", string.Empty)
                                              .Replace(Globals.generatedPostfix, string.Empty);
            var pos = enemy.transform.position;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((ushort)id);
                w.Write(key);
                w.Write(pos.x);
                w.Write(pos.y);
                SpawnData.WriteParent(w, SpawnSync.EncodeParent(parentTrans));
                w.Flush();
                Plugin.Log.LogInfo($"[EnemySync] host dynamic spawn id {id} = {key} @ ({pos.x:F1},{pos.y:F1})");
                return ms.ToArray();
            }
        }

        // ── Client: apply a host-sent dynamic spawn ───────────────────────────
        public static void ClientApplySpawn(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                int id = r.ReadUInt16();
                string key = r.ReadString();
                float x = r.ReadSingle(), y = r.ReadSingle();
                var parent = SpawnSync.DecodeParent(SpawnData.ReadParent(r));

                if (_byId.ContainsKey(id)) return; // already spawned (dup delivery)

                ClientSpawnActive = true;
                try
                {
                    var enemy = Enemy.Spawn(key, new Vector3(x, y, 0f), parent,
                        dropLoot: true, alerted: false, spawnCard: false);
                    if (enemy != null)
                    {
                        enemy.name += Globals.generatedPostfix;
                        AssignNetId(enemy, id);
                        Plugin.Log.LogInfo($"[EnemySync] client applied dynamic spawn id {id} = {key}");
                    }
                    else Plugin.Log.LogWarning($"[EnemySync] client dynamic spawn '{key}' returned null");
                }
                finally { ClientSpawnActive = false; }
            }
        }

        private static bool IsDead(Enemy e) =>
            e == null || (e.fsm != null && e.fsm.currentStateName == DeadStateName);

        // ── Host: snapshot of all live synced enemies ────────────────────────
        // Format: [count u16] then per enemy: [id u16][x f][y f][facing b][hp i16][state str]
        public static byte[]? HostSerialize()
        {
            if (_byId.Count == 0) return null;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(++_serial);
                w.Write(Time.unscaledTime);
                PacketIO.Text(w, UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
                long countPos = ms.Position;
                w.Write((ushort)0);
                ushort n = 0;
                foreach (var kv in _byId)
                {
                    var e = kv.Value;
                    if (IsDead(e)) continue;
                    var pos = e.transform.position;
                    short hp = e.health != null
                        ? (short)Mathf.Clamp(e.health.CurrentHealthValue, short.MinValue, short.MaxValue)
                        : (short)0;
                    w.Write((ushort)kv.Key);
                    w.Write(pos.x);
                    w.Write(pos.y);
                    w.Write((byte)e.facingDirection);
                    w.Write(hp);
                    w.Write(e.fsm != null ? e.fsm.currentStateName : string.Empty);
                    var animation = e.anim.GetCurrentAnimatorStateInfo(0);
                    w.Write(animation.fullPathHash); w.Write(animation.normalizedTime); w.Write(e.anim.speed);
                    w.Write(e.spriteRenderer != null && e.spriteRenderer.enabled);
                    n++;
                }
                MaybeDiag(true, n);
                if (n == 0) return null;
                w.Flush();
                var buf = ms.ToArray();
                buf[countPos] = (byte)(n & 0xFF);
                buf[countPos + 1] = (byte)(n >> 8);
                return buf;
            }
        }

        // ── Host: ids that just died → reliable EnemyDied. ───────────────────
        public static void HostCollectDeaths(List<int> outDead)
        {
            outDead.Clear();
            _tmpDead.Clear();
            foreach (var kv in _byId)
                if (IsDead(kv.Value)) { outDead.Add(kv.Key); _tmpDead.Add(kv.Key); }
            foreach (var id in _tmpDead) _byId.Remove(id);
        }

        // ── Client: feed a snapshot into the interpolation buffers ───────────
        public static void ClientReceive(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                uint serial = r.ReadUInt32();
                float serverTime = r.ReadSingle();
                string scene = PacketIO.Text(r);
                if (scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene().name || serial <= _lastSerial) return;
                if (float.IsNaN(serverTime) || float.IsInfinity(serverTime) || serverTime < _lastServerTime) throw new InvalidDataException("Invalid enemy simulation timestamp");
                _lastServerTime = serverTime;
                _lastSerial = serial;
                int count = r.ReadUInt16();
                if (count > 2048) throw new InvalidDataException("Invalid enemy count");
                float now = Time.unscaledTime;
                for (int i = 0; i < count; i++)
                {
                    int id = r.ReadUInt16();
                    var p = new Vector2(r.ReadSingle(), r.ReadSingle());
                    if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsInfinity(p.x) || float.IsInfinity(p.y) || Mathf.Abs(p.x) > 100000 || Mathf.Abs(p.y) > 100000) throw new InvalidDataException("Invalid enemy position");
                    byte facing = r.ReadByte();
                    int hp = r.ReadInt16();
                    string state = r.ReadString();
                    int animation = r.ReadInt32(); float animationTime = r.ReadSingle(), animationSpeed = r.ReadSingle();
                    bool visible = r.ReadBoolean();
                    if (float.IsNaN(animationTime) || float.IsInfinity(animationTime) || float.IsNaN(animationSpeed)
                        || float.IsInfinity(animationSpeed)) throw new InvalidDataException("Invalid enemy animation");

                    if (!_buf.TryGetValue(id, out var b))
                    {
                        b = new Buf { Cur = p, CurTime = now, CurServerTime = serverTime };
                        _buf[id] = b;
                    }
                    if (now > b.CurTime)
                    {
                        b.Prev = b.Cur; b.PrevTime = b.CurTime; b.PrevServerTime = b.CurServerTime; b.HasPrev = true;
                    }
                    b.Cur = p;
                    b.CurTime = now;
                    b.CurServerTime = serverTime;
                    b.Facing = facing;
                    b.Hp = hp;
                    b.State = state;
                    b.Animation = animation; b.AnimationTime = animationTime; b.AnimationSpeed = animationSpeed; b.Visible = visible;
                }
                PacketIO.End(r);
                MaybeDiag(false, (ushort)count);
            }
        }

        // ── Client: apply interpolated (or briefly extrapolated) transforms ──
        public static void ClientInterpolate()
        {
            if (_buf.Count == 0) return;
            float now = Time.unscaledTime;
            float renderTime = now - SendInterval; // render one send-interval behind
            foreach (var kv in _buf)
            {
                if (!_byId.TryGetValue(kv.Key, out var enemy) || enemy == null) continue;
                var b = kv.Value;

                Vector2 pos;
                if (!b.HasPrev)
                {
                    pos = b.Cur;
                }
                else
                {
                    float dt = b.CurTime - b.PrevTime;
                    if (dt <= 0f) dt = SendInterval;
                    float u = (renderTime - b.PrevTime) / dt;
                    if (u <= 1f)
                    {
                        pos = Vector2.Lerp(b.Prev, b.Cur, Mathf.Clamp01(u));
                    }
                    else
                    {
                        // Snapshot is late — dead-reckon along the host's last known
                        // velocity (motion, not AI), capped so we never run away.
                        float ahead = Mathf.Min((renderTime - b.CurTime), MaxExtrap);
                        float x, y;
                        SnapshotMotion.Extrapolate(b.Prev.x, b.Prev.y, b.PrevServerTime, b.Cur.x, b.Cur.y, b.CurServerTime, ahead, out x, out y);
                        pos = new Vector2(x, y);
                    }
                }

                var rb = enemy.GetComponent<Rigidbody2D>();
                if (rb != null) { rb.velocity = Vector2.zero; rb.position = pos; }
                enemy.transform.position = new Vector3(pos.x, pos.y, enemy.transform.position.z);
                enemy.facingDirection = (FacingDirection)b.Facing;
                if (enemy.health != null && enemy.health.CurrentHealthValue != b.Hp)
                    enemy.health.CurrentHealthValue = b.Hp; // host-authoritative HP

                // Alive AI OnEnter paths require host-only targets/coroutines. Replaying
                // Attack here threw and aborted the entire sync pump. Mirror the animator,
                // not AI execution; reliable ClientKill retains native death cleanup.
                if (enemy.anim != null && enemy.anim.HasState(0, b.Animation))
                {
                    var animation = enemy.anim.GetCurrentAnimatorStateInfo(0);
                    if (animation.fullPathHash != b.Animation || Mathf.Abs(animation.normalizedTime - b.AnimationTime) > 0.3f)
                        enemy.anim.Play(b.Animation, 0, b.AnimationTime);
                    enemy.anim.speed = Mathf.Clamp(b.AnimationSpeed, 0, 5);
                    if (enemy.spriteRenderer != null) enemy.spriteRenderer.enabled = b.Visible;
                }
            }
        }

        // ── Client: force a puppet enemy into its Dead state (host-driven) ───
        public static void ClientKill(int id)
        {
            if (_byId.TryGetValue(id, out var enemy) && enemy != null)
            {
                var fsm = enemy.fsm;
                if (fsm != null && fsm.currentStateName != DeadStateName
                    && fsm.HasState(DeadStateName))
                    fsm.ChangeState(DeadStateName); // EnemyDropLoot suppressed on the client
            }
            _byId.Remove(id);
            _buf.Remove(id);
        }

        private static void MaybeDiag(bool host, int count)
        {
            if (Time.unscaledTime - _lastDiag < 2f) return;
            _lastDiag = Time.unscaledTime;
            Plugin.Log.LogInfo(host
                ? $"[EnemySync] host streaming {count} enemies (registry {_byId.Count})"
                : $"[EnemySync] client applied {count} enemies (registry {_byId.Count}, buf {_buf.Count})");
        }
    }
}


