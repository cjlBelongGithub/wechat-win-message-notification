using System.Xml.Linq;
using WxToastNotifier.Models;
using WxToastNotifier.Services;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception("失败：" + name);
    Console.WriteLine("通过：" + name);
}

var imageSession = new SessionRecord("wxid_image", 100, 3, 1, null, null, null, 1, false);
Check(MessageRules.HasDisplayableContent(imageSession) &&
      MessageRules.Compose(imageSession, new Dictionary<string, ContactEntry>()).Content == "[图片]",
      "空摘要图片消息");
Check(!MessageRules.HasDisplayableContent(imageSession with { LastMsgType = 1 }),
      "空摘要普通消息");
var stickerSession = imageSession with { LastMsgType = 47 };
Check(MessageRules.HasDisplayableContent(stickerSession) &&
      MessageRules.Compose(stickerSession, new Dictionary<string, ContactEntry>()).Content == "[表情包]",
      "空摘要表情包");
Check(MessageRules.Compose(stickerSession with { Summary = "<msg><emoji /></msg>" },
      new Dictionary<string, ContactEntry>()).Content == "[表情包]", "表情包摘要规范化");

Check(MessageRules.IsGroup("room@chatroom") && !MessageRules.IsGroup("wxid_a"), "区分群聊");
Check(MessageRules.AvatarUri("http://wx.qlogo.cn/a")?.Scheme == "https" &&
      MessageRules.AvatarUri("file:///a") == null, "头像地址使用 HTTPS");
Check(MessageRules.IsMuted("wxid_a", null, 0x200), "单聊勿扰位");
Check(!MessageRules.IsMuted("wxid_a", null, 0), "单聊正常");
Check(MessageRules.IsMuted("room@chatroom", 0, 0), "群聊勿扰");
Check(!MessageRules.IsMuted("room@chatroom", 1, 0x200), "群聊忽略单聊位");
Check(MessageRules.ShouldSkip(NotifyMode.FollowWeChat, true), "跟随勿扰");
Check(!MessageRules.ShouldSkip(NotifyMode.All, true) && MessageRules.ShouldSkip(NotifyMode.None, false), "独立提醒模式");
Check(!MessageRules.ShouldNotifyDirection(true, true) &&
      !MessageRules.ShouldNotifyDirection(null, false) &&
      MessageRules.ShouldNotifyDirection(null, true) &&
      MessageRules.ShouldNotifyDirection(false, false), "消息方向与未读回退");
var stats = new MessageOverview();
for (var i = 0; i < 6; i++) stats.Add(new NewMessage($"id{i}", $"联系人{i}", "消息", i));
stats.Add(new NewMessage("id0", "联系人0", "更新", 10));
Check(stats.Total == 7 && stats.Recent().Count == 5 &&
      stats.Recent()[0].Username == "id0" && stats.Recent()[0].Count == 2 &&
      stats.Recent()[0].Preview == "更新", "概览计数与最近会话");
stats.Clear();
Check(stats.Total == 0 && stats.Recent().Count == 0, "清空概览");
var contacts = new Dictionary<string, ContactEntry>
{
    ["room@chatroom"] = new("room@chatroom", "项目群", null, null, null),
    ["wxid_a"] = new("wxid_a", "小明", "同事", null, null)
};
var session = new SessionRecord("room@chatroom", 100, 1, 1, "wxid_a: 你好", "wxid_a", "小明", 1, false);
var message = MessageRules.Compose(session, contacts);
Check(message.DisplayName == "同事" && message.GroupName == "项目群" && message.Content == "你好", "群消息发件人和群名");
Check(MessageRules.Compose(session with { LastSender = null }, contacts).DisplayName == "同事", "从摘要识别群发件人");
var xml = XDocument.Parse(MessageRules.BuildToastXml(message with { Content = "<消息>&" }, "ms-appdata:///local/avatar.png", NotificationLayout.Original));
Check(xml.Descendants("text").First().Value == "同事" && xml.ToString().Contains("项目群"), "通知标题和群名");
Check(xml.Root?.Attribute("activationType")?.Value == "protocol" &&
      xml.Root.Attribute("launch")?.Value == MessageRules.OpenWeChatUri, "通知点击打开微信");
Check(xml.Descendants("text").Last().Value == "<消息>&" && xml.Descendants("image").Any(), "XML 转义和头像");
var overview = XDocument.Parse(MessageRules.BuildOverviewXml(
    [new OverviewEntry("room@chatroom", "项目群 / 小明", "<你好>", 2, 100)], 2));
Check(overview.Descendants("text").First().Value.Contains("2 条") &&
      overview.Descendants("audio").First().Attribute("silent")?.Value == "true", "静默概览");
Check(overview.Root?.Attribute("launch")?.Value == MessageRules.OpenWeChatUri, "概览点击打开微信");

var watchRoot = Directory.CreateTempSubdirectory("wx-watcher-test-").FullName;
var sessionDir = Path.Combine(watchRoot, "session");
var contactDir = Path.Combine(watchRoot, "contact");
Directory.CreateDirectory(sessionDir);
Directory.CreateDirectory(contactDir);
var wal = Path.Combine(sessionDir, "session.db-wal");
try
{
    using var watcher = new DatabaseChangeWatcher(watchRoot, Console.WriteLine);
    File.WriteAllText(wal, "test");
    Check(await watcher.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None), "WAL 文件事件");
    using var cancel = new CancellationTokenSource();
    cancel.Cancel();
    try
    {
        await watcher.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        throw new Exception("取消等待失败");
    }
    catch (OperationCanceledException) { Console.WriteLine("通过：取消监听等待"); }
}
finally
{
    if (File.Exists(wal)) File.Delete(wal);
    Directory.Delete(sessionDir);
    Directory.Delete(contactDir);
    Directory.Delete(watchRoot);
}

var layoutMessage = new NewMessage("room@chatroom", "Alice", "<hello>&", 0, "Team");
foreach (var layout in Enum.GetValues<NotificationLayout>())
{
    var doc = XDocument.Parse(MessageRules.BuildToastXml(layoutMessage, null, layout));
    var lines = doc.Descendants("text").Select(t => t.Value).ToArray();
    var expected = layout switch {
        NotificationLayout.GroupFirst => new[] { "Team", "Alice：<hello>&" },
        NotificationLayout.SenderAndGroup => new[] { "Alice · Team", "<hello>&" },
        _ => new[] { "Alice", "群聊 · Team", "<hello>&" }
    };
    Check(lines.SequenceEqual(expected), "Group layout " + layout);
    var direct = XDocument.Parse(MessageRules.BuildToastXml(layoutMessage with { GroupName = null }, null, layout));
    Check(direct.Descendants("text").Select(t => t.Value).SequenceEqual(new[] { "Alice", "<hello>&" }),
        "Direct layout " + layout);
}
var defaults = System.Text.Json.JsonSerializer.Deserialize<AppConfig>("{}");
Check(defaults?.NotificationLayout == NotificationLayout.GroupFirst, "Old config uses group-first default");
var configPath = Path.Combine(watchRoot + "-layout.json");
try {
    var config = new AppConfig { NotificationLayout = NotificationLayout.SenderAndGroup };
    config.Save(configPath);
    Check(AppConfig.Load(configPath).NotificationLayout == NotificationLayout.SenderAndGroup, "Layout persisted");
} finally { if (File.Exists(configPath)) File.Delete(configPath); }
