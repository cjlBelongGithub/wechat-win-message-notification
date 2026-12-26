using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
using WxToastNotifier.Models;

namespace WxToastNotifier.Services;

/// <summary>
/// 通过 WinRT 的 ToastNotificationManager 把消息推送到系统通知中心（Toast）。
/// 与 PowerToys LightSwitch 同款实现：MSIX 打包下无需 app 通知 COM server 注册。
/// </summary>
public sealed class ToastService
{
    public Action<string>? Diagnostic { get; set; }
    public volatile bool StackedBannersEnabled;
    public Action<NewMessage, string?>? ShowStackedBanner { get; set; }
    public string? LastError { get; private set; }
    public volatile NotificationLayout Layout = NotificationLayout.GroupFirst;
    public volatile bool OverviewEnabled = false;
    private readonly object _overviewLock = new();
    private readonly MessageOverview _overview = new();

    public void AddToOverview(NewMessage msg)
    {
        lock (_overviewLock)
        {
            if (!OverviewEnabled) return;
            _overview.Add(msg);
            try
            {
                SendOverview(_overview, "overview");
            }
            catch (Exception ex) { LastOverviewError = ex.GetType().Name; return; }
            LastOverviewError = null;
        }
    }

    public string? LastOverviewError { get; private set; }

    private static void SendOverview(MessageOverview overview, string tag)
    {
        var xml = new Windows.Data.Xml.Dom.XmlDocument();
        xml.LoadXml(MessageRules.BuildOverviewXml(overview.Recent(), overview.Total));
        var toast = new ToastNotification(xml)
        {
            Tag = tag, Group = "overview", SuppressPopup = true
        };
        ToastNotificationManager.CreateToastNotifier().Show(toast);
    }

    public string? ShowOverviewPreview()
    {
        var sample = new MessageOverview();
        sample.Add(new NewMessage("demo1", "测试联系人", "你好", 0));
        sample.Add(new NewMessage("demo2", "测试成员", "会议开始了", 0, "测试群"));
        try { SendOverview(sample, "ovpreview"); return null; }
        catch (Exception ex) { return ex.GetType().Name; }
    }

    public void ClearOverview()
    {
        lock (_overviewLock)
        {
            _overview.Clear();
            try
            {
                ToastNotificationManager.History.Remove("overview", "overview");
                ToastNotificationManager.History.Remove("ovpreview", "overview");
                LastOverviewError = null;
            }
            catch (Exception ex) { LastOverviewError = ex.GetType().Name; }
        }
    }

    public void Show(NewMessage msg, string? avatarPath = null, bool diagnostics = false, bool stageImage = false)
    {
        try
        {
            var staged = false;
            string? stagedUri = null;
            if (!string.IsNullOrEmpty(avatarPath) && File.Exists(avatarPath) &&
                (stageImage || (!diagnostics && ToastImageStore.IsEncrypted(avatarPath))))
            {
                try { stagedUri = ToastImageStore.Stage(avatarPath); staged = true; }
                catch (Exception ex) { Diagnostic?.Invoke("通知头像临时副本创建失败（" + ex.GetType().Name + "）"); }
            }
            if (stageImage && !staged)
                throw new IOException("无法创建测试图片临时副本");
            var src = stagedUri ?? (string.IsNullOrEmpty(avatarPath) ? null :
                avatarPath.StartsWith("ms-appx:///", StringComparison.OrdinalIgnoreCase) ? avatarPath : ToImageSrc(avatarPath));
            var xml = new Windows.Data.Xml.Dom.XmlDocument();
            xml.LoadXml(MessageRules.BuildToastXml(msg, src, Layout));
            var notifier = ToastNotificationManager.CreateToastNotifier();
            var toast = new ToastNotification(xml)
            {
                Tag = Guid.NewGuid().ToString("N"),
                Group = "messages"
            };
            var customBanner = !diagnostics && StackedBannersEnabled && ShowStackedBanner != null &&
                notifier.Setting == NotificationSetting.Enabled;
            if (customBanner) toast.SuppressPopup = true;
            // 临时图片保留两天，通知在副本清理前过期。
            if (staged) toast.ExpirationTime = DateTimeOffset.Now.AddDays(1);
            toast.Failed += (_, args) => Diagnostic?.Invoke("通知平台异步失败：" + args.ErrorCode);
            if (diagnostics)
            {
                var sourceKind = src == null ? "无图片" :
                    src.StartsWith("ms-appdata:", StringComparison.OrdinalIgnoreCase) ? "ms-appdata" :
                    src.StartsWith("ms-appx:", StringComparison.OrdinalIgnoreCase) ? "ms-appx" :
                    src.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? "file" : "其他路径";
                var size = avatarPath != null && File.Exists(avatarPath) ? new FileInfo(avatarPath).Length : 0;
                Diagnostic?.Invoke($"通知图片诊断：来源={sourceKind}，布局=左侧，文件字节={size}，通知设置={notifier.Setting}");
            }
            notifier.Show(toast);
            if (customBanner) ShowStackedBanner?.Invoke(msg, avatarPath);
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.GetType().Name;
        }
    }

    /// <summary>
    /// 打包应用的 Toast 图片只支持 ms-appx / ms-appdata / http(s)，file:/// 会被静默丢弃。
    /// 缓存放在 LocalFolder 下时转换为 ms-appdata:///local/...；否则退回 file://（非打包场景）。
    /// </summary>
    private static string? ToImageSrc(string path)
    {
        if (!File.Exists(path)) return null;

        try
        {
            var localRoot = Windows.Storage.ApplicationData.Current.LocalFolder.Path;
            if (path.StartsWith(localRoot, StringComparison.OrdinalIgnoreCase))
            {
                var rel = path[localRoot.Length..].TrimStart('\\', '/').Replace('\\', '/');
                return "ms-appdata:///local/" + rel;
            }
        }
        catch
        {
            // 非打包运行时没有 ApplicationData，走 file:// 兜底
        }

        return new Uri(path).AbsoluteUri;
    }
}
