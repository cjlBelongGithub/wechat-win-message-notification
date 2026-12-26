using System.Security;
using System.Text.RegularExpressions;
using WxToastNotifier.Models;

namespace WxToastNotifier.Services;

/// <summary>不依赖 Windows API 的判定与排版规则。</summary>
public static class MessageRules
{
    public const string OpenWeChatUri = "wx-notifier-wechat://open/";
    public static bool IsGroup(string username) => username.EndsWith("@chatroom", StringComparison.Ordinal);

    public static Uri? AvatarUri(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme == Uri.UriSchemeHttps) return uri;
        if (uri.Scheme != Uri.UriSchemeHttp) return null;
        // 微信联系人可能保存 HTTP 地址，优先尝试同地址的 HTTPS。
        return new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = uri.IsDefaultPort ? -1 : uri.Port }.Uri;
    }

    public static bool ShouldNotifyDirection(bool? fromSelf, bool unreadIncreased) =>
        fromSelf == false || (fromSelf == null && unreadIncreased);

    public static bool HasDisplayableContent(SessionRecord session) =>
        !string.IsNullOrWhiteSpace(session.Summary) || session.LastMsgType is 3 or 47;

    private static string DisplayContent(SessionRecord session)
    {
        if (session.LastMsgType == 47) return "[表情包]";
        if (string.IsNullOrWhiteSpace(session.Summary) && session.LastMsgType == 3) return "[图片]";
        return session.Summary ?? "";
    }

    public static string? GroupSender(SessionRecord session)
    {
        if (!string.IsNullOrWhiteSpace(session.LastSender)) return session.LastSender;
        var match = Regex.Match(session.Summary ?? "", @"^(wxid_[\w-]+):\s*");
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>单聊免打扰位：contact.flag 的 0x200。</summary>
    public const long DirectMuteBit = 0x200;

    /// <summary>
    /// 单聊和群聊用的是两个不同字段，不能混着判断：
    /// 群聊看 chat_room_notify（0 = 免打扰，1 = 正常提醒）；单聊看 flag 的 0x200 位。
    /// 字段缺失时按「未免打扰」处理，宁可多提醒也不漏消息。
    /// </summary>
    public static bool IsMuted(string username, long? chatRoomNotify, long flag) =>
        IsGroup(username) ? chatRoomNotify == 0 : (flag & DirectMuteBit) != 0;

    /// <summary>按用户选择的提醒方式决定是否跳过。</summary>
    public static bool ShouldSkip(NotifyMode mode, bool muted) => mode switch
    {
        NotifyMode.All => false,
        NotifyMode.None => true,
        _ => muted,
    };

    public static bool IsMessageShard(string fileName) => Regex.IsMatch(fileName, @"^message_\d+\.db$");

    public static IEnumerable<string> SelfCandidates(string accountDirName)
    {
        if (string.IsNullOrEmpty(accountDirName)) yield break;
        yield return accountDirName;
        var i = accountDirName.LastIndexOf('_');
        if (i > 0) yield return accountDirName[..i];
    }

    /// <summary>把会话记录翻译成通知：单聊标题是对方备注名；群聊标题是发言人，并带群名。</summary>
    public static NewMessage Compose(SessionRecord s, IReadOnlyDictionary<string, ContactEntry> contacts)
    {
        contacts.TryGetValue(s.Username, out var chat);
        var chatName = chat?.DisplayName ?? s.Username;
        var summary = DisplayContent(s);

        if (!IsGroup(s.Username))
            return new NewMessage(s.Username, chatName, summary, s.LastTimestamp);

        ContactEntry? member = null;
        var senderId = GroupSender(s);
        if (!string.IsNullOrEmpty(senderId)) contacts.TryGetValue(senderId, out member);

        var sender = FirstNonBlank(member?.Remark, s.LastSenderDisplayName, member?.NickName) ?? "群成员";
        var content = StripSenderPrefix(summary, senderId, s.LastSenderDisplayName, member?.Remark, member?.NickName);
        if (string.IsNullOrWhiteSpace(content) && s.LastMsgType == 3) content = "[图片]";
        var groupName = chat == null || chatName == s.Username ? "未命名群聊" : chatName;
        return new NewMessage(s.Username, sender, content, s.LastTimestamp, groupName);
    }

    /// <summary>群摘要常带「发送人:\n」前缀，发送人已经在标题里，去掉。</summary>
    public static string StripSenderPrefix(string summary, params string?[] names)
    {
        foreach (var n in names)
        {
            if (string.IsNullOrEmpty(n)) continue;
            foreach (var sep in new[] { ":", "：" })
                if (summary.StartsWith(n + sep, StringComparison.Ordinal))
                    return summary[(n.Length + 1)..].TrimStart();
        }
        return Regex.Replace(summary, @"^wxid_[\w-]+:\s*", "");
    }

    /// <summary>群聊：发言人 / 群名 / 内容三行 + 方形群头像；单聊：名字 / 内容 + 圆形头像。</summary>
    public static string BuildToastXml(NewMessage msg, string? imageSrc, NotificationLayout layout = NotificationLayout.GroupFirst)
    {
        var title = string.IsNullOrWhiteSpace(msg.DisplayName) ? "微信消息" : msg.DisplayName;
        var group = msg.GroupName;
        var hasGroup = !string.IsNullOrWhiteSpace(group);
        var content = msg.Content;
        if (hasGroup && layout == NotificationLayout.GroupFirst)
        {
            content = title + "：" + content;
            title = group!;
        }
        else if (hasGroup && layout == NotificationLayout.SenderAndGroup)
        {
            title += " · " + group;
        }
        var xml = $"<toast activationType=\"protocol\" launch=\"{OpenWeChatUri}\"><visual><binding template=\"ToastGeneric\">" + Text(title);
        if (hasGroup && layout == NotificationLayout.Original)
            xml += Text("群聊 · " + group);
        xml += Text(content);
        if (!string.IsNullOrEmpty(imageSrc))
        {
            xml += $"<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"{Escape(imageSrc)}\"/>";
        }
        return xml + "</binding></visual></toast>";
    }

    private static string Text(string s) => $"<text>{Escape(s)}</text>";

    public static string BuildOverviewXml(IReadOnlyList<OverviewEntry> entries, int total)
    {
        var xml = $"<toast activationType=\"protocol\" launch=\"{OpenWeChatUri}\"><visual><binding template=\"ToastGeneric\">" + Text($"微信消息概览 · {total} 条");
        static string Line(OverviewEntry entry)
        {
            var preview = entry.Preview.Length > 60
                ? entry.Preview[..(char.IsHighSurrogate(entry.Preview[59]) ? 59 : 60)] + "…"
                : entry.Preview;
            return Text($"{entry.Label}（{entry.Count}）  {preview}");
        }
        if (entries.Count > 0) xml += Line(entries[0]);
        if (entries.Count > 1 || total > 0)
        {
            xml += "<group><subgroup>";
            foreach (var entry in entries.Skip(1).Take(4)) xml += Line(entry);
            if (total > 0) xml += Text("本次统计，清空概览后重新计数");
            xml += "</subgroup></group>";
        }
        return xml + "</binding></visual><audio silent=\"true\"/></toast>";
    }

    // 消息里可能有 XML 不允许的控制字符，先剔除，否则整条通知会丢
    private static string Escape(string s) =>
        SecurityElement.Escape(Regex.Replace(s, @"[\x00-\x08\x0B\x0C\x0E-\x1F]", ""))!;

    /// <summary>按文件头识别图片类型；不是图片返回 null。</summary>
    public static string? ImageExtension(byte[]? b)
    {
        if (b == null || b.Length < 8) return null;
        if (b[0] == 0xFF && b[1] == 0xD8) return ".jpg";
        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return ".png";
        if (b[0] == 'G' && b[1] == 'I' && b[2] == 'F') return ".gif";
        return null;
    }

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
