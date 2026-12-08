using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace WolMultiplayer.Network
{
    // Full host state, periodically repeated: independently visited rooms and missed packets recover.
    internal static class RoomStateSync
    {
        private sealed class Row
        {
            internal Vector2 Position;
            internal int Id, Kind;
            internal bool Active, Cleared, Gates;
        }
        private static readonly FieldInfo North = AccessTools.Field(typeof(SurvivalRoom), "northGate");
        private static readonly Dictionary<int, SoulPowerup> Souls = new Dictionary<int, SoulPowerup>();
        private static byte[]? _incoming;
        private static float _nextSend, _nextLog, _nextDiagnostic;
        private static uint _serial, _lastSerial;
        private static int _scene;
        private static readonly SnapshotGate Outgoing = new SnapshotGate(4);
        private static SurvivalRoom? _clearingRoom;
        internal static bool HostOnlyPrefix() => !NetManager.IsConnected || NetManager.IsHost;
        internal static bool DisablePrefix(SurvivalRoom __instance) => HostOnlyPrefix() || _clearingRoom == __instance;
        internal static void Receive(byte[] data) { if (data.Length <= 256 * 1024) _incoming = data; }
        internal static void Reset() { _incoming = null; _lastSerial = 0; _nextSend = 0; _scene = 0; Souls.Clear(); Outgoing.Reset(); }
        private static void Position(BinaryWriter w, Component obj) { w.Write(obj.transform.position.x); w.Write(obj.transform.position.y); }
        private static Vector2 Position(BinaryReader r)
        {
            float x = r.ReadSingle(), y = r.ReadSingle();
            if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y)
                || Mathf.Abs(x) > 100000 || Mathf.Abs(y) > 100000) throw new InvalidDataException("Invalid world position");
            return new Vector2(x, y);
        }
        internal static void Tick()
        {
            if (!NetManager.IsConnected || LoadingScreen.loading || NetManager.PendingSceneName != null) return;
            int scene = SceneManager.GetActiveScene().GetHashCode();
            if (_scene != scene) { Reset(); _scene = scene; }
            if (NetManager.IsHost)
            {
                if (Time.unscaledTime < _nextSend) return;
                _nextSend = Time.unscaledTime + 0.1f;
                using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
                {
                    w.Write(++_serial); PacketIO.Text(w, SceneManager.GetActiveScene().name);
                    var rooms = UnityEngine.Object.FindObjectsOfType<SurvivalRoom>();
                    w.Write(rooms.Length);
                    foreach (var room in rooms)
                    {
                        Position(w, room); w.Write(room.order); w.Write(room.triggered); w.Write(room.roomCleared);
                        var north = North.GetValue(room) as GameObject;
                        w.Write(room.order == 0 && north != null && north.activeSelf && room.triggered);
                    }
                    var walls = UnityEngine.Object.FindObjectsOfType<RetractableWall>();
                    w.Write(walls.Length);
                    foreach (var wall in walls) { Position(w, wall); w.Write(wall.activated); }
                    var spikes = UnityEngine.Object.FindObjectsOfType<FloorSpike>();
                    w.Write(spikes.Length);
                    foreach (var spike in spikes) { Position(w, spike); w.Write((int)spike.currentState); }
                    var souls = UnityEngine.Object.FindObjectsOfType<SoulPowerup>();
                    w.Write(souls.Length);
                    foreach (var soul in souls) { Position(w, soul); w.Write(soul.GetInstanceID()); }
                    byte[] snapshot = stream.ToArray();
                    if (Outgoing.Send(snapshot, Time.unscaledTime)) NetManager.SendMsg(MsgType.RoomState, snapshot);
                    Diagnostic(true, rooms.Length, walls.Length, spikes.Length, souls.Length);
                }
                return;
            }
            var data = _incoming; _incoming = null;
            if (data == null) return;
            try { Apply(data); }
            catch (Exception e)
            {
                if (Time.unscaledTime >= _nextLog) { _nextLog = Time.unscaledTime + 5; Plugin.Log.LogWarning("[RoomState] snapshot rejected: " + e.Message); }
            }
        }
        private static void Apply(byte[] data)
        {
            var rooms = new List<Row>(); var walls = new List<Row>(); var spikes = new List<Row>(); var souls = new List<Row>();
            uint serial;
            using (var stream = new MemoryStream(data)) using (var r = new BinaryReader(stream))
            {
                serial = r.ReadUInt32(); string scene = PacketIO.Text(r);
                if (scene != SceneManager.GetActiveScene().name || serial <= _lastSerial) return;
                int count = PacketIO.Number(r, 1024);
                for (int i = 0; i < count; i++) rooms.Add(new Row { Position = Position(r), Id = PacketIO.Number(r, 1000), Active = r.ReadBoolean(), Cleared = r.ReadBoolean(), Gates = r.ReadBoolean() });
                count = PacketIO.Number(r, 4096);
                for (int i = 0; i < count; i++) walls.Add(new Row { Position = Position(r), Active = r.ReadBoolean() });
                count = PacketIO.Number(r, 4096);
                for (int i = 0; i < count; i++) spikes.Add(new Row { Position = Position(r), Kind = PacketIO.Number(r, 2) });
                count = PacketIO.Number(r, 2048);
                for (int i = 0; i < count; i++) souls.Add(new Row { Position = Position(r), Id = r.ReadInt32() });
                PacketIO.End(r);
            }
            _lastSerial = serial;
            var localRooms = UnityEngine.Object.FindObjectsOfType<SurvivalRoom>();
            foreach (var row in rooms) foreach (var room in localRooms)
            {
                if (room.order != row.Id || !Near(room, row)) continue;
                var north = North.GetValue(room) as GameObject;
                if (north == null) continue; // Wait for native Start; next full snapshot retries.
                room.triggered = row.Active;
                if (row.Cleared && !room.roomCleared)
                {
                    // Keep native clear callbacks. WorldRewardSync owns the host's
                    // actual chest; a second local roll races its snapshot.
                    if (room.hazardRoomList == null) room.hazardRoomList = new List<HazardRoom>();
                    bool treasure = room.spawnTreasureChest;
                    room.spawnTreasureChest = false;
                    _clearingRoom = room;
                    try { room.Disable(true, row.Gates); }
                    finally { room.spawnTreasureChest = treasure; _clearingRoom = null; }
                }
                room.roomCleared = row.Cleared;
                if (room.order != 0) continue;
                bool gates = north.activeSelf && (bool)AccessTools.Field(typeof(SurvivalRoom), "gatesInstantiated").GetValue(room);
                if (row.Gates && !gates) { room.InstantiateWalls(); room.ToggleGates(true); }
                else if (!row.Gates && north.activeSelf) room.ToggleGates(false);
            }
            foreach (var wall in UnityEngine.Object.FindObjectsOfType<RetractableWall>())
            {
                Row? found = null;
                foreach (var row in walls) if (Near(wall, row)) { found = row; break; }
                bool active = found != null && found.Active;
                if (wall.activated != active) { if (active) wall.Activate(true); else wall.Disable(true); }
            }
            foreach (var spike in UnityEngine.Object.FindObjectsOfType<FloorSpike>()) foreach (var row in spikes)
            {
                if (!Near(spike, row) || (int)spike.currentState == row.Kind) continue;
                if (row.Kind == 0) spike.Disable(); else if (row.Kind == 1) spike.Prime(); else spike.Activate();
            }
            var seen = new HashSet<int>();
            foreach (var row in souls)
            {
                seen.Add(row.Id);
                SoulPowerup soul;
                if (!Souls.TryGetValue(row.Id, out soul) || soul == null)
                {
                    soul = GameController.itemSpawner.GetCurrentItem(ItemSpawner.PoolType.SoulPowerup) as SoulPowerup;
                    if (soul == null) continue;
                    soul.Reset(); soul.useLifeTime = false; soul.finishedMoving = true;
                    soul.transform.position = row.Position; soul.Activate(); Souls[row.Id] = soul;
                }
                else soul.transform.position = row.Position;
            }
            var removed = new List<int>();
            foreach (var pair in Souls) if (!seen.Contains(pair.Key)) { if (pair.Value != null) pair.Value.Disable(); removed.Add(pair.Key); }
            foreach (int id in removed) Souls.Remove(id);
            Diagnostic(false, rooms.Count, walls.Count, spikes.Count, souls.Count);
        }
        private static void Diagnostic(bool host, int rooms, int walls, int spikes, int souls)
        {
            if (Time.unscaledTime < _nextDiagnostic) return;
            _nextDiagnostic = Time.unscaledTime + 5;
            Plugin.Log.LogInfo("[RoomState] " + (host ? "host" : "client") + " rooms=" + rooms + " walls=" + walls + " spikes=" + spikes + " souls=" + souls);
        }
        private static bool Near(Component obj, Row row) => ((Vector2)obj.transform.position - row.Position).sqrMagnitude < 0.0025f;
    }
}
