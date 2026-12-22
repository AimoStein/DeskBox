using System.Runtime.InteropServices;

namespace DeskBox.Services;

/// <summary>通过系统自带的 ADO 提供程序查询 Windows Search 本地文件索引。</summary>
internal static class WindowsSearch
{
    private static readonly SemaphoreSlim QueryGate = new(1, 1);
    private const int Limit = 32;

    // 设置页不一定收录在文件索引中。只使用已知的系统 URI，不把搜索词当作命令。
    private static readonly (string Name, string Page, string Keywords)[] Settings =
    [
        ("显示设置", "display", "分辨率 亮度 缩放 显示器 屏幕 HDR"),
        ("声音", "sound", "音量 扬声器 耳机 麦克风 音频"),
        ("蓝牙和设备", "bluetooth", "Bluetooth"),
        ("网络和 Internet", "network", "网络连接 以太网"),
        ("Wi-Fi", "network-wifi", "无线网络 wifi"),
        ("代理", "network-proxy", "proxy"),
        ("电源和电池", "powersleep", "睡眠 电源管理"),
        ("存储", "storagesense", "磁盘 空间"),
        ("系统信息", "about", "关于 设备名称 电脑配置"),
        ("通知", "notifications", "勿扰"),
        ("剪贴板", "clipboard", "剪切板"),
        ("个性化", "personalization", "外观"),
        ("背景", "personalization-background", "壁纸 桌面背景"),
        ("颜色", "colors", "深色模式 浅色模式"),
        ("任务栏", "taskbar", "隐藏任务栏"),
        ("开始菜单", "personalization-start", "开始屏幕"),
        ("已安装的应用", "appsfeatures", "卸载程序 应用和功能"),
        ("默认应用", "defaultapps", "默认浏览器 文件关联"),
        ("启动应用", "startupapps", "开机启动 自启动"),
        ("鼠标", "mousetouchpad", "指针"),
        ("打印机和扫描仪", "printers", "打印"),
        ("语言和区域", "regionlanguage", "键盘 输入法"),
        ("日期和时间", "dateandtime", "时区"),
        ("登录选项", "signinoptions", "密码 PIN 指纹"),
        ("隐私和安全性", "privacy", "权限"),
        ("Windows 安全中心", "windowsdefender", "防火墙 病毒防护"),
        ("Windows 更新", "windowsupdate", "检查更新 系统更新"),
        ("搜索 Windows", "cortana-windowssearch", "搜索索引 索引选项"),
    ];

    internal static IEnumerable<LaunchEntry> FindSettings(string query) =>
        Settings.Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .Select(s => new LaunchEntry("ms-settings:" + s.Page, s.Name));

    internal static async Task<LaunchEntry[]?> FindFilesAsync(string query, CancellationToken token)
    {
        if (query.Length is 0 or > 256 || query.Any(char.IsControl)) return [];
        // ADO 是同步接口。快速输入只保留最后一个等待中的请求。
        await QueryGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ReadIndex(query, token), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidCastException)
        {
            // Windows Search 可被用户关闭。应用和设置仍可正常搜索。
            return null;
        }
        finally { QueryGate.Release(); }
    }

    private static LaunchEntry[]? ReadIndex(string query, CancellationToken token)
    {
        if (Type.GetTypeFromProgID("ADODB.Connection") is not { } type ||
            Activator.CreateInstance(type) is not { } connection) return null;
        dynamic db = connection;
        try
        {
            db.ConnectionTimeout = 3;
            db.CommandTimeout = 4;
            db.Open("Provider=Search.CollatorDSO.1;Extended Properties='Application=Windows';");
            var entries = new List<LaunchEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Read(NameCondition(query), Limit);
            if (entries.Count < Limit && query.Length >= 2 && query.Any(char.IsLetterOrDigit))
            {
                // 文件名优先。正文结果只取文档，沿用索引的相关度排序。
                try
                {
                    Read($"System.Kind = 'document' AND FREETEXT(System.Search.Contents, '{Escape(query)}')", 8);
                }
                catch (COMException) { /* 部分索引不支持正文查询，保留文件名结果。 */ }
            }
            return entries.ToArray();

            void Read(string condition, int count)
            {
                token.ThrowIfCancellationRequested();
                var sql = $"SELECT TOP {count} System.ItemUrl FROM SystemIndex WHERE SCOPE='file:' AND " +
                    condition + " ORDER BY System.Search.Rank DESC, System.DateModified DESC";
                dynamic rows = db.Execute(sql);
                try
                {
                    if (rows.EOF) return;
                    object[,] values = rows.GetRows();
                    for (var i = 0; i < values.GetLength(1) && entries.Count < Limit; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (values[0, i] is not string url || LocalPath(url) is not { } path ||
                            !seen.Add(path) || !FsUtil.PathExists(path)) continue;
                        entries.Add(LaunchEntry.FromPath(path));
                    }
                }
                finally { Marshal.ReleaseComObject(rows); }
            }
        }
        finally { Marshal.ReleaseComObject(connection); }
    }

    private static string Escape(string text) => text.Replace("'", "''");

    internal static string NameCondition(string query)
    {
        // 短前缀走索引分词，避免对单个字母进行昂贵的全表子串匹配。
        if (query.Length <= 2 && query.All(char.IsAsciiLetterOrDigit))
            return $"CONTAINS(System.FileName, '\"{query}*\"')";
        var literal = Escape(query).Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
        return $"System.FileName LIKE '%{literal}%'";
    }

    internal static string? LocalPath(string url)
    {
        // ItemPathDisplay 可能是本地化的虚拟目录名，ItemUrl 才包含真实路径。
        if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
        var path = url[5..];
        if (path.StartsWith("///", StringComparison.Ordinal) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            path = uri.LocalPath;
        path = path.Replace('/', '\\');
        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' ? path : null;
    }
}
