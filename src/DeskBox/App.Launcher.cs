using System.Windows.Interop;
using System.Windows.Threading;
using DeskBox.Interop;
using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox;

public partial class App
{
    private bool _launcherMode;
    private LauncherWindow? _launcher;
    private WindowsKeyLauncher? _winKey;
    private LauncherCatalog _launcherCatalog = new(Array.Empty<LaunchEntry>(), Array.Empty<LaunchEntry>());
    private DispatcherTimer? _launcherRefresh;
    private DispatcherTimer? _launcherDebounce;
    private bool _launcherScanning;
    private bool _launcherScanPending;
    private int _launcherCatalogRevision;
    private readonly Dictionary<string, FileSystemWatcher> _launcherWatchers = new(StringComparer.OrdinalIgnoreCase);

    private void StartLauncher(bool firstRun, string[] args)
    {
        _launcher = new LauncherWindow(_config);
        _launcher.IsVisibleChanged += (_, _) =>
        {
            if (!_launcher.IsVisible) _taskbar?.RestoreFullscreen(new WindowInteropHelper(_launcher).Handle);
        };
        _launcher.ConfigChanged += LauncherConfigChanged;
        _launcher.UsageChanged += () =>
        {
            RefreshLauncher();
            ScheduleSave();
        };
        _launcher.ShortcutDeleted += RemoveLauncherShortcut;
        _launcher.SettingsRequested += () => ShowSettings(_launcher);
        RefreshLauncher();
        WatchLauncher();
        _startupComplete = true;
        RestoreStartupPriority();
        LogStartupStage("开始面板已就绪");
        StartupTrace.EndStartupAfter(TimeSpan.FromSeconds(2));
        FinishStartupWork(firstRun, args);
    }

    private void PreviewLauncher()
    {
        _config = Models.ConfigStore.Load();
        ThemeManager.Apply(_config.Theme);
        _launcher = new LauncherWindow(_config, preview: true);
        _launcher.ConfigChanged += () =>
        {
            _launcherCatalogRevision++;
            RefreshLauncher();
            RequestLauncherScan();
        };
        _launcher.UsageChanged += RefreshLauncher;
        _launcher.ShortcutDeleted += RemoveLauncherShortcut;
        _launcher.Closed += (_, _) => Shutdown();
        RefreshLauncher();
        WatchLauncher();
        _launcher.Open();
    }

    private void WatchLauncher()
    {
        _launcherDebounce = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _launcherDebounce.Tick += async (_, _) =>
        {
            _launcherDebounce.Stop();
            await ScanLauncherAsync();
        };
        var checks = 0;
        _launcherRefresh = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _launcherRefresh.Tick += (_, _) =>
        {
            if (_launcher is { IsVisible: false }) _taskbar?.RestoreFullscreen();
            if (++checks % 8 == 0) RequestLauncherScan();
        };
        _launcherRefresh.Start();
        RefreshLauncherWatchers();
        RequestLauncherScan();
    }

    private void OpenLauncher()
    {
        if (_exiting || _launcher is null) return;
        _launcher.Open();
    }

    private async void ToggleLauncher(IntPtr source)
    {
        if (_exiting || _launcher is null) return;
        if (_launcher.IsVisible && _launcher.IsSessionActive)
        {
            _launcher.Hide();
            return;
        }

        _launcher.Open(source);
        if (!DesktopTaskbar.IsFullscreen(source)) return;

        var handle = new WindowInteropHelper(_launcher).Handle;
        // 全屏切换时 WPF 的 IsActive 可能早于系统前台变化。只在原窗口仍占前台时重试。
        if (NativeMethods.GetForegroundWindow() == source)
        {
            await Task.Delay(80);
            if (_exiting || !_launcher.IsVisible) return;
            if (NativeMethods.GetForegroundWindow() == source) NativeMethods.SetForegroundWindow(handle);
        }
        if (NativeMethods.GetForegroundWindow() == handle)
            (_taskbar ??= new DesktopTaskbar()).ShowForLauncher(source);
    }

    private void RefreshWinKey()
    {
        if (_config.LauncherHotkeyEnabled)
        {
            if (_winKey is not null) return;
            _winKey = WindowsKeyLauncher.TryRegister(ToggleLauncher);
            if (_winKey is null)
                _tray?.ShowInfo("简桌快捷键不可用", "无法注册 Win + `，请检查快捷键冲突。双击托盘图标仍可打开简桌。");
            else
                Log.Info("开始面板已注册快捷键 Win + `。");
        }
        else
        {
            _winKey?.Dispose();
            _winKey = null;
        }
    }

    private void LauncherConfigChanged()
    {
        _launcherCatalogRevision++;
        RefreshLauncher();
        RefreshLauncherWatchers();
        RequestLauncherScan();
        ScheduleSave();
    }

    private void RefreshLauncher()
    {
        if (_launcher is null) return;
        if (LauncherGroupBoard.AssignSlots(_config.Boxes) && _ownsConfig) ScheduleSave();
        _launcher.SetSections(_launcherCatalog.Sections(_config));
    }

    private void RemoveLauncherShortcut(string path)
    {
        _launcherCatalogRevision++;
        _launcherCatalog = _launcherCatalog.WithoutPath(path);
        IconCache.Invalidate(path);
        RequestLauncherScan();
    }

    private void RequestLauncherScan()
    {
        if (_exiting || _launcherDebounce is null) return;
        _launcherScanPending = true;
        _launcherDebounce.Stop();
        _launcherDebounce.Start();
    }

    private async Task ScanLauncherAsync()
    {
        if (_exiting || _launcherScanning || !_launcherScanPending) return;
        _launcherScanning = true;
        _launcherScanPending = false;
        var revision = _launcherCatalogRevision;
        try
        {
            var references = VirtualGroups.References(_config).Select(entry => entry.Path).ToArray();
            var legacyFolders = _config.Boxes.Where(box => !box.IsVirtual)
                .Select(box => LauncherCatalog.LegacyBoxFolder(box, _config)).ToArray();
            var catalog = await LauncherCatalog.ScanAsync(_shell, _config.EffectiveBoxRoot, _config.ShowHiddenFiles,
                references, legacyFolders);
            if (_exiting || revision != _launcherCatalogRevision) return;
            var restored = catalog.RestoreRewrittenShortcuts(_config);
            if (_ownsConfig)
            {
                var pruned = catalog.PruneMissingReferences(_config, _launcherCatalog);
                var merged = catalog.MergeGroupShortcutCopies(_config);
                if (restored || pruned || merged) ScheduleSave();
            }
            _launcherCatalog = catalog;
            RefreshLauncherWatchers();
            RefreshLauncher();
        }
        catch (Exception ex) { Log.Warn("刷新开始面板失败: " + ex.Message); }
        finally
        {
            _launcherScanning = false;
            if (_launcherScanPending && !_exiting) _launcherDebounce?.Start();
        }
    }

    private void RefreshLauncherWatchers()
    {
        if (_exiting) return;
        var programs = LauncherCatalog.ProgramsFolders().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var roots = VirtualGroups.References(_config)
            .Where(entry => !VirtualGroups.IsShell(entry.Path))
            .Select(entry => Path.GetDirectoryName(entry.Path))
            .Concat(new[] { _shell.DesktopPath, _shell.PublicDesktopPath }).Concat(programs)
            .Where(Directory.Exists).Select(path => path!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var root in _launcherWatchers.Keys.Where(root => !roots.Contains(root)).ToArray())
        {
            _launcherWatchers[root].Dispose();
            _launcherWatchers.Remove(root);
        }
        foreach (var root in roots.Where(root => !_launcherWatchers.ContainsKey(root)))
        {
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = programs.Contains(root),
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                };
                watcher.Created += LauncherFilesChanged;
                watcher.Changed += LauncherFilesChanged;
                watcher.Deleted += LauncherFilesChanged;
                watcher.Renamed += LauncherFilesChanged;
                watcher.Error += (_, _) => Dispatcher.BeginInvoke(() =>
                {
                    if (_launcherWatchers.Remove(root, out var failed)) failed.Dispose();
                    RequestLauncherScan();
                });
                watcher.EnableRaisingEvents = true;
                _launcherWatchers.Add(root, watcher);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                watcher?.Dispose();
                Log.Warn("监听面板项目失败: " + ex.Message);
            }
        }
    }

    private void LauncherFilesChanged(object sender, FileSystemEventArgs args) => Dispatcher.BeginInvoke(() =>
    {
        if (_exiting) return;
        _launcherCatalogRevision++;
        if (args is RenamedEventArgs rename)
        {
            IconCache.Invalidate(rename.OldFullPath);
            if (LauncherCatalog.RenameReference(_config, rename.OldFullPath, rename.FullPath))
                LauncherConfigChanged();
        }
        IconCache.Invalidate(args.FullPath);
        RequestLauncherScan();
    });

    private void StopLauncher()
    {
        _winKey?.Dispose();
        _launcherRefresh?.Stop();
        _launcherDebounce?.Stop();
        foreach (var watcher in _launcherWatchers.Values) watcher.Dispose();
        _launcherWatchers.Clear();
    }
}
