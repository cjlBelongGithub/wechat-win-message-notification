namespace WxToastNotifier.Models;

/// <summary>session.db 中 SessionTable 的一行。</summary>
public sealed record SessionRecord(
    string Username,
    long LastTimestamp,
    int LastMsgType,
    int UnreadCount,
    string? Summary,
    string? LastSender,
    string? LastSenderDisplayName,
    long LastMsgLocalId,
    bool Muted);

/// <summary>contact.db 中 contact 表的一行（名称为 remark 优先，其次 nick_name）。</summary>
public sealed record ContactEntry(
    string Username,
    string? NickName,
    string? Remark,
    string? SmallHeadUrl,
    string? HeadImgMd5,
    string? BigHeadUrl = null)
{
    public string DisplayName => !string.IsNullOrWhiteSpace(Remark)
        ? Remark!
        : !string.IsNullOrWhiteSpace(NickName) ? NickName! : Username;
}

/// <summary>一条待推送的新消息通知。群消息的 DisplayName 是发言人，GroupName 是群名；单聊 GroupName 为 null。</summary>
public sealed record NewMessage(string Username, string DisplayName, string Content, long Timestamp, string? GroupName = null);

/// <summary>本次概览中的会话统计。</summary>
public sealed record OverviewEntry(string Username, string Label, string Preview, int Count, long Sequence);
