using System.Net.Http;
using System.Collections.Concurrent;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WxToastNotifier.Data;

namespace WxToastNotifier.Services;

/// <summary>联系人/群头像的本地缓存，只在需要推送时读取。</summary>
public sealed class AvatarService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(3),
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };
    private static readonly TimeSpan UrlCacheLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, DateTime> _retryAfter = new(StringComparer.Ordinal);
    private long _refreshRequestedTicks;

    private readonly string _cacheDir = Path.Combine(CacheRoot(), "avatars");
    private readonly Action<string> _log;

    /// <summary>
    /// 头像缓存根目录。打包应用必须放在 ApplicationData.LocalFolder（LocalState）下，
    /// 这样 Toast 才能用 ms-appdata:///local/ 引用；LocalCache\Local 无法被 ms-appdata 访问。
    /// </summary>
    private static string CacheRoot()
    {
        try { return Windows.Storage.ApplicationData.Current.LocalFolder.Path; }
        catch { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WxToastNotifier"); }
    }

    private readonly WeChatDatabase _db;

    public AvatarService(WeChatDatabase db, Action<string> log)
    {
        _db = db;
        _log = log;
    }

    /// <summary>下次收到对应消息时重新尝试头像源，保留历史通知引用的图片。</summary>
    public void RequestRefresh()
    {
        Interlocked.Exchange(ref _refreshRequestedTicks, DateTime.UtcNow.Ticks);
        _retryAfter.Clear();
    }

    /// <summary>
    /// 取某会话的头像文件：优先微信本地头像库（群头像也在里面），没有再按 URL 下载（最多等 2 秒）。
    /// </summary>
    public string? TryGet(string username, string? url, string? bigUrl = null)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            byte[]? bytes = null;
            var reason = "本地头像库无记录";
            try { bytes = _db.ReadHeadImage(username); }
            catch (Exception ex) { reason = "本地头像库不可读：" + ex.Message; }

            bytes = NormalizeImage(bytes);
            if (MessageRules.ImageExtension(bytes) is { } ext)
                return Save(Md5Hex(username) + "-" + Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes!)), ext, bytes!);

            var userKey = Md5Hex(username);
            var localCached = Directory.EnumerateFiles(_cacheDir, userKey + "-*")
                .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault(IsValidCachedImage);
            foreach (var candidate in new[] { url, bigUrl }.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct())
            {
                if (MessageRules.AvatarUri(candidate) is not { } imageUri) continue;
                var key = Md5Hex(candidate!);
                var cached = Directory.EnumerateFiles(_cacheDir, key + "-*")
                    .Concat(Directory.EnumerateFiles(_cacheDir, key + ".*"))
                    .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault(IsValidCachedImage);
                var refreshTicks = Interlocked.Read(ref _refreshRequestedTicks);
                if (cached != null && File.GetLastWriteTimeUtc(cached) >= DateTime.UtcNow - UrlCacheLifetime &&
                    File.GetLastWriteTimeUtc(cached).Ticks >= refreshTicks) return cached;
                if (_retryAfter.TryGetValue(key, out var retryAt) && DateTime.UtcNow < retryAt)
                {
                    if (cached != null) localCached ??= cached;
                    continue;
                }
                try
                {
                    var downloaded = NormalizeImage(Http.GetByteArrayAsync(imageUri).GetAwaiter().GetResult());
                    if (MessageRules.ImageExtension(downloaded) is { } e)
                    {
                        var path = Save(key + "-" + Convert.ToHexString(
                            System.Security.Cryptography.MD5.HashData(downloaded!)), e, downloaded!);
                        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                        _retryAfter.TryRemove(key, out _);
                        return path;
                    }
                    reason += "，URL 返回的不是可用图片";
                }
                catch (Exception ex) { reason += "，头像 URL 请求失败：" + ex.Message; }
                _retryAfter[key] = DateTime.UtcNow + RetryDelay;
                _log($"头像刷新失败 {username}：{reason}" + (cached != null ? "，暂用旧缓存" : ""));
                localCached ??= cached;
            }
            if (localCached != null) return localCached;
            _log($"⚠️ 无头像 {username}（{reason}）");
        }
        catch (Exception ex)
        {
            _log($"⚠️ 头像获取失败 {username}：{ex.Message}");
        }
        return null;
    }

    private static bool IsValidCachedImage(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length is < 8 or > 2 * 1024 * 1024) return false;
            var bytes = File.ReadAllBytes(path);
            return MessageRules.ImageExtension(bytes) switch
            {
                ".jpg" => bytes.Length >= 4 && bytes[^2] == 0xff && bytes[^1] == 0xd9,
                ".png" => bytes.Length >= 12 && bytes.AsSpan(bytes.Length - 8, 4).SequenceEqual("IEND"u8),
                ".gif" => bytes[^1] == 0x3b,
                _ => false
            };
        }
        catch { return false; }
    }

    private static byte[]? NormalizeImage(byte[]? bytes)
    {
        if (bytes is not { Length: >= 8 } || bytes.Length > 10 * 1024 * 1024) return null;
        try { return ConvertImageAsync(bytes).GetAwaiter().GetResult(); }
        catch { return null; } // 系统缺少 WebP 解码器时继续尝试头像 URL。
    }

    private static async Task<byte[]> ConvertImageAsync(byte[] bytes)
    {
        using var input = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(input.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        var decoder = await BitmapDecoder.CreateAsync(input);
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) throw new InvalidOperationException("头像尺寸无效");
        var scale = Math.Min(1.0, 256.0 / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var width = Math.Max(1u, (uint)(decoder.PixelWidth * scale));
        var height = Math.Max(1u, (uint)(decoder.PixelHeight * scale));
        var transform = new BitmapTransform { ScaledWidth = width, ScaledHeight = height };
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            width, height, decoder.DpiX, decoder.DpiY, pixels.DetachPixelData());
        await encoder.FlushAsync();
        using var reader = new DataReader(output.GetInputStreamAt(0));
        await reader.LoadAsync(checked((uint)output.Size));
        var png = new byte[checked((int)output.Size)];
        reader.ReadBytes(png);
        return png;
    }

    private string Save(string name, string ext, byte[] bytes)
    {
        var path = Path.Combine(_cacheDir, name + ext);
        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        return path;
    }

    private static string Md5Hex(string s)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
