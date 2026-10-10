using System;
using System.IO;
using System.Reflection;
using System.Linq;
using System.Text;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // ── F9: summoner-minion spawn relay ─────────────────────────────────────
    // Summoner minions (BasicMinion / Seeker) are Entities spawned via
    // ChaosInst<T> inside Summoner's nested summon states — they bypass
    // Enemy.Spawn entirely, so EnemySpawnRecordPatch never sees them and
    // clients never see the minions at all.
    //
    // HOST: postfix both overloads, capture the fresh minion + its prefab +
    // the summoner's net id, broadcast MsgType.EntitySpawn:
    //   [summonerId u16][prefabName str][x f][y f][hp i16]
    // CLIENT: find the local summoner by id, locate its matching summon state
    // via FSM states dictionary, read the same private prefab field (the
    // client's replayed enemy carries identical serialized fields), then
    // replicate the vanilla setup lines (parentTrans/isEnemy/health/scale) and
    // register into parent.summonedEnemies so the vanilla dead-state cleanup
    // works.
    internal static class EntitySpawnSync
    {
        private const string MinionStateName = "SummonerMinionState";
        private const string SeekerStateName = "SummonerSeekerState";

        // ── HOST ────────────────────────────────────────────────────────────
        internal static void HostRelayMinion(object state)
        {
            HostRelay(state, "minionPrefab", "currentMinion");
        }

        internal static void HostRelaySeeker(object state)
        {
            HostRelay(state, "seekerPrefab", "currentSeeker");
        }

        private static void HostRelay(object state, string prefabField, string minionField)
        {
            if (!NetManager.IsConnected || !NetManager.IsHost) return;
            try
            {
                var t = state.GetType();
                var ent = AccessTools.Field(t, "parent")?.GetValue(state) as Enemy;
                if (ent == null) return;
                int sumId = GetNetId(ent);
                if (sumId < 0) return; // unsynced summoner: nothing to key off

                var prefab = AccessTools.Field(t, prefabField)?.GetValue(state) as GameObject;
                var minion = AccessTools.Field(t, minionField)?.GetValue(state) as Entity;
                int hp = 35;
                var hv = AccessTools.Field(t, "healthValue");
                if (hv != null) hp = (int)hv.GetValue(state);

                using (var ms = new MemoryStream())
                using (var w = new BinaryWriter(ms))
                {
                    w.Write((ushort)sumId);
                    w.Write(prefab != null ? prefab.name : string.Empty);
                    w.Write(minion != null ? minion.transform.position.x : 0f);
                    w.Write(minion != null ? minion.transform.position.y : 0f);
                    w.Write((short)hp);
                    NetManager.SendMsg(MsgType.EntitySpawn, ms.ToArray());
                }
                Plugin.Log.LogInfo($"[EntitySpawn] relayed {t.Name} minion for summoner id {sumId}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"[EntitySpawn] host relay failed: {e.Message}");
            }
        }

        private static int GetNetId(Enemy e)
        {
            foreach (var kv in EnemyStateSync.SnapshotIds())
                if (kv.Value == e) return kv.Key;
            return -1;
        }

        // ── CLIENT ──────────────────────────────────────────────────────────
        internal static void ClientApply(byte[] data)
        {
            try
            {
                ushort sumId;
                string prefabName;
                float x, y;
                short hp;
                using (var ms = new MemoryStream(data))
                using (var r = new BinaryReader(ms))
                {
                    sumId = r.ReadUInt16();
                    prefabName = r.ReadString();
                    x = r.ReadSingle();
                    y = r.ReadSingle();
                    hp = r.ReadInt16();
                }
                if (!EnemyStateSync.TryGetEnemy(sumId, out var summoner) || summoner == null)
                    return; // summoner puppet not materialized yet; acceptable loss

                var fsm = summoner.fsm;
                if (fsm == null) return;

                // Locate whichever summon state matches the relayed minion kind
                // by probing both known state types for their prefab field.
                GameObject prefab = null;
                bool seeker = IsSeekerPrefabName(prefabName);
                string stateType = seeker ? SeekerStateName : MinionStateName;
                string prefabField = seeker ? "seekerPrefab" : "minionPrefab";

                foreach (var kv in EnumerateStates(fsm))
                {
                    if (!kv.Key.Contains(stateType)) continue;
                    var pf = AccessTools.Field(kv.Value.GetType(), prefabField);
                    if (pf != null) prefab = pf.GetValue(kv.Value) as GameObject;
                    if (prefab != null) break;
                }
                if (prefab == null)
                {
                    // last resort: search ALL states for any prefab whose name matches
                    foreach (var kv in EnumerateStates(fsm))
                    {
                        var pf = AccessTools.Field(kv.Value.GetType(), "minionPrefab");
                        if (pf == null)
                            pf = AccessTools.Field(kv.Value.GetType(), "seekerPrefab");
                        if (pf == null) continue;
                        var go = pf.GetValue(kv.Value) as GameObject;
                        if (go != null && go.name == prefabName) { prefab = go; break; }
                    }
                }
                if (prefab == null) return;

                var minion = UnityEngine.Object.Instantiate(prefab,
                    new Vector3(x, y, 0f), Quaternion.identity);
                minion.name = prefabName + summoner.skillCategory;
                var bm = minion.GetComponent<Entity>();
                if (bm == null) return;

                var pt = AccessTools.Field(bm.GetType(), "parentTrans");
                if (pt != null && pt.FieldType == typeof(Transform))
                    pt.SetValue(bm, summoner.transform);
                minion.transform.localScale *= 1.25f;
                AccessTools.Field(bm.GetType(), "isEnemy")?.SetValue(bm, true);
                var sh = AccessTools.Field(bm.GetType(), "startingHealth");
                sh?.SetValue(bm, (int)hp);

                RegisterIntoSummonedList(summoner, bm);
                Plugin.Log.LogInfo($"[EntitySpawn] client applied '{prefabName}' for summoner id {sumId}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"[EntitySpawn] client apply failed: {e.Message}");
            }
        }

        private static void RegisterIntoSummonedList(Enemy summoner, Entity minion)
        {
            try
            {
                var listField = AccessTools.Field(typeof(Enemy), "summonedEnemies");
                var list = listField?.GetValue(summoner) as System.Collections.IList;
                list?.Add(minion);
            }
            catch { /* cosmetic registration only */ }
        }

        private static System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, object>> EnumerateStates(FSM fsm)
        {
            var dict = AccessTools.Field(typeof(FSM), "states")?.GetValue(fsm)
                as System.Collections.Generic.Dictionary<string, IState>;
            if (dict == null) yield break;
            foreach (var kv in dict)
                yield return new System.Collections.Generic.KeyValuePair<string, object>(kv.Key, kv.Value);
        }

        private static bool IsSeekerPrefabName(string name) =>
            name != null && name.IndexOf("Seeker", StringComparison.OrdinalIgnoreCase) >= 0;
    }
}



