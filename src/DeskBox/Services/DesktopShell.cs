using System.IO;
using Microsoft.Win32;
using DeskBox.Interop;

namespace DeskBox.Services;

/// <summary>负责与「桌面」这个系统对象打交道：图标显隐、桌面条目枚举。</summary>
public sealed class DesktopShell
{
    // 路径解析会走 shell（SHGetFolderPath），开机时可能几十毫秒；放到第一次真正用到时再解析，
    // 别让它在 App 构造阶段挡住盒子。
    private readonly Lazy<string> _desktopPath;
    private readonly Lazy<string> _publicDesktopPath;

    public DesktopShell(string? desktopPath = null, string? publicDesktopPath = null)
    {
        _desktopPath = new Lazy<string>(() => desktopPath ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        _publicDesktopPath = new Lazy<string>(() => publicDesktopPath ?? (desktopPath is null
            ? Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) : ""));
    }

    public string DesktopPath => _desktopPath.Value;

    public string PublicDesktopPath => _publicDesktopPath.Value;

    /// <summary>桌面图标当前是否可见（读取资源管理器自己的设置）。</summary>
    public bool IconsVisible
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
                var value = key?.GetValue("HideIcons");
                return value is not int i || i == 0;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>切换系统桌面图标显示，用的是资源管理器自己的菜单命令，不写坏系统设置。</summary>
    public bool ToggleIcons()
    {
        var defView = NativeMethods.FindDesktopDefView();
        if (defView == IntPtr.Zero || NativeMethods.ClassNameOf(defView) != "SHELLDLL_DefView" ||
            NativeMethods.ClassNameOf(NativeMethods.GetAncestor(defView, NativeMethods.GA_ROOT)) is not ("Progman" or "WorkerW"))
        {
            Log.Warn("未找到桌面图标视图，无法切换图标显示。");
            return false;
        }

        var visible = IconsVisible;
        if (NativeMethods.SendMessageTimeout(defView, NativeMethods.WM_COMMAND, NativeMethods.CMD_TOGGLE_DESKTOP_ICONS,
                IntPtr.Zero, NativeMethods.SMTO_ABORTIFHUNG, 1000, out _) == IntPtr.Zero)
        {
            Log.Warn("Explorer 未响应桌面图标显隐命令。");
            return false;
        }

        // 给 Explorer 留出同步设置的时间，不重复发送可能反转结果的切换命令。
        for (var retry = 0; retry <= 20; retry++)
        {
            if (IconsVisible != visible) return true;
            if (retry < 20) Thread.Sleep(25);
        }
        Log.Warn("Explorer 未更改桌面图标显隐设置。");
        return false;
    }

    public bool SetIconsVisible(bool visible)
    {
        if (IconsVisible == visible)
        {
            return true;
        }

        return ToggleIcons();
    }

    /// <summary>枚举桌面上的条目（不含我们的盒子根目录与 desktop.ini）。</summary>
    public List<string> EnumerateItems(string excludeFolder, bool includeHidden)
    {
        var result = new List<string>();
        var excluded = Normalize(excludeFolder);

        var desktopItems = EnumerateSafe(DesktopPath);
        if (!string.IsNullOrEmpty(PublicDesktopPath)) desktopItems = desktopItems.Concat(EnumerateSafe(PublicDesktopPath));
        foreach (var path in desktopItems.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (excluded.Length > 0 && string.Equals(Normalize(path), excluded, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!includeHidden && FsUtil.IsHiddenOrSystem(path))
            {
                continue;
            }

            result.Add(path);
        }

        result.Sort((a, b) =>
        {
            var aDir = Directory.Exists(a);
            var bDir = Directory.Exists(b);
            if (aDir != bDir)
            {
                return aDir ? -1 : 1;
            }

            return string.Compare(Path.GetFileName(a), Path.GetFileName(b), StringComparison.CurrentCultureIgnoreCase);
        });

        return result;
    }

    private static IEnumerable<string> EnumerateSafe(string directory)
    {
        try
        {
            return Directory.GetFileSystemEntries(directory);
        }
        catch (Exception ex)
        {
            Log.Warn($"枚举桌面失败: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
