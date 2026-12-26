using System.Text.Json;
using System.Text.Json.Serialization;

namespace WxToastNotifier.Models;

/// <summary>顺序与界面下拉框一致。</summary>
public enum NotifyMode { FollowWeChat, All, None }

/// <summary>应用配置，保存在可执行文件旁的 config.json。</summary>
public enum NotificationLayout { GroupFirst, SenderAndGroup, Original }

public sealed class AppConfig
{
    public NotificationLayout NotificationLayout { get; set; } = NotificationLayout.GroupFirst;
    public bool OverviewEnabled { get; set; } = false;
    public bool StackedBannersEnabled { get; set; } = false;
    /// <summary>微信 db_storage 目录；留空 = 自动检测当前登录账号（推荐）。</summary>
    public string DbStorage { get; set; } = "";

    /// <summary>用户从候选账号中明确选择的目录；留空表示自动选择。</summary>
    public string SelectedDbStorage { get; set; } = "";

    /// <summary>微信 4.1+ passphrase，64 位 hex 或 32 字节原文；与 KeysFile 二选一。</summary>
    public string? Passphrase { get; set; }

    /// <summary>既有 all_keys.json 路径（由 Python 提取工具生成）。</summary>
    public string? KeysFile { get; set; }

    /// <summary>打开应用后自动开始监听；微信未启动时等它启动。</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>单聊提醒方式。</summary>
    public NotifyMode DirectMode { get; set; } = NotifyMode.FollowWeChat;

    /// <summary>群聊提醒方式。</summary>
    public NotifyMode GroupMode { get; set; } = NotifyMode.FollowWeChat;

    /// <summary>首次运行时是否已经默认开启过开机自启（之后尊重用户的开关）。</summary>
    public bool BootConfigured { get; set; }

    public static string GetDefaultConfigPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WxToastNotifier",
        "config.json");

    public static AppConfig Load(string? path = null)
    {
        path ??= GetDefaultConfigPath();
        if (File.Exists(path))
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize(json, AppConfigJsonContext.Default.AppConfig) ?? new AppConfig();
        }
        return new AppConfig();
    }

    public void Save(string? path = null)
    {
        path ??= GetDefaultConfigPath();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, AppConfigJsonContext.Default.AppConfig));
    }

    /// <summary>
    /// 自动定位微信 db_storage。保留此方法供旧调用方使用；多候选时返回最近活动的候选。
    /// </summary>
    public static string TryAutoDetectDbStorage()
    {
        return DiscoverDbStorageCandidates().OrderByDescending(c => c.LastActivity).FirstOrDefault()?.Path ?? "";
    }

    public sealed record DbStorageCandidate(string Path, string AccountId, DateTime LastActivity, int DatabaseCount)
    {
        public string DisplayName => $"{AccountId}（最近活动：{LastActivity:yyyy-MM-dd HH:mm}，数据库 {DatabaseCount} 个）";
    }

    /// <summary>返回所有可读的候选账号；单个目录损坏或无权限时跳过。</summary>
    public static IReadOnlyList<DbStorageCandidate> DiscoverDbStorageCandidates()
    {
        var result = new List<DbStorageCandidate>();
        IEnumerable<string> roots;
        try { roots = CandidateRoots().Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); }
        catch { return result; }

        foreach (var root in roots)
        {
            IEnumerable<string> accountDirs;
            try { accountDirs = Directory.EnumerateDirectories(root).ToList(); }
            catch { continue; }
            foreach (var accountDir in accountDirs)
            {
                var db = Path.Combine(accountDir, "db_storage");
                if (!Directory.Exists(db)) continue;
                try
                {
                    var files = Directory.EnumerateFiles(db, "*.db", SearchOption.AllDirectories)
                        .Where(f => !f.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) &&
                                    !f.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (files.Count == 0) continue;
                    var latest = files.Select(FileActivityTime).Concat(
                        files.SelectMany(f => new[] { f + "-wal", f + "-shm" }).Select(FileActivityTime))
                        .DefaultIfEmpty(DateTime.MinValue).Max();
                    var accountId = new DirectoryInfo(accountDir).Name;
                    result.Add(new DbStorageCandidate(db, accountId, latest, files.Count));
                }
                catch { }
            }
        }
        return result.GroupBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(c => c.LastActivity).First())
            .OrderByDescending(c => c.LastActivity).ToList();
    }

    public static bool IsValidDbStorage(string path)
    {
        try
        {
            return Directory.Exists(path) && Directory.EnumerateFiles(path, "*.db", SearchOption.AllDirectories).Any();
        }
        catch { return false; }
    }

    private static DateTime FileActivityTime(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTime(path) : DateTime.MinValue; }
        catch { return DateTime.MinValue; }
    }

    /// <summary>默认位置是「文档\xwechat_files」；改过存储位置的，微信会记在 %APPDATA% 的 ini 里。</summary>
    private static IEnumerable<string> CandidateRoots()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        yield return Path.Combine(docs, "xwechat_files");

        var iniDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Tencent", "xwechat", "config");
        if (!Directory.Exists(iniDir)) yield break;

        foreach (var ini in Directory.EnumerateFiles(iniDir, "*.ini"))
        {
            string dir;
            try { dir = File.ReadAllText(ini).Trim(); }
            catch (Exception) { continue; }
            if (Directory.Exists(dir)) yield return Path.Combine(dir, "xwechat_files");
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppConfig))]
internal partial class AppConfigJsonContext : JsonSerializerContext
{
}
