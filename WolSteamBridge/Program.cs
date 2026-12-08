using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Steamworks;
using WolMultiplayer.Bridge;

namespace WolSteamBridge;

internal sealed class Program : IDisposable
{
    private const string Compatibility = "wol-duo-1.3.6-p15";
    private readonly object _emitGate = new();
    private volatile bool _sdkInitialized, _disposed;
    private int _initDeadlineMs = 20000;
    private readonly TcpClient _ipc = new();
    private readonly ConcurrentQueue<BridgeFrame> _commands = new();
    private readonly Queue<byte[]> _reliable = new();
    private int _commandBytes, _reliableBytes;
    private volatile bool _running = true;
    private NetworkStream _stream = null!;
    private bool _steamReady, _host, _connected;
    private CSteamID _lobby, _expectedHost;
    private HSteamListenSocket _listen;
    private HSteamNetConnection _connection;
    private RelayPackets _fragments = new();
    private readonly List<IDisposable> _callbacks = new();
    private readonly IntPtr[] _messages = new IntPtr[32];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastDetails, _connectStarted;
    private long _lastHeartbeat;
    private bool _waitingForLobby = true;
#if DEBUG
    private bool _lab;
#endif

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 5 && args[0] == "--input" && args[1] == "--port" && args[3] == "--owner")
            {
                InputHost.Run(int.Parse(args[2]), int.Parse(args[4]));
                return 0;
            }
            using var bridge = new Program();
            bridge.Run(args);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    private void Run(string[] args)
    {
        string Arg(string key)
        {
            int index = Array.IndexOf(args, key);
            if (index < 0 || index + 1 == args.Length) throw new ArgumentException("Missing " + key);
            return args[index + 1];
        }
        int port = int.Parse(Arg("--port"));
        uint app = uint.Parse(Arg("--appid"));
        if (app != 445980) throw new ArgumentException("This bridge is for Wizard of Legend (445980)");
        string token = Environment.GetEnvironmentVariable("WOL_BRIDGE_TOKEN") ?? "";
        if (token.Length != 64) throw new ArgumentException("Missing local bridge token");
        _host = Arg("--mode") == "host";
        ulong lobby = ulong.Parse(Arg("--lobby"));
        _ipc.Connect(IPAddress.Loopback, port);
        _ipc.NoDelay = true;
        _ipc.SendTimeout = 5000;
        _stream = _ipc.GetStream();
        Emit(BridgeKind.Authenticate, Encoding.UTF8.GetBytes(token));
        _ = Task.Run(ReadCommands);
        int ownerArg = Array.IndexOf(args, "--owner");
        int owner = ownerArg >= 0 ? int.Parse(args[ownerArg + 1]) : 0;
#if DEBUG
        int timeoutArg = Array.IndexOf(args, "--test-init-timeout");
        if (timeoutArg >= 0) _initDeadlineMs = Math.Clamp(int.Parse(args[timeoutArg + 1]), 100, 20000);
#endif
        var supervisor = new Thread(() => Supervise(owner)) { IsBackground = true, Name = "Steam bridge supervisor" };
        supervisor.Start();
        try
        {
            // This SDK lives only in this process, never in the old Unity Mono process.
            Environment.SetEnvironmentVariable("SteamAppId", app.ToString());
            Environment.SetEnvironmentVariable("SteamGameId", app.ToString());
            Text(BridgeKind.Status, "Initializing Steam API...");
#if DEBUG
            if (args.Contains("--test-stall-init")) Thread.Sleep(Timeout.Infinite);
#endif
            var init = SteamAPI.InitEx(out string initError);
            if (init != ESteamAPIInitResult.k_ESteamAPIInitResult_OK)
                throw new InvalidOperationException("Steam initialization failed: " + init + ": " + initError);
            _steamReady = true;
            if (SteamUtils.GetAppID().m_AppId != app) throw new InvalidOperationException("Unexpected Steam AppID");
            if (!Packsize.Test() || !DllCheck.Test()) throw new InvalidOperationException("Incompatible Steam SDK binaries");
            Configure(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_P2P_Transport_ICE_Enable, 0);
            Configure(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendBufferSize, 8 * 1024 * 1024);
            SteamNetworkingUtils.InitRelayNetworkAccess();
            _callbacks.Add(Callback<SteamNetConnectionStatusChangedCallback_t>.Create(ConnectionChanged));
            _callbacks.Add(Callback<LobbyChatUpdate_t>.Create(LobbyChanged));
            _callbacks.Add(Callback<GameLobbyJoinRequested_t>.Create(JoinRequested));
            _callbacks.Add(Callback<GameRichPresenceJoinRequested_t>.Create(t =>
            {
                string[] words = t.m_rgchConnect.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 2 && words[0] == "+connect_lobby" && ulong.TryParse(words[1], out ulong id))
                    JoinRequested(new GameLobbyJoinRequested_t { m_steamIDLobby = new CSteamID(id), m_steamIDFriend = t.m_steamIDFriend });
            }));
            Text(BridgeKind.Status, "Steam ready; relay-only routing (ICE disabled)");
            Emit(BridgeKind.Ready, Array.Empty<byte>());
            _sdkInitialized = true;
            _connectStarted = _clock.ElapsedMilliseconds;
#if DEBUG
            int labArg = Array.IndexOf(args, "--lab-port");
            if (labArg >= 0)
            {
                ushort labPort = ushort.Parse(args[labArg + 1]);
                if (labPort < 20000) throw new ArgumentException("Use an unprivileged lab port >=20000");
                _lab = true; _waitingForLobby = false;
                int lag = int.Parse(Arg("--lab-lag")), loss = int.Parse(Arg("--lab-loss"));
                if (lag < 0 || lag > 2500 || loss < 0 || loss > 50) throw new ArgumentException("Invalid lab network impairment");
                Configure(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_FakePacketLag_Send, lag);
                IntPtr value = Marshal.AllocHGlobal(4);
                try
                {
                    Marshal.WriteInt32(value, BitConverter.SingleToInt32Bits(loss));
                    if (!SteamNetworkingUtils.SetConfigValue(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_FakePacketLoss_Send,
                        ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, IntPtr.Zero,
                        ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Float, value)) throw new InvalidOperationException("Cannot configure lab packet loss");
                }
                finally { Marshal.FreeHGlobal(value); }
                var address = new SteamNetworkingIPAddr(); address.SetIPv4(0x7f000001, labPort);
                if (_host) _listen = SteamNetworkingSockets.CreateListenSocketIP(ref address, 0, null);
                else _connection = SteamNetworkingSockets.ConnectByIPAddress(ref address, 0, null);
                Text(BridgeKind.Status, "LAB: native loopback, " + lag + "ms send lag, " + loss + "% send loss; not relay");
            }
            else
#endif
            if (_host)
            {
                _listen = SteamNetworkingSockets.CreateListenSocketP2P(27, 0, null);
                if (_listen == HSteamListenSocket.Invalid) throw new InvalidOperationException("Steam P2P listen failed for AppID 445980");
                var created = CallResult<LobbyCreated_t>.Create((t, failed) =>
                {
                    if (failed || t.m_eResult != EResult.k_EResultOK) { Fail("Steam lobby creation failed: " + t.m_eResult); return; }
                    _lobby = new CSteamID(t.m_ulSteamIDLobby);
                    SteamMatchmaking.SetLobbyData(_lobby, "wol_duo", Compatibility);
                    SteamMatchmaking.SetLobbyData(_lobby, "name", "Wizard of Legend - Duo");
                    SteamFriends.SetRichPresence("connect", "+connect_lobby " + _lobby.m_SteamID);
                    _waitingForLobby = false;
                    Text(BridgeKind.Lobby, _lobby.m_SteamID.ToString());
                    Text(BridgeKind.Status, "Lobby ready; waiting for your friend");
                });
                _callbacks.Add(created);
                created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 2));
            }
            else JoinLobby(new CSteamID(lobby));
            while (_running)
            {
                SteamAPI.RunCallbacks();
                DrainCommands();
                FlushReliable();
                Receive();
                if (_connected && _clock.ElapsedMilliseconds - _lastHeartbeat >= 1000)
                {
                    _lastHeartbeat = _clock.ElapsedMilliseconds;
                    SendPacket(new byte[] { 255, 0 }, Constants.k_nSteamNetworkingSend_UnreliableNoNagle);
                }
                if (_waitingForLobby && _clock.ElapsedMilliseconds - _connectStarted > 30000)
                    Fail("Steam lobby request timed out");
                if (!_host && !_connected && _clock.ElapsedMilliseconds - _connectStarted > 60000)
                    Fail("Steam Relay connection timed out");
                if (_connected && _clock.ElapsedMilliseconds - _lastDetails > 10000)
                {
                    _lastDetails = _clock.ElapsedMilliseconds;
                    if (SteamNetworkingSockets.GetConnectionInfo(_connection, out var info))
                    {
                        if (!AllowedRoute(info)) { ClosePeer("Steam did not provide an authenticated encrypted relay route"); continue; }
                        Text(BridgeKind.Status,
#if DEBUG
                            _lab ? "LAB: Steam native loopback connected (not relay)" :
#endif
                            "Steam Relay connected");
                        Console.WriteLine("Remote relay POP=" + info.m_idPOPRemote.m_SteamNetworkingPOPID);
                        if (SteamNetworkingSockets.GetDetailedConnectionStatus(_connection, out string details, 8192) == 0)
                            foreach (string line in details.Split('\n').Where(s => s.Contains("relay", StringComparison.OrdinalIgnoreCase) || s.Contains("Ping:")).Take(8))
                                Console.WriteLine(line.Trim());
                    }
                }
                Thread.Sleep(4);
            }
        }
        catch (Exception e) { Fail(e.Message); }
    }

    private static void Configure(ESteamNetworkingConfigValue key, int value)
    {
        IntPtr ptr = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(ptr, value);
            if (!SteamNetworkingUtils.SetConfigValue(key, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global,
                IntPtr.Zero, ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32, ptr))
                throw new InvalidOperationException("Steam configuration unavailable: " + key);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    private void JoinLobby(CSteamID lobby)
    {
        if (!lobby.IsLobby()) throw new ArgumentException("Invalid Steam lobby ID");
        var entered = CallResult<LobbyEnter_t>.Create((t, failed) =>
        {
            if (failed || t.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            { Fail("Unable to enter Steam lobby: " + t.m_EChatRoomEnterResponse); return; }
            _lobby = new CSteamID(t.m_ulSteamIDLobby);
            if (SteamMatchmaking.GetLobbyData(_lobby, "wol_duo") != Compatibility)
            { Fail("This lobby uses a different game or mod version"); return; }
            _expectedHost = SteamMatchmaking.GetLobbyOwner(_lobby);
            if (_expectedHost == SteamUser.GetSteamID()) { Fail("Use two Steam accounts on separate PCs for real Steam Relay play"); return; }
            _waitingForLobby = false;
            Text(BridgeKind.Lobby, _lobby.m_SteamID.ToString());
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID(_expectedHost);
            _connection = SteamNetworkingSockets.ConnectP2P(ref identity, 27, 0, null);
            if (_connection == HSteamNetConnection.Invalid) Fail("Steam Relay dial failed");
        });
        _callbacks.Add(entered);
        entered.Set(SteamMatchmaking.JoinLobby(lobby));
    }

    private bool Member(CSteamID user)
    {
        if (_lobby == CSteamID.Nil) return false;
        int count = SteamMatchmaking.GetNumLobbyMembers(_lobby);
        for (int i = 0; i < count; i++) if (SteamMatchmaking.GetLobbyMemberByIndex(_lobby, i) == user) return true;
        return false;
    }

    private void ConnectionChanged(SteamNetConnectionStatusChangedCallback_t t)
    {
        var state = t.m_info.m_eState;
        if (_host && state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting)
        {
            CSteamID user = t.m_info.m_identityRemote.GetSteamID();
            bool authorized = Member(user) && user != SteamUser.GetSteamID();
#if DEBUG
            if (_lab) authorized = t.m_info.m_addrRemote.IsLocalHost();
#endif
            if (_connection != HSteamNetConnection.Invalid || !authorized
                || t.m_info.m_hListenSocket != _listen)
            { SteamNetworkingSockets.CloseConnection(t.m_hConn, 1000, "Not an available duo lobby member", false); return; }
            _connection = t.m_hConn;
            if (SteamNetworkingSockets.AcceptConnection(_connection) != EResult.k_EResultOK)
            { ClosePeer("Steam accept failed"); return; }
        }
        if (t.m_hConn != _connection) return;
        if (state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected)
        {
            var user = t.m_info.m_identityRemote.GetSteamID();
            bool authorized = Member(user) && (_host || user == _expectedHost);
#if DEBUG
            if (_lab) authorized = t.m_info.m_addrRemote.IsLocalHost();
#endif
            if (!authorized) { ClosePeer("Unexpected Steam identity"); return; }
            if (!AllowedRoute(t.m_info)) { ClosePeer("Steam did not provide an authenticated encrypted relay route"); return; }
            _connected = true;
            Emit(BridgeKind.Connected, Array.Empty<byte>());
            Text(BridgeKind.Status,
#if DEBUG
                _lab ? "LAB: Steam native loopback connected (not relay)" :
#endif
                "Steam Relay connected (direct ICE disabled)");
        }
        else if (state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer
            || state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally)
            ClosePeer("Steam connection closed: " + t.m_info.m_szEndDebug);
    }

    private void LobbyChanged(LobbyChatUpdate_t t)
    {
        if (t.m_ulSteamIDLobby != _lobby.m_SteamID) return;
        if (!_host && (!Member(_expectedHost) || SteamMatchmaking.GetLobbyOwner(_lobby) != _expectedHost))
            Fail("The host left the session");
        else if (_host && _connected && SteamNetworkingSockets.GetConnectionInfo(_connection, out var info)
            && !Member(info.m_identityRemote.GetSteamID())) ClosePeer("Your friend left the lobby");
    }

    private bool AllowedRoute(SteamNetConnectionInfo_t info)
    {
#if DEBUG
        if (_lab) return info.m_addrRemote.IsLocalHost();
#endif
        return (info.m_nFlags & Constants.k_nSteamNetworkConnectionInfoFlags_Relayed) != 0
            && (info.m_nFlags & (Constants.k_nSteamNetworkConnectionInfoFlags_Unauthenticated
                | Constants.k_nSteamNetworkConnectionInfoFlags_Unencrypted | Constants.k_nSteamNetworkConnectionInfoFlags_LoopbackBuffers)) == 0;
    }

    private void JoinRequested(GameLobbyJoinRequested_t t)
    {
        if (!_host && !_connected && t.m_steamIDLobby == _lobby) return;
        Text(BridgeKind.JoinRequested, t.m_steamIDLobby.m_SteamID.ToString());
        Text(BridgeKind.Status, "Invite received. Join lobby " + t.m_steamIDLobby.m_SteamID + " from the mod menu.");
    }

    private void ReadCommands()
    {
        try
        {
            while (_running)
            {
                var command = BridgeWire.Read(_stream);
                if (Interlocked.Add(ref _commandBytes, command.Data.Length + 1) > BridgeWire.MaxQueuedBytes)
                    throw new InvalidDataException("Bridge command queue overflow");
                _commands.Enqueue(command);
            }
        }
        catch { _running = false; }
    }

    private void DrainCommands()
    {
        for (int count = 0; count < 256 && _commands.TryDequeue(out var command); count++)
        {
            Interlocked.Add(ref _commandBytes, -command.Data.Length - 1);
            if (command.Kind == BridgeKind.Close) { FlushReliable(); ClosePeer("Disconnected locally", true); continue; }
            if (command.Kind == BridgeKind.Invite)
            {
                if (_host && _lobby != CSteamID.Nil) SteamFriends.ActivateGameOverlayInviteDialog(_lobby);
                continue;
            }
            if (command.Kind != BridgeKind.Reliable && command.Kind != BridgeKind.Unreliable)
                throw new InvalidDataException("Unknown bridge command");
            if (!_connected) continue;
            if (command.Kind == BridgeKind.Unreliable && command.Data.Length <= 1200)
            {
                byte[] packet = RelayPackets.Encode(command.Data).First();
                SendPacket(packet, Constants.k_nSteamNetworkingSend_UnreliableNoNagle);
            }
            else foreach (byte[] packet in RelayPackets.Encode(command.Data))
            {
                if (_reliableBytes + packet.Length > BridgeWire.MaxQueuedBytes) throw new InvalidDataException("Relay send queue overflow");
                _reliable.Enqueue(packet); _reliableBytes += packet.Length;
            }
        }
    }

    private EResult SendPacket(byte[] packet, int flags)
    {
        var pin = GCHandle.Alloc(packet, GCHandleType.Pinned);
        try { return SteamNetworkingSockets.SendMessageToConnection(_connection, pin.AddrOfPinnedObject(), (uint)packet.Length, flags, out _); }
        finally { pin.Free(); }
    }

    private void FlushReliable()
    {
        for (int i = 0; i < 32 && _connected && _reliable.Count > 0; i++)
        {
            var packet = _reliable.Peek();
            var result = SendPacket(packet, Constants.k_nSteamNetworkingSend_ReliableNoNagle);
            if (result == EResult.k_EResultLimitExceeded) break;
            if (result != EResult.k_EResultOK) { ClosePeer("Relay send failed: " + result); break; }
            _reliable.Dequeue(); _reliableBytes -= packet.Length;
        }
    }

    private void Receive()
    {
        if (!_connected) return;
        int count = SteamNetworkingSockets.ReceiveMessagesOnConnection(_connection, _messages, _messages.Length);
        if (count < 0) { ClosePeer("Relay receive failed"); return; }
        for (int i = 0; i < count; i++)
        {
            try
            {
                var message = Marshal.PtrToStructure<SteamNetworkingMessage_t>(_messages[i]);
                if (message.m_cbSize < 2 || message.m_cbSize > RelayPackets.ChunkSize + 5)
                    throw new InvalidDataException("Invalid Steam relay packet length");
                byte[] data = new byte[message.m_cbSize];
                Marshal.Copy(message.m_pData, data, 0, data.Length);
                if (data.Length == 2 && data[0] == 255 && data[1] == 0)
                { Emit(BridgeKind.Heartbeat, Array.Empty<byte>()); continue; }
                byte[]? complete = _fragments.Receive(data);
                if (complete != null) Emit(BridgeKind.Game, complete);
            }
            catch (Exception e) { ClosePeer("Invalid relay data: " + e.Message); }
            finally { SteamNetworkingMessage_t.Release(_messages[i]); }
        }
    }

    private void ClosePeer(string reason, bool linger = false)
    {
        if (_connection != HSteamNetConnection.Invalid)
            SteamNetworkingSockets.CloseConnection(_connection, 1000, reason, linger);
        _connection = HSteamNetConnection.Invalid;
        _connected = false; _reliable.Clear(); _reliableBytes = 0; _fragments = new RelayPackets();
        Text(BridgeKind.Disconnected, reason);
        if (!_host) _running = false;
    }
    private void Fail(string message) { Text(BridgeKind.Failed, message); _running = false; }
    private void Text(BridgeKind kind, string message) { Emit(kind, Encoding.UTF8.GetBytes(message)); }
    private void Emit(BridgeKind kind, byte[] data) { lock (_emitGate) BridgeWire.Write(_stream, kind, data); }
    private void Supervise(int owner)
    {
        Process? parent;
        try { parent = owner > 0 ? Process.GetProcessById(owner) : null; }
        catch (ArgumentException) { Environment.Exit(0); return; }
        using var parentHandle = parent;
        long stopping = -1;
        while (!_disposed)
        {
            bool parentGone;
            try { parentGone = parent != null && parent.HasExited; } catch { parentGone = true; }
            if (parentGone || !_running)
            {
                if (stopping < 0) stopping = _clock.ElapsedMilliseconds;
                if (_clock.ElapsedMilliseconds - stopping > 2000) Environment.Exit(0);
            }
            else if (!_sdkInitialized && _clock.ElapsedMilliseconds > _initDeadlineMs)
            {
                _ = Task.Run(() => { try { Fail("Steam API initialization timed out. Restart Steam and retry."); } catch { } });
                Thread.Sleep(100);
                Environment.Exit(2); // Native init cannot be cancelled; terminate only this helper.
            }
            Thread.Sleep(100);
        }
    }

    public void Dispose()
    {
        _running = false;
        if (_steamReady)
        {
            if (_connection != HSteamNetConnection.Invalid) SteamNetworkingSockets.CloseConnection(_connection, 1000, "Session ended", false);
            if (_listen != HSteamListenSocket.Invalid) SteamNetworkingSockets.CloseListenSocket(_listen);
            if (_lobby != CSteamID.Nil) SteamMatchmaking.LeaveLobby(_lobby);
            SteamFriends.ClearRichPresence();
            foreach (var callback in _callbacks) callback.Dispose();
            SteamAPI.Shutdown();
        }
        _ipc.Dispose();
        _disposed = true;
    }
}
