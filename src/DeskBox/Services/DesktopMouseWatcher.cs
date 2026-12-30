using System.Runtime.InteropServices;
using System.Windows.Automation;
using DeskBox.Interop;
using WinForms = System.Windows.Forms;

namespace DeskBox.Services;

/// <summary>只观察 Explorer 桌面上的双击，所有鼠标消息都继续交给系统。</summary>
public sealed class DesktopMouseWatcher : IDisposable
{
    internal readonly record struct Click(IntPtr Window, POINT Point, uint Time);

    private readonly NativeMethods.LowLevelMouseProc _callback;
    private IntPtr _hook;
    private Click _previous;
    private bool _checking;

    public DesktopMouseWatcher() => _callback = HookProc;

    public event EventHandler? EmptyDesktopDoubleClicked;

    public bool Enabled { get; set; } = true;

    public void Start()
    {
        if (_hook != IntPtr.Zero)
        {
            return;
        }

        _hook = NativeMethods.SetWindowsHookEx(
            NativeMethods.WH_MOUSE_LL,
            _callback,
            NativeMethods.GetModuleHandle(null),
            0);

        if (_hook == IntPtr.Zero)
        {
            Log.Warn("安装鼠标钩子失败，桌面双击将不可用。");
        }
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && wParam == NativeMethods.WM_LBUTTONDOWN)
            {
                var first = _previous;
                _previous = default;
                if (Enabled && !_checking)
                {
                    var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    var click = new Click(NativeMethods.WindowFromPoint(data.pt), data.pt, data.time);
                    if (IsDoubleClick(first, click, WinForms.SystemInformation.DoubleClickTime,
                            WinForms.SystemInformation.DoubleClickSize))
                        _ = CheckDesktopAsync(first, click);
                    else
                        _previous = click;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("鼠标钩子异常: " + ex.Message);
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    internal static bool IsDoubleClick(Click first, Click second, int interval, System.Drawing.Size area) =>
        first.Window != IntPtr.Zero && first.Window == second.Window &&
        unchecked(second.Time - first.Time) <= interval &&
        Math.Abs(second.Point.X - first.Point.X) <= area.Width / 2 &&
        Math.Abs(second.Point.Y - first.Point.Y) <= area.Height / 2;

    private async Task CheckDesktopAsync(Click first, Click second)
    {
        _checking = true;
        try
        {
            // Explorer 的 UI Automation 查询可能等待跨进程响应，不能阻塞低级钩子。
            var empty = await Task.Run(() => IsEmptyDesktop(first, second));
            if (empty && Enabled && _hook != IntPtr.Zero)
                EmptyDesktopDoubleClicked?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.Warn("桌面命中检测失败: " + ex.Message);
        }
        finally { _checking = false; }
    }

    private static bool IsEmptyDesktop(Click first, Click second)
    {
        var window = first.Window;
        var root = NativeMethods.GetAncestor(window, NativeMethods.GA_ROOT);
        if (!NativeMethods.IsDesktopWindow(root)) return false;
        var view = NativeMethods.FindDesktopDefView();
        if (view == IntPtr.Zero || NativeMethods.GetAncestor(view, NativeMethods.GA_ROOT) != root) return false;
        if (NativeMethods.WindowFromPoint(first.Point) != window ||
            NativeMethods.WindowFromPoint(second.Point) != window) return false;

        var list = NativeMethods.FindWindowEx(view, IntPtr.Zero, "SysListView32", null);
        var surface = new DesktopSurface(root, NativeMethods.GetAncestor(view, NativeMethods.GA_PARENT), view, list);
        return surface.IsBackground(first, second, HitTest);
    }

    // 钩子和 UI Automation 均使用物理屏幕坐标，保留副屏负坐标，不再换算为 WPF 单位。
    private static ControlType? HitTest(POINT point) =>
        AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y))?.Current.ControlType;

    internal readonly record struct DesktopSurface(IntPtr Root, IntPtr Parent, IntPtr View, IntPtr List)
    {
        internal bool IsBackground(Click first, Click second, Func<POINT, ControlType?> hitTest)
        {
            var window = first.Window;
            if (window == IntPtr.Zero || window != second.Window) return false;
            // 隐藏图标列表后，壁纸或视图本身接收点击，仍能双击恢复。
            if (window == View || window == Parent || window == Root) return true;
            // 两次均须命中列表背景，排除列表项、图标文字和重命名编辑框。
            return window == List && hitTest(first.Point) == ControlType.List &&
                   (first.Point.Equals(second.Point) || hitTest(second.Point) == ControlType.List);
        }
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }
}
