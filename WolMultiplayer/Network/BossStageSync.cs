using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace WolMultiplayer.Network
{
    // BossRoom instantiates directly, outside Enemy.Spawn. Only the host runs
    // its scenario; guests mirror the identified boss and terminal room state.
    internal static class BossStageSync
    {
        private sealed class Row
        {
            internal Vector2 Position, Spawn, Exit;
            internal string Kind = "";
            internal int Id = -1;
            internal bool Triggered, Ready, Defeated, Despawned, ExitSpawned, HasBoss, Wall, Paused;
        }
        private static FieldInfo Field(string name) => AccessTools.Field(typeof(BossRoomEventHandler), name);
        private static readonly FieldInfo BossField = Field("boss"), SpawnField = Field("bossSpawnPosition"), ExitField = Field("exitPosition"), WallField = Field("triggerWall"), ExitPrefab = Field("exitPortalPrefab");
        private static readonly Dictionary<int, int> HostIds = new Dictionary<int, int>();
        private static readonly Dictionary<int, Boss> Actors = new Dictionary<int, Boss>();
        private static readonly HashSet<int> Exits = new HashSet<int>(), IntroExited = new HashSet<int>();
        private static readonly SnapshotGate Outgoing = new SnapshotGate(4);
        private static byte[]? _incoming;
        private static List<Row>? _manifest;
        private static float _next;
        private static int _scene;
        private static uint _serial, _applied;
        private static bool _paused;
        internal static bool HostOnlyPrefix() => !NetManager.IsConnected || NetManager.IsHost;
        internal static void Receive(byte[] data) { if (data.Length <= 16384) _incoming = data; }
        internal static void Reset()
        { HostIds.Clear(); Actors.Clear(); Exits.Clear(); IntroExited.Clear(); Outgoing.Reset(); _incoming = null; _manifest = null; _next = 0; _scene = 0; _applied = 0; _paused = false; }
        private static bool Flag(BossRoomEventHandler room, string name) => (bool)Field(name).GetValue(room);
        private static void Vector(BinaryWriter w, Vector2 value) { w.Write(value.x); w.Write(value.y); }
        private static Vector2 Vector(BinaryReader r)
        {
            float x = r.ReadSingle(), y = r.ReadSingle();
            if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y) || Mathf.Abs(x) > 100000 || Mathf.Abs(y) > 100000) throw new InvalidDataException("Invalid boss position");
            return new Vector2(x, y);
        }
        private static bool Known(string kind) => kind == "IceBoss" || kind == "EarthBoss" || kind == "FireBoss" || kind == "AirBoss" || kind == "LightningBoss" || kind == "FinalBoss";
        internal static void Tick()
        {
            if (!NetManager.IsConnected || LoadingScreen.loading || NetManager.PendingSceneName != null) return;
            int scene = SceneManager.GetActiveScene().GetHashCode();
            if (_scene != scene) { Reset(); _scene = scene; }
            if (NetManager.IsHost) { HostTick(); return; }
            var incoming = _incoming; _incoming = null;
            if (incoming != null)
            {
                try
                {
                    using (var r = new BinaryReader(new MemoryStream(incoming)))
                    {
                        uint serial = r.ReadUInt32(); string name = PacketIO.Text(r); int count = PacketIO.Number(r, 16);
                        var rows = new List<Row>();
                        for (int i = 0; i < count; i++)
                        {
                            var row = new Row { Position = Vector(r), Kind = PacketIO.Text(r), Id = r.ReadInt32(), Spawn = Vector(r), Exit = Vector(r),
                                Triggered = r.ReadBoolean(), HasBoss = r.ReadBoolean(), Ready = r.ReadBoolean(), Defeated = r.ReadBoolean(), Despawned = r.ReadBoolean(), ExitSpawned = r.ReadBoolean(), Wall = r.ReadBoolean(), Paused = r.ReadBoolean() };
                            if (!Known(row.Kind) || row.Id < -1 || row.Id > 65535) throw new InvalidDataException("Invalid boss identity");
                            rows.Add(row);
                        }
                        PacketIO.End(r);
                        if (name == SceneManager.GetActiveScene().name && serial > _applied) { _manifest = rows; _applied = serial; }
                    }
                }
                catch (Exception e) { Plugin.Log.LogWarning("[BossStage] Dropped snapshot: " + e.Message); }
            }
            if (_manifest == null || GameController.playerScripts == null) return;
            foreach (var row in _manifest) Apply(row);
        }
        private static void HostTick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.1f;
            var rooms = UnityEngine.Object.FindObjectsOfType<BossRoomEventHandler>();
            if (rooms.Length == 0) return;
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            {
                w.Write(++_serial); PacketIO.Text(w, SceneManager.GetActiveScene().name); w.Write(rooms.Length);
                foreach (var room in rooms)
                {
                    var boss = BossField.GetValue(room) as Boss;
                    int id = -1;
                    if (boss != null)
                    {
                        var identity = boss.GetComponent<EnemyNetId>();
                        if (identity == null) { EnemyStateSync.HostBuildDynamicSpawn(boss, boss.transform.parent); identity = boss.GetComponent<EnemyNetId>(); }
                        id = identity.Id; HostIds[room.GetInstanceID()] = id;
                    }
                    else { int previous; if (HostIds.TryGetValue(room.GetInstanceID(), out previous)) id = previous; }
                    bool any = false, paused = true;
                    if (GameController.activePlayers != null) foreach (var p in GameController.activePlayers)
                        if (p != null && !p.IsDead) { any = true; paused &= p.fsm.defaultStateName == "Paused"; }
                    Vector(w, room.transform.position); PacketIO.Text(w, room.bossID); w.Write(id);
                    Vector(w, (Vector3)SpawnField.GetValue(room)); Vector(w, (Vector3)ExitField.GetValue(room));
                    w.Write(!room.GetComponent<Collider2D>().enabled); w.Write(boss != null);
                    w.Write(Flag(room, "bossSpawned")); w.Write(Flag(room, "bossDefeated")); w.Write(Flag(room, "bossDespawned")); w.Write(Flag(room, "exitSpawned"));
                    var wall = WallField.GetValue(room) as GameObject; w.Write(wall != null && wall.activeSelf); w.Write(any && paused);
                }
                byte[] data = stream.ToArray(); if (Outgoing.Send(data, Time.unscaledTime)) NetManager.SendMsg(MsgType.BossStage, data);
            }
        }
        private static void Apply(Row row)
        {
            BossRoomEventHandler? room = null;
            foreach (var candidate in UnityEngine.Object.FindObjectsOfType<BossRoomEventHandler>())
                if (candidate.bossID == row.Kind && Vector2.Distance(candidate.transform.position, row.Position) < 0.1f) { room = candidate; break; }
            if (room == null || WallField.GetValue(room) == null) return;
            room.GetComponent<Collider2D>().enabled = !row.Triggered;
            ((GameObject)WallField.GetValue(room)).SetActive(row.Wall);
            Boss boss;
            if (row.HasBoss && row.Id >= 0 && (!Actors.TryGetValue(row.Id, out boss) || boss == null))
            {
                boss = UnityEngine.Object.Instantiate(ChaosBundle.Get("Assets/Prefabs/Bosses/" + row.Kind + ".prefab"), row.Spawn, Quaternion.identity).GetComponent<Boss>();
                EnemyStateSync.AssignNetId(boss, row.Id); Actors[row.Id] = boss; BossField.SetValue(room, boss);
                Plugin.Log.LogInfo("[BossStage] Bound host boss " + row.Kind + " id=" + row.Id);
            }
            if (Actors.TryGetValue(row.Id, out boss) && boss != null)
            {
                if (row.Ready && boss.fsm != null && IntroExited.Add(row.Id)) boss.ExitIntro();
                if (row.Defeated && boss.fsm != null && boss.fsm.currentStateName != "Dead" && boss.fsm.currentStateName != "Outro")
                { boss.health.CurrentHealthValue = 0; boss.fsm.ChangeState("Dead"); }
                if (row.Despawned && boss.fsm != null && boss.fsm.currentStateName != "Outro") boss.fsm.ChangeState("Outro");
            }
            Field("bossSpawned").SetValue(room, row.Ready); Field("bossDefeated").SetValue(room, row.Defeated); Field("bossDespawned").SetValue(room, row.Despawned); Field("exitSpawned").SetValue(room, row.ExitSpawned);
            if (row.Triggered && row.Paused != _paused && GameController.activePlayers != null && GameController.activePlayers.Length > 0)
            { GameController.PauseAllPlayers(row.Paused); _paused = row.Paused; }
            if (row.ExitSpawned && Exits.Add(room.GetInstanceID()))
            {
                UnityEngine.Object.Instantiate((GameObject)ExitPrefab.GetValue(room), row.Exit, Quaternion.identity);
                Plugin.Log.LogInfo("[BossStage] Host boss exit restored");
            }
        }
    }
}
