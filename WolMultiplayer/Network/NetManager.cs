using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using UnityEngine;

namespace WolMultiplayer.Network
{
    public enum ConnectionState { Idle, Hosting, Connecting, Connected }

    public enum MsgType : byte
    {
        InputState     = 0x01,
        RoomTransition = 0x02,
        BiomeOrder     = 0x04,
        LayoutData     = 0x05,
        SpawnData      = 0x06,
        TerrainData    = 0x07,
        PlayerState    = 0x08,
        PvpMode        = 0x09,
        PvpSkillDrop   = 0x0A,
        PvpReset       = 0x0B,
        SkillPickup    = 0x0C,
        PlayerConfig   = 0x0D,
        PvpChoice      = 0x0E,
        Ping           = 0x0F,
        Pong           = 0x10,
        EnemyState     = 0x11,
        EnemyDied      = 0x12,
        EnemySpawn     = 0x13,
        SurvivalCleared = 0x14,
        Hello          = 0x15,
        Welcome        = 0x16, // h->c: [u16 assignedSlot]
        Reject         = 0x17, // h->c: [byte reason] 0=version,1=full — then close
        LootEvent      = 0x18, // BOTH ways (F7): relayed pickup/economy RESULT —
                               // [byte kind][byte slot]... see PickupSyncPatch codec
        DriveGo        = 0x19, // h->c (F2 wave-R3 AutoTest): rendezvous complete —
                               // every instance opens its scripted drive NOW.
                               // Empty payload; deterministic synchronized drive
                               // windows (replaces the client +26s timing fallback).
        Leave          = 0x1A,
        SessionProgress = 0x1C, // host -> client: bounded progress snapshot, memory only on guest
        WalletState = 0x1D, // host -> client: absolute shared balances
        ShopState = 0x1E,
        ShopBuyRequest = 0x1F,
        InputMotion = 0x20,
        RoomState = 0x21,
        BossStage = 0x22,
        WorldRewards = 0x23,
        EntitySpawn    = 0x1B, // c->h (F2-HOTFIX wave 3): DELIBERATE exit goodbye —
                               // sent immediately before a planned link teardown
                               // (app quit / scenario finish). Lets the host log
                               // an orderly INFO goodbye instead of an anomaly-
                               // class disconnect warning. Empty payload.
    }

    public static class NetManager
    {
        public const int Port = 7890;

        // ── Wire-protocol handshake ───────────────────────────────────────────
        // V2: the client dials with Hello [protoVer][modVer]; the host answers
        // Welcome [u16 assignedSlot] or Reject [reason] and closes. Bump
        // ProtocolVersion on ANY wire change; mismatched peers reject cleanly.
        // v3 (F7): adds LootEvent 0x18 (pickup/economy result relay).
        // v4 (F2 R3): adds DriveGo 0x19 (rendezvous drive-window broadcast).
        // v5 (F2-HOTFIX wave 3): adds Leave 0x1A (deliberate-exit goodbye,
        // teardown grace — clean quits no longer surface as anomaly letters).
        // v6 (F4 steps 2+3): join-time world replay — BiomeOrder/LayoutData/
        // SpawnData/TerrainData/RoomTransition are additionally EMITTED
        // TARGETED at Hello-grant to peers who missed the current floor's
        // generation broadcasts (mid-level joins + reconnects; WorldReplay).
        // Wire ENCODINGS are unchanged; the bump exists because mixed-version
        // pairs break the feature subtly rather than loudly (an older host
        // never serves the bundle → a rejoining peer hangs in the menu
        // silently; an older client loses SpawnData to its stale first-life
        // latch) — mismatched peers now reject cleanly instead.
            public const ushort ProtocolVersion = 15;
        public const int MaxSlots = 4;

        private static bool _peerValidated;
        public static bool PeerValidated => _peerValidated;

        // ── Slot registry ─────────────────────────────────────────────────────
        // Slots are NETWORK player ids == playerScripts indices. Slot 0 = host
        // human; each connected client owns exactly one of slots 1..MaxPlayers-1.
        // Host maps transport connId -> slot here; clients learn their slot from
        // the Welcome message.
        public static int OwnSlot { get; private set; } = -1;
        private static readonly Dictionary<int, int> _peerSlot = new Dictionary<int, int>(); // connId -> slot

        private static int AllocateSlot()
        {
            var used = new HashSet<int>(_peerSlot.Values);
            for (int s = 1; s < Plugin.MaxPlayersValue; s++)
                if (!used.Contains(s)) return s;
            return -1; // full
        }

        private static void ReleaseSlot(int connId)
        {
            int slot;
            lock (_peerLock) { if (!_peerSlot.TryGetValue(connId, out slot)) return; _peerSlot.Remove(connId); }
            Monitor.Enter(inputLock);
            try
            {
                RemoteInputs[slot] = new InputState(); PendingInputs[slot] = null; ReplayedEdges[slot] = 0;
                var retained = new Queue<EdgeFrame>();
                while (incomingEdges.Count > 0) { var edge = incomingEdges.Dequeue(); if (edge.Slot != slot) retained.Enqueue(edge); }
                while (retained.Count > 0) incomingEdges.Enqueue(retained.Dequeue());
            }
            finally { Monitor.Exit(inputLock); }
        }

        private static readonly object _peerLock = new object();

        private static void SendHello()
        {
            try
            {
                byte[] payload;
                using (var ms = new System.IO.MemoryStream())
                using (var w = new System.IO.BinaryWriter(ms))
                {
                    w.Write(ProtocolVersion);
                    w.Write(PluginInfo.Version);
                    w.Flush();
                    payload = ms.ToArray();
                }
                SendMsg(MsgType.Hello, payload);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"[Net] Failed to send Hello: {e.Message}");
            }
        }

        public static ConnectionState State { get; private set; } = ConnectionState.Idle;
        // Host: connected means >=1 slotted peer. Client: handshake complete.
        public static bool IsConnected =>
            IsHost ? PeerCount > 0
                   : (State == ConnectionState.Connected && OwnSlot >= 0 && _peerValidated);
        public static bool IsHost { get; private set; }

        // Round-trip latency (ms), measured via Ping/Pong on a shared monotonic clock.
        // -1 until the first pong. Written on the net thread, read on the main thread
        // (int read/write is atomic; a stale value for one frame is fine for a HUD).
        private static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        public static int LastRttMs { get; private set; } = -1;

        // ── Application-level liveness ────────────────────────────────────────
        // Both peers exchange traffic constantly while connected (pings @2/s plus
        // the state streams), so total inbound silence means the link is dead —
        // including the TCP case a blocking Receive can't detect (cable pull /
        // power loss produce no FIN/RST). Checked from LateUpdate; UDP's own 8s
        // DisconnectTimeout remains as the transport-level backstop.
        private const int LivenessTimeoutMs = 5000;
        // F4-REPAIR (A1): duplicate-hello warnings are throttled so a hostile
        // hello flood can't spam the log while we keep ignoring it.
        private const int RehelloWarnIntervalMs = 5000;
        private static int _lastRehelloWarnMs;
        private static int _lastReceiveMs;                                   // client-side single link
        private static readonly Dictionary<int, int> _lastRecvByConn = new Dictionary<int, int>(); // host per-peer
        public static void CheckLiveness()
        {
            if (IsHost)
            {
                // Per-peer: a silent peer drops THAT peer only; the host stays up.
                List<int> silent = null!;
                int nowMs = (int)clock.ElapsedMilliseconds;
                lock (_peerLock)
                {
                    foreach (var kv in _peerSlot)
                    {
                        if (!_lastRecvByConn.TryGetValue(kv.Key, out var last)) continue;
                        if (nowMs - last >= LivenessTimeoutMs)
                            (silent ??= new List<int>()).Add(kv.Key);
                    }
                }
                if (silent == null) return;
                foreach (var connId in silent)
                {
                    Plugin.Log.LogError($"[Net] Peer connId={connId} silent >{LivenessTimeoutMs}ms — dropping it.");
                    _transport?.Disconnect(connId);
                    ReleaseSlot(connId); // OnPeerDisconnected also fires; idempotent
                    if (_lastRecvByConn.ContainsKey(connId)) _lastRecvByConn.Remove(connId);
                }
                return;
            }

            if (!IsConnected) return;
            int silentForMs = (int)clock.ElapsedMilliseconds - _lastReceiveMs;
            if (silentForMs < LivenessTimeoutMs) return;
            Plugin.Log.LogError($"[Net] Peer silent for {silentForMs}ms (no messages) — treating connection as dropped.");
            DroppedUnexpectedly = true;
            Disconnect();
        }

        public static void SendPing()
        {
            if (!IsConnected) return;
            SendMsg(MsgType.Ping, BitConverter.GetBytes(clock.ElapsedMilliseconds));
        }
        // Per-slot remote input. Slot 0 is the host human (never remote); slots
        // 1..3 carry each client's relayed input on the host, and on a client hold
        // the OTHER players' relayed input (its own slot simulates locally).
        public static InputState[] RemoteInputs = new InputState[MaxSlots];
        private static readonly int[] _fairLastMs = new int[MaxSlots];
        static NetManager()
        {
            for (int i = 0; i < MaxSlots; i++) RemoteInputs[i] = new InputState();
        }
        public static bool JoinRequested { get; private set; }
        // Set on the net thread when the connection drops unexpectedly; consumed on the main thread.
        public static bool DroppedUnexpectedly { get; private set; }
        public static void ClearDropFlag() => DroppedUnexpectedly = false;

        // Set on the net thread when a RoomTransition message arrives; consumed on the main thread.
        public static string? PendingSceneName { get; private set; }
        public static void ConsumePendingScene() => PendingSceneName = null;

        // Pending biome order string received on the net thread; applied on the main thread.
        public static string? PendingBiomeOrder { get; private set; }
        public static void ConsumePendingBiomeOrder() => PendingBiomeOrder = null;

#if DEBUG
        // ── AutoTest wire-arrival oracle (DEBUG only) ─────────────────────
        // Monotonic arrival counts for the replay-relevant messages. The
        // Pending* fields are single-slot latest-wins consumed by the pump
        // every frame, so a once-per-frame scenario poller armed at Welcome
        // can MISS an arrival that was consumed before its next sample
        // (proven D3: autotest-runs/2026-08-25_18-48-39 client3 L76-87 —
        // BiomeOrder received AND applied post-rejoin yet sampled MISSING).
        // Counters make arrivals observable regardless of consumption timing;
        // scenarios zero them when arming fresh evidence so only POST-arm
        // traffic counts. Same documented-purpose pattern as
        // PlayerStateSync.HasStreamPos. Strictly MORE complete evidence than
        // the racy null-polling it replaces — never weaker.
        internal static int DebugBiomeArrivals;
        internal static int DebugLayoutArrivals;
        internal static int DebugSpawnArrivals;
        internal static int DebugTerrainArrivals;
        internal static int DebugRoomTransitionArrivals;
#endif

        // Set on the net thread when a LayoutData message arrives; consumed by the replay coroutine.
        public static byte[]? PendingLayoutData { get; private set; }
        public static byte[] ConsumePendingLayoutData()
        {
            var d = PendingLayoutData!;
            PendingLayoutData = null;
            return d;
        }

        // Set on the net thread when a SpawnData message arrives; applied once the level is ready.
        public static byte[]? PendingSpawnData { get; private set; }
        public static byte[] ConsumePendingSpawnData()
        {
            var d = PendingSpawnData!;
            PendingSpawnData = null;
            return d;
        }

        // Set on the net thread when a TerrainData message arrives; applied at GenerateWalls.
        public static byte[]? PendingTerrainData { get; private set; }
        public static byte[] ConsumePendingTerrainData()
        {
            var d = PendingTerrainData!;
            PendingTerrainData = null;
            return d;
        }

        // F4 steps 2+3: invalidate any world-replay pendings at the exact
        // boundary where they lose validity — the start of a NEW generation.
        // Legit join-bundle traffic always arrives BEFORE the client's
        // generation begins (the bundle precedes its scene relay), so healthy
        // flows are untouched; only stale same-floor duplicates or leftovers
        // from an earlier floor can be non-empty here. Called from the client
        // StartGenerator prefix.
        internal static void ClearPendingWorldData()
        {
            PendingLayoutData = null;
            PendingSpawnData = null;
            PendingTerrainData = null;
        }

        // Latest player state snapshot (latest-wins; stale frames are dropped).
        public static byte[]? PendingPlayerState { get; private set; }
        public static byte[] ConsumePendingPlayerState()
        {
            var d = PendingPlayerState!;
            PendingPlayerState = null;
            return d;
        }
        // Set on the net thread when a PvpMode message arrives; applied on the main thread.
        public static byte[]? PendingPvpMode { get; private set; }
        public static byte[] ConsumePendingPvpMode()
        {
            var d = PendingPvpMode!;
            PendingPvpMode = null;
            return d;
        }

        // Set on the net thread when the host broadcasts DriveGo (F2 AutoTest
        // rendezvous); consumed on the main thread by the scenario tick.
        public static bool PendingDriveGo { get; private set; }
#if DEBUG
        internal static byte[] DebugDrivePayload = new byte[0];
#endif
        public static void ConsumeDriveGo() => PendingDriveGo = false;

        // Queued PvP skill drops (order matters; multiple can arrive between frames).
        private static readonly Queue<byte[]> pvpSkillDropQueue = new Queue<byte[]>();
        public static byte[]? DequeuePvpSkillDrop()
        {
            Monitor.Enter(pvpSkillDropQueue);
            try { return pvpSkillDropQueue.Count > 0 ? pvpSkillDropQueue.Dequeue() : null; }
            finally { Monitor.Exit(pvpSkillDropQueue); }
        }

        // Queued skill pickups (order matters).
        private static readonly Queue<byte[]> skillPickupQueue = new Queue<byte[]>();
        public static byte[]? DequeueSkillPickup()
        {
            Monitor.Enter(skillPickupQueue);
            try { return skillPickupQueue.Count > 0 ? skillPickupQueue.Dequeue() : null; }
            finally { Monitor.Exit(skillPickupQueue); }
        }

        // Queued loot/economy result events (F7, reliable — order matters: a
        // store withdraw must apply before a later balance-dependent event).
        private static readonly Queue<byte[]> lootEventQueue = new Queue<byte[]>();
        public static byte[]? DequeueLootEvent()
        {
            Monitor.Enter(lootEventQueue);
            try { return lootEventQueue.Count > 0 ? lootEventQueue.Dequeue() : null; }
            finally { Monitor.Exit(lootEventQueue); }
        }

        // Enemy-state snapshots (each processed on the main thread to feed the
        // interpolation buffers). Bounded so a stall can't grow it unboundedly.
        private static readonly Queue<byte[]> enemyStateQueue = new Queue<byte[]>();
        public static byte[]? DequeueEnemyState()
        {
            Monitor.Enter(enemyStateQueue);
            try { return enemyStateQueue.Count > 0 ? enemyStateQueue.Dequeue() : null; }
            finally { Monitor.Exit(enemyStateQueue); }
        }

        // Enemy spawn events (reliable, order-preserving): runtime/dynamic enemies
        // (factory waves, summons) are created only on the host, which assigns the id
        // and replays the spawn here. The client must apply every one, so this is NOT
        // bounded/dropped like the snapshot queue.
        private static readonly Queue<byte[]> enemySpawnQueue = new Queue<byte[]>();
        public static byte[]? DequeueEnemySpawn()
        {
            Monitor.Enter(enemySpawnQueue);
            try { return enemySpawnQueue.Count > 0 ? enemySpawnQueue.Dequeue() : null; }
            finally { Monitor.Exit(enemySpawnQueue); }
        }

        // Survival-room wave-clear events (reliable): the host owns room progression;
        // the client mirrors the "wave N cleared" decision so its own gate logic fires.
        private static readonly Queue<int> survivalClearedQueue = new Queue<int>();
        public static bool TryDequeueSurvivalCleared(out int order)
        {
            Monitor.Enter(survivalClearedQueue);
            try
            {
                if (survivalClearedQueue.Count > 0) { order = survivalClearedQueue.Dequeue(); return true; }
                order = -1; return false;
            }
            finally { Monitor.Exit(survivalClearedQueue); }
        }

        // Enemy death events (reliable): the host's enemy is removed before the next
        // snapshot, so death can't ride the snapshot — it's a discrete reliable msg.
        private static readonly Queue<int> enemyDiedQueue = new Queue<int>();
        public static bool TryDequeueEnemyDied(out int id)
        {
            Monitor.Enter(enemyDiedQueue);
            try
            {
                if (enemyDiedQueue.Count > 0) { id = enemyDiedQueue.Dequeue(); return true; }
                id = -1; return false;
            }
            finally { Monitor.Exit(enemyDiedQueue); }
        }

        // Set on the net thread when the host relays its post-match stage reset.
        public static bool PendingPvpReset { get; private set; }
        public static void ConsumePvpReset() => PendingPvpReset = false;

        // The winner's rematch/exit selection, relayed from the DECIDER (the winner's
        // instance) to the peer. 0 = rematch (Confirm), 1 = exit (Cancel).
        public static int? PendingPvpChoice { get; private set; }
        public static void SetPvpChoice(int sel) => PendingPvpChoice = sel;
        public static void ConsumePvpChoice() => PendingPvpChoice = null;

        // Button EDGES (down/up) are per-frame events. Skill casts read
        // GetButtonDown (a one-frame edge, verified TransitionToSkill), so under
        // rapid input several distinct edges can arrive in one host-frame window.
        // Coalescing them into a single set (the earlier design) collapsed N presses
        // into one GetButtonDown → lost casts (found 2026-08-03). Instead each client
        // input-frame that carries any edge is queued as its own entry and replayed
        // ONE per host frame — preserving edge count. Draining more than one per
        // frame would re-coalesce, so we never do. Continuous state (move/aim/held)
        // is latest-wins directly on RemoteInput.
        private sealed class EdgeFrame
        {
            public readonly InputState State;
            public readonly int Slot;
            public readonly HashSet<string> Pressed;
            public readonly HashSet<string> Released;
            public EdgeFrame(InputState state)
            { State = state; Slot = state.Slot; Pressed = state.PressedButtons; Released = state.ReleasedButtons; }
        }
        private static readonly Queue<EdgeFrame> incomingEdges = new Queue<EdgeFrame>();
        private static readonly InputState?[] PendingInputs = new InputState?[MaxSlots];
        private static readonly uint[] ReplayedEdges = new uint[MaxSlots];
        // Bounds added latency under sustained client-faster-than-host: drop oldest
        // edge beyond this (~130ms at 60fps) rather than lag unboundedly.
        private const int MaxQueuedEdgeFrames = 8;

        private static ITransport? _transport;
        private static readonly object inputLock = new object();

        // Which transport is active this session (for the HUD/logs).
        public static bool UsingUdp { get; private set; }

        // Build the active transport (config-selected) and wire its callbacks. Both
        // implement ITransport, so nothing above this method changes.
        private static ITransport CreateTransport()
        {
            UsingUdp = !Plugin.UsingSteam && Plugin.UseUdp != null && Plugin.UseUdp.Value;
            ITransport t = Plugin.UsingSteam ? (ITransport)new SteamTransport() : UsingUdp ? new UdpTransport() : (ITransport)new TcpTransport();
            t.OnPeerConnected    = OnPeerConnected;
            t.OnPeerDisconnected = OnPeerDisconnectedConn;
            t.OnConnectFailed    = OnTransportConnectFailed;
            t.OnMessage          = DispatchMsg;
            var udp = t as UdpTransport;
            if (udp != null) udp.IsOrderlyLeave = IsOrderlyLeave; // teardown grace
            Plugin.Log.LogInfo($"[Net] Transport = {(Plugin.UsingSteam ? "Steam Relay" : UsingUdp ? "UDP (LiteNetLib)" : "TCP")}");
            return t;
        }
        internal static void PollTransport() { _transport?.Poll(); }
        internal static void InviteSteamFriend() { SteamInvites.Invite(); }

        // F4-REPAIR (A3 hygiene): replacing _transport used to leak the old
        // instance's listener/dial threads, letting stale dials and Hellos race
        // fresh attempts (the redial-churn class). Stop synchronously first.
        private static void StopStaleTransport()
        {
            var stale = _transport;
            _transport = null;
            if (stale == null) return;
            try { stale.Stop(); }
            catch (Exception e) { Plugin.Log.LogWarning($"[Net] Stale transport stop failed: {e.Message}"); }
        }

        public static void StartHost()
        {
            IsHost = true;
            State = ConnectionState.Hosting;
            OwnSlot = 0; // the host human is slot 0
            StopStaleTransport();
            _transport = CreateTransport();
            try { _transport.StartHost(Port, Math.Max(1, Plugin.MaxPlayersValue - 1)); }
            catch (Exception e)
            {
                // A transport start failure (bind error, dependency throw) must not
                // leave us wedged in Hosting — the AutoTest client retries only from
                // Idle, and so would any future reconnect logic.
                Plugin.Log.LogError($"[Net] StartHost failed: {e.Message}");
                OnTransportConnectFailed();
            }
        }

        public static void StartClient(string hostIP)
        {
            IsHost = false;
            State = ConnectionState.Connecting;
            StopStaleTransport();
            _transport = CreateTransport();
            try { SessionProgress.BeginGuest(); _transport.StartClient(hostIP, Port); }
            catch (Exception e)
            {
                Plugin.Log.LogError($"[Net] StartClient failed: {e.Message}");
                OnTransportConnectFailed();
            }
        }

        // ── Orderly exit announcement (teardown grace, F2-HOTFIX wave 3) ──────
        // A DELIBERATE local quit announces itself on the wire BEFORE tearing
        // the link down, so the surviving side logs an orderly goodbye instead
        // of an anomaly-class disconnect warning. Evidence: AutoTest clients
        // quit during the host finish-grace and every clean goodbye surfaced
        // as "[Net/UDP] … disconnected: RemoteConnectionClose" on the host
        // (G6 teardown-echo class). Genuine drops never send Leave and keep
        // their full warnings — nothing is suppressed but the false alarm.
        public static void OrderlyExit()
        {
            if (_transport == null || !IsConnected) return;
            try { SendMsg(MsgType.Leave, new byte[0]); }
            catch (Exception e) { Plugin.Log.LogWarning($"[Net] OrderlyExit announce failed: {e.Message}"); }
        }

        // connIds that announced a deliberate Leave; consulted by the transport
        // layer when their disconnect event lands. Guarded by _peerLock.
        private static readonly HashSet<int> _orderlyLeaves = new HashSet<int>();
        private static bool IsOrderlyLeave(int connId)
        {
            lock (_peerLock) return _orderlyLeaves.Contains(connId);
        }

        // ── Transport callbacks (invoked on the transport's net thread(s)) ────
        private static void OnPeerConnected(int connId)
        {
            if (IsHost)
            {
                lock (_peerLock)
                {
                    _peerSlot[connId] = -1; // pending handshake
                    // F4-REPAIR (A3): start the silence clock at ACCEPT. Without
                    // a seeded entry CheckLiveness skipped peers that never sent
                    // a message, so half-open ghosts lived forever. DispatchMsg
                    // keeps refreshing the stamp from the first real message on.
                    _lastRecvByConn[connId] = (int)clock.ElapsedMilliseconds;
                }
                Plugin.Log.LogInfo($"[Net] Peer connId={connId} awaiting join handshake.");
                // The client will send its Hello now; we answer Welcome/Reject there.
                return;
            }

            // CLIENT path: the connection is up — start the join handshake.
            State = ConnectionState.Connected;
            _lastReceiveMs = (int)clock.ElapsedMilliseconds;
            _peerValidated = false;
            OwnSlot = -1;
            SendHello();
            Plugin.Log.LogInfo("[Net] Connected — requesting join slot...");
        }

        private static void OnPeerDisconnectedConn(int connId, bool unexpected)
        {
            int slot;
            // An announced Leave (deliberate exit) downgrades this goodbye from
            // anomaly-class warning to orderly INFO — the teardown grace.
            bool orderly;
            lock (_peerLock)
            {
                _peerSlot.TryGetValue(connId, out slot);
                orderly = _orderlyLeaves.Remove(connId);
                _peerSlot.Remove(connId);
            }

            if (!IsHost)
            {
                OnPeerDisconnectedClientDrop(connId, unexpected);
                return;
            }

            if (slot > 0)
            {
                if (orderly)
                    Plugin.Log.LogInfo($"[Net] Slot {slot} (connId={connId}) left the session (orderly goodbye).");
                else
                    Plugin.Log.LogWarning($"[Net] Slot {slot} (connId={connId}) left the session.");
            }
            if (PeerCount == 0 && State == ConnectionState.Connected)
            {
                State = ConnectionState.Hosting; // back to waiting for peers, game keeps running solo
                Plugin.Log.LogInfo("[Net] All peers gone — hosting again.");
            }
        }

        private static void OnPeerDisconnectedClientDrop(int connId, bool unexpected)
        {
            // Client path: losing THE connection is a session-ending event.
            if (!IsHost && unexpected && State == ConnectionState.Connected)
            {
                DroppedUnexpectedly = true;
                Disconnect();
            }
        }

        private static int PeerCount
        {
            get
            {
                // F4-REPAIR (A3): only peers holding a REAL slot count. Pending
                // pre-handshake dials (slot -1) used to inflate this and could
                // false-GREEN join predicates against a ghost connection.
                lock (_peerLock)
                {
                    int slotted = 0;
                    foreach (var kv in _peerSlot) if (kv.Value > 0) slotted++;
                    return slotted;
                }
            }
        }
        // Test/observability surface: number of currently registered peers.
        public static int PeerSlotCount => PeerCount;
        // True when a live network peer HOLDS this slot (granted via Welcome).
        public static bool IsSlotConnected(int slot)
        {
            lock (_peerLock)
            {
                foreach (var s in _peerSlot.Values) if (s == slot) return true;
            }
            return false;
        }

        private static void OnTransportConnectFailed()
        {
            State = ConnectionState.Idle;
            IsHost = false;
            OwnSlot = -1;
            _transport?.Stop(); // release the UDP poll thread (safe from any thread)
            _transport = null;
        }

        public static void SendInput(InputState state) =>
            SendMsg(state.PressedButtons.Count != 0 || state.ReleasedButtons.Count != 0
                ? MsgType.InputState : MsgType.InputMotion, state.SerializeWithSlot());

        // Send a typed message to EVERY connected peer (callable from any thread).
        // The transport handles framing/reliability; delivery mode is chosen centrally.
        // Hello and Pong BYPASS the session gate: Hello IS the join request (the
        // client is by definition not "connected" yet), and Pong keeps the liveness
        // probe working across every state transition (found live 2026-08-25:
        // gating them left the client unable to join at all and silenced RTT).
        public static void SendMsg(MsgType type, byte[] data)
        {
            if (_transport == null) return;
            if (!IsConnected && type != MsgType.Hello && type != MsgType.Pong) return;
            _transport?.Broadcast(type, data, DeliveryFor(type));
        }

        // Targeted send (handshake replies, per-peer biome orders). Host-side.
        internal static void SendTo(int connId, MsgType type, byte[] data, DeliveryMode delivery)
        {
            if (!IsHost) return;
            _transport?.Send(connId, type, data, delivery);
        }

        // Per-message delivery policy. TCP ignores it; UDP maps it to a LiteNetLib
        // channel. High-rate state is latest-wins (unreliable); everything the game
        // logic must not lose (spawns, deaths, room/pvp events, config, input edges)
        // is reliable-ordered. Ping/Pong stay unreliable so retransmits don't skew RTT.
        internal static DeliveryMode DeliveryFor(MsgType type)
        {
            switch (type)
            {
                case MsgType.PlayerState:
                case MsgType.InputMotion:
                case MsgType.RoomState:
                case MsgType.EnemyState:
                case MsgType.Ping:
                case MsgType.Pong:
                    return DeliveryMode.Unreliable;
                default:
                    return DeliveryMode.ReliableOrdered;
            }
        }

        public static void FlushRemoteInput()
        {
            Monitor.Enter(inputLock);
            try
            {
                // Clear last frame's edges on ALL slots, then replay exactly one
                // queued edge-frame this host frame (preserves each client press/
                // release as its own GetButtonDown/Up edge).
                for (int i = 0; i < MaxSlots; i++)
                {
                    var pending = PendingInputs[i];
                    if (pending != null && pending.Sequence > RemoteInputs[i].Sequence && pending.ReadyAfter(ReplayedEdges[i]))
                    {
                        RemoteInputs[i].MoveVector = pending.MoveVector;
                        RemoteInputs[i].AimVector = pending.AimVector;
                        RemoteInputs[i].HeldButtons = pending.HeldButtons;
                        RemoteInputs[i].Sequence = pending.Sequence;
                    }
                    RemoteInputs[i].PressedButtons.Clear();
                    RemoteInputs[i].ReleasedButtons.Clear();
                }
                if (incomingEdges.Count > 0)
                {
                    var frame = incomingEdges.Dequeue();
                    var ri = RemoteInputs[frame.Slot];
                    // A late reliable dash must use its own direction, not a newer
                    // neutral motion packet which overtook it on the other channel.
                    ri.MoveVector = frame.State.MoveVector; ri.AimVector = frame.State.AimVector;
                    ri.HeldButtons = frame.State.HeldButtons; ri.Sequence = frame.State.Sequence;
                    ReplayedEdges[frame.Slot] = frame.State.Sequence;
                    foreach (var b in frame.Pressed)  ri.PressedButtons.Add(b);
                    foreach (var b in frame.Released) ri.ReleasedButtons.Add(b);
                }
            }
            finally
            {
                Monitor.Exit(inputLock);
            }
        }

        public static void Disconnect()
        {
            InputCapture.ResetNetwork(); PlayerStateSync.Reset(); CombatSync.Reset(); RoomStateSync.Reset(); BossStageSync.Reset(); WorldRewardSync.Reset();
            System.Array.Clear(PendingInputs, 0, PendingInputs.Length);
            System.Array.Clear(ReplayedEdges, 0, ReplayedEdges.Length);
            SessionProgress.Disconnected();
            SessionEconomy.Reset();
            ShopSync.Reset();
            State = ConnectionState.Idle;
            IsHost = false;
            JoinRequested = false;
            LastRttMs = -1;
            _peerValidated = false;
            OwnSlot = -1;
            PendingJoinSlot = -1;
            PendingSceneName = null;
            PendingBiomeOrder = null;
            PendingLayoutData = null;
            PendingSpawnData = null;
            PendingTerrainData = null;
            PendingPlayerState = null;
            PendingPvpMode = null;
            PendingPvpReset = false;
            PendingPvpChoice = null;
            PendingDriveGo = false;
            Monitor.Enter(pvpSkillDropQueue);
            try { pvpSkillDropQueue.Clear(); }
            finally { Monitor.Exit(pvpSkillDropQueue); }
            Monitor.Enter(skillPickupQueue);
            try { skillPickupQueue.Clear(); }
            finally { Monitor.Exit(skillPickupQueue); }
            Monitor.Enter(lootEventQueue);
            try { lootEventQueue.Clear(); }
            finally { Monitor.Exit(lootEventQueue); }
            Monitor.Enter(enemyStateQueue);
            try { enemyStateQueue.Clear(); }
            finally { Monitor.Exit(enemyStateQueue); }
            Monitor.Enter(enemySpawnQueue);
            try { enemySpawnQueue.Clear(); }
            finally { Monitor.Exit(enemySpawnQueue); }
            Monitor.Enter(survivalClearedQueue);
            try { survivalClearedQueue.Clear(); }
            finally { Monitor.Exit(survivalClearedQueue); }
            Monitor.Enter(enemyDiedQueue);
            try { enemyDiedQueue.Clear(); }
            finally { Monitor.Exit(enemyDiedQueue); }
            Monitor.Enter(inputLock);
            try { incomingEdges.Clear(); }
            finally { Monitor.Exit(inputLock); }
            lock (_peerLock) { _peerSlot.Clear(); _orderlyLeaves.Clear(); }
            lock (_peerLock) { _lastRecvByConn.Clear(); }
            WorldReplay.Reset();
            for (int i = 0; i < MaxSlots; i++) RemoteInputs[i] = new InputState();
            PlayerConfigSync.Reset();
            WolMultiplayer.PvpMatchEnd.ResetPromptGuards();
            SpawnSync.Reset();
            WolMultiplayer.SurvivalRoomRecordPatch.ResetSeen();
            LayoutReplay.BeginRecording();
            _transport?.Stop();
            _transport = null;
            Plugin.Log.LogInfo("[Net] Disconnected.");
        }

        public static void ConsumeJoinRequest() => JoinRequested = false;

        // Host: the slot granted by the most recent successful handshake; consumed
        // by gameplay-side join handling (spawn logic keyed per slot).
        public static int PendingJoinSlot { get; private set; } = -1;
        public static void ConsumePendingJoinSlot() => PendingJoinSlot = -1;

        // ── AutoTest hook (DEBUG builds only) ────────────────────────────────
        // corrupt-fuzz feeds hostile frames through the REAL production dispatch
        // entry — no test double exists anywhere near the wire.
#if DEBUG
        internal static void DispatchForTest(MsgType type, byte[] data)
        {
            DispatchMsg(0, type, data);
        }
#endif

        private static void DispatchMsg(int connId, MsgType type, byte[] data)
        {
            // A transport connection does not grant ownership before the version/slot handshake.
            if (IsHost && type != MsgType.Hello && type != MsgType.Ping && type != MsgType.Pong && type != MsgType.Leave)
            {
                int slot;
                lock (_peerLock) { if (!_peerSlot.TryGetValue(connId, out slot) || slot <= 0) return; }
                if (type != MsgType.InputState && type != MsgType.InputMotion && type != MsgType.PlayerConfig && type != MsgType.LootEvent && type != MsgType.PvpChoice && type != MsgType.ShopBuyRequest) return;
                if ((type == MsgType.InputState || type == MsgType.InputMotion || type == MsgType.PlayerConfig || type == MsgType.ShopBuyRequest) && (data.Length == 0 || data[0] != slot)) return;
                if (type == MsgType.LootEvent)
                {
                    if (data.Length < 2 || data[1] != slot) return;
                    // Shared world wallets and shop results can only originate at host.
                    if (data[0] == PickupSyncPatch.KindGold || data[0] == PickupSyncPatch.KindPlat
                        || data[0] == PickupSyncPatch.KindStoreBuy || data[0] == PickupSyncPatch.KindParity) return;
                }
            }
            // Touch BEFORE handling so even a malformed message proves the link is
            // alive. Then guard the whole handler: a throw here used to propagate
            // into TcpTransport.ReadLoop's catch and kill a healthy connection as
            // an "unexpected drop" (and dropped the rest of a UDP poll batch).
            TouchPeer(connId);
            try
            {
                HandleMsg(connId, type, data);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"[Net] Error handling msg 0x{(byte)type:X2} len={data.Length}: {e}");
            }
        }
        internal static void TouchPeer(int connId)
        {
            if (IsHost) { lock (_peerLock) _lastRecvByConn[connId] = (int)clock.ElapsedMilliseconds; }
            else _lastReceiveMs = (int)clock.ElapsedMilliseconds;
        }

        private static void HandleMsg(int connId, MsgType type, byte[] data)
        {
            switch (type)
            {
                case MsgType.Hello:
                {
                    // HOST side of the handshake: validate, grant a slot or reject.
                    if (!IsHost) break; // clients never receive Hello in v2

                    // F4-REPAIR (A1): a hello on an ALREADY-WELCOMED connection is
                    // a duplicate/hostile replay against a LIVE session. The old
                    // slot-blind gate ran it through version validation and tore
                    // the legit session down (reject + disconnect) whenever a late
                    // corrupt hello landed on the recovered connection. Ignore it
                    // deterministically instead — the session is never destroyed
                    // by a repeat hello. First-hello handling below (unslotted
                    // conns, slot -1) is byte-identical to the pre-repair flow.
                    int heldSlot;
                    lock (_peerLock) { _peerSlot.TryGetValue(connId, out heldSlot); }
                    if (heldSlot > 0)
                    {
                        int nowMs = (int)clock.ElapsedMilliseconds;
                        if (nowMs - _lastRehelloWarnMs >= RehelloWarnIntervalMs)
                        {
                            _lastRehelloWarnMs = nowMs;
                            Plugin.Log.LogWarning(
                                $"[Net] Duplicate Hello on ESTABLISHED connId={connId} (slot {heldSlot}) ignored — session preserved.");
                        }
                        break;
                    }

                    if (data.Length < 2)
                    {
                        Plugin.Log.LogError($"[Net] Malformed Hello from connId={connId} — disconnecting.");
                        _transport?.Disconnect(connId);
                        ReleaseSlot(connId);
                        break;
                    }
                    ushort ver = BitConverter.ToUInt16(data, 0);
                    string peerMod = data.Length > 2
                        ? Encoding.UTF8.GetString(data, 2, data.Length - 2)
                        : "unknown";
                    if (ver != ProtocolVersion)
                    {
                        Plugin.Log.LogError($"[Net] PROTOCOL MISMATCH: peer v{ver} (mod {peerMod}) vs ours v{ProtocolVersion} (mod {PluginInfo.Version}). Rejecting.");
                        SendTo(connId, MsgType.Reject, new byte[] { 0 }, DeliveryMode.ReliableOrdered);
                        Thread.Sleep(50); // give the reject a moment to flush
                        _transport?.Disconnect(connId);
                        ReleaseSlot(connId);
                        break;
                    }
                    int slot = AllocateSlot();
                    if (slot < 0)
                    {
                        Plugin.Log.LogWarning($"[Net] Lobby full — rejecting connId={connId} (mod {peerMod}).");
                        SendTo(connId, MsgType.Reject, new byte[] { 1 }, DeliveryMode.ReliableOrdered);
                        Thread.Sleep(50);
                        _transport?.Disconnect(connId);
                        ReleaseSlot(connId);
                        break;
                    }
                    lock (_peerLock) { _peerSlot[connId] = slot; }
                    SendTo(connId, MsgType.Welcome, BitConverter.GetBytes((ushort)slot), DeliveryMode.ReliableOrdered);
                    // F4 steps 2+3: every granted slot — first join, late join,
                    // or reconnect — is queued for join-time world replay. The
                    // mechanism itself decides deterministically who needs the
                    // full current-floor bundle vs biome-order-only.
                    WorldReplay.EnqueueJoinReplay(connId, slot);
                    JoinRequested = true;
                    PendingJoinSlot = slot;
                    Plugin.Log.LogInfo($"[Net] Handshake OK: connId={connId} joined as SLOT {slot} (protocol v{ver}, mod v{peerMod}).");
                    break;
                }
                case MsgType.Welcome:
                {
                    // CLIENT: our slot assignment. From here we are fully joined.
                    if (IsHost || data.Length < 2) break;
                    int grantedSlot = BitConverter.ToUInt16(data, 0);
                    if (grantedSlot < 1 || grantedSlot >= Plugin.MaxPlayersValue) { Disconnect(); break; }
                    OwnSlot = grantedSlot;
                    _peerValidated = true;
                    // F4 steps 2+3: a Welcome starts a FRESH world-replay
                    // session. First-life latches must never consume the
                    // incoming join bundle early — a stale ClientLevelReady=true
                    // (previous life's generated level) would let the pump apply
                    // SpawnData while still at the menu, losing it for the real
                    // level; a stale HasPendingOffset could override one replay
                    // offset. Deterministic reset tied to the join event.
                    SpawnSync.ClientLevelReady = false;
                    LayoutReplay.HasPendingOffset = false;
#if DEBUG
                    // D3 resolution (final form): the arrival oracle is scoped
                    // BY THE JOIN ITSELF — zeroed HERE inside the ordered
                    // message stream, so any later increment is by construction
                    // a POST-Welcome arrival (reliable-ordered delivery
                    // guarantees Welcome is handled before anything behind it).
                    // Scenario-tick zeroing alone raced the same frame as the
                    // first post-Welcome messages (run 2026-08-25_22-36-16:
                    // biome wiped between arm and first sample).
                    DebugBiomeArrivals = 0;
                    DebugLayoutArrivals = 0;
                    DebugSpawnArrivals = 0;
                    DebugTerrainArrivals = 0;
                    DebugRoomTransitionArrivals = 0;
#endif
                    Plugin.Log.LogInfo($"[Net] Welcome — assigned SLOT {OwnSlot}.");
                    break;
                }
                case MsgType.Reject:
                {
                    if (IsHost || data.Length < 1) break;
                    string why = data[0] == 0 ? "mod version mismatch - update BOTH installs"
                               : data[0] == 1 ? "lobby is full"
                               : "unknown reason";
                    Plugin.Log.LogError($"[Net] Join REJECTED by host: {why}.");
                    // F4-REPAIR (A2): the game's ChaosStopwatch backing the
                    // notice UI initializes late (InitStopwatch during UI boot);
                    // a reject landing before that must not NRE the handler.
                    try { GameUI.BroadcastNoticeMessage("Join rejected: " + why); }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning(
                            $"[Net] Reject notice unavailable ({e.Message}) — reject still enforced.");
                    }
                    Disconnect();
                    break;
                }
                case MsgType.InputState:
                case MsgType.InputMotion:
                {
                    var state = InputState.Deserialize(data); // [slot][payload]
                    int slot = state.Slot;
                    if (slot < 0 || slot >= MaxSlots)
                    {
                        Plugin.Log.LogWarning($"[Net] InputState for invalid slot {slot} ignored.");
                        break;
                    }
                    Monitor.Enter(inputLock);
                    try
                    {
                        var ri = RemoteInputs[slot];
                        // F6 fairness (sample-and-hold): when enabled, remote
                        // CONTINUOUS inputs refresh at most every 50ms - remote
                        // wizards move in uniform steps, equalizing per-player
                        // latency. Button edges always land immediately.
                        bool fairnessHold = Plugin.FairnessInputDelay != null &&
                                            Plugin.FairnessInputDelay.Value && slot >= 1 &&
                                            _fairLastMs[slot] != 0 &&
                                            Environment.TickCount - _fairLastMs[slot] < 50;
                        if (!fairnessHold && state.Sequence > ri.Sequence
                            && (PendingInputs[slot] == null || state.Sequence > PendingInputs[slot]!.Sequence))
                        {
                            if (slot >= 1) _fairLastMs[slot] = Environment.TickCount;
                            PendingInputs[slot] = state;
                        }
                        // Queue this frame's edges only if it carries any — empty
                        // frames must not fill the queue and delay real edges behind
                        // them. One entry drained per host frame in FlushRemoteInput.
                        if (state.PressedButtons.Count > 0 || state.ReleasedButtons.Count > 0)
                        {
                            if (incomingEdges.Count >= MaxQueuedEdgeFrames)
                                incomingEdges.Dequeue(); // drop oldest, bound latency
                            incomingEdges.Enqueue(new EdgeFrame(state));
                        }
                    }
                    finally { Monitor.Exit(inputLock); }
                    break;
                }
                case MsgType.BiomeOrder:
                    PendingBiomeOrder = Encoding.UTF8.GetString(data);
#if DEBUG
                    System.Threading.Interlocked.Increment(ref DebugBiomeArrivals);
#endif
                    Plugin.Log.LogInfo($"[Net] BiomeOrder received: {PendingBiomeOrder}");
                    break;
                case MsgType.LayoutData:
                    PendingLayoutData = data;
#if DEBUG
                    System.Threading.Interlocked.Increment(ref DebugLayoutArrivals);
#endif
                    Plugin.Log.LogInfo($"[Net] LayoutData received: {data.Length} bytes");
                    break;
                case MsgType.SpawnData:
                    PendingSpawnData = data;
#if DEBUG
                    System.Threading.Interlocked.Increment(ref DebugSpawnArrivals);
#endif
                    Plugin.Log.LogInfo($"[Net] SpawnData received: {data.Length} bytes");
                    break;
                case MsgType.TerrainData:
                    PendingTerrainData = data;
#if DEBUG
                    System.Threading.Interlocked.Increment(ref DebugTerrainArrivals);
#endif
                    Plugin.Log.LogInfo($"[Net] TerrainData received: {data.Length} bytes");
                    break;
                case MsgType.PlayerState:
                    PendingPlayerState = data; // latest-wins, no log (60/s)
                    break;
                case MsgType.RoomState:
                    RoomStateSync.Receive(data);
                    break;
                case MsgType.BossStage:
                    if (!IsHost) BossStageSync.Receive(data);
                    break;
                case MsgType.WorldRewards:
                    if (!IsHost) WorldRewardSync.Receive(data);
                    break;
                case MsgType.PvpMode:
                    PendingPvpMode = data;
                    break;
                case MsgType.PvpSkillDrop:
                    Monitor.Enter(pvpSkillDropQueue);
                    try { pvpSkillDropQueue.Enqueue(data); }
                    finally { Monitor.Exit(pvpSkillDropQueue); }
                    break;
                case MsgType.PvpReset:
                    PendingPvpReset = true;
                    break;
                case MsgType.PvpChoice:
                    PendingPvpChoice = data.Length > 0 ? data[0] : 0;
                    break;
                case MsgType.SkillPickup:
                    Monitor.Enter(skillPickupQueue);
                    try { skillPickupQueue.Enqueue(data); }
                    finally { Monitor.Exit(skillPickupQueue); }
                    break;
                case MsgType.LootEvent:
                    Monitor.Enter(lootEventQueue);
                    try { lootEventQueue.Enqueue(data); } // reliable — never dropped
                    finally { Monitor.Exit(lootEventQueue); }
                    break;
                case MsgType.DriveGo:
#if DEBUG
                    DebugDrivePayload = data;
#endif
                    if (!IsHost) PendingDriveGo = true;   // host-only broadcast; empty payload
                    break;
                case MsgType.EntitySpawn:
                    if (!NetManager.IsHost) EntitySpawnSync.ClientApply(data);
                    break;
                case MsgType.Leave:
                {
                    // HOST side only: a client announcing its deliberate exit
                    // (app quit / scenario finish) BEFORE tearing the link.
                    // Marks the conn so its disconnect lands as an orderly
                    // INFO goodbye instead of an anomaly-class warning.
                    if (!IsHost) break;
                    int leaveSlot;
                    lock (_peerLock)
                    {
                        if (!_peerSlot.TryGetValue(connId, out leaveSlot)) break; // unknown conn
                        _orderlyLeaves.Add(connId);
                    }
                    Plugin.Log.LogInfo($"[Net] Slot {leaveSlot} (connId={connId}) announced orderly leave.");
                    break;
                }
                case MsgType.PlayerConfig:
                    PlayerConfigSync.OnReceived(data); // latest-wins per player, atomic ref writes
                    break;
                case MsgType.SessionProgress:
                    if (!IsHost) SessionProgress.Receive(data);
                    break;
                case MsgType.WalletState:
                    if (!IsHost) SessionEconomy.Receive(data);
                    break;
                case MsgType.ShopState:
                    if (!IsHost) ShopSync.Receive(data);
                    break;
                case MsgType.ShopBuyRequest:
                    if (IsHost) ShopSync.ReceiveRequest(data);
                    break;
                case MsgType.RoomTransition:
                    ClearPendingWorldData();
                    ShopSync.SceneChanging();
                    PendingSceneName = Encoding.UTF8.GetString(data);
#if DEBUG
                    System.Threading.Interlocked.Increment(ref DebugRoomTransitionArrivals);
#endif
                    Plugin.Log.LogInfo($"[Net] RoomTransition received: {PendingSceneName}");
                    break;
                case MsgType.EnemyState:
                    Monitor.Enter(enemyStateQueue);
                    try
                    {
                        if (enemyStateQueue.Count >= 6) enemyStateQueue.Dequeue(); // bound
                        enemyStateQueue.Enqueue(data);
                    }
                    finally { Monitor.Exit(enemyStateQueue); }
                    break;
                case MsgType.EnemyDied:
                    if (data.Length < 4) { Plugin.Log.LogWarning("[Net] EnemyDied with bad length ignored."); break; }
                    Monitor.Enter(enemyDiedQueue);
                    try { enemyDiedQueue.Enqueue(BitConverter.ToInt32(data, 0)); }
                    finally { Monitor.Exit(enemyDiedQueue); }
                    break;
                case MsgType.EnemySpawn:
                    Monitor.Enter(enemySpawnQueue);
                    try { enemySpawnQueue.Enqueue(data); } // reliable — never dropped
                    finally { Monitor.Exit(enemySpawnQueue); }
                    break;
                case MsgType.SurvivalCleared:
                    if (data.Length < 4) { Plugin.Log.LogWarning("[Net] SurvivalCleared with bad length ignored."); break; }
                    Monitor.Enter(survivalClearedQueue);
                    try { survivalClearedQueue.Enqueue(BitConverter.ToInt32(data, 0)); }
                    finally { Monitor.Exit(survivalClearedQueue); }
                    break;
                case MsgType.Ping:
                    SendMsg(MsgType.Pong, data); // echo the sender's timestamp back immediately
                    break;
                case MsgType.Pong:
                    // data holds OUR original send timestamp — RTT on our own clock.
                    long sent = BitConverter.ToInt64(data, 0);
                    LastRttMs = (int)(clock.ElapsedMilliseconds - sent);
                    break;
                default:
                    Plugin.Log.LogWarning($"[Net] Unknown msg type 0x{(byte)type:X2} len={data.Length}");
                    break;
            }
        }
    }
}







