using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using DeskBox.Interop;

namespace DeskBox.Services;

/// <summary>只向系统注册 Win + `，保留单按 Win 和其他系统组合键的原有行为。</summary>
internal sealed class WindowsKeyLauncher : IDisposable
{
    private const int HotkeyId = 1;
    private const int WmHotkey = 0x0312;
    private const int ModWin = 0x0008, ModNoRepeat = 0x4000;
    private const int VkOem3 = 0xC0; // 主键盘上的反引号（~）键
    private readonly HwndSource _source;
    private readonly Action<IntPtr> _toggle;

    private WindowsKeyLauncher(Action<IntPtr> toggle)
    {
        _toggle = toggle;
        // 面板首次打开前还没有窗口句柄。用仅接收消息的窗口独立管理快捷键。
        _source = new HwndSource(new HwndSourceParameters("DeskBox.LauncherHotkey")
        {
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            WindowStyle = 0,
        });
        _source.AddHook(OnMessage);
    }

    internal static WindowsKeyLauncher? TryRegister(Action<IntPtr> toggle)
    {
        try
        {
            var launcher = new WindowsKeyLauncher(toggle);
            if (RegisterHotKey(launcher._source.Handle, HotkeyId, ModWin | ModNoRepeat, VkOem3))
                return launcher;

            var error = Marshal.GetLastWin32Error();
            launcher._source.Dispose();
            Log.Warn($"无法注册 Win + ` 快捷键（错误 {error}）：{new Win32Exception(error).Message}");
        }
        catch (Win32Exception ex)
        {
            Log.Warn("无法创建快捷键消息窗口：" + ex.Message);
        }
        return null;
    }

    internal static bool IsLauncherHotkey(int message, IntPtr id, IntPtr keys) =>
        message == WmHotkey && id == HotkeyId && (keys & ~ModNoRepeat) == ((VkOem3 << 16) | ModWin);

    private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (IsLauncherHotkey(message, wParam, lParam))
        {
            handled = true;
            _toggle(NativeMethods.GetForegroundWindow());
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_source.IsDisposed) return;
        UnregisterHotKey(_source.Handle, HotkeyId);
        _source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, int modifiers, int key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
