using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;
using DeskBox.Interop;

namespace DeskBox.Services;

/// <summary>临时隐藏任务栏；只恢复本次由程序隐藏的窗口，不修改系统的自动隐藏设置。</summary>
public sealed class DesktopTaskbar : IDisposable
{
    private readonly HashSet<IntPtr> _hiddenWindows = new();
    private readonly DispatcherTimer _timer;
    private IntPtr _fullscreenWindow;
    private uint _fullscreenThread;

    public DesktopTaskbar()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _timer.Tick += (_, _) => HideVisibleTaskbars();
    }

    internal static bool IsFullscreen(IntPtr window)
    {
        // 最大化窗口的外框也可能覆盖显示器，使用客户区区分普通最大化和无边框全屏。
        var origin = new POINT();
        if (window == IntPtr.Zero || NativeMethods.IsDesktopWindow(window) || NativeMethods.IsIconic(window) ||
            !GetClientRect(window, out var client) || !ClientToScreen(window, ref origin)) return false;
        return CoversScreen(new Rectangle(origin.X, origin.Y, client.Right, client.Bottom),
            Screen.FromHandle(window).Bounds);
    }

    internal static bool CoversScreen(Rectangle client, Rectangle screen) =>
        client.Left <= screen.Left + 1 && client.Top <= screen.Top + 1 &&
        client.Right >= screen.Right - 1 && client.Bottom >= screen.Bottom - 1;

    internal void ShowForLauncher(IntPtr source)
    {
        if (_timer.IsEnabled || !IsFullscreen(source)) return;
        var thread = NativeMethods.GetWindowThreadProcessId(source, out _);
        // 全屏时任务栏通常仍有 WS_VISIBLE，但 Explorer 把它压在应用下方。
        // 暂时撤销该窗口的全屏标记，让 Explorer 自行恢复对应显示器上的任务栏。
        if (thread != 0 && MarkFullscreen(source, false))
        {
            _fullscreenWindow = source;
            _fullscreenThread = thread;
        }
    }

    internal void RestoreFullscreen(IntPtr launcher = default)
    {
        var window = _fullscreenWindow;
        if (window == IntPtr.Zero) return;
        if (NativeMethods.GetWindowThreadProcessId(window, out _) == _fullscreenThread && IsFullscreen(window))
        {
            // 切到其他应用时不应压低任务栏。等原全屏窗口再次处于前台时再恢复。
            var foreground = NativeMethods.GetForegroundWindow();
            if (foreground != window && foreground != launcher) return;
            MarkFullscreen(window, true);
        }
        _fullscreenWindow = IntPtr.Zero;
    }

    private static bool MarkFullscreen(IntPtr window, bool fullscreen)
    {
        ITaskbarList2? taskbar = null;
        try
        {
            taskbar = (ITaskbarList2)new TaskbarList();
            taskbar.HrInit();
            taskbar.MarkFullscreenWindow(window, fullscreen);
            return true;
        }
        catch (COMException ex)
        {
            Log.Warn("切换面板时无法更新任务栏全屏状态: " + ex.Message);
            return false;
        }
        finally
        {
            if (taskbar is not null) Marshal.ReleaseComObject(taskbar);
        }
    }

    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
    private class TaskbarList { }

    [ComImport, Guid("602D4995-B13A-429B-A66E-1935E44F4317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList2
    {
        void HrInit();
        void AddTab(IntPtr window);
        void DeleteTab(IntPtr window);
        void ActivateTab(IntPtr window);
        void SetActiveAlt(IntPtr window);
        void MarkFullscreenWindow(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
    }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);

    public void SetHidden(bool hidden)
    {
        if (hidden)
        {
            HideVisibleTaskbars();
            _timer.Start();
        }
        else
        {
            Restore();
        }
    }

    private void HideVisibleTaskbars()
    {
        // Explorer 重启或显示器变化后句柄可能失效；新出现的任务栏也要跟着隐藏。
        _hiddenWindows.RemoveWhere(hwnd => !NativeMethods.IsWindow(hwnd) || !NativeMethods.IsTaskbarWindow(hwnd));
        foreach (var hwnd in NativeMethods.FindTaskbarWindows())
        {
            if (NativeMethods.IsWindowVisible(hwnd) && NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE))
            {
                _hiddenWindows.Add(hwnd);
            }
        }
    }

    private void Restore()
    {
        _timer.Stop();
        foreach (var hwnd in _hiddenWindows)
        {
            if (NativeMethods.IsWindow(hwnd) && NativeMethods.IsTaskbarWindow(hwnd))
            {
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
            }
        }
        _hiddenWindows.Clear();
    }

    public void Dispose()
    {
        RestoreFullscreen();
        Restore();
    }
}
