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
            public byte Facing;
            public int Hp;
            public string? State;
            public bool HasPrev;
        }
        private static readonly Dictionary<int, Buf> _buf = new Dictionary<int, Buf>();
        private const float SendInterval = 0.05f;   // 20 Hz host send
        private const float MaxExtrap    = 0.15f;   // cap dead-reckoning to 150 ms

        private const string DeadStateName = "Dead";

        private static float _lastDiag;

        public static void ResetLevel()
        {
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
                int count = r.ReadUInt16();
                float now = Time.unscaledTime;
                for (int i = 0; i < count; i++)
                {
                    int id = r.ReadUInt16();
                    var p = new Vector2(r.ReadSingle(), r.ReadSingle());
                    byte facing = r.ReadByte();
                    int hp = r.ReadInt16();
                    string state = r.ReadString();

                    if (!_buf.TryGetValue(id, out var b))
                    {
                        b = new Buf { Cur = p, CurTime = now };
                        _buf[id] = b;
                    }
                    b.Prev = b.Cur;
                    b.PrevTime = b.CurTime;
                    b.HasPrev = true;
                    b.Cur = p;
                    b.CurTime = now;
                    b.Facing = facing;
                    b.Hp = hp;
                    b.State = state;
                }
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
                        Vector2 vel = (b.Cur - b.Prev) / dt;
                        float ahead = Mathf.Min((renderTime - b.CurTime), MaxExtrap);
                        pos = b.Cur + vel * ahead;
                    }
                }

                var rb = enemy.GetComponent<Rigidbody2D>();
                if (rb != null) { rb.velocity = Vector2.zero; rb.position = pos; }
                enemy.transform.position = new Vector3(pos.x, pos.y, enemy.transform.position.z);
                enemy.facingDirection = (FacingDirection)b.Facing;
                if (enemy.health != null && enemy.health.CurrentHealthValue != b.Hp)
                    enemy.health.CurrentHealthValue = b.Hp; // host-authoritative HP

                // Drive the FSM state from the host so animations (idle/attack/hurt)
                // match. Never override a locally-dying puppet.
                if (b.State != null && enemy.fsm != null
                    && enemy.fsm.currentStateName != DeadStateName
                    && enemy.fsm.currentStateName != b.State
                    && enemy.fsm.HasState(b.State))
                    enemy.fsm.ChangeState(b.State);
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


