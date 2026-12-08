using System;
using System.Collections.Generic;
using System.Threading;
using LiteNetLib;
using LNetManager = LiteNetLib.NetManager; // avoid clash with our NetManager

namespace WolMultiplayer.Network
{
    // Reliable-UDP transport on LiteNetLib (0.9.5.2, net35 build). The HOST accepts
    // up to maxRemotePeers key-checked clients (LiteNetLib is natively multi-peer);
    // a client has exactly one implicit connection. Wire = [1-byte MsgType][payload].
    //
    // Delivery: ReliableOrdered -> DeliveryMethod.ReliableOrdered; Unreliable ->
    // DeliveryMethod.Unreliable (oversized unreliable falls back to ReliableUnordered
    // rather than throwing TooBigPacketException).
    internal sealed class UdpTransport : ITransport
    {
        private const string ConnectKey = "wol-mp";
        private const int UnreliableSafeLimit = 1200;

        private LNetManager? _net;
        private EventBasedNetListener? _listener;
        private readonly Dictionary<NetPeer, int> _peerIds = new Dictionary<NetPeer, int>();
        private readonly Dictionary<int, NetPeer> _peersById = new Dictionary<int, NetPeer>();
        private int _nextConnId;
        private Thread? _pollThread;
        private volatile bool _running;
        private volatile bool _connected; // client-side: the connection is established
        private bool _isHost;
        private int _remoteCapacity = 1;

        public bool IsConnected
        {
            get
            {
                if (_isHost) { lock (_peerIds) return _peerIds.Count > 0; }
                return _connected;
            }
        }

        public Action<int>? OnPeerConnected { get; set; }
        public Action<int, bool>? OnPeerDisconnected { get; set; }
        public Action? OnConnectFailed { get; set; }
        public Action<int, MsgType, byte[]>? OnMessage { get; set; }
        // Teardown grace (F2-HOTFIX wave 3): wired by NetManager. True when this
        // connId announced a deliberate Leave — its disconnect is logged as an
        // orderly INFO goodbye instead of an anomaly-class warning.
        public Func<int, bool>? IsOrderlyLeave { get; set; }

        public void StartHost(int port, int maxRemotePeers)
        {
            _isHost = true;
            _remoteCapacity = maxRemotePeers;
            SetupNet();
            if (!_net!.Start(port))
            {
                Plugin.Log.LogError($"[Net/UDP] Failed to bind port {port}");
                OnConnectFailed?.Invoke();
                return;
            }
            Plugin.Log.LogInfo($"[Net/UDP] Hosting on port {port}, capacity {maxRemotePeers} peers...");
            StartPolling();
        }

        public void StartClient(string host, int port)
        {
#if DEBUG
            if (Plugin.DebugProxyPort.Value > 0) port = Plugin.DebugProxyPort.Value;
#endif
            _isHost = false;
            SetupNet();
            if (!_net!.Start()) // ephemeral local port
            {
                Plugin.Log.LogError("[Net/UDP] Failed to start client socket");
                OnConnectFailed?.Invoke();
                return;
            }
            Plugin.Log.LogInfo($"[Net/UDP] Connecting to {host}:{port}...");
            _net.Connect(host, port, ConnectKey);
            StartPolling();
        }

        private void SetupNet()
        {
            _listener = new EventBasedNetListener();

            // Host: only accept key-bearing peers while under capacity.
            _listener.ConnectionRequestEvent += request =>
            {
                bool room;
                lock (_peerIds) { room = _peerIds.Count < _remoteCapacity; }
                if (_isHost && room)
                {
                    request.AcceptIfKey(ConnectKey);
                }
                else
                {
                    Plugin.Log.LogWarning("[Net/UDP] Connection rejected (capacity or not hosting).");
                    request.Reject();
                }
            };

            _listener.PeerConnectedEvent += peer =>
            {
                int connId;
                lock (_peerIds)
                {
                    connId = _nextConnId++;
                    _peerIds[peer] = connId;
                    _peersById[connId] = peer;
                }
                if (!_isHost) _connected = true;
                Plugin.Log.LogInfo($"[Net/UDP] Peer connId={connId} connected.");
                OnPeerConnected?.Invoke(connId);
            };

            _listener.PeerDisconnectedEvent += (peer, info) =>
            {
                int? connId;
                lock (_peerIds)
                {
                    if (_peerIds.TryGetValue(peer, out var id))
                    {
                        connId = id;
                        _peerIds.Remove(peer);
                        _peersById.Remove(id);
                    }
                    else connId = null;
                }

                if (connId.HasValue)
                {
                    if (!_isHost) _connected = false;
                    // An ANNOUNCED deliberate exit (MsgType.Leave arrived first)
                    // is an orderly goodbye, not an anomaly: INFO without the
                    // reason enum, and wasUnexpected=false downstream. Genuine
                    // drops keep the full warning + reason string.
                    bool orderly = IsOrderlyLeave != null && IsOrderlyLeave(connId.Value);
                    if (orderly)
                        Plugin.Log.LogInfo($"[Net/UDP] Peer connId={connId} departed (orderly goodbye).");
                    else
                        Plugin.Log.LogWarning($"[Net/UDP] Peer connId={connId} disconnected: {info.Reason}");
                    OnPeerDisconnected?.Invoke(connId.Value, !orderly);
                }
                else
                {
                    // Never became a registered peer -> failed client connect.
                    Plugin.Log.LogWarning($"[Net/UDP] Connect failed: {info.Reason}");
                    OnConnectFailed?.Invoke();
                }
            };

            _listener.NetworkReceiveEvent += (peer, reader, method) =>
            {
                byte[] raw = reader.GetRemainingBytes(); // returns a COPY (verified) — safe before Recycle
                reader.Recycle();
                if (raw.Length < 1) return;
                int? connId;
                lock (_peerIds) { connId = _peerIds.TryGetValue(peer, out var id) ? id : (int?)null; }
                if (!connId.HasValue) return;
                var type = (MsgType)raw[0];
                byte[] data = new byte[raw.Length - 1];
                if (data.Length > 0) Array.Copy(raw, 1, data, 0, data.Length);
                OnMessage?.Invoke(connId.Value, type, data);
            };

            _net = new LNetManager(_listener)
            {
                DisconnectTimeout = 8000,
                PingInterval = 1000,
            };
        }

        private void StartPolling()
        {
            _running = true;
            _pollThread = new Thread(PollLoop) { IsBackground = true, Name = "WolNet-UDP" };
            _pollThread.Start();
        }

        private void PollLoop()
        {
            while (_running)
            {
                try { _net?.PollEvents(); }
                catch (Exception e) { Plugin.Log.LogWarning($"[Net/UDP] Poll error: {e.Message}"); }
                Thread.Sleep(1);
            }
            StopInternal(); // loop exited (Stop requested) -> tear down here, off any callback stack
        }

        public void Poll() { /* handled on the dedicated poll thread */ }

        public void Send(int connId, MsgType type, byte[] data, DeliveryMode delivery)
        {
            NetPeer? peer;
            lock (_peerIds) { _peersById.TryGetValue(connId, out peer); }
            SendToPeer(peer, type, data, delivery);
        }

        public void Broadcast(MsgType type, byte[] data, DeliveryMode delivery)
        {
            NetPeer[] snapshot;
            lock (_peerIds)
            {
                snapshot = new NetPeer[_peersById.Count];
                _peersById.Values.CopyTo(snapshot, 0);
            }
            foreach (var p in snapshot) SendToPeer(p, type, data, delivery);
        }

        private void SendToPeer(NetPeer? peer, MsgType type, byte[] data, DeliveryMode delivery)
        {
            if (peer == null || !_running) return;

            byte[] payload = new byte[data.Length + 1];
            payload[0] = (byte)type;
            if (data.Length > 0) Array.Copy(data, 0, payload, 1, data.Length);

            DeliveryMethod method = delivery == DeliveryMode.ReliableOrdered
                ? DeliveryMethod.ReliableOrdered
                : DeliveryMethod.Unreliable;
            if (method == DeliveryMethod.Unreliable && payload.Length > UnreliableSafeLimit)
                method = DeliveryMethod.ReliableUnordered;

            try { peer.Send(payload, 0, method); }
            catch (Exception e) { Plugin.Log.LogWarning($"[Net/UDP] Send error ({type}): {e.Message}"); }
        }

        public void Disconnect(int connId)
        {
            NetPeer? peer;
            lock (_peerIds) { _peersById.TryGetValue(connId, out peer); }
            if (peer != null)
            {
                try { peer.Disconnect(); } catch (Exception e) { Plugin.Log.LogWarning($"[Net/UDP] Disconnect({connId}): {e.Message}"); }
            }
        }

        private volatile bool _stopped;

        public void Stop()
        {
            // Final reliable-frame drain: a just-enqueued reliable message (the
            // Leave goodbye, a last state frame) needs one poll-thread cycle
            // (~1ms) to reach the wire before _net.Stop() kills the peer.
            // Bounded 30ms, only when peers exist, never on the poll thread.
            bool hasPeers;
            lock (_peerIds) { hasPeers = _peerIds.Count > 0; }
            if (hasPeers && Thread.CurrentThread != _pollThread)
                Thread.Sleep(30);

            _running = false;   // ask the poll loop to exit
            _connected = false;

            // Disconnect/connect-fail events fire ON the poll thread and route back
            // here via NetManager. Never Join or tear down LiteNetLib from that thread.
            if (Thread.CurrentThread == _pollThread) return;

            try { _pollThread?.Join(300); } catch { }
            StopInternal();
        }

        private void StopInternal()
        {
            if (_stopped) return;
            _stopped = true;
            try { _net?.Stop(); } catch { }
            _net = null;
            _listener = null;
            lock (_peerIds) { _peerIds.Clear(); _peersById.Clear(); }
        }
    }
}
