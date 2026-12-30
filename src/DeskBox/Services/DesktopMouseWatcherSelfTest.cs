using System.Windows.Automation;
using DeskBox.Interop;
using static DeskBox.Services.DesktopMouseWatcher;

namespace DeskBox.Services;

internal static class DesktopMouseWatcherSelfTest
{
    internal static void Run(Action<string, bool, string> check)
    {
        var desktop = new DesktopSurface(Root: 1, Parent: 2, View: 3, List: 4);
        var first = new Click(desktop.List, new POINT(-2100, -100), 100);
        var second = new Click(desktop.List, new POINT(-2098, -99), 700);
        var area = new System.Drawing.Size(6, 4);
        check("桌面双击遵循系统间隔及范围，仅接受同一窗口",
            IsDoubleClick(first, second, 600, area) &&
            !IsDoubleClick(first, second, 599, area) &&
            !IsDoubleClick(first, second with { Point = new(-2096, -99) }, 600, area) &&
            !IsDoubleClick(first, second with { Window = 5 }, 600, area) &&
            !IsDoubleClick(default, default, 600, area), "");

        check("多屏双击沿用两次点击的物理屏幕坐标",
            desktop.IsBackground(first, second, p => p.Equals(first.Point) || p.Equals(second.Point)
                ? ControlType.List : null), "");
        ControlType?[] items = [ControlType.ListItem, ControlType.DataItem, ControlType.Text,
            ControlType.Image, ControlType.Edit, null];
        check("任一次点击命中图标、文字、编辑框或无法确认时不切换图标",
            items.All(type =>
                !desktop.IsBackground(first, second, p => p.Equals(first.Point) ? type : ControlType.List) &&
                !desktop.IsBackground(first, second, p => p.Equals(second.Point) ? type : ControlType.List)), "");

        bool ClickWindow(IntPtr window) => desktop.IsBackground(
            first with { Window = window }, second with { Window = window }, _ => null);
        check("隐藏图标列表后双击桌面视图或壁纸仍可恢复",
            ClickWindow(desktop.View) && ClickWindow(desktop.Parent) && ClickWindow(desktop.Root), "");
        check("任务栏和其它窗口双击保持原行为", !ClickWindow(5) && !ClickWindow(IntPtr.Zero), "");
    }
}
