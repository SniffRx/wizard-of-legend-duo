using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace WolMultiplayer.Network
{
    // Parent transform reference that survives serialization: rooms and halls are
    // identical on both sides after layout replay, so an index into the tuple lists
    // plus a child path below the room root identifies any parent transform.
    public struct ParentRef
    {
        public byte Kind;       // 0 = room, 1 = hall, 2 = levelContainer, 3 = none
        public int Index;       // into GridRoomTupleList / GridHallTupleList
        public string ChildPath; // transform path below the root ("" = the root itself)
    }

    public struct EnemyRecord
    {
        public string PrefabKey;
        public float X, Y;
        public ParentRef Parent;
    }

    public struct PropRecord
    {
        public string DecoTypeName; // Decoration subclass, e.g. "ExplosiveBarrelDeco"
        public float X, Y;
        public ParentRef Parent;
    }

    public struct FactoryRecord
    {
        public string EnemyPrefabKey;
        public float X, Y;
        public float SpawnTimer;
        public float SpawnAreaX, SpawnAreaY;
        public float SpawnInterval;
        public int MaxSpawnCycles;
        public int EnemiesPerCycle;
    }

    public class SurvivalRoomRecord
    {
        public ParentRef Parent;
        public float X, Y;
        public int Order;
        public float BoxSizeX, BoxSizeY; // only meaningful when Order == 0
        public bool SpawnTreasureChest;
        public string TreasureChestLootID = string.Empty;
        public List<FactoryRecord> Factories = new List<FactoryRecord>();
    }

    public class SpawnData
    {
        public int TotalEnemyCount;
        public List<EnemyRecord> Enemies = new List<EnemyRecord>();
        public List<PropRecord> Props = new List<PropRecord>();
        public List<SurvivalRoomRecord> SurvivalRooms = new List<SurvivalRoomRecord>();

        public byte[] Serialize()
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(TotalEnemyCount);

                w.Write(Enemies.Count);
                foreach (var e in Enemies)
                {
                    w.Write(e.PrefabKey);
                    w.Write(e.X); w.Write(e.Y);
                    WriteParent(w, e.Parent);
                }

                w.Write(Props.Count);
                foreach (var p in Props)
                {
                    w.Write(p.DecoTypeName);
                    w.Write(p.X); w.Write(p.Y);
                    WriteParent(w, p.Parent);
                }

                w.Write(SurvivalRooms.Count);
                foreach (var s in SurvivalRooms)
                {
                    WriteParent(w, s.Parent);
                    w.Write(s.X); w.Write(s.Y);
                    w.Write(s.Order);
                    w.Write(s.BoxSizeX); w.Write(s.BoxSizeY);
                    w.Write(s.SpawnTreasureChest);
                    w.Write(s.TreasureChestLootID);
                    w.Write(s.Factories.Count);
                    foreach (var f in s.Factories)
                    {
                        w.Write(f.EnemyPrefabKey);
                        w.Write(f.X); w.Write(f.Y);
                        w.Write(f.SpawnTimer);
                        w.Write(f.SpawnAreaX); w.Write(f.SpawnAreaY);
                        w.Write(f.SpawnInterval);
                        w.Write(f.MaxSpawnCycles);
                        w.Write(f.EnemiesPerCycle);
                    }
                }

                w.Flush();
                return ms.ToArray();
            }
        }

        public static SpawnData Deserialize(byte[] data)
        {
            var result = new SpawnData();
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                result.TotalEnemyCount = r.ReadInt32();

                int enemyCount = r.ReadInt32();
                if (enemyCount < 0 || enemyCount > 10000)
                    throw new InvalidDataException($"SpawnData enemy count out of range: {enemyCount}");
                for (int i = 0; i < enemyCount; i++)
                {
                    var e = new EnemyRecord();
                    e.PrefabKey = r.ReadString();
                    e.X = r.ReadSingle(); e.Y = r.ReadSingle();
                    e.Parent = ReadParent(r);
                    result.Enemies.Add(e);
                }

                int propCount = r.ReadInt32();
                if (propCount < 0 || propCount > 10000)
                    throw new InvalidDataException($"SpawnData prop count out of range: {propCount}");
                for (int i = 0; i < propCount; i++)
                {
                    var p = new PropRecord();
                    p.DecoTypeName = r.ReadString();
                    p.X = r.ReadSingle(); p.Y = r.ReadSingle();
                    p.Parent = ReadParent(r);
                    result.Props.Add(p);
                }

                int survCount = r.ReadInt32();
                if (survCount < 0 || survCount > 512)
                    throw new InvalidDataException($"SpawnData survival-room count out of range: {survCount}");
                for (int i = 0; i < survCount; i++)
                {
                    var s = new SurvivalRoomRecord();
                    s.Parent = ReadParent(r);
                    s.X = r.ReadSingle(); s.Y = r.ReadSingle();
                    s.Order = r.ReadInt32();
                    s.BoxSizeX = r.ReadSingle(); s.BoxSizeY = r.ReadSingle();
                    s.SpawnTreasureChest = r.ReadBoolean();
                    s.TreasureChestLootID = r.ReadString();
                    int fCount = r.ReadInt32();
                    for (int j = 0; j < fCount; j++)
                    {
                        var f = new FactoryRecord();
                        f.EnemyPrefabKey = r.ReadString();
                        f.X = r.ReadSingle(); f.Y = r.ReadSingle();
                        f.SpawnTimer = r.ReadSingle();
                        f.SpawnAreaX = r.ReadSingle(); f.SpawnAreaY = r.ReadSingle();
                        f.SpawnInterval = r.ReadSingle();
                        f.MaxSpawnCycles = r.ReadInt32();
                        f.EnemiesPerCycle = r.ReadInt32();
                        s.Factories.Add(f);
                    }
                    result.SurvivalRooms.Add(s);
                }
            }
            return result;
        }

        public static void WriteParent(BinaryWriter w, ParentRef p)
        {
            w.Write(p.Kind);
            w.Write(p.Index);
            w.Write(p.ChildPath ?? string.Empty);
        }

        public static ParentRef ReadParent(BinaryReader r)
        {
            var p = new ParentRef();
            p.Kind      = r.ReadByte();
            p.Index     = r.ReadInt32();
            p.ChildPath = r.ReadString();
            return p;
        }
    }

    public static class SpawnSync
    {
        // Host: currently accumulating spawn records during level generation.
        public static SpawnData? Recording;

        // Host: true while EnemyDecorator.DecorateTupleList is running — gates
        // Enemy.Spawn recording to generation-time spawns only.
        public static bool EnemyRecordWindow;

        // Host: true between StartGenerator and levelGeneratedEventHandlers.
        public static bool HostGenActive;

        // Client: true between StartGenerator and levelGeneratedEventHandlers —
        // gates Decoration.SpawnPrefab suppression to generation only.
        public static bool ClientGenActive;

        // Client: set by the levelGenerated event; spawn data may only be applied
        // to a fully generated level.
        public static bool ClientLevelReady;

        public static void BeginRecording()
        {
            Recording = new SpawnData();
        }

        public static void Reset()
        {
            Recording = null;
            EnemyRecordWindow = false;
            HostGenActive = false;
            ClientGenActive = false;
            ClientLevelReady = false;
        }

        // Encode a parent transform as room/hall index + child path.
        public static ParentRef EncodeParent(Transform parent)
        {
            var result = new ParentRef { Kind = 3, Index = -1, ChildPath = string.Empty };
            if (parent == null) return result;

            // Walk up looking for a known room/hall root or the level container.
            var pathParts = new List<string>();
            Transform current = parent;
            while (current != null)
            {
                for (int i = 0; i < Level.GridRoomTupleList.Count; i++)
                {
                    var room = Level.GridRoomTupleList[i].Second;
                    if (room != null && current == room.transform)
                        return new ParentRef { Kind = 0, Index = i, ChildPath = JoinPath(pathParts) };
                }
                for (int i = 0; i < Level.GridHallTupleList.Count; i++)
                {
                    var hall = Level.GridHallTupleList[i].Second;
                    if (hall != null && current == hall.transform)
                        return new ParentRef { Kind = 1, Index = i, ChildPath = JoinPath(pathParts) };
                }
                if (Level.levelContainer != null && current == Level.levelContainer)
                    return new ParentRef { Kind = 2, Index = -1, ChildPath = JoinPath(pathParts) };

                pathParts.Insert(0, current.name);
                current = current.parent;
            }
            return result;
        }

        public static Transform? DecodeParent(ParentRef p)
        {
            Transform? root = null;
            switch (p.Kind)
            {
                case 0:
                    if (p.Index >= 0 && p.Index < Level.GridRoomTupleList.Count)
                        root = Level.GridRoomTupleList[p.Index].Second?.transform;
                    break;
                case 1:
                    if (p.Index >= 0 && p.Index < Level.GridHallTupleList.Count)
                        root = Level.GridHallTupleList[p.Index].Second?.transform;
                    break;
                case 2:
                    root = Level.levelContainer;
                    break;
            }
            if (root == null) return null;
            if (string.IsNullOrEmpty(p.ChildPath)) return root;
            var child = root.Find(p.ChildPath);
            return child != null ? child : root;
        }

        static string JoinPath(List<string> parts) =>
            parts.Count == 0 ? string.Empty : string.Join("/", parts.ToArray());
    }
}
