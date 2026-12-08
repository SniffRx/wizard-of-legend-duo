using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using WolMultiplayer.Bridge;
using WolMultiplayer.Devices;
using WolMultiplayer.Network;
using UnityEngine;

if (SteamLifecycle.Fixture(args)) return;
int passed = 0;
void Check(string name, Action test) { test(); Console.WriteLine("PASS " + name); passed++; }
void Assert(bool condition) { if (!condition) throw new Exception("Assertion failed"); }
void Invalid(Action test)
{
    try { test(); } catch (IOException) { return; } catch (InvalidDataException) { return; }
    throw new Exception("Malformed data was accepted");
}
Check("frame partial reads", () =>
{
    using var memory = new MemoryStream();
    BridgeWire.Write(memory, BridgeKind.Reliable, new byte[] { 1, 2, 3 }); memory.Position = 0;
    using var partial = new PartialStream(memory);
    var frame = BridgeWire.Read(partial);
    Assert(frame.Kind == BridgeKind.Reliable && frame.Data.SequenceEqual(new byte[] { 1, 2, 3 }));
});
Check("reject invalid frame lengths before allocation", () =>
{
    foreach (int length in new[] { -1, 0, int.MaxValue, BridgeWire.MaxPayload + 2 })
        Invalid(() => BridgeWire.Read(new MemoryStream(BitConverter.GetBytes(length))));
    Invalid(() => BridgeWire.Read(new MemoryStream(new byte[] { 5, 0, 0, 0, 1 })));
});
Check("relay fragmentation and interleaved snapshots", () =>
{
    foreach (int size in new[] { 1, 1200, 48000, 48001, 96000, BridgeWire.MaxPayload })
    {
        byte[] source = new byte[size]; new System.Random(size).NextBytes(source);
        var decoder = new RelayPackets(); byte[]? result = null;
        foreach (var part in RelayPackets.Encode(source))
        {
            var value = decoder.Receive(part); if (value != null) result = value;
            if (part[0] != 0)
                Assert(decoder.Receive(new byte[] { 0, 99 })!.SequenceEqual(new byte[] { 99 }));
        }
        Assert(result != null && result.SequenceEqual(source));
    }
});
Check("relay rejects malformed fragments", () =>
{
    foreach (byte[] part in new[] { Array.Empty<byte>(), new byte[] { 2, 1 }, new byte[] { 4, 1 }, new byte[] { 1, 255, 255, 255, 127, 0 } })
        Invalid(() => new RelayPackets().Receive(part));
    var decoder = new RelayPackets();
    decoder.Receive(RelayPackets.Encode(new byte[50000]).First());
    Invalid(() => decoder.Receive(new byte[] { 3, 1 }));
});
Check("two keyboards keep identical keys independent", () =>
{
    var a = new KeyboardKeys(); var b = new KeyboardKeys();
    a.Key(87, true); b.Key(87, true); a.Key(87, false);
    Assert(!a.Held.Contains(87) && b.Held.Contains(87));
    b.Clear(); Assert(b.Held.Count == 0 && b.Pressed.Count == 0);
});
Check("held keyboard plus gamepad has one edge", () =>
{
    var first = ButtonValue.Merge(false, true, false, true);
    var second = ButtonValue.Merge(first.Held, true, true, true);
    var releasedKeyboard = ButtonValue.Merge(second.Held, false, true, false);
    var releasedBoth = ButtonValue.Merge(releasedKeyboard.Held, false, false, false);
    Assert(first.Down && !second.Down && !second.Up && !releasedKeyboard.Up && releasedBoth.Up);
});
Check("tap between frames and keyboard repeat", () =>
{
    var keys = new KeyboardKeys(); keys.Key(74, true); keys.Key(74, true); keys.Key(74, false);
    var tap = ButtonValue.Merge(false, keys.Held.Contains(74), false, keys.Pressed.Contains(74));
    Assert(tap.Down && tap.Up && !tap.Held && keys.Pressed.Count == 1);
});
Check("bindings validation", () =>
{
    Assert(DuoBindings.Parse(DuoBindings.Defaults)["Skill1"] == 32);
    foreach (string value in new[] { "Up=Unknown", "Up=W;Up=S", "broken" })
    {
        bool rejected = false; try { DuoBindings.Parse(value); } catch (FormatException) { rejected = true; }
        Assert(rejected);
    }
});
Check("old and future world snapshots cannot cross a scene boundary", () =>
{
    var host = new WorldEpoch(); var client = new WorldEpoch();
    var old = host.Encode(true, 0x08, new byte[] { 1 });
    Assert(client.Decode(false, old, out _, out _));
    var scene = host.Encode(true, 0x02, new byte[] { 2 });
    var next = host.Encode(true, 0x08, new byte[] { 3 });
    Assert(!client.Decode(false, next, out _, out _));
    Assert(client.Decode(false, scene, out _, out _));
    Assert(client.Decode(false, next, out _, out _));
    Assert(!client.Decode(false, old, out _, out _));
    var staleInput = new WorldEpoch().Encode(false, 0x01, new byte[] { 4 });
    Assert(!host.Decode(true, staleInput, out _, out _));
    Invalid(() => client.Decode(false, new byte[4], out _, out _));
});
Check("production input codec rejects NaN, infinity, unknown actions and trailing bytes", () =>
{
    var valid = new InputState { Slot = 1, MoveVector = new Vector2(1, 0) };
    valid.PressedButtons.Add("Skill0");
    Assert(InputState.Deserialize(valid.Serialize()).PressedButtons.Contains("Skill0"));
    foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, 2f })
    {
        valid.MoveVector = new Vector2(invalid, 0);
        Invalid(() => InputState.Deserialize(valid.Serialize()));
    }
    valid.MoveVector = Vector2.zero; valid.HeldButtons.Add("ForgedAction");
    Invalid(() => InputState.Deserialize(valid.Serialize()));
    valid.HeldButtons.Clear();
    Invalid(() => InputState.Deserialize(valid.Serialize().Concat(new byte[] { 0 }).ToArray()));
});

Check("progress strings and counts reject truncated or excessive data", () =>
{
    using var memory = new MemoryStream();
    using var writer = new BinaryWriter(memory, Encoding.UTF8, true);
    PacketIO.Text(writer, "host-progress"); writer.Flush(); memory.Position = 0;
    using var reader = new BinaryReader(memory, Encoding.UTF8, true);
    Assert(PacketIO.Text(reader) == "host-progress"); PacketIO.End(reader);
    Invalid(() => PacketIO.Text(new BinaryReader(new MemoryStream(new byte[] { 0xff, 0xff, 0xff, 0x7f }))));
    Invalid(() => PacketIO.Text(new BinaryReader(new MemoryStream(new byte[] { 3, 0, 0, 0, 65 }))));
    Invalid(() => PacketIO.Text(writer, new string('a', 1025)));
    Invalid(() => PacketIO.End(new BinaryReader(new MemoryStream(new byte[1]))));
});
Check("wallet, shop stock and buy intents reject a previous world epoch", () =>
{
    foreach (byte type in new byte[] { 0x1D, 0x1E, 0x1F, 0x20, 0x21, 0x22, 0x23 })
    {
        var host = new WolMultiplayer.Bridge.WorldEpoch(); var guest = new WolMultiplayer.Bridge.WorldEpoch();
        byte[] oldState = host.Encode(true, type, new byte[] { 1 });
        Assert(guest.Decode(false, host.Encode(true, 0x02, new byte[0]), out _, out _));
        Assert(!guest.Decode(false, oldState, out _, out _));
        Assert(guest.Decode(false, host.Encode(true, type, new byte[] { 2 }), out _, out _));
    }
});

Check("prediction compares acknowledged past rather than ping-delayed present", () =>
{
    var history = new PredictionHistory();
    for (uint seq = 1; seq <= 60; seq++) history.Record(seq, seq * 0.1f, 0);
    Assert(history.Reconcile(30, 3, 0, out float dx, out float dy) && Math.Abs(dx) < 0.00001f && dy == 0);
    // At 300 ms RTT the current wizard is far ahead, including during a dash.
    Assert(history.Reconcile(40, 4, 0, out dx, out dy) && Math.Abs(dx) < 0.00001f);
    Assert(!history.Reconcile(39, 999, 999, out _, out _));
    Assert(history.Reconcile(41, 5.1f, 2, out dx, out dy) && Math.Abs(dx - 1) < 0.00001f && dy == 2);
    Assert(history.Reconcile(42, 5.2f, 2, out dx, out dy) && Math.Abs(dx) < 0.00001f && dy == 0);
    history.Reset();
    Assert(!history.Reconcile(43, 0, 0, out _, out _));
});
Check("unreliable motion waits for its reliable skill edge", () =>
{
    var press = new InputState { Slot = 1, Sequence = 10, LastEdge = 10, MoveVector = new Vector2(1, 0) };
    press.PressedButtons.Add("Skill1");
    var neutral = InputState.Deserialize(new InputState { Slot = 1, Sequence = 12, LastEdge = 10 }.Serialize());
    Assert(!neutral.ReadyAfter(8));
    var received = InputState.Deserialize(press.Serialize());
    Assert(received.MoveVector.x == 1 && received.PressedButtons.Contains("Skill1"));
    Assert(neutral.ReadyAfter(received.Sequence));
    press.LastEdge = 11;
    Invalid(() => InputState.Deserialize(press.Serialize()));
});
Check("ordinary reconciliation is bounded, dash-deferred and camera-continuous", () =>
{
    var smooth = new ReconciliationSmoother(); smooth.Add(-2, 0);
    smooth.Step(1f / 60, true, out float x, out float y);
    Assert(x == 0 && y == 0 && smooth.PendingX == -2);
    float applied = 0;
    for (int i = 0; i < 120; i++)
    {
        float before = smooth.ViewX;
        smooth.Step(1f / 60, false, out x, out y); applied += x;
        Assert(Math.Abs(x) <= 4f / 60 + 0.00001f && y == 0);
        Assert(Math.Abs(x + smooth.ViewX - before) < 0.08f);
    }
    Assert(Math.Abs(applied + 2) < 0.0001f && Math.Abs(smooth.PendingX) < 0.0001f && Math.Abs(smooth.ViewX) < 0.0001f);
    var history = new PredictionHistory(); history.Record(1, 0, 0);
    Assert(history.Reconcile(1, 0.1f, 0, out x, out y, 0.15f) && x == 0 && y == 0);
});
Check("unchanged durable snapshots are cached with recovery heartbeat", () =>
{
    var cache = new SnapshotGate(1);
    Assert(cache.Send(new byte[] { 1, 10 }, 0));
    Assert(!cache.Send(new byte[] { 2, 10 }, 0.1f));
    Assert(cache.Send(new byte[] { 3, 11 }, 0.2f));
    Assert(!cache.Send(new byte[] { 4, 11 }, 1.1f));
    Assert(cache.Send(new byte[] { 5, 11 }, 1.21f));
    cache.Reset(); Assert(cache.Send(new byte[] { 6, 11 }, 1.22f));
});
Check("jitter bursts use host time and cannot fling an enemy beyond its snapshot", () =>
{
    SnapshotMotion.Extrapolate(0, 0, 1, 5, 0, 1.5f, 0.1f, out float x, out float y);
    Assert(Math.Abs(x - 6) < 0.0001f && y == 0);
    SnapshotMotion.Extrapolate(0, 0, 1, 40, 30, 1.05f, 10, out x, out y);
    Assert(Math.Abs(Math.Sqrt((x - 40) * (x - 40) + (y - 30) * (y - 30)) - 1) < 0.0001f);
    SnapshotMotion.Extrapolate(0, 0, 2, 5, 7, 2, 0.1f, out x, out y);
    Assert(x == 5 && y == 7);
    SnapshotMotion.Extrapolate(0, 0, 1, 5, 7, 2, -1, out x, out y);
    Assert(x == 5 && y == 7);
});

foreach (string mode in new[] { "auth", "lobby", "no-read", "blocked" })
    Check("Steam lifecycle " + mode + " cancels without blocking", () => SteamLifecycle.Check(mode));
int watchdogArg = Array.IndexOf(args,"--watchdog-bridge");
if(watchdogArg >= 0)
{
    Check("native init watchdog bounds a blocked helper", () => SteamLifecycle.Watchdog(args[watchdogArg+1],false));
    Check("blocked helper exits after parent IPC closes", () => SteamLifecycle.Watchdog(args[watchdogArg+1],true));
    Check("two native Steam helpers exchange queued traffic and cancel", () => SteamLifecycle.NativePair(args[watchdogArg+1]));
}

if (args.Length >= 2 && args[0] == "--bridge")
{
    string exe = Path.GetFullPath(args[1]);
    void Probe(bool input)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)!, RedirectStandardError = true, RedirectStandardOutput = true };
        string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        info.Environment["WOL_BRIDGE_TOKEN"] = token;
        if (input) foreach (string word in new[] { "--input", "--port", port.ToString(), "--owner", Environment.ProcessId.ToString() }) info.ArgumentList.Add(word);
        else foreach (string word in new[] { "--port", port.ToString(), "--mode", "host", "--lobby", "0", "--appid", "445980" }) info.ArgumentList.Add(word);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(15000);
            using var client = listener.AcceptTcpClientAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            client.ReceiveTimeout = 35000;
            var stream = client.GetStream(); var hello = BridgeWire.Read(stream);
            Assert(hello.Kind == BridgeKind.Authenticate && Encoding.UTF8.GetString(hello.Data) == token);
            if (input)
            {
                Thread.Sleep(1500);
                if (process.HasExited) throw new Exception("Input host failed: " + stderr.GetAwaiter().GetResult());
                Console.WriteLine("Native Raw Input helper alive; registration succeeded (no physical key test)");
            }
            else
            {
                bool lobby = false;
                while (!lobby)
                {
                    var frame = BridgeWire.Read(stream); string text = Encoding.UTF8.GetString(frame.Data);
                    Console.WriteLine(frame.Kind + ": " + text);
                    if (frame.Kind == BridgeKind.Failed) throw new Exception(text);
                    if (frame.Kind == BridgeKind.Lobby) { Assert(ulong.TryParse(text, out ulong id) && id != 0); lobby = true; }
                }
            }
            client.Close();
            Assert(process.WaitForExit(6000));
            Assert(process.ExitCode == 0);
        }
        finally
        {
            listener.Stop(); if (!process.HasExited) process.Kill(true);
            process.WaitForExit();
            string error = stderr.GetAwaiter().GetResult(); if (error.Length > 0) Console.WriteLine(error);
        }
    }
    Check("native Raw Input helper IPC and shutdown", () => Probe(true));
    if (args.Contains("--steam")) Check("real Steam AppID 445980 relay init and lobby creation", () => Probe(false));
}
Console.WriteLine("RESULT: " + passed + " checks passed");

sealed class PartialStream(Stream inner) : Stream
{
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(1, count));
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
