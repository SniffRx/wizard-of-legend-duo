using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // ── Host: gate Enemy.Spawn recording to generation-time spawns ────────────

    [HarmonyPatch(typeof(EnemyDecorator), "DecorateTupleList")]
    internal static class DecorateTupleListPatch
    {
        [HarmonyPrefix]
        static bool Prefix()
        {
            if (!NetManager.IsConnected) return true;
            if (NetManager.IsHost)
            {
                SpawnSync.EnemyRecordWindow = true;
                return true;
            }
            // Client: enemies come from the host via SpawnData.
            Plugin.Log.LogInfo("[SpawnSync] Client enemy decoration suppressed");
            return false;
        }

        [HarmonyPostfix]
        static void Postfix()
        {
            SpawnSync.EnemyRecordWindow = false;
        }
    }

    // ── Host: record every generation-time enemy spawn ────────────────────────

    [HarmonyPatch(typeof(Enemy), "Spawn",
        typeof(string), typeof(Vector3), typeof(Transform), typeof(bool),
        typeof(bool), typeof(bool), typeof(bool), typeof(bool))]
    internal static class EnemySpawnRecordPatch
    {
        [HarmonyPostfix]
        static void Postfix(Enemy __result, Transform parentTrans)
        {
            if (__result == null || !NetManager.IsConnected || !NetManager.IsHost) return;

            // ── Static, generation-time enemy → record into SpawnData for the
            // client's deterministic replay. Identity = record index. ──────────
            if (SpawnSync.EnemyRecordWindow && SpawnSync.Recording != null)
            {
                // The spawned object is named "<PrefabKey>(Clone)" at this point
                // (elemental replacement may have changed the requested name).
                string key = __result.gameObject.name.Replace("(Clone)", string.Empty);
                var pos = __result.transform.position;
                SpawnSync.Recording.Enemies.Add(new EnemyRecord
                {
                    PrefabKey = key,
                    X = pos.x,
                    Y = pos.y,
                    Parent = SpawnSync.EncodeParent(parentTrans)
                });
                EnemyStateSync.AssignNetId(__result, SpawnSync.Recording.Enemies.Count - 1);
                return;
            }

            // ── Dynamic, runtime enemy (factory wave / summon) → the host owns it:
            // allocate an id and replay the spawn to the client. Never during level
            // generation (those are the static records above). ─────────────────
            if (!SpawnSync.HostGenActive)
            {
                var payload = EnemyStateSync.HostBuildDynamicSpawn(__result, parentTrans);
                if (payload != null) NetManager.SendMsg(MsgType.EnemySpawn, payload);
            }
        }
    }

    // ── Host: record survival room + factory configs after they are built ─────

    [HarmonyPatch(typeof(EnemyDecorator), "SpawnSurvivalRoom")]
    internal static class SurvivalRoomRecordPatch
    {
        private static readonly HashSet<int> _seen = new HashSet<int>();

        public static void ResetSeen() => _seen.Clear();

        [HarmonyPostfix]
        static void Postfix(Room givenRoom)
        {
            if (!SpawnSync.EnemyRecordWindow || !NetManager.IsHost) return;
            if (SpawnSync.Recording == null || givenRoom == null) return;

            foreach (var sr in givenRoom.EnemiesTrans.GetComponentsInChildren<SurvivalRoom>())
            {
                if (!_seen.Add(sr.GetInstanceID())) continue;

                var rec = new SurvivalRoomRecord
                {
                    Parent = SpawnSync.EncodeParent(sr.transform.parent),
                    X = sr.transform.position.x,
                    Y = sr.transform.position.y,
                    Order = sr.order,
                    SpawnTreasureChest = sr.spawnTreasureChest,
                    TreasureChestLootID = sr.treasureChestLootID ?? string.Empty
                };
                if (sr.order == 0)
                {
                    var box = sr.GetComponent<BoxCollider2D>();
                    if (box != null) { rec.BoxSizeX = box.size.x; rec.BoxSizeY = box.size.y; }
                }
                foreach (var f in sr.GetComponentsInChildren<EnemyFactory>())
                {
                    rec.Factories.Add(new FactoryRecord
                    {
                        EnemyPrefabKey = f.enemyPrefabKey,
                        X = f.transform.position.x,
                        Y = f.transform.position.y,
                        SpawnTimer = f.spawnTimer,
                        SpawnAreaX = f.spawnArea.x,
                        SpawnAreaY = f.spawnArea.y,
                        SpawnInterval = f.spawnInterval,
                        MaxSpawnCycles = f.maxSpawnCycles,
                        EnemiesPerCycle = f.enemiesPerCycle
                    });
                }
                SpawnSync.Recording.SurvivalRooms.Add(rec);
            }
        }
    }

    // ── Both sides: Decoration.SpawnPrefab — record on host, suppress on client ─

    [HarmonyPatch(typeof(Decoration), "SpawnPrefab")]
    internal static class DecorationSpawnPrefabPatch
    {
        [HarmonyPrefix]
        static bool Prefix()
        {
            // Client: physical props come from the host; skip local spawning.
            if (NetManager.IsConnected && !NetManager.IsHost && SpawnSync.ClientGenActive)
                return false;
            return true;
        }

        [HarmonyPostfix]
        static void Postfix(GameObject __result, Decoration __instance)
        {
            if (!SpawnSync.HostGenActive || !NetManager.IsHost) return;
            if (__result == null || SpawnSync.Recording == null) return;

            SpawnSync.Recording.Props.Add(new PropRecord
            {
                DecoTypeName = __instance.GetType().FullName,
                X = __result.transform.position.x,
                Y = __result.transform.position.y,
                Parent = SpawnSync.EncodeParent(__result.transform.parent)
            });
        }
    }

    // ── Client: apply a received SpawnData to the generated level ─────────────

    internal static class SpawnApplier
    {
        // Cache of Decoration instances constructed to resolve their prefab field.
        private static readonly Dictionary<string, GameObject?> _decoPrefabCache =
            new Dictionary<string, GameObject?>();

        public static void Apply(SpawnData data)
        {
            int enemies = 0, props = 0, survs = 0;

            // Per-item try/catch: enemy ids ARE record indices, so one failed spawn
            // must not abort the loop (a batch abort would shift every later id and
            // corrupt the whole enemy-sync session). A skipped record leaves its id
            // unbound; snapshots for it are ignored, deaths no-op — everything after
            // stays aligned.
            for (int i = 0; i < data.Enemies.Count; i++)
            {
                var e = data.Enemies[i];
                try
                {
                    var parent = SpawnSync.DecodeParent(e.Parent);
                    var enemy = Enemy.Spawn(e.PrefabKey, new Vector3(e.X, e.Y, 0f), parent,
                        dropLoot: true, alerted: false, spawnCard: false);
                    if (enemy != null)
                    {
                        enemy.name += Globals.generatedPostfix;
                        // Identity = index in the replayed list (matches the host's record).
                        EnemyStateSync.AssignNetId(enemy, i);
                        enemies++;
                    }
                }
                catch (System.Exception ex)
                {
                    Plugin.Log.LogError($"[SpawnSync] Enemy {i} '{e.PrefabKey}' failed (skipped, ids stay aligned): {ex.Message}");
                }
            }

            foreach (var p in data.Props)
            {
                try
                {
                    var prefab = ResolveDecoPrefab(p.DecoTypeName);
                    if (prefab == null)
                    {
                        Plugin.Log.LogWarning($"[SpawnSync] No prefab for deco '{p.DecoTypeName}'");
                        continue;
                    }
                    var obj = UnityEngine.Object.Instantiate(prefab, new Vector3(p.X, p.Y, 0f), Quaternion.identity);
                    obj.name += Globals.generatedPostfix;
                    var parent = SpawnSync.DecodeParent(p.Parent);
                    if (parent != null) obj.transform.SetParent(parent);
                    props++;
                }
                catch (System.Exception ex)
                {
                    Plugin.Log.LogError($"[SpawnSync] Prop '{p.DecoTypeName}' failed (skipped): {ex.Message}");
                }
            }

            foreach (var s in data.SurvivalRooms)
            {
                try
                {
                    ApplySurvivalRoom(s);
                    survs++;
                }
                catch (System.Exception ex)
                {
                    Plugin.Log.LogError($"[SpawnSync] Survival room order {s.Order} failed (skipped): {ex.Message}");
                }
            }

            Level.totalEnemyCount = data.TotalEnemyCount;
            Plugin.Log.LogInfo($"[SpawnSync] Applied: {enemies} enemies, {props} props, " +
                $"{survs} survival rooms, totalEnemyCount={data.TotalEnemyCount}");
        }

        private static void ApplySurvivalRoom(SurvivalRoomRecord s)
        {
            var parent = SpawnSync.DecodeParent(s.Parent);
            var srObj = UnityEngine.Object.Instantiate(SurvivalRoom.Prefab,
                new Vector3(s.X, s.Y, 0f), Quaternion.identity, parent);
            var sr = srObj.GetComponent<SurvivalRoom>();
            sr.order = s.Order;
            sr.gameObject.name += Globals.generatedPostfix;
            if (s.Order == 0)
            {
                var box = sr.GetComponent<BoxCollider2D>();
                if (box != null && s.BoxSizeX > 0f) box.size = new Vector2(s.BoxSizeX, s.BoxSizeY);
            }
            else
            {
                foreach (var col in sr.GetComponents<Collider2D>()) col.enabled = false;
            }
            sr.spawnTreasureChest = s.SpawnTreasureChest;
            if (!string.IsNullOrEmpty(s.TreasureChestLootID))
                sr.treasureChestLootID = s.TreasureChestLootID;

            foreach (var f in s.Factories)
            {
                var factory = UnityEngine.Object.Instantiate(EnemyFactory.Prefab,
                    new Vector3(f.X, f.Y, 0f), Quaternion.identity, sr.transform)
                    .GetComponent<EnemyFactory>();
                factory.enemyPrefabKey = f.EnemyPrefabKey;
                factory.spawnTimer = f.SpawnTimer;
                factory.invalidSpawnArea = Vector2.zero;
                factory.enemiesPerCycle = f.EnemiesPerCycle;
                factory.spawnArea = new Vector2(f.SpawnAreaX, f.SpawnAreaY);
                factory.spawnInterval = f.SpawnInterval;
                factory.maxSpawnCycles = f.MaxSpawnCycles;
            }
        }

        static GameObject? ResolveDecoPrefab(string typeName)
        {
            if (_decoPrefabCache.TryGetValue(typeName, out var cached)) return cached;

            GameObject? prefab = null;
            try
            {
                var type = AccessTools.TypeByName(typeName);
                if (type != null && typeof(Decoration).IsAssignableFrom(type))
                {
                    var deco = (Decoration)Activator.CreateInstance(type);
                    prefab = (GameObject)AccessTools.Field(typeof(Decoration), "prefab").GetValue(deco);
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"[SpawnSync] Deco prefab resolve failed for '{typeName}': {e.Message}");
            }
            _decoPrefabCache[typeName] = prefab;
            return prefab;
        }
    }
}
