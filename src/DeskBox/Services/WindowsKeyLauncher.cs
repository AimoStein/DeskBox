using System.Runtime.InteropServices;
using System.Windows.Threading;
using DeskBox.Interop;

namespace DeskBox.Services;

/// <summary>保留物理 Win 键按下与所有组合键，只替换单按时的松开事件。</summary>
internal sealed class WindowsKeyLauncher : IDisposable
{
    private const int LeftWin = 0x5B, RightWin = 0x5C;
    private const uint ExtendedKey = 0x01, KeyUp = 0x02;
    private static readonly UIntPtr ReplayTag = new(0x44425857);
    private readonly Dispatcher _dispatcher;
    private readonly Action<IntPtr> _toggle;
    private readonly KeyboardProc _callback;
    private Dispatcher? _hookDispatcher;
    private volatile bool _disposed;
    private int _inputVersion;
    private IntPtr _hook;
    private int _candidate;

    internal WindowsKeyLauncher(Dispatcher dispatcher, Action<IntPtr> toggle)
    {
        _dispatcher = dispatcher;
        _toggle = toggle;
        _callback = OnKey;
    }

    internal bool Start()
    {
        if (_disposed) return false;
        if (_hookDispatcher is not null) return true;

        // 低级钩子在安装线程上收消息。界面加载图标或切换全屏时不能阻塞它，否则系统会移除钩子。
        var ready = new TaskCompletionSource<Dispatcher?>();
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _hook = SetWindowsHookEx(13, _callback, NativeMethods.GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                ready.SetResult(null);
                Log.Warn("无法监听 Win 键: " + error);
                return;
            }
            ready.SetResult(dispatcher);
            try { Dispatcher.Run(); }
            finally { UnhookWindowsHookEx(_hook); }
        }) { IsBackground = true, Name = "DeskBox Win key" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        _hookDispatcher = ready.Task.GetAwaiter().GetResult();
        return _hookDispatcher is not null;
    }

    private IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && !_disposed)
        {
            var key = Marshal.PtrToStructure<KeyEvent>(data);
            var msg = (int)message;
            if (key.Extra != ReplayTag && msg is 0x100 or 0x101 or 0x104 or 0x105)
            {
                var down = msg is 0x100 or 0x104;
                if (down) Interlocked.Increment(ref _inputVersion);
                var vk = (int)key.VirtualKey;
                var winDown = down && vk is LeftWin or RightWin;
                if (Observe(ref _candidate, vk, down, winDown && Down(vk), winDown && AnyModifierDown()))
                {
                    var source = NativeMethods.GetForegroundWindow();
                    var replayed = ReplayRelease((ushort)vk);
                    var version = Volatile.Read(ref _inputVersion);
                    _dispatcher.BeginInvoke(() => DispatchTap(source, replayed, version), DispatcherPriority.Input);
                    // 发送失败时必须让物理抬键通过，否则系统会一直认为 Win 按着。
                    if (replayed) return new IntPtr(1);
                }
            }
        }
        return CallNextHookEx(_hook, code, message, data);
    }

    private async void DispatchTap(IntPtr source, bool replayed, int version)
    {
        if (!replayed)
        {
            // 高权限前台可能拒绝 SendInput。等待原生开始菜单取得前台，再由面板接手。
            // 如果用户已经切换应用或按了别的键，取消这次补救。
            for (var i = 0; i < 12; i++)
            {
                await Task.Delay(30);
                if (_disposed || version != Volatile.Read(ref _inputVersion)) return;
                var current = NativeMethods.GetForegroundWindow();
                if (current == IntPtr.Zero || current == source) continue;
                if (!IsStartMenu(current)) return;
                break;
            }
        }
        if (!_disposed) _toggle(source);
    }

    private static bool IsStartMenu(IntPtr window)
    {
        NativeMethods.GetWindowThreadProcessId(window, out var pid);
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return process.ProcessName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal static bool Observe(ref int candidate, int key, bool down, bool repeated, bool modified)
    {
        if (key is not (LeftWin or RightWin))
        {
            // 全屏应用中常在按 Win 后才松开之前按住的移动键，这不是 Win 组合键。
            if (down) candidate = 0;
            return false;
        }
        if (down)
        {
            if (!repeated) candidate = modified ? 0 : key;
            return false;
        }
        var tap = candidate == key;
        candidate = 0;
        return tap;
    }

    private static bool AnyModifierDown() =>
        Down(0x10) || Down(0x11) || Down(0x12) || Down(LeftWin) || Down(RightWin);

    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private static bool ReplayRelease(ushort vk)
    {
        // 完整发送未分配虚拟键的按下和松开，确保系统先看到组合键，再释放真实的 Win。
        const ushort mask = 0xE8;
        var events = new[] { Input.Key(mask, 0), Input.Key(mask, KeyUp), Input.Key(vk, KeyUp | ExtendedKey) };
        return SendInput((uint)events.Length, events, Marshal.SizeOf<Input>()) == events.Length;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hookDispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
    }

    private delegate IntPtr KeyboardProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyEvent
    {
        public uint VirtualKey, ScanCode, Flags, Time;
        public UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;

        public static Input Key(ushort key, uint flags) => new()
        {
            Type = 1,
            Data = new InputData { Keyboard = new KeyboardInput { Key = key, Flags = flags, Extra = ReplayTag } },
        };
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse; // INPUT 的大小由完整 union 决定。
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr Extra;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, KeyboardProc callback, IntPtr module, uint thread);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] input, int size);
}
