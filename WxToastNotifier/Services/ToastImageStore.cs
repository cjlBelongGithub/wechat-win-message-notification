using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace WxToastNotifier.Services;

/// <summary>为 Windows 桌面通知准备可读取的头像副本。原始缓存保持不变。</summary>
internal static class ToastImageStore
{
    private static readonly object Gate = new();
    private static DateTime _nextCleanup = DateTime.MinValue;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(2);
    private static readonly Regex OwnedName = new(@"^[0-9a-f]{64}\.(png|jpg|gif)$", RegexOptions.CultureInvariant);

    public static bool IsEncrypted(string path) =>
        (File.GetAttributes(path) & FileAttributes.Encrypted) != 0;

    public static string Stage(string path)
    {
        lock (Gate)
        {
            var directory = Path.Combine(Path.GetTempPath(), "WxToastNotifierToastImages");
            Directory.CreateDirectory(directory);
            if (IsEncrypted(directory))
                throw new IOException("通知临时目录也启用了 EFS 加密");

            if (DateTime.UtcNow >= _nextCleanup)
            {
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    if (!OwnedName.IsMatch(Path.GetFileName(file))) continue;
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow - Retention) File.Delete(file);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                _nextCleanup = DateTime.UtcNow.AddHours(12);
            }

            // 写入字节，避免复制操作继承源文件的 EFS 属性。
            var bytes = File.ReadAllBytes(path);
            var extension = MessageRules.ImageExtension(bytes)
                ?? throw new IOException("不支持的通知图片格式");
            var name = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() + extension;
            var target = Path.Combine(directory, name);
            if (!File.Exists(target)) File.WriteAllBytes(target, bytes);
            if (IsEncrypted(target)) throw new IOException("通知图片副本仍被 EFS 加密");
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
            return new Uri(Path.GetFullPath(target)).AbsoluteUri;
        }
    }
}
