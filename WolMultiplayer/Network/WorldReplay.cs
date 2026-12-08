using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;

namespace WolMultiplayer.Network
{
    // ── F4 steps 2+3: bounded world replay for mid-level joins/rejoins ───────
    //
    // Host-authoritative record-and-replay stays the mechanism: the host never
    // shares a seed and never assumes determinism — it hands a joining peer
    // byte-identical recorded artifacts (LayoutData/SpawnData/TerrainData)
    // plus BiomeOrder and the scene relay, targeted to the new connection,
    // reliable-ordered so arrival order matches emission order on both
    // transports. The scene relay goes LAST so the client's pending world
    // data is armed before its load begins — the exact order a first-life
    // peer experiences.
    //
    // Retention: snapshot bytes are captured at the exact sites that already
    // broadcast them at generation completion (Plugin layout edge /
    // Plugin.OnLevelGenerated / TerrainSyncPatch), stamped with the scene they
    // belong to, so a rejoined peer replays THIS floor, not a stale one.
    //
    // Floor classes (all decisions deterministic, never timing-based):
    //   - PROCEDURAL floor with retention matching the current scene: full
    //     bundle (biome + layout + spawn + terrain + scene relay).
    //   - STATIC hub floor ("PlayerRoom" — LayoutGenerator never runs there;
    //     proven by zero generation artifacts in every recorded run): the
    //     scene relay ALONE reproduces exactly what first-life peers get —
    //     identical-by-construction content.
    //   - Anything else (non-hub scene with foreign/partial retention — e.g.
    //     a floor generated while no peer was connected): withheld with a
    //     named warning. Withholding beats half-replaying; half a replay is
    //     the silent-desync class. The peer waits safely at the menu and
    //     fully joins on the next floor transition via the normal broadcasts.
    //
    // Grants taken while the host sits at the title screen flow through the
    // PROVEN generation-broadcast path (stage 1 = biome order only) — that is
    // byte-for-byte parity with the biome-only queue this mechanism replaces.
    public static class WorldReplay
    {
        private struct JoinReplayPeer
        {
            public int ConnId;
            public int Slot;
            public bool BiomeSent;  // stage-1 dedupe across bounded retries
            public long EnqueuedAtMs; // bounded-retry clock for unstable floors
        }

        // The pre-run hub. Static scene: no generator artifacts exist or are
        // needed — every instance loads identical content natively.
        private const string HubScene = "PlayerRoom";
        private const string InitialScene = "InitialLoad";
        private const string TitleScene = "TitleScreen";

        // How long a bundle may wait for the host floor to go stable (grant
        // landing during a load/generation) before giving up deterministically.
        // Generous: covers slow-machine scene loads several times over.
        private const long FloorStableTimeoutMs = 30000;
        // Max peers processed per pump frame — bounded work, no starvation.
        private const int MaxPumpPerFrame = 4;

        // Monotonic cross-thread-safe clock (Environment.TickCount wraps; this
        // does not). Used only for the bounded-retry deadline.
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private static readonly object Gate = new object();
        // Written by the Hello handler on the transport's NET thread; drained
        // by HostPump on the main thread.
        private static readonly Queue<JoinReplayPeer> _pendingPeers = new Queue<JoinReplayPeer>();

        // Retained CURRENT-floor snapshots + the scene they belong to.
        // Written on the main thread at the three generation-broadcast capture
        // points (which all run inside the same scene); read on the main
        // thread in HostPump/ServeFloor. No cross-thread access, no lock.
        private static string? _retainedScene;
        private static byte[]? _retainedLayout;
        private static byte[]? _retainedSpawn;
        private static byte[]? _retainedTerrain;

        // ── capture points (host, main thread) ────────────────────────────
        public static void RetainLayout(byte[] data)
        {
            _retainedScene = Application.loadedLevelName;
            _retainedLayout = data;
        }
        public static void RetainSpawn(byte[] data) { _retainedSpawn = data; }
        public static void RetainTerrain(byte[] data) { _retainedTerrain = data; }

        // Called from the Hello handler (net thread) on EVERY granted slot —
        // first join, late join, and reconnect alike; the pump sorts out who
        // needs what deterministically.
        public static void EnqueueJoinReplay(int connId, int slot)
        {
            var peer = new JoinReplayPeer
            {
                ConnId = connId,
                Slot = slot,
                BiomeSent = false,
                EnqueuedAtMs = Clock.ElapsedMilliseconds,
            };
            lock (Gate) _pendingPeers.Enqueue(peer);
        }

        // Session teardown (NetManager.Disconnect).
        public static void Reset()
        {
            lock (Gate) _pendingPeers.Clear();
            _retainedScene = null;
            _retainedLayout = null;
            _retainedSpawn = null;
            _retainedTerrain = null;
        }

        // ── pump (host, main thread — Plugin.LateUpdate) ──────────────────
        public static void HostPump()
        {
            if (!NetManager.IsHost) return;
            for (int i = 0; i < MaxPumpPerFrame; i++)
            {
                JoinReplayPeer peer;
                lock (Gate)
                {
                    if (_pendingPeers.Count == 0) return;
                    peer = _pendingPeers.Dequeue();
                }

                // The peer left again before we served it — nothing to do.
                if (!NetManager.IsSlotConnected(peer.Slot))
                {
                    Plugin.Log.LogInfo($"[Sync] JoinReplay dropped for slot {peer.Slot} — peer left before emission.");
                    continue;
                }

                // Stage 1 — biome order for EVERY granted slot, immediately:
                // parity with the superseded biome-only queue (first joins at
                // the title screen must see zero behavioral change).
                if (!peer.BiomeSent)
                {
                    SessionProgress.SendTo(peer.ConnId);
                    peer.BiomeSent = true;
                    SendBiomeOrder(peer);
                }

                // Stage 2 — grants taken at the title/pre-game have nothing to
                // replay yet; the proven generation-broadcast flow owns them.
                string scene = Application.loadedLevelName;
                if (scene == TitleScene || scene == InitialScene) continue;

                // A grant landing mid-load/mid-generation waits here (bounded)
                // until the floor stops moving, then gets served in full —
                // retention completes BEFORE stability, so the bundle is
                // always self-consistent by the time it can be sent.
                if (!FloorStable())
                {
                    if (Clock.ElapsedMilliseconds - peer.EnqueuedAtMs >= FloorStableTimeoutMs)
                    {
                        Plugin.Log.LogWarning($"[Sync] JoinReplay gave up waiting for a stable floor (slot {peer.Slot}).");
                        continue;
                    }
                    lock (Gate) _pendingPeers.Enqueue(peer); // deterministic bounded retry
                    continue;
                }
                ServeFloor(peer);
            }
        }

        // Stage 2 decision tree — see the floor-classes doc at the header.
        private static void ServeFloor(JoinReplayPeer peer)
        {
            string scene = Application.loadedLevelName;
            bool complete = _retainedLayout != null && _retainedSpawn != null && _retainedTerrain != null;

            if (complete && _retainedScene == scene)
            {
                SendSceneRelay(peer.ConnId, scene); // Establish the new world before its retained data.
                NetManager.SendTo(peer.ConnId, MsgType.LayoutData, _retainedLayout!, DeliveryMode.ReliableOrdered);
                NetManager.SendTo(peer.ConnId, MsgType.SpawnData, _retainedSpawn!, DeliveryMode.ReliableOrdered);
                NetManager.SendTo(peer.ConnId, MsgType.TerrainData, _retainedTerrain!, DeliveryMode.ReliableOrdered);
                Plugin.Log.LogInfo(
                    "[Sync] JoinReplay bundle -> slot " + peer.Slot + " (connId=" + peer.ConnId + "): " +
                    "layout=" + _retainedLayout!.Length + "B, spawn=" + _retainedSpawn!.Length + "B, " +
                    "terrain=" + _retainedTerrain!.Length + "B, scene=" + scene);
                return;
            }

            if (scene == HubScene || scene == "Tutorial" || GameController.bossLevelNameDict.ContainsValue(scene) || scene.StartsWith("FinalBoss", System.StringComparison.Ordinal))
            {
                // Fresh saves start in the authored Tutorial scene, which has no procedural retention.
                // Static floor: the scene relay alone reproduces exactly what
                // a first-life peer loads (identical-by-construction content).
                SendSceneRelay(peer.ConnId, scene);
                Plugin.Log.LogInfo(
                    "[Sync] JoinReplay relay-only -> slot " + peer.Slot + " (connId=" + peer.ConnId + "): " +
                    "static floor '" + scene + "' — scene relay suffices (first-join parity).");
                return;
            }

            // Non-hub scene without matching retention: withholding beats
            // half-replaying (silent-desync class). Named warning; the peer
            // fully joins on the next floor transition.
            Plugin.Log.LogWarning(
                "[Sync] JoinReplay withheld for slot " + peer.Slot +
                ": non-hub scene '" + scene + "' has " + (complete ? "foreign" : "no") +
                " retained generation data (complete=" + complete + ", retainedScene=" +
                (_retainedScene ?? "null") + ") — peer stays at menu; fully joins next transition.");
        }

        private static void SendSceneRelay(int connId, string scene)
        {
            NetManager.SendTo(connId, MsgType.RoomTransition,
                Encoding.UTF8.GetBytes(scene), DeliveryMode.ReliableOrdered);
        }

        private static void SendBiomeOrder(JoinReplayPeer peer)
        {
            string order = string.Join(",", GameController.levelNameList.ToArray());
            NetManager.SendTo(peer.ConnId, MsgType.BiomeOrder,
                Encoding.UTF8.GetBytes(order), DeliveryMode.ReliableOrdered);
            Plugin.Log.LogInfo($"[Sync] JoinReplay biome -> slot {peer.Slot} (connId={peer.ConnId}): {order}");
        }

        // A floor is replayable exactly when nothing about it is still moving.
        private static bool FloorStable()
        {
            string s = Application.loadedLevelName;
            return s != TitleScene && s != InitialScene
                   && !LoadingScreen.loading && !LayoutGenerator.isGenerating;
        }
    }
}
