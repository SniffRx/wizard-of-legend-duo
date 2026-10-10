using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace WolMultiplayer.Network
{
    // Multi-peer TCP transport: framed [1-byte MsgType][4-byte len][payload], one
    // accept loop + one read thread and send lock PER CLIENT. DeliveryMode ignored
    // (a TCP stream is always reliable+ordered). connIds are incrementing ints.
    internal sealed class TcpTransport : ITransport
    {
        private sealed class TcpPeer
        {
            public readonly int ConnId;
            public TcpClient Client;
            public readonly object SendLock = new object();
            public volatile bool Connected;

            public TcpPeer(int connId, TcpClient client)
            { ConnId = connId; Client = client; }
        }

        private const int MaxFrameBytes = 16 * 1024 * 1024;

        private TcpListener? _listener;
        private TcpPeer? _clientPeer;              // client-side single connection
        private readonly List<TcpPeer> _peers = new List<TcpPeer>(); // host-side
        private int _nextConnId;
        private Thread? _acceptThread;
        private volatile bool _running;

        public bool IsConnected
        {
            get
            {
                lock (_peers) { if (_peers.Count > 0) return true; }
                return _clientPeer != null && _clientPeer.Connected;
            }
        }

        public Action<int>? OnPeerConnected { get; set; }
        public Action<int, bool>? OnPeerDisconnected { get; set; }
        public Action? OnConnectFailed { get; set; }
        public Action<int, MsgType, byte[]>? OnMessage { get; set; }

        public void StartHost(int port, int maxRemotePeers)
        {
            // Capacity is enforced by NetManager's slot allocator at Hello time,
            // not here — maxRemotePeers is accepted for ITransport symmetry.

            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Start();
            _running = true;
            Plugin.Log.LogInfo($"[Net/TCP] Hosting on port {port}, capacity {maxRemotePeers} peers...");
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "WolNet-TCP-Accept" };
            _acceptThread.Start();
        }

        public void StartClient(string host, int port)
        {
            _running = true;
            _thread = new Thread(() => ClientLoop(host, port)) { IsBackground = true, Name = "WolNet-Client" };
            _thread.Start();
        }

        private Thread? _thread;

        public void Poll() { /* blocking read threads — nothing to pump */ }

        // ------- Host: accept every dialer; the Hello handshake enforces -------
        // capacity (NetManager Hello handler → Reject reason=full → close).
        // F4 repair R4: the old accept-time socket close PRECEDED any Hello, so
        // an over-capacity client saw connect-then-unexpected-drop instead of
        // the uniform app-level reject UDP already delivers. Rejected peers are
        // pruned by Disconnect(connId) → RemovePeer, so the peer list stays honest.
        private void AcceptLoop()
        {
            try
            {
                while (_running)
                {
                    TcpClient client;
                    try { client = _listener!.AcceptTcpClient(); }
                    catch (Exception) { break; } // listener stopped
                    if (!_running) { try { client.Close(); } catch { } break; }
                    client.NoDelay = true;
                    var peer = new TcpPeer(_nextConnId++, client);
                    lock (_peers) { _peers.Add(peer); }
                    Plugin.Log.LogInfo($"[Net/TCP] Peer connId={peer.ConnId} connected. Starting read...");
                    peer.Connected = true;
                    var t = new Thread(() => ReadLoop(peer)) { IsBackground = true, Name = "WolNet-TCP-Read" + peer.ConnId };
                    t.Start();
                    OnPeerConnected?.Invoke(peer.ConnId);
                }
            }
            finally
            {
                Plugin.Log.LogInfo("[Net/TCP] Accept loop exited.");
            }
        }
        // ------- Client thread -------
        private void ClientLoop(string host, int port)
        {
            Plugin.Log.LogInfo($"[Net/TCP] Connecting to {host}:{port}...");
            try
            {
                var client = new TcpClient();
                client.Connect(host, port);
                client.NoDelay = true;
                _clientPeer = new TcpPeer(0, client) { Connected = true };
                Plugin.Log.LogInfo("[Net/TCP] Connected to host! Starting read...");
                OnPeerConnected?.Invoke(0);
                ReadLoop(_clientPeer);
            }
            catch (Exception e)
            {
                if (_running)
                {
                    Plugin.Log.LogError($"[Net/TCP] ClientLoop error: {e.Message}");
                    OnConnectFailed?.Invoke();
                }
            }
        }

        // ------- Read loop (one per connection) -------
        private void ReadLoop(TcpPeer peer)
        {
            byte[] typeBuf = new byte[1];
            byte[] lenBuf = new byte[4];
            Socket sock = peer.Client.Client;
            try
            {
                while (peer.Connected && _running)
                {
                    ReceiveExact(sock, typeBuf, 1);
                    var msgType = (MsgType)typeBuf[0];
                    ReceiveExact(sock, lenBuf, 4);
                    int length = BitConverter.ToInt32(lenBuf, 0);
                    if (length < 0 || length > MaxFrameBytes)
                        throw new Exception($"Protocol violation: frame length {length} for msg 0x{(byte)msgType:X2}");
                    byte[] data = new byte[length];
                    if (length > 0) ReceiveExact(sock, data, length);

                    OnMessage?.Invoke(peer.ConnId, msgType, data);
                }
            }
            catch (Exception e)
            {
                if (peer.Connected && _running)
                {
                    Plugin.Log.LogWarning($"[Net/TCP] Read error (connId={peer.ConnId}): {e.Message}");
                    RemovePeer(peer, unexpected: true);
                }
            }
            Plugin.Log.LogInfo($"[Net/TCP] Read loop exited (connId={peer.ConnId}).");
        }

        private void RemovePeer(TcpPeer peer, bool unexpected)
        {
            peer.Connected = false;
            bool removed = false;
            lock (_peers) { removed = _peers.Remove(peer); }
            if (_clientPeer == peer) { /* keep handle; IsConnected reflects flag */ }
            try { peer.Client.Client?.Shutdown(SocketShutdown.Both); } catch { }
            try { peer.Client.Close(); } catch { }
            if (removed || _clientPeer == peer)
                OnPeerDisconnected?.Invoke(peer.ConnId, unexpected);
        }

        public void Send(int connId, MsgType type, byte[] data, DeliveryMode delivery)
        {
            TcpPeer? peer = FindPeer(connId);
            if (peer == null || !peer.Connected) return;

            bool drop = false;
            Monitor.Enter(peer.SendLock);
            try
            {
                SendExact(peer, new byte[] { (byte)type });
                SendExact(peer, BitConverter.GetBytes(data.Length));
                SendExact(peer, data);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"[Net/TCP] Send error (connId={connId}): {e.Message}");
                drop = true;
            }
            finally { Monitor.Exit(peer.SendLock); }

            if (drop && peer.Connected) RemovePeer(peer, unexpected: true);
        }

        public void Broadcast(MsgType type, byte[] data, DeliveryMode delivery)
        {
            // F4-REPAIR (A3 ROOT FIX): _peers is the HOST-side list. A client
            // registers only _clientPeer (ClientLoop), so broadcasting over
            // _peers alone silently dropped EVERY client->host message — Hello,
            // Pong, input — since the multi-peer rewrite: the host never saw a
            // handshake (ghost "slot -1" peers), RTT never resolved, and the
            // liveness watchdog exempted never-spoken peers forever.
            TcpPeer? cli = _clientPeer;
            if (cli != null) { Send(cli.ConnId, type, data, delivery); return; }

            TcpPeer[] snapshot;
            lock (_peers) { snapshot = _peers.ToArray(); }
            foreach (var p in snapshot) Send(p.ConnId, type, data, delivery);
        }

        public void Disconnect(int connId)
        {
            TcpPeer? peer = FindPeer(connId);
            if (peer != null) RemovePeer(peer, unexpected: false);
        }

        private TcpPeer? FindPeer(int connId)
        {
            if (_clientPeer != null && _clientPeer.ConnId == connId) return _clientPeer;
            lock (_peers)
            {
                foreach (var p in _peers) if (p.ConnId == connId) return p;
            }
            return null;
        }

        public void Stop()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
            TcpPeer[] all;
            lock (_peers) { all = _peers.ToArray(); _peers.Clear(); }
            var list = new List<TcpPeer>(all);
            if (_clientPeer != null) list.Add(_clientPeer);
            foreach (var p in list)
            {
                p.Connected = false;
                try { p.Client?.Client?.Shutdown(SocketShutdown.Both); } catch { }
                try { p.Client?.Close(); } catch { }
            }
            _clientPeer = null;
            _listener = null;
        }

        private static void ReceiveExact(Socket sock, byte[] buf, int count)
        {
            int received = 0;
            while (received < count)
            {
                int n = sock.Receive(buf, received, count - received, SocketFlags.None);
                if (n == 0) throw new Exception("Connection closed by remote.");
                received += n;
            }
        }

        private static void SendExact(TcpPeer peer, byte[] buf)
        {
            var sock = peer.Client!.Client;
            int sent = 0;
            while (sent < buf.Length)
                sent += sock.Send(buf, sent, buf.Length - sent, SocketFlags.None);
        }
    }
}
