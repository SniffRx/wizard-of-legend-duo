using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using WolMultiplayer.Bridge;

namespace WolMultiplayer.Network
{
    internal sealed class SteamTransport : ITransport
    {
        private TcpListener? _listener;
        private TcpClient? _client;
        private NetworkStream? _stream;
        private Process? _process;
        private Thread? _reader;
        private Thread? _writer;
        private volatile bool _running;
        private readonly object _gate = new object();
        private readonly Queue<BridgeFrame> _outgoing = new Queue<BridgeFrame>();
        private int _outgoingBytes;
        private bool _sdkReady;
        private readonly string? _executableOverride;
        private readonly string _extraArguments;
        private readonly int _startupTimeoutMs;
        internal SteamTransport(string? executableOverride = null, string extraArguments = "", int startupTimeoutMs = 20000)
        { _executableOverride = executableOverride; _extraArguments = extraArguments; _startupTimeoutMs = startupTimeoutMs; }
        private readonly Queue<BridgeFrame> _incoming = new Queue<BridgeFrame>();
        private int _queuedBytes;
        private string _token = "";
        private volatile string? _failure;
        private long _started;
        private readonly Stopwatch _startupClock = new Stopwatch();
        private volatile bool _authenticated;
        private bool _isHost;
        private readonly WorldEpoch _epoch = new WorldEpoch();
        public bool IsConnected { get; private set; }
        internal static string LobbyId = "";
        internal static string Status = "";
        public Action<int>? OnPeerConnected { get; set; }
        public Action<int, bool>? OnPeerDisconnected { get; set; }
        public Action? OnConnectFailed { get; set; }
        public Action<int, MsgType, byte[]>? OnMessage { get; set; }

        public void StartHost(int port, int maxRemotePeers) { _isHost = true; Start("host", "0"); }
        public void StartClient(string host, int port)
        {
            ulong lobby;
            if (!ulong.TryParse(host, out lobby) || lobby == 0) throw new ArgumentException("Enter a Steam lobby ID");
            Start("join", lobby.ToString());
        }

        private void Start(string mode, string lobby)
        {
            string directory = Path.Combine(BepInEx.Paths.GameRootPath, "WolDuo");
            if (_started != 0) throw new InvalidOperationException("Create a new transport for a new Steam session");
            string exe = _executableOverride ?? Path.Combine(directory, "WolSteamBridge.exe");
            if (!File.Exists(exe)) throw new FileNotFoundException("Steam bridge is missing. Install the complete mod package.", exe);
            LobbyId = ""; Status = "Starting Steam Relay...";
            _token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(4);
            int localPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _running = true;
            _started = DateTime.UtcNow.Ticks;
            _startupClock.Start();
            var start = new ProcessStartInfo(exe,
                "--port " + localPort + " --mode " + mode + " --lobby " + lobby + " --appid 445980 --owner " + Process.GetCurrentProcess().Id + " " + _extraArguments);
#if DEBUG
            if (Plugin.SteamLabPort.Value >= 20000) start.Arguments += " --lab-port " + Plugin.SteamLabPort.Value
                + " --lab-lag " + Plugin.SteamLabLag.Value + " --lab-loss " + Plugin.SteamLabLoss.Value;
#endif
            start.WorkingDirectory = directory;
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.WindowStyle = ProcessWindowStyle.Hidden;
            start.RedirectStandardOutput = true; start.RedirectStandardError = true;
            start.EnvironmentVariables["WOL_BRIDGE_TOKEN"] = _token;
            _process = Process.Start(start) ?? throw new InvalidOperationException("Steam bridge process did not start");
            Plugin.Log.LogInfo("[Steam] Bridge started pid=" + _process.Id + " UTC=" + DateTime.UtcNow.ToString("o"));
            _process.OutputDataReceived += (sender, e) => { if (!string.IsNullOrEmpty(e.Data)) Plugin.Log.LogInfo("[Steam SDK] " + e.Data); };
            _process.ErrorDataReceived += (sender, e) => { if (!string.IsNullOrEmpty(e.Data)) Plugin.Log.LogWarning("[Steam SDK] " + e.Data); };
            _process.BeginOutputReadLine(); _process.BeginErrorReadLine();
            _reader = new Thread(ReadLoop) { IsBackground = true, Name = "WoL Steam bridge" };
            _reader.Start();
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = "WoL Steam writer" };
            _writer.Start();
        }

        private void ReadLoop()
        {
            try
            {
                while (_running && !_authenticated)
                {
                    var candidate = _listener!.AcceptTcpClient();
                    Monitor.Enter(_gate);
                    try { if (!_running) { candidate.Close(); return; } _client = candidate; }
                    finally { Monitor.Exit(_gate); }
                    candidate.NoDelay = true;
                    candidate.SendTimeout = 1000;
                    candidate.ReceiveTimeout = 3000;
                    var stream = candidate.GetStream();
                    try
                    {
                        var hello = BridgeWire.Read(stream);
                        if (hello.Kind != BridgeKind.Authenticate || Encoding.UTF8.GetString(hello.Data) != _token)
                            throw new InvalidDataException("Unauthenticated local bridge");
                    }
                    catch { candidate.Close(); continue; }
                    Monitor.Enter(_gate);
                    try
                    {
                        if (!_running) { candidate.Close(); return; }
                        _stream = stream; _authenticated = true; Monitor.PulseAll(_gate);
                    }
                    finally { Monitor.Exit(_gate); }
                    Plugin.Log.LogInfo("[Steam] Bridge authenticated UTC=" + DateTime.UtcNow.ToString("o"));
                    candidate.ReceiveTimeout = 0;
                    _listener.Stop();
                }
                while (_running)
                {
                    var frame = BridgeWire.Read(_stream!);
                    Monitor.Enter(_gate);
                    try
                    {
                        if (_queuedBytes + frame.Data.Length + 1 > BridgeWire.MaxQueuedBytes)
                            throw new InvalidDataException("Steam bridge queue overflow");
                        _queuedBytes += frame.Data.Length + 1;
                        _incoming.Enqueue(frame);
                    }
                    finally { Monitor.Exit(_gate); }
                }
            }
            catch (Exception e) { if (_running) _failure = e.Message; }
        }

        public void Poll()
        {
            if (!_running) return;
            for (int count = 0; count < 256; count++)
            {
                BridgeFrame? frame;
                Monitor.Enter(_gate);
                try
                {
                    frame = _incoming.Count == 0 ? null : _incoming.Dequeue();
                    if (frame != null) _queuedBytes -= frame.Data.Length + 1;
                }
                finally { Monitor.Exit(_gate); }
                if (frame == null) break;
                switch (frame.Kind)
                {
                    case BridgeKind.Ready: _sdkReady = true; break;
                    case BridgeKind.Connected:
                        if (!IsConnected) { IsConnected = true; OnPeerConnected?.Invoke(1); }
                        break;
                    case BridgeKind.Game:
                        if (IsConnected && frame.Data.Length > 0)
                        {
                            try
                            {
                                byte type; byte[] data;
                                if (_epoch.Decode(_isHost, frame.Data, out type, out data))
                                    OnMessage?.Invoke(1, (MsgType)type, data);
                            }
                            catch (InvalidDataException e) { _failure = "Invalid world packet: " + e.Message; }
                        }
                        break;
                    case BridgeKind.Disconnected:
                        bool hadPeer = IsConnected; IsConnected = false;
                        Status = Encoding.UTF8.GetString(frame.Data);
                        if (!_isHost) _failure = Status;
                        if (hadPeer) OnPeerDisconnected?.Invoke(1, true);
                        else if (!_isHost) _failure = Status;
                        break;
                    case BridgeKind.Failed: _failure = Encoding.UTF8.GetString(frame.Data); break;
                    case BridgeKind.Lobby: LobbyId = Encoding.UTF8.GetString(frame.Data); break;
                    case BridgeKind.Status: Status = Encoding.UTF8.GetString(frame.Data); Plugin.Log.LogInfo("[Steam] " + Status); break;
                    case BridgeKind.JoinRequested: SteamInvites.Queue(Encoding.UTF8.GetString(frame.Data)); break;
                    case BridgeKind.Heartbeat: if (IsConnected) NetManager.TouchPeer(1); break;
                }
                if (!_running) return;
            }
            long elapsed = _startupClock.ElapsedMilliseconds;
            if (!_sdkReady && elapsed > _startupTimeoutMs)
                _failure = _authenticated ? "Steam API initialization timed out. Restart Steam and retry." : "Steam bridge startup timed out";
            if (_sdkReady && _isHost && LobbyId.Length == 0 && elapsed > 55000) _failure = "Steam lobby creation timed out";
            if (_sdkReady && !_isHost && !IsConnected && elapsed > 70000) _failure = "Steam Relay connection timed out";
            if (_failure != null)
            {
                Status = _failure;
                Plugin.Log.LogError("[Steam] " + _failure);
                bool connected = IsConnected;
                Stop();
                if (connected) OnPeerDisconnected?.Invoke(1, true);
                if (_isHost || !connected) OnConnectFailed?.Invoke();
            }
        }

        public void Send(int connId, MsgType type, byte[] data, DeliveryMode delivery)
        {
            if (!IsConnected || connId != 1) return;
            byte[] frame = _epoch.Encode(_isHost, (byte)type, data);
            Write(delivery == DeliveryMode.ReliableOrdered ? BridgeKind.Reliable : BridgeKind.Unreliable, frame);
        }
        public void Broadcast(MsgType type, byte[] data, DeliveryMode delivery) { Send(1, type, data, delivery); }
        public void Disconnect(int connId) { if (connId == 1) Write(BridgeKind.Close, new byte[0]); }
        internal void Invite() { Write(BridgeKind.Invite, new byte[0]); }
        private void Write(BridgeKind kind, byte[] data)
        {
            Monitor.Enter(_gate);
            try
            {
                if (!_running) return;
                if (_outgoingBytes + data.Length + 1 > BridgeWire.MaxQueuedBytes) { _failure = "Steam outgoing queue overflow"; return; }
                _outgoing.Enqueue(new BridgeFrame(kind, data)); _outgoingBytes += data.Length + 1;
                Monitor.PulseAll(_gate);
            }
            finally { Monitor.Exit(_gate); }
        }
        private void WriteLoop()
        {
            try
            {
                while (true)
                {
                    BridgeFrame frame; NetworkStream stream;
                    Monitor.Enter(_gate);
                    try
                    {
                        while (_running && (_stream == null || _outgoing.Count == 0)) Monitor.Wait(_gate);
                        if (!_running) return;
                        stream = _stream!; frame = _outgoing.Dequeue(); _outgoingBytes -= frame.Data.Length + 1;
                    }
                    finally { Monitor.Exit(_gate); }
                    BridgeWire.Write(stream, frame.Kind, frame.Data);
                }
            }
            catch (Exception e) { if (_running) _failure = e.Message; }
        }
        public void Stop()
        {
            LobbyId = ""; Status = _failure ?? "Steam session ended";
            TcpClient? client; TcpListener? listener; Process? process; Thread? reader, writer;
            Monitor.Enter(_gate);
            try
            {
                if (!_running) return;
                _running = false; IsConnected = false;
                client = _client; listener = _listener; process = _process; reader = _reader; writer = _writer;
                _client = null; _listener = null; _process = null; _reader = _writer = null; _stream = null;
                _incoming.Clear(); _outgoing.Clear(); _queuedBytes = _outgoingBytes = 0;
                Monitor.PulseAll(_gate);
            }
            finally { Monitor.Exit(_gate); }
            // Socket close and old Mono Process/async-output cleanup can block. Never
            // wait for them from Unity's UI, even if SteamAPI.Init is stuck in native code.
            ThreadPool.QueueUserWorkItem(_ => {
                try { client?.Client.Shutdown(SocketShutdown.Both); } catch { }
                try { client?.Close(); } catch { }
                try { listener?.Stop(); } catch { }
                if (process != null)
                {
                    try { if (!process.WaitForExit(1000)) { process.Kill(); process.WaitForExit(1000); } } catch { }
                    try { process.Dispose(); } catch { }
                }
                try { reader?.Join(500); writer?.Join(500); } catch { }
            });
        }
    }
}
