using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using WolMultiplayer.Bridge;

namespace WolMultiplayer.Devices
{
    internal sealed class RawKeyboards : IDisposable
    {
        internal struct KeyEvent { internal string Device; internal int Key; internal bool Down; }
        private readonly object _gate = new object();
        private readonly Queue<KeyEvent> _events = new Queue<KeyEvent>();
        private readonly TcpListener _listener;
        private TcpClient? _client;
        private Process? _process;
        private readonly Thread _reader;
        private volatile bool _running = true;
        internal volatile string? Error;
        private bool _reset;
        private readonly string _token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

        internal RawKeyboards()
        {
            string directory = Path.Combine(BepInEx.Paths.GameRootPath, "WolDuo");
            string exe = Path.Combine(directory, "WolSteamBridge.exe");
            if (!File.Exists(exe)) throw new FileNotFoundException("Install WolSteam from the complete mod package", exe);
            _listener = new TcpListener(IPAddress.Loopback, 0); _listener.Start(4);
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            var start = new ProcessStartInfo(exe, "--input --port " + port + " --owner " + Process.GetCurrentProcess().Id);
            start.UseShellExecute = false; start.CreateNoWindow = true; start.WindowStyle = ProcessWindowStyle.Hidden;
            start.WorkingDirectory = directory; start.EnvironmentVariables["WOL_BRIDGE_TOKEN"] = _token;
            _process = Process.Start(start);
            _reader = new Thread(ReadLoop) { IsBackground = true, Name = "WoL Input bridge" }; _reader.Start();
        }

        private void ReadLoop()
        {
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (_running && _client == null)
                {
                    if (DateTime.UtcNow > deadline || (_process != null && _process.HasExited))
                        throw new IOException("Keyboard helper did not start");
                    if (!_listener.Pending()) { Thread.Sleep(50); continue; }
                    var candidate = _listener.AcceptTcpClient(); candidate.ReceiveTimeout = 3000;
                    try
                    {
                        var hello = BridgeWire.Read(candidate.GetStream());
                        if (hello.Kind != BridgeKind.Authenticate || Encoding.UTF8.GetString(hello.Data) != _token)
                            throw new InvalidDataException("Invalid input helper token");
                        candidate.ReceiveTimeout = 0; _client = candidate;
                    }
                    catch { candidate.Close(); }
                }
                _listener.Stop();
                while (_running)
                {
                    var frame = BridgeWire.Read(_client!.GetStream());
                    var e = new KeyEvent { Device = "", Key = 0 };
                    if (frame.Kind == BridgeKind.KeyboardEvent)
                    {
                        using (var buffer = new MemoryStream(frame.Data))
                        using (var reader = new BinaryReader(buffer, Encoding.UTF8))
                        {
                            e.Device = reader.ReadString(); e.Key = reader.ReadInt32(); e.Down = reader.ReadBoolean();
                            if (e.Device.Length > 4096 || e.Key < 0 || e.Key > 255 || buffer.Position != buffer.Length)
                                throw new InvalidDataException("Invalid raw keyboard event");
                        }
                    }
                    else if (frame.Kind != BridgeKind.FocusLost) throw new InvalidDataException("Unknown input helper event");
                    Monitor.Enter(_gate);
                    try
                    {
                        if (frame.Kind == BridgeKind.FocusLost) { _events.Clear(); _reset = true; }
                        else if (_events.Count < 4096) _events.Enqueue(e);
                        else throw new InvalidDataException("Raw keyboard queue overflow");
                    }
                    finally { Monitor.Exit(_gate); }
                }
            }
            catch (Exception e) { if (_running) Error = e.Message; }
        }
        internal KeyEvent[] Drain(out bool reset)
        {
            Monitor.Enter(_gate);
            try { var result = _events.ToArray(); _events.Clear(); reset = _reset || Error != null; _reset = false; return result; }
            finally { Monitor.Exit(_gate); }
        }
#if DEBUG
        internal void DebugEvent(KeyEvent e)
        {
            Monitor.Enter(_gate);
            try { _events.Enqueue(e); }
            finally { Monitor.Exit(_gate); }
        }
#endif
        public void Dispose()
        {
            _running = false; _client?.Close(); _listener.Stop(); _reader.Join(1000);
            if (_process != null)
            {
                try { if (!_process.WaitForExit(1500)) _process.Kill(); } catch { }
                _process.Dispose(); _process = null;
            }
        }
    }
}
