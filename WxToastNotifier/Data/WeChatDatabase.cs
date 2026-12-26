using Microsoft.Data.Sqlite;
using WxToastNotifier.Models;
using WxToastNotifier.Security;
using WxToastNotifier.Services;

namespace WxToastNotifier.Data;

/// <summary>
/// 解密微信数据库并读取会话/联系人，同时探测免打扰标记列。
/// 解密输出写入临时目录，绝不改动微信原始文件。
/// </summary>
public sealed class WeChatDatabase
{
    public const string SessionDb = @"session\session.db";
    public const string ContactDb = @"contact\contact.db";

    private readonly string _dbStorage;
    private readonly KeySet _keys;

    /// <summary>微信 db_storage 源目录（用于文件变化监控触发即时推送）。</summary>
    public string DbStorage => _dbStorage;
    private readonly AppConfig _config;
    private readonly string _tempRoot;

    /// <summary>解密缓存：relDb → (db/wal 大小与时间戳)，用于跳过未变化的库、避免每轮重复解密。</summary>
    private readonly Dictionary<string, (long DbSize, long WalSize, DateTime DbMtime, DateTime WalMtime)> _decryptCache = new(StringComparer.Ordinal);
    private readonly object _decryptLock = new();

    public WeChatDatabase(string dbStorage, KeySet keys, AppConfig config)
    {
        _dbStorage = dbStorage;
        _keys = keys;
        _config = config;
        _tempRoot = Path.Combine(Path.GetTempPath(), "WxToastNotifier");
        Directory.CreateDirectory(_tempRoot);
    }

    /// <summary>会话表列名（introspect 后可用）。</summary>
    public IReadOnlyList<string> SessionColumns { get; private set; } = Array.Empty<string>();

    /// <summary>联系人表列名。</summary>
    public IReadOnlyList<string> ContactColumns { get; private set; } = Array.Empty<string>();

    /// <summary>会话表建表 SQL（用于人工核对免打扰字段）。</summary>
    public string? SessionTableSql { get; private set; }

    /// <summary>把某个加密 db 解密到临时文件（含 WAL 补齐），返回临时路径。</summary>
    public string DecryptToTemp(string relDb)
    {
        lock (_decryptLock) return DecryptToTempLocked(relDb);
    }

    private string DecryptToTempLocked(string relDb)
    {
        var key = _keys.For(relDb)
            ?? throw new InvalidOperationException($"缺少数据库密钥：{relDb}（请先提取密钥或配置 passphrase）");

        var src = Path.Combine(_dbStorage, relDb);
        if (!File.Exists(src))
            throw new FileNotFoundException($"微信数据库不存在：{src}");

        var safeName = relDb.Replace('\\', '_').Replace('/', '_');
        var dest = Path.Combine(_tempRoot, safeName);

        var dbInfo = new FileInfo(src);
        var wal = src + "-wal";
        var walInfo = File.Exists(wal) ? new FileInfo(wal) : null;
        var dbMtime = dbInfo.LastWriteTimeUtc;
        var walMtime = walInfo?.LastWriteTimeUtc ?? DateTime.MinValue;

        // 源文件（db + wal）未变化时复用已解密的临时文件，避免每轮轮询重复做完整解密
        if (File.Exists(dest) &&
            _decryptCache.TryGetValue(relDb, out var c) &&
            c.DbSize == dbInfo.Length && c.WalSize == (walInfo?.Length ?? 0) &&
            c.DbMtime == dbMtime && c.WalMtime == walMtime)
        {
            return dest;
        }

        WeChatCrypto.FullDecrypt(src, dest, key);
        if (walInfo != null)
            WeChatCrypto.DecryptWal(wal, dest, key);

        _decryptCache[relDb] = (dbInfo.Length, walInfo?.Length ?? 0, dbMtime, walMtime);
        return dest;
    }

    /// <summary>列出会话/联系人表结构并探测免打扰列。</summary>
    public void IntrospectSchema()
    {
        var sessionPath = DecryptToTemp(SessionDb);
        SessionColumns = ReadTableColumns(sessionPath, "SessionTable", out var sessionSql);
        SessionTableSql = sessionSql;

        try
        {
            var contactPath = DecryptToTemp(ContactDb);
            ContactColumns = ReadTableColumns(contactPath, "contact", out _);
        }
        catch (Exception)
        {
            ContactColumns = Array.Empty<string>();
        }
    }

    /// <summary>读取所有有消息的会话（含免打扰标记）。</summary>
    public List<SessionRecord> ReadSessions()
    {
        var path = DecryptToTemp(SessionDb);
        var result = new List<SessionRecord>();

        using var conn = OpenReadOnly(path);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT username, last_timestamp, last_msg_type, unread_count, summary, " +
            "last_msg_sender, last_sender_display_name, last_msg_locald_id FROM SessionTable WHERE last_timestamp > 0";

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            result.Add(new SessionRecord(
                GetString(r, "username") ?? "",
                GetInt64(r, "last_timestamp"),
                GetInt32(r, "last_msg_type"),
                GetInt32(r, "unread_count"),
                GetString(r, "summary"),
                GetString(r, "last_msg_sender"),
                GetString(r, "last_sender_display_name"),
                GetInt64(r, "last_msg_locald_id"),
                false));
        }
        return result;
    }

    /// <summary>读取每个会话是否免打扰（单聊、群聊规则见 MessageRules.IsMuted）。</summary>
    public Dictionary<string, bool> ReadMuteFlags()
    {
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            using var conn = OpenReadOnly(DecryptToTemp(ContactDb));
            using var cmd = conn.CreateCommand();
            // 部分微信版本缺少其中一个字段，分别读取可用字段，避免另一类会话也失效。
            var groupColumn = ContactColumns.Contains("chat_room_notify") ? "chat_room_notify" : "NULL";
            var flagColumn = ContactColumns.Contains("flag") ? "flag" : "NULL";
            cmd.CommandText = $"SELECT username, {groupColumn} AS chat_room_notify, {flagColumn} AS flag FROM contact";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var name = GetString(r, "username");
                if (string.IsNullOrEmpty(name)) continue;
                var idx = r.GetOrdinal("chat_room_notify");
                long? notify = r.IsDBNull(idx) ? null : r.GetInt64(idx);
                if (MessageRules.IsGroup(name))
                {
                    if (notify.HasValue) result[name] = notify.Value == 0;
                }
                else if (!r.IsDBNull(r.GetOrdinal("flag")))
                {
                    result[name] = MessageRules.IsMuted(name, null, GetInt64(r, "flag"));
                }
            }
        }
        catch (Exception)
        {
            // contact.db 暂时不可读时，退回推送所有会话
        }
        return result;
    }

    /// <summary>读取联系人（username → 显示名）。</summary>
    public Dictionary<string, ContactEntry> ReadContacts()
    {
        var result = new Dictionary<string, ContactEntry>(StringComparer.Ordinal);
        try
        {
            var path = DecryptToTemp(ContactDb);
            using var conn = OpenReadOnly(path);
            using var cmd = conn.CreateCommand();
            string Column(string name) => ContactColumns.Contains(name) ? name : $"NULL AS {name}";
            cmd.CommandText = $"SELECT username, {Column("nick_name")}, {Column("remark")}, " +
                              $"{Column("small_head_url")}, {Column("head_img_md5")}, {Column("big_head_url")} FROM contact WHERE username IS NOT NULL";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var name = GetString(r, "username");
                if (string.IsNullOrEmpty(name)) continue;
                result[name] = new ContactEntry(
                    name,
                    GetString(r, "nick_name"),
                    GetString(r, "remark"),
                    GetString(r, "small_head_url"),
                    GetString(r, "head_img_md5"),
                    GetString(r, "big_head_url"));
            }
        }
        catch (Exception)
        {
            // contact.db 不可用时仅影响显示名，不影响通知内容
        }
        return result;
    }

    public const string HeadImageDb = @"head_image\head_image.db";

    /// <summary>
    /// 解析当前账号的内部 username。目录名通常是「username_后缀」，但设置过微信号的老账号，
    /// 目录名用的可能是微信号(alias)，所以 username 和 alias 两列都要匹配。
    /// </summary>
    public string? ResolveSelfUsername()
    {
        if (_selfUsername != null) return _selfUsername;
        try
        {
            using var conn = OpenReadOnly(DecryptToTemp(ContactDb));
            foreach (var candidate in MessageRules.SelfCandidates(AccountDirName()))
            {
                using var cmd = conn.CreateCommand();
                var aliasCheck = ContactColumns.Contains("alias") ? " OR alias = @u" : "";
                cmd.CommandText = $"SELECT username FROM contact WHERE username = @u{aliasCheck} " +
                                  "ORDER BY (username = @u) DESC LIMIT 1";
                cmd.Parameters.AddWithValue("@u", candidate);
                if (cmd.ExecuteScalar() is string name && name.Length > 0)
                    return _selfUsername = name;
            }
        }
        catch (Exception)
        {
            // contact.db 暂时不可读，下次再试
        }
        return null;
    }

    private string? _selfUsername;

    private string AccountDirName() =>
        Path.GetFileName(Path.GetDirectoryName(_dbStorage.TrimEnd('\\', '/'))) ?? "";

    /// <summary>消息库按大小分片：message_0.db、message_1.db…，新消息在最新的分片里。</summary>
    private IEnumerable<string> MessageShards()
    {
        var dir = Path.Combine(_dbStorage, "message");
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return Directory.EnumerateFiles(dir, "message_*.db")
            .Where(f => MessageRules.IsMessageShard(Path.GetFileName(f)))
            .OrderByDescending(f => File.Exists(f + "-wal")
                ? File.GetLastWriteTimeUtc(f + "-wal")
                : File.GetLastWriteTimeUtc(f))
            .Select(f => Path.Combine("message", Path.GetFileName(f)))
            .ToList();
    }

    /// <summary>出现了还没有密钥的新消息分片（需要重新提取密钥）。</summary>
    public bool HasUnkeyedMessageDb() => MessageShards().Any(rel => _keys.For(rel) == null);

    /// <summary>
    /// 在消息库里查这条会话最新消息是否自己发出。返回 null 表示消息还没落盘或无法判定。
    /// 必须同时匹配 create_time，否则消息库比会话库写得慢时会读到上一条（别人的）消息。
    /// real_sender_id 是各分片自己的 Name2Id.rowid，不能跨分片复用。
    /// </summary>
    public bool? IsSentBySelf(SessionRecord s, string selfUsername)
    {
        var table = $"Msg_{Md5Hex(s.Username)}";
        foreach (var rel in MessageShards())
        {
            try
            {
                using var conn = OpenReadOnly(DecryptToTemp(rel));
                using var schema = conn.CreateCommand();
                schema.CommandText = $"PRAGMA table_info(\"{table}\")";
                var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var rows = schema.ExecuteReader())
                    while (rows.Read()) columns.Add(rows.GetString(1));
                if (!columns.Contains("local_id") || !columns.Contains("create_time")) continue;
                using var cmd = conn.CreateCommand();
                var direction = columns.Contains("is_send") ? "m.is_send" : "NULL";
                using var hasNameMap = conn.CreateCommand();
                hasNameMap.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='Name2Id' COLLATE NOCASE";
                var sender = columns.Contains("real_sender_id") && hasNameMap.ExecuteScalar() != null
                    ? "(SELECT user_name FROM Name2Id WHERE rowid = m.real_sender_id)" : "NULL";
                cmd.CommandText = $"SELECT {direction}, {sender} FROM \"{table}\" m " +
                    "WHERE m.create_time = @ts AND (@id <= 0 OR m.local_id = @id) ORDER BY m.local_id DESC LIMIT 1";
                cmd.Parameters.AddWithValue("@ts", s.LastTimestamp);
                cmd.Parameters.AddWithValue("@id", s.LastMsgLocalId);
                using var row = cmd.ExecuteReader();
                if (!row.Read()) continue;
                if (!row.IsDBNull(0) && row.GetInt64(0) is 0 or 1) return row.GetInt64(0) == 1;
                if (!row.IsDBNull(1) && row.GetString(1) is { Length: > 0 } senderName)
                    return senderName == selfUsername;
            }
            catch (Exception)
            {
                // 该分片没有这个会话的表、缺密钥或正在写入：看下一个
            }
        }
        return null;
    }

    /// <summary>从微信本地头像库读取头像原图（好友、群聊都在里面），读不到返回 null。</summary>
    public byte[]? ReadHeadImage(string username)
    {
        using var conn = OpenReadOnly(DecryptToTemp(HeadImageDb));
        using var schema = conn.CreateCommand();
        schema.CommandText = "PRAGMA table_info(head_image)";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var rows = schema.ExecuteReader())
            while (rows.Read()) columns.Add(rows.GetString(1));
        var userColumn = new[] { "username", "user_name", "usrname" }.FirstOrDefault(columns.Contains);
        var imageColumn = new[] { "image_buffer", "img_buffer" }.FirstOrDefault(columns.Contains);
        if (userColumn == null || imageColumn == null)
            throw new InvalidOperationException("头像数据库表结构不受支持");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {imageColumn} FROM head_image WHERE {userColumn} = @u LIMIT 1";
        cmd.Parameters.AddWithValue("@u", username);
        return cmd.ExecuteScalar() as byte[];
    }

    /// <summary>
    /// 读取当前账户的「微信号」(contact.alias)，为空则退化为「昵称」(nick_name)，再无则返回 null。
    /// db_storage 所在目录名形如 wxid_xxx_后缀，去掉最后一个下划线后缀即为 contact 表中的 username。
    /// </summary>
    public string? ReadSelfDisplayName()
    {
        string path;
        try { path = DecryptToTemp(ContactDb); }
        catch (Exception) { return null; }

        var dirName = Path.GetFileName(Path.GetDirectoryName(_dbStorage.TrimEnd('\\', '/')));
        if (string.IsNullOrEmpty(dirName)) return null;

        using var conn = OpenReadOnly(path);

        var lastUnderscore = dirName.LastIndexOf('_');
        var candidates = lastUnderscore > 0
            ? new[] { dirName[..lastUnderscore], dirName }
            : new[] { dirName };

        foreach (var username in candidates)
        {
            var display = QuerySelfDisplay(conn, username);
            if (display != null) return display;
        }
        return null;
    }

    private static string? QuerySelfDisplay(SqliteConnection conn, string username)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT alias, nick_name FROM contact WHERE username = @u LIMIT 1";
        cmd.Parameters.AddWithValue("@u", username);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;

        var alias = r.IsDBNull(0) ? "" : r.GetString(0);
        var nick = r.IsDBNull(1) ? "" : r.GetString(1);

        return !string.IsNullOrWhiteSpace(alias) ? alias
            : !string.IsNullOrWhiteSpace(nick) ? nick
            : null;
    }

    private static string Md5Hex(string s)
    {
        var hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        return conn;
    }

    private static List<string> ReadTableColumns(string dbPath, string table, out string? createSql)
    {
        var columns = new List<string>();
        createSql = null;
        using var conn = OpenReadOnly(dbPath);
        using (var c = conn.CreateCommand())
        {
            c.CommandText = $"SELECT sql FROM sqlite_master WHERE type='table' AND name='{table}'";
            createSql = c.ExecuteScalar() as string;
        }
        using (var c = conn.CreateCommand())
        {
            c.CommandText = $"PRAGMA table_info(\"{table}\")";
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                var name = GetString(r, "name");
                if (!string.IsNullOrEmpty(name)) columns.Add(name);
            }
        }
        return columns;
    }

    private static string? GetString(SqliteDataReader r, string col)
    {
        try
        {
            var idx = r.GetOrdinal(col);
            return r.IsDBNull(idx) ? null : r.GetString(idx);
        }
        catch (IndexOutOfRangeException) { return null; }
    }

    private static int GetInt32(SqliteDataReader r, string col)
    {
        try { var idx = r.GetOrdinal(col); return r.IsDBNull(idx) ? 0 : r.GetInt32(idx); }
        catch (IndexOutOfRangeException) { return 0; }
    }

    private static long GetInt64(SqliteDataReader r, string col)
    {
        try { var idx = r.GetOrdinal(col); return r.IsDBNull(idx) ? 0 : r.GetInt64(idx); }
        catch (IndexOutOfRangeException) { return 0; }
    }
}
