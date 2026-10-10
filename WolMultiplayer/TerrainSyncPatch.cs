using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // Pits and other terrain edits are made by tile-mutating decorations with local
    // random rolls (e.g. HallwayPitDecoration, spawnChance 0.24). Instead of syncing
    // each decoration, the host sends the final terrain grid and the client overwrites.
    //
    // MUST run at TileGrid.InitLayerVertices — the step that computes each tile's mesh
    // vertex/uv data — BEFORE it runs. LevelGenerator order is: InitLayerVertices →
    // GenerateWalls → MeshGenerator. Applying at GenerateWalls (the old point) was too
    // late: the vertices were already built from the OLD terrain, so overwriting
    // tile.terrain afterward left vertex/uv arrays mismatched → "Mesh.uv is out of
    // bounds" → invisible floor on the client (found via logs 2026-08-04). Decorations
    // (which finalize pits) run before InitLayerVertices, so terrain is final here.
    [HarmonyPatch(typeof(TileGrid), "InitLayerVertices")]
    internal static class TerrainSyncPatch
    {
        [HarmonyPrefix]
        static void Prefix(TileGrid __instance)
        {
            if (!NetManager.IsConnected) return;

            if (NetManager.IsHost && SpawnSync.HostGenActive)
            {
                byte[] data = SerializeTerrain(__instance);
                // F4 step 3 (WorldReplay): retain the exact bytes being
                // broadcast so a later mid-level join/rejoin can replay THIS
                // floor's final terrain byte-identically. (Justified boundary
                // extension: this is the ONLY TerrainData serialization site —
                // without it the join-replay bundle cannot exist.)
                WorldReplay.RetainTerrain(data);
                NetManager.SendMsg(MsgType.TerrainData, data);
                Plugin.Log.LogInfo($"[TerrainSync] TerrainData sent: {data.Length} bytes (pre-vertices)");
            }
            else if (!NetManager.IsHost && NetManager.PendingTerrainData != null)
            {
                byte[] data = NetManager.ConsumePendingTerrainData();
                ApplyTerrain(__instance, data);
            }
        }

        // RLE encoding: [rows:4][cols:4] then runs of [value:1][runLength:4].
        // value 0 = null tile, otherwise terrainType + 1.
        static byte[] SerializeTerrain(TileGrid grid)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                int rows = grid.RowCount, cols = grid.ColCount;
                w.Write(rows);
                w.Write(cols);

                byte runValue = 0;
                int runLength = 0;
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        var tile = grid[r, c];
                        byte v = tile == null ? (byte)0 : (byte)((int)tile.terrain + 1);
                        if (v == runValue) { runLength++; continue; }
                        if (runLength > 0) { w.Write(runValue); w.Write(runLength); }
                        runValue = v;
                        runLength = 1;
                    }
                }
                if (runLength > 0) { w.Write(runValue); w.Write(runLength); }
                w.Flush();
                return ms.ToArray();
            }
        }

        static void ApplyTerrain(TileGrid grid, byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                int rows = r.ReadInt32();
                int cols = r.ReadInt32();
                if (rows != grid.RowCount || cols != grid.ColCount)
                {
                    Plugin.Log.LogWarning($"[TerrainSync] Grid size mismatch: host {rows}x{cols} " +
                        $"vs local {grid.RowCount}x{grid.ColCount} — skipping");
                    return;
                }

                int changed = 0, structureMismatch = 0;
                int row = 0, col = 0;
                while (ms.Position < ms.Length)
                {
                    if (row >= rows)
                    {
                        // Run stream claims more cells than the grid — corrupt or
                        // hostile payload. Stop at the grid end instead of indexing
                        // out of range mid-level-generation.
                        Plugin.Log.LogWarning("[TerrainSync] Trailing run data beyond grid — payload truncated/corrupt?");
                        break;
                    }
                    byte v = r.ReadByte();
                    int run = r.ReadInt32();
                    if (run < 0) throw new System.IO.InvalidDataException($"Negative run length: {run}");
                    for (int i = 0; i < run; i++)
                    {
                        var tile = grid[row, col];
                        if (v == 0)
                        {
                            // Host has no tile here. Layout is synced, so a local tile
                            // here means structural divergence — log, don't touch.
                            if (tile != null) structureMismatch++;
                        }
                        else
                        {
                            var terrain = (Tile.TerrainType)(v - 1);
                            if (tile == null)
                            {
                                structureMismatch++;
                            }
                            else if (tile.terrain != terrain)
                            {
                                tile.terrain = terrain;
                                changed++;
                            }
                        }
                        col++;
                        if (col >= cols) { col = 0; row++; }
                    }
                }
                Plugin.Log.LogInfo($"[TerrainSync] Applied: {changed} tiles corrected, " +
                    $"{structureMismatch} structural mismatches");
            }
        }
    }
}
