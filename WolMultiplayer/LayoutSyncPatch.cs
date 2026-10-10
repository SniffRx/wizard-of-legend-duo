using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // ── PlaceTileGrid: record on host, override roomConnOffset on client ──────

    [HarmonyPatch(typeof(LayoutGenerator), "PlaceTileGrid")]
    internal static class PlaceTileGridSyncPatch
    {
        // Host: record the final placement after PlaceTileGrid succeeds.
        [HarmonyPostfix]
        static void Postfix(bool __result, MapDirections givenDirection, RoomStub givenStub, bool isRoom)
        {
            if (!__result) return;
            if (!NetManager.IsConnected || !NetManager.IsHost) return;

            var offset = (IntVec2)AccessTools.Field(typeof(LayoutGenerator), "roomConnOffset").GetValue(null);
            LayoutReplay.RecordPlacement(givenStub.name, offset.x, offset.y, (int)givenDirection, isRoom);
        }

        // Both host and client: after PlaceTileGrid assigns roomConnOffset, call OverrideConnOffset.
        // On the host the method is a no-op (HasPendingOffset is false).
        // On the client it replaces the random value with the host's authoritative position.
        [HarmonyTranspiler]
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var roomConnOffsetField = AccessTools.Field(typeof(LayoutGenerator), "roomConnOffset");
            var overrideMethod      = AccessTools.Method(typeof(LayoutReplay), "OverrideConnOffset");
            bool patched = false;

            foreach (var inst in instructions)
            {
                yield return inst;
                if (!patched && inst.opcode == OpCodes.Stsfld)
                {
                    var fi = inst.operand as FieldInfo;
                    if (fi != null && fi.Name == "roomConnOffset" && fi.DeclaringType == typeof(LayoutGenerator))
                    {
                        yield return new CodeInstruction(OpCodes.Call, overrideMethod);
                        patched = true;
                    }
                }
            }

            if (!patched)
                Plugin.Log.LogWarning("[LayoutSync] Transpiler: roomConnOffset stsfld not found — layout replay will not work");
        }
    }

    // ── StartGenerator: begin recording on host, replace with replay on client ─

    [HarmonyPatch(typeof(LayoutGenerator), "StartGenerator")]
    internal static class StartGeneratorSyncPatch
    {
        [HarmonyPrefix]
        static bool Prefix(MonoBehaviour givenMono, TileGrid tileGrid)
        {
            if (!NetManager.IsConnected) return true;

            if (NetManager.IsHost)
            {
                // Clear host recordings at the start of each new generation.
                LayoutReplay.BeginRecording();
                SpawnSync.BeginRecording();
                SpawnSync.HostGenActive = true;
                SurvivalRoomRecordPatch.ResetSeen();
                return true; // let original run
            }

            // ── Client: suppress original and run replay ──────────────────────
            SpawnSync.ClientGenActive = true;
            SpawnSync.ClientLevelReady = false;
            // F4 steps 2+3: world-replay pendings from an EARLIER floor lose
            // validity at this boundary — drop them so a stale leftover can
            // never be replayed onto the new floor. Join-bundle traffic for
            // THIS floor always precedes the relayed load that got us here.
            NetManager.ClearPendingWorldData();
            AccessTools.Field(typeof(LayoutGenerator), "currentMonobehaviour").SetValue(null, givenMono);
            AccessTools.Field(typeof(LayoutGenerator), "currentTileGrid").SetValue(null, tileGrid);
            LayoutGenerator.isGenerating = true;

            // SetGenerationVars sets up roomContainer/hallContainer and clears lists.
            AccessTools.Method(typeof(LayoutGenerator), "SetGenerationVars").Invoke(null, null);

            // LoadRoomData is idempotent; start it so stubs are available.
            givenMono.StartCoroutine(LayoutGenerator.LoadRoomData(givenMono));
            givenMono.StartCoroutine(ReplayCoroutine(givenMono));

            return false; // suppress original StartGenerator
        }

        static IEnumerator ReplayCoroutine(MonoBehaviour mono)
        {
            var roomDataLoadedField = AccessTools.Field(typeof(LayoutGenerator), "roomDataLoaded");

            // Wait for room stub data and layout message from host.
            while (!(bool)roomDataLoadedField.GetValue(null) || NetManager.PendingLayoutData == null)
                yield return null;

            byte[] data    = NetManager.ConsumePendingLayoutData();
            var records    = LayoutSerializer.Deserialize(data);
            Plugin.Log.LogInfo($"[LayoutSync] Replaying {records.Count} placements from host");

            // Replicate GenerateLayout's setup that the suppressed original would do.
            if (Level.resetUsedRooms)
            {
                Level.resetUsedRooms = false;
                LayoutGenerator.ClearLists();
                var createdList = (List<RoomStub>)AccessTools.Field(typeof(LayoutGenerator), "createdRoomsList").GetValue(null);
                createdList.Clear();
                var mainMisc = (List<RoomStub>)AccessTools.Field(typeof(LayoutGenerator), "mainMiscList").GetValue(null);
                AccessTools.Field(typeof(LayoutGenerator), "availableMiscList").SetValue(null, new List<RoomStub>(mainMisc));
            }
            var mapStart = LayoutGenerator.mapStart;
            Level.startPosition = new Vector2(mapStart.y, -mapStart.x) + new Vector2(12f, -14f);

            // Cache reflected methods used in the loop.
            var placeRoomMethod = AccessTools.Method(typeof(LayoutGenerator), "PlaceRoom",
                new[] { typeof(IntVec2), typeof(MapDirections), typeof(RoomStub), typeof(bool) });
            var placeHallMethod = AccessTools.Method(typeof(LayoutGenerator), "PlaceHallway",
                new[] { typeof(IntVec2), typeof(MapDirections), typeof(RoomStub) });
            var getOppMethod    = AccessTools.Method(typeof(LayoutGenerator), "GetOppositeDirection");
            var fillMethod      = AccessTools.Method(typeof(LayoutGenerator), "FillMissedConnections");
            var removeMethod    = AccessTools.Method(typeof(LayoutGenerator), "RemoveExtraConnectionsFromSectionList");

            // A dummy startPosition — roomConnOffset is always overridden by our transpiler
            // so the value passed as startPosition does not affect tile placement.
            var fakeStart = new IntVec2(0, 0);

            int failCount = 0;
            foreach (var rec in records)
            {
                var stub = FindStub(rec.Name);
                if (stub == null)
                {
                    Plugin.Log.LogWarning($"[LayoutSync] Stub '{rec.Name}' not found — skipping");
                    failCount++;
                    continue;
                }

                // The recorded direction is what PlaceTileGrid received (incomingPlaceRoomDir).
                // PlaceRoom computes: incomingPlaceRoomDir = GetOppositeDirection(givenDirection).
                // So to reproduce the same incomingPlaceRoomDir we must pass its opposite back.
                var recordedDir = (MapDirections)rec.Direction;
                var callDir     = (MapDirections)getOppMethod.Invoke(null, new object[] { recordedDir });

                LayoutReplay.SetPendingOffset(new IntVec2(rec.RowOffset, rec.ColOffset));

                bool ok;
                if (rec.IsRoom)
                    ok = (bool)placeRoomMethod.Invoke(null, new object[] { fakeStart, callDir, stub, false });
                else
                    ok = (bool)placeHallMethod.Invoke(null, new object[] { fakeStart, callDir, stub });

                if (!ok)
                {
                    failCount++;
                    Plugin.Log.LogWarning($"[LayoutSync] Placement FAILED: {rec.Name} isRoom={rec.IsRoom} " +
                        $"offset=({rec.RowOffset},{rec.ColOffset}) dir={recordedDir}");
                }

                yield return null;
            }

            // Deterministic post-processing (same as end of GenerateLayout).
            fillMethod.Invoke(null, null);
            removeMethod.Invoke(null, new object[] { Level.GridRoomTupleList, new IntVec2(4, 2) });

            // Hold here until the host's final terrain has arrived. The host sends
            // TerrainData at its GenerateWalls (after all decorations); waiting now
            // guarantees it is available when OUR GenerateWalls prefix applies it —
            // the client's decoration pass is fast and would otherwise race ahead.
            while (NetManager.IsConnected && NetManager.PendingTerrainData == null)
                yield return null;

            Level.tileGrid                = (TileGrid)AccessTools.Field(typeof(LayoutGenerator), "currentTileGrid").GetValue(null);
            LayoutGenerator.isGenerating  = false;
            Plugin.Log.LogInfo($"[LayoutSync] Layout replay complete. failed={failCount}/{records.Count} " +
                $"rooms={Level.GridRoomTupleList.Count} halls={Level.GridHallTupleList.Count}");
        }

        // Search all LayoutGenerator collections for a stub by name.
        static RoomStub? FindStub(string name)
        {
            foreach (string fn in _singletonFields)
            {
                var s = AccessTools.Field(typeof(LayoutGenerator), fn).GetValue(null) as RoomStub;
                if (s != null && s.name == name) return s;
            }
            foreach (string fn in _dictFields)
            {
                var dict = AccessTools.Field(typeof(LayoutGenerator), fn).GetValue(null)
                    as Dictionary<MapDirections, List<RoomStub>>;
                if (dict == null) continue;
                foreach (var list in dict.Values)
                    foreach (var s in list)
                        if (s != null && s.name == name) return s;
            }
            var misc = AccessTools.Field(typeof(LayoutGenerator), "mainMiscList").GetValue(null)
                as List<RoomStub>;
            if (misc != null)
                foreach (var s in misc)
                    if (s != null && s.name == name) return s;
            return null;
        }

        static readonly string[] _singletonFields =
        {
            "startRoom", "exitRoom", "itemStoreRoom", "skillStoreRoom",
            "cursedStoreRoom", "shufflerRoom", "doctorRoom", "collectorRoom",
            "tailorRoom", "bankerRoom", "pinataRoom", "partyRoom",
            "nsHallway", "ewHallway"
        };

        static readonly string[] _dictFields =
        {
            "mainRoomDict", "mainHallwayDict", "mainFloorPlanDict", "mainEndRoomDict"
        };
    }
}
