using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace WolSteamBridge.Input
{
    // Runs outside Unity: Raw Input permits only one registration per usage class per process.
    internal sealed class RawKeyboards : IDisposable
    {
        internal struct KeyEvent
        {
            internal string Device;
            internal int Key;
            internal bool Down;
        }
        private readonly object _gate = new object();
        private readonly Queue<KeyEvent> _events = new Queue<KeyEvent>();
        private readonly Dictionary<IntPtr, string> _names = new Dictionary<IntPtr, string>();
        private readonly Thread _thread;
        private readonly WndProc _proc;
        private IntPtr _window;
        private readonly ManualResetEvent _ready = new ManualResetEvent(false);
        private readonly uint _processId;
        private volatile bool _stopping;
        internal string? Error;
        private bool _overflow;

        internal RawKeyboards(uint processId)
        {
            _processId = processId;
            _proc = WindowProc;
            _thread = new Thread(Run) { IsBackground = true, Name = "WoL Raw Input" };
            _thread.Start();
            if (!_ready.WaitOne(3000, false)) Error = "Raw Input initialization timed out";
        }

        internal KeyEvent[] Drain()
        {
            Monitor.Enter(_gate);
            try
            {
                var result = _events.ToArray(); _events.Clear();
                if (_overflow) { Error = "Raw Input event queue overflow; reopen device setup"; _overflow = false; }
                return result;
            }
            finally { Monitor.Exit(_gate); }
        }

        internal bool Focused
        {
            get { uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid); return pid == _processId; }
        }

        private void Run()
        {
            string className = "WoLDuoRawInput" + _processId;
            IntPtr instance = GetModuleHandle(null);
            try
            {
                var cls = new WindowClass { cbSize = (uint)Marshal.SizeOf(typeof(WindowClass)), lpfnWndProc = _proc, hInstance = instance, lpszClassName = className };
                if (RegisterClassEx(ref cls) == 0) throw new Win32Exception();
                _window = CreateWindowEx(0, className, "", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, instance, IntPtr.Zero);
                if (_window == IntPtr.Zero) throw new Win32Exception();
                var devices = new[] { new RawDevice { usagePage = 1, usage = 6, flags = 0x2100, target = _window } };
                if (!RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf(typeof(RawDevice)))) throw new Win32Exception();
                EnumerateKeyboards();
                _ready.Set();
                Message msg;
                while (!_stopping)
                {
                    int result = GetMessage(out msg, IntPtr.Zero, 0, 0);
                    if (result <= 0) break;
                    TranslateMessage(ref msg); DispatchMessage(ref msg);
                }
            }
            catch (Exception e) { Error = e.Message; }
            finally
            {
                if (_window != IntPtr.Zero) DestroyWindow(_window);
                UnregisterClass(className, instance);
                _window = IntPtr.Zero; _ready.Set();
            }
        }

        private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam)
        {
            try
            {
                if (msg == 0x00FF && Focused) ReadKey(lparam);
                if (msg == 0x00FE)
                {
                    bool connected = wparam.ToInt64() == 1;
                    string name = DeviceName(lparam);
                    if (!connected) _names.Remove(lparam);
                    Enqueue(new KeyEvent { Device = name, Key = 0, Down = connected });
                }
            }
            catch (Exception e) { Error = e.Message; }
            return DefWindowProc(hwnd, msg, wparam, lparam);
        }

        private void ReadKey(IntPtr raw)
        {
            uint size = 0;
            uint header = (uint)Marshal.SizeOf(typeof(RawHeader));
            if (GetRawInputData(raw, 0x10000003, IntPtr.Zero, ref size, header) != 0 || size < header + 16 || size > 4096) return;
            IntPtr memory = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(raw, 0x10000003, memory, ref size, header) != size) return;
                var info = Marshal.PtrToStructure<RawHeader>(memory);
                if (info.type != 1 || info.device == IntPtr.Zero) return;
                int key = (ushort)Marshal.ReadInt16(memory, (int)header + 6);
                if (key == 255) return;
                bool down = (Marshal.ReadInt16(memory, (int)header + 2) & 1) == 0;
                Enqueue(new KeyEvent { Device = DeviceName(info.device), Key = key, Down = down });
            }
            finally { Marshal.FreeHGlobal(memory); }
        }

        private void EnumerateKeyboards()
        {
            uint count = 0, size = (uint)Marshal.SizeOf(typeof(DeviceList));
            if (GetRawInputDeviceList(null, ref count, size) == uint.MaxValue || count > 256) throw new Win32Exception();
            var devices = new DeviceList[count];
            uint found = GetRawInputDeviceList(devices, ref count, size);
            if (found == uint.MaxValue) throw new Win32Exception();
            for (int i = 0; i < found; i++)
                if (devices[i].type == 1) Enqueue(new KeyEvent { Device = DeviceName(devices[i].device), Key = 0, Down = true });
        }

        private string DeviceName(IntPtr device)
        {
            string? value;
            if (_names.TryGetValue(device, out value)) return value;
            uint length = 0;
            if (GetRawInputDeviceInfo(device, 0x20000007, null, ref length) == uint.MaxValue || length == 0 || length > 4096)
                throw new Win32Exception();
            var buffer = new StringBuilder((int)length + 1);
            if (GetRawInputDeviceInfo(device, 0x20000007, buffer, ref length) == uint.MaxValue) throw new Win32Exception();
            value = buffer.ToString(); _names.Add(device, value); return value;
        }

        private void Enqueue(KeyEvent e)
        {
            Monitor.Enter(_gate);
            try { if (_events.Count < 4096) _events.Enqueue(e); else _overflow = true; }
            finally { Monitor.Exit(_gate); }
        }

        public void Dispose()
        {
            _stopping = true;
            if (_window != IntPtr.Zero) PostMessage(_window, 0, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(3000);
            // Do not dispose _ready while a delayed native startup may still call Set().
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass
        {
            internal uint cbSize, style; internal WndProc lpfnWndProc; internal int cbClsExtra, cbWndExtra;
            internal IntPtr hInstance, hIcon, hCursor, hbrBackground; internal string? lpszMenuName; internal string lpszClassName; internal IntPtr hIconSm;
        }
        [StructLayout(LayoutKind.Sequential)] private struct RawDevice { internal ushort usagePage, usage; internal uint flags; internal IntPtr target; }
        [StructLayout(LayoutKind.Sequential)] private struct DeviceList { internal IntPtr device; internal uint type; }
        [StructLayout(LayoutKind.Sequential)] private struct RawHeader { internal uint type, size; internal IntPtr device, wparam; }
        [StructLayout(LayoutKind.Sequential)] private struct Message { internal IntPtr hwnd; internal uint message; internal UIntPtr wparam; internal IntPtr lparam; internal uint time; internal int x, y; internal uint lPrivate; }
        [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClass cls);
        [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string cls, IntPtr instance);
        [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
        [DllImport("user32", SetLastError = true)] private static extern bool RegisterRawInputDevices(RawDevice[] devices, uint count, uint size);
        [DllImport("user32", SetLastError = true)] private static extern uint GetRawInputDeviceList([In, Out] DeviceList[]? devices, ref uint count, uint size);
        [DllImport("user32")] private static extern uint GetRawInputData(IntPtr raw, uint command, IntPtr data, ref uint size, uint header);
        [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, StringBuilder? data, ref uint size);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetMessage(out Message msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32")] private static extern bool TranslateMessage(ref Message msg);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr DispatchMessage(ref Message msg);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
        [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    }
}
