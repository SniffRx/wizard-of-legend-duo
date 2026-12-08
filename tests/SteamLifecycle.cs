using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using WolMultiplayer.Bridge;
using WolMultiplayer.Network;

internal static class SteamLifecycle
{
    internal static bool Fixture(string[] args)
    {
        int fixture = Array.IndexOf(args, "--fixture-mode");
        if (fixture < 0) return false;
        string mode = args[fixture + 1];
        int port = int.Parse(args[Array.IndexOf(args, "--port") + 1]);
        using var client = new TcpClient(); client.Connect(IPAddress.Loopback, port);
        var stream = client.GetStream();
        BridgeWire.Write(stream, BridgeKind.Authenticate, Encoding.UTF8.GetBytes(Environment.GetEnvironmentVariable("WOL_BRIDGE_TOKEN")!));
        if (mode == "blocked") { Thread.Sleep(Timeout.Infinite); return true; }
        if (mode == "lobby" || mode == "no-read")
        {
            BridgeWire.Write(stream, BridgeKind.Ready, Array.Empty<byte>());
            BridgeWire.Write(stream, BridgeKind.Lobby, Encoding.UTF8.GetBytes("123456789"));
        }
        if (mode == "no-read")
        {
            BridgeWire.Write(stream, BridgeKind.Connected, Array.Empty<byte>());
            Thread.Sleep(Timeout.Infinite); return true;
        }
        try { while (true) BridgeWire.Read(stream); } catch (IOException) { return true; }
    }
    private static void Until(Func<bool> done, Action tick, int ms = 5000)
    {
        var timer = Stopwatch.StartNew();
        while (!done()) { if (timer.ElapsedMilliseconds > ms) throw new Exception("Lifecycle timeout"); tick(); Thread.Sleep(5); }
    }
    internal static void Check(string mode)
    {
        string root = Path.Combine(Path.GetTempPath(), "wol-transport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "WolDuo"));
        BepInEx.Paths.GameRootPath = root;
        var transport = new SteamTransport(Environment.ProcessPath!, "--fixture-mode " + mode, 400);
        bool failed = false;
        transport.OnConnectFailed = () => failed = true;
        try
        {
            transport.StartHost(7890, 1);
            int pid = WolMultiplayer.Plugin.Log.BridgePid;
            if (mode == "auth")
            {
                Until(() => failed, transport.Poll);
                if (!SteamTransport.Status.Contains("initialization timed out")) throw new Exception("Authenticated startup was not bounded");
            }
            else if (mode == "lobby")
            {
                Until(() => SteamTransport.LobbyId.Length > 0, transport.Poll);
                if (failed) throw new Exception("Ready lobby failed");
            }
            else if (mode == "no-read")
            {
                Until(() => transport.IsConnected, transport.Poll);
                var payload = new byte[60000];
                for (int i = 0; i < 100; i++) transport.Broadcast(MsgType.PlayerState, payload, DeliveryMode.ReliableOrdered);
            }
            else Thread.Sleep(200);
            var elapsed = Stopwatch.StartNew(); transport.Stop();
            if (elapsed.ElapsedMilliseconds > 100) throw new Exception("Stop blocked UI: " + elapsed.ElapsedMilliseconds + "ms");
            transport.Stop(); // Idempotent cancellation.
            Until(() => Exited(pid), () => { }, 5000);
        }
        finally { transport.Stop(); }
    }
    private static bool Exited(int pid)
    {
        try { using var child=Process.GetProcessById(pid); return child.HasExited; } catch (ArgumentException) { return true; }
    }
    internal static void Watchdog(string executable, bool closeParentIpc)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string token=Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N");
        var info=new ProcessStartInfo(executable) { WorkingDirectory=Path.GetDirectoryName(executable)!, UseShellExecute=false,
            CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true };
        info.Environment["WOL_BRIDGE_TOKEN"]=token;
        foreach(string arg in new[]{"--port",port.ToString(),"--mode","host","--lobby","0","--appid","445980","--owner",Environment.ProcessId.ToString(),
            "--test-stall-init","--test-init-timeout",closeParentIpc?"20000":"400"}) info.ArgumentList.Add(arg);
        using var process=Process.Start(info)!;
        var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
        try
        {
            using var timeout=new CancellationTokenSource(5000);
            using var client=listener.AcceptTcpClientAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            client.ReceiveTimeout=4000;
            var hello=BridgeWire.Read(client.GetStream());
            if(hello.Kind!=BridgeKind.Authenticate) throw new Exception("Missing auth");
            if(closeParentIpc) client.Close();
            if(!process.WaitForExit(4500)) throw new Exception("Stuck native init left a helper alive");
            if(process.ExitCode!=(closeParentIpc?0:2)) throw new Exception("Wrong watchdog exit: "+process.ExitCode+stderr.GetAwaiter().GetResult());
        }
        finally { if(!process.HasExited) process.Kill(true); process.WaitForExit(); }
    }
    internal static void NativePair(string executable)
    {
        string root=Path.Combine(Path.GetTempPath(),"wol-native-pair-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root,"WolDuo")); BepInEx.Paths.GameRootPath=root;
        int port=Random.Shared.Next(25000,50000);
        string extra="--lab-port "+port+" --lab-lag 80 --lab-loss 3";
        var host=new SteamTransport(executable,extra);var guest=new SteamTransport(executable,extra);
        bool hostGot=false,guestGot=false,failed=false;
        host.OnConnectFailed=guest.OnConnectFailed=()=>failed=true;
        host.OnMessage=(_,type,data)=>hostGot=type==MsgType.PlayerState && data.SequenceEqual(new byte[]{4,5,6});
        guest.OnMessage=(_,type,data)=>guestGot=type==MsgType.PlayerState && data.SequenceEqual(new byte[]{1,2,3});
        int hostPid=0,guestPid=0;
        try
        {
            host.StartHost(7890,1);hostPid=WolMultiplayer.Plugin.Log.BridgePid;
            guest.StartClient("1",7890);guestPid=WolMultiplayer.Plugin.Log.BridgePid;
            Until(()=>host.IsConnected&&guest.IsConnected,()=>{host.Poll();guest.Poll();if(failed)throw new Exception(SteamTransport.Status);},30000);
            host.Broadcast(MsgType.PlayerState,new byte[]{1,2,3},DeliveryMode.ReliableOrdered);
            var motionClock=Stopwatch.StartNew();long nextMotion=0;
            Until(()=>hostGot&&guestGot,()=>
            {
                // Production state is periodic. A single unreliable sample may
                // legitimately be lost by the lab's 3 percent loss injection.
                if(!hostGot&&motionClock.ElapsedMilliseconds>=nextMotion)
                { nextMotion=motionClock.ElapsedMilliseconds+200;guest.Broadcast(MsgType.PlayerState,new byte[]{4,5,6},DeliveryMode.Unreliable); }
                host.Poll();guest.Poll();if(failed)throw new Exception(SteamTransport.Status);
            },10000);
        }
        finally
        {
            var elapsed=Stopwatch.StartNew();host.Stop();guest.Stop();
            if(elapsed.ElapsedMilliseconds>100)throw new Exception("Pair stop blocked UI");
            Until(()=> (hostPid==0||Exited(hostPid)) && (guestPid==0||Exited(guestPid)),()=>{},6000);
        }
    }
}
