using WxToastNotifier.Data;
using WxToastNotifier.Models;

namespace WxToastNotifier.Services;

/// <summary>
/// 文件事件触发读取，合并连续写入，每 15 秒核对一次文件状态以补偿丢失事件。
/// </summary>
public sealed class MessageMonitor
{
    private readonly WeChatDatabase _db;
    private readonly ToastService _toast;
    private readonly Action<string> _log;

    private CancellationTokenSource? _cts;
    private (FileStamp Session, FileStamp SessionWal, FileStamp Contact, FileStamp ContactWal) _lastSignature;
    private readonly record struct FileStamp(long Length, long ModifiedTicks);
    private static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ChangeBatchDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan PendingInterval = TimeSpan.FromMilliseconds(150);
    private long _startEpoch;
    private Dictionary<string, long> _lastSeen = new(StringComparer.Ordinal);
    private Dictionary<string, bool> _muteFlags = new(StringComparer.Ordinal);
    private Dictionary<string, ContactEntry> _contacts = new(StringComparer.Ordinal);
    private readonly AvatarService _avatars;

    /// <summary>已推送过的「会话|时间戳」组合，防止同一条消息被重复推送。</summary>
    private readonly HashSet<string> _notified = new(StringComparer.Ordinal);

    /// <summary>聚合/占位会话：订阅号合集、服务号合集。它们与真实会话重复，且公众号文章推送也走这里，一律跳过。</summary>
    private static readonly HashSet<string> AggregatorUsernames = new(StringComparer.Ordinal)
    {
        "brandsessionholder",
        "brandservicesessionholder",
    };

    /// <summary>只推送监听启动之后到达的消息，容忍 120 秒时钟/写入偏差。</summary>
    private const long HistoryGraceSeconds = 120;

    /// <summary>新消息事件（在后台线程触发，UI 需自行调度）。</summary>
    public event Action<NewMessage>? NewMessage;

    /// <summary>消息库可能比会话库晚落盘，判定不了发送人时最多等这么久。</summary>
    private static readonly TimeSpan SenderWait = TimeSpan.FromSeconds(1.5);

    private readonly List<(SessionRecord Session, DateTime Deadline, bool UnreadIncreased)> _pending = new();
    private readonly Dictionary<string, long> _lastLocalId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _lastUnread = new(StringComparer.Ordinal);
    private string? _self;
    private DateTime _nextPendingCheck;

    public MessageMonitor(WeChatDatabase db, ToastService toast, Action<string> log)
    {
        _db = db;
        _toast = toast;
        _log = log;
        _avatars = new AvatarService(db, log);
    }

    /// <summary>单聊 / 群聊的提醒方式，界面改动后立即生效。</summary>
    public NotifyMode DirectMode { get; set; }
    public NotifyMode GroupMode { get; set; }

    /// <summary>当前被微信设为免打扰的会话名，供用户核对判定是否正确。</summary>
    public (List<string> Direct, List<string> Groups, int UnknownDirect, int UnknownGroups) MutedChats()
    {
        var contacts = _contacts;
        var muted = _muteFlags.Where(m => m.Value && contacts.ContainsKey(m.Key)).Select(m => m.Key).ToList();
        return (muted.Where(u => !MessageRules.IsGroup(u)).Select(u => contacts[u].DisplayName).ToList(),
                muted.Where(MessageRules.IsGroup).Select(u => contacts[u].DisplayName).ToList(),
                contacts.Keys.Count(u => !MessageRules.IsGroup(u) && !_muteFlags.ContainsKey(u)),
                contacts.Keys.Count(u => MessageRules.IsGroup(u) && !_muteFlags.ContainsKey(u)));
    }

    public bool IsRunning => _cts is { IsCancellationRequested: false };

    public WeChatDatabase Database => _db;

    public Task<(int Found, int Total)> RefreshAvatarsAsync()
    {
        _avatars.RequestRefresh();
        var token = _cts?.Token ?? CancellationToken.None;
        return Task.Run(() =>
        {
            var users = _db.ReadSessions()
                .Where(s => !string.IsNullOrWhiteSpace(s.Username))
                .OrderByDescending(s => s.LastTimestamp)
                .Take(50)
                .Select(s => MessageRules.IsGroup(s.Username) ? MessageRules.GroupSender(s) ?? s.Username : s.Username)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var found = 0;
            var contacts = _contacts;
            foreach (var user in users)
            {
                token.ThrowIfCancellationRequested();
                contacts.TryGetValue(user, out var contact);
                if (_avatars.TryGet(user, contact?.SmallHeadUrl, contact?.BigHeadUrl) != null) found++;
            }
            return (found, users.Count);
        }, token);
    }

    public Task<(string Name, string Path)?> FindAvatarPreviewAsync()
    {
        var token = _cts?.Token ?? CancellationToken.None;
        return Task.Run<(string Name, string Path)?>(() =>
        {
            foreach (var session in _db.ReadSessions().OrderByDescending(s => s.LastTimestamp).Take(10))
            {
                token.ThrowIfCancellationRequested();
                var user = MessageRules.IsGroup(session.Username) ? MessageRules.GroupSender(session) : session.Username;
                if (string.IsNullOrEmpty(user)) continue;
                _contacts.TryGetValue(user, out var contact);
                var path = _avatars.TryGet(user, contact?.SmallHeadUrl, contact?.BigHeadUrl);
                if (path != null) return (contact?.DisplayName ?? "联系人", path);
            }
            return null;
        }, token);
    }

    /// <summary>初始化失败会抛异常，由调用方决定何时重试。</summary>
    public void Start()
    {
        if (IsRunning) return;
        _startEpoch = DateTimeOffset.Now.ToUnixTimeSeconds();

        _db.IntrospectSchema();
        _contacts = _db.ReadContacts();
        var self = _self = _db.ResolveSelfUsername();
        _log(self != null ? $"✓ 已识别当前账号：{self}" : "⚠️ 未能识别当前账号，自己发的消息只能按未读数过滤");
        RefreshMuteFlags();
        var watcher = new DatabaseChangeWatcher(_db.DbStorage, _log);
        try
        {
            _lastSignature = CurrentSig();
            InitializeBaseline();
            var cts = new CancellationTokenSource();
            _cts = cts;
            _ = Task.Run(async () =>
            {
                try { await RunLoopAsync(watcher, cts.Token).ConfigureAwait(false); }
                finally { watcher.Dispose(); cts.Dispose(); }
            });
        }
        catch { watcher.Dispose(); throw; }
    }

    public void Stop()
    {
        Interlocked.Exchange(ref _cts, null)?.Cancel();
        _log("已停止监听");
    }

    private async Task RunLoopAsync(DatabaseChangeWatcher watcher, CancellationToken token)
    {
        var fallbackAt = DateTime.UtcNow + FallbackInterval;
        var retryAt = DateTime.MaxValue;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var wakeAt = fallbackAt < retryAt ? fallbackAt : retryAt;
                if (_pending.Count > 0 && _nextPendingCheck < wakeAt) wakeAt = _nextPendingCheck;
                var changedEvent = await watcher.WaitAsync(wakeAt - now, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (changedEvent)
                {
                    // 固定合并窗口，持续写入时也能定期处理。
                    await Task.Delay(ChangeBatchDelay, token).ConfigureAwait(false);
                    watcher.Drain();
                }

                now = DateTime.UtcNow;
                var fallback = now >= fallbackAt;
                if (fallback)
                {
                    watcher.RepairIfNeeded();
                    fallbackAt = now + FallbackInterval;
                }
                if (changedEvent || fallback || now >= retryAt)
                {
                    var signature = CurrentSig();
                    var contactChanged = signature.Contact != _lastSignature.Contact ||
                                         signature.ContactWal != _lastSignature.ContactWal;
                    if (signature != _lastSignature)
                    {
                        if (contactChanged) _contacts = _db.ReadContacts();
                        Poll();
                        // 读取成功后才提交签名，失败时可以重试。
                        _lastSignature = signature;
                    }
                    retryAt = DateTime.MaxValue;
                }
                token.ThrowIfCancellationRequested();
                ProcessPending(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log($"监听处理异常，将重试：{ex.Message}");
                retryAt = DateTime.UtcNow.AddMilliseconds(500);
                if (_pending.Count > 0) _nextPendingCheck = retryAt;
            }
        }
    }

    private (FileStamp Session, FileStamp SessionWal, FileStamp Contact, FileStamp ContactWal) CurrentSig()
    {
        var root = _db.DbStorage;
        return (FileSig(root, "session", "session.db"), FileSig(root, "session", "session.db-wal"),
                FileSig(root, "contact", "contact.db"), FileSig(root, "contact", "contact.db-wal"));
    }

    private static FileStamp FileSig(string root, string dir, string name)
    {
        try
        {
            var fi = new FileInfo(Path.Combine(root, dir, name));
            return fi.Exists ? new FileStamp(fi.Length, fi.LastWriteTimeUtc.Ticks) : new FileStamp(-1, 0);
        }
        catch { return new FileStamp(-1, 0); }
    }

    private void InitializeBaseline()
    {
        var sessions = _db.ReadSessions();
        _lastSeen = sessions
            .Where(s => !string.IsNullOrEmpty(s.Username))
            .ToDictionary(s => s.Username, s => s.LastTimestamp, StringComparer.Ordinal);
        foreach (var s in sessions)
            if (!string.IsNullOrEmpty(s.Username))
            {
                _lastLocalId[s.Username] = s.LastMsgLocalId;
                _lastUnread[s.Username] = s.UnreadCount;
            }
        _log($"✓ 已建立基线（{_lastSeen.Count} 个会话），开始监听新消息…");
    }

    private void Poll()
    {
        RefreshMuteFlags(); // 每轮先刷新免打扰标记，切换免打扰后能及时生效

        var sessions = _db.ReadSessions();
        var minTs = _startEpoch - HistoryGraceSeconds;

        foreach (var s in sessions)
        {
            if (string.IsNullOrEmpty(s.Username)) continue;
            if (AggregatorUsernames.Contains(s.Username)) continue;

            bool isNew;
            if (!_lastSeen.TryGetValue(s.Username, out var prevTs))
            {
                // 新增会话：仅当有未读时才提示
                isNew = s.UnreadCount > 0;
            }
            else
            {
                // 同一秒内的连续消息时间戳相同，再比一次消息序号
                isNew = s.LastTimestamp > prevTs ||
                        (s.LastTimestamp == prevTs && s.LastMsgLocalId > _lastLocalId.GetValueOrDefault(s.Username));
            }

            _lastSeen[s.Username] = Math.Max(prevTs, s.LastTimestamp);
            _lastLocalId[s.Username] = s.LastMsgLocalId;
            var unreadIncreased = s.UnreadCount > _lastUnread.GetValueOrDefault(s.Username);
            _lastUnread[s.Username] = s.UnreadCount;

            if (!isNew) continue;
            if (!MessageRules.HasDisplayableContent(s)) continue;

            // 跳过历史消息：打开/同步微信时批量刷入的旧消息时间戳早于监听启动时间
            if (s.LastTimestamp < minTs) continue;

            // 同一条消息只推一次
            if (!_notified.Add($"{s.Username}|{s.LastTimestamp}|{s.LastMsgLocalId}")) continue;

            var isGroup = MessageRules.IsGroup(s.Username);
            var mode = isGroup ? GroupMode : DirectMode;
            if (MessageRules.ShouldSkip(mode, _muteFlags.GetValueOrDefault(s.Username)))
            {
                var info = MessageRules.Compose(s, _contacts);
                var why = mode == NotifyMode.None ? "已设为不提醒" : "微信免打扰";
                _log($"[跳过·{why}] {(isGroup ? "群聊 " + info.GroupName : "单聊 " + info.DisplayName)}");
                continue;
            }

            _pending.Add((s, DateTime.UtcNow + SenderWait, unreadIncreased));
            _nextPendingCheck = DateTime.MinValue;
        }

        if (_notified.Count > 2000) _notified.Clear();

    }

    private void ProcessPending(CancellationToken token)
    {
        if (_pending.Count == 0 || DateTime.UtcNow < _nextPendingCheck) return;
        _nextPendingCheck = DateTime.UtcNow + PendingInterval;

        var self = _self ??= _db.ResolveSelfUsername();
        for (var i = 0; i < _pending.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (s, deadline, unreadIncreased) = _pending[i];
            bool? fromSelf = null;
            if (self != null)
            {
                // 单聊会话的 last_msg_sender 可能是对方账号，不能用来判断消息方向。
                fromSelf = _db.IsSentBySelf(s, self);
                if (fromSelf == null && MessageRules.IsGroup(s.Username) && MessageRules.GroupSender(s) is { } sender)
                    fromSelf = sender == self;
            }
            if (fromSelf == null && DateTime.UtcNow < deadline) continue;

            _pending.RemoveAt(i--);
            // 方向未知时仅在未读数确实增加时提醒，避免旧未读导致自己发送的消息弹窗。
            if (!MessageRules.ShouldNotifyDirection(fromSelf, unreadIncreased)) continue;
            token.ThrowIfCancellationRequested();
            Push(s);
        }
    }

    private void Push(SessionRecord s)
    {
        var msg = MessageRules.Compose(s, _contacts);
        var avatarUser = MessageRules.IsGroup(s.Username) ? MessageRules.GroupSender(s) ?? s.Username : s.Username;
        _contacts.TryGetValue(avatarUser, out var avatarContact);
        var avatar = _avatars.TryGet(avatarUser, avatarContact?.SmallHeadUrl, avatarContact?.BigHeadUrl);
        if (avatar == null && avatarUser != s.Username && _contacts.TryGetValue(s.Username, out var group))
            avatar = _avatars.TryGet(s.Username, group.SmallHeadUrl, group.BigHeadUrl);
        _toast.Show(msg, avatar);
        if (_toast.LastError != null) _log($"⚠️ 通知发送失败：{_toast.LastError}");
        _toast.AddToOverview(msg);
        if (_toast.LastOverviewError != null) _log($"⚠️ 概览更新失败：{_toast.LastOverviewError}");
        NewMessage?.Invoke(msg);
        var where = msg.GroupName == null ? msg.DisplayName : $"{msg.GroupName} / {msg.DisplayName}";
        _log($"[通知] {where}: {msg.Content}");
    }

    private int _lastMutedCount = -1;

    private void RefreshMuteFlags()
    {
        _muteFlags = _db.ReadMuteFlags();
        var muted = _muteFlags.Count(m => m.Value);
        if (muted != _lastMutedCount)
        {
            _lastMutedCount = muted;
            _log($"✓ 免打扰：单聊 {_muteFlags.Count(m => m.Value && !MessageRules.IsGroup(m.Key))} 个，群聊 {_muteFlags.Count(m => m.Value && MessageRules.IsGroup(m.Key))} 个");
        }
    }
}
