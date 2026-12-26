using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WxToastNotifier.Services;

/// <summary>
/// 检测微信（Weixin.exe）是否在运行，并负责拉起已安装的微信。
/// </summary>
public static class WeChatProcessService
{
    private const string ProcessName = "Weixin";
    private const string DefaultInstallDir = @"C:\Program Files\Tencent\Weixin";

    public static bool IsRunning()
    {
        var processes = Process.GetProcessesByName(ProcessName);
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    /// <summary>定位微信安装目录（优先注册表，回退默认路径）。</summary>
    public static string? FindInstallDir()
    {
        var candidates = new[]
        {
            ReadRegistry(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Tencent\Weixin"),
            ReadRegistry(Registry.CurrentUser, @"Software\Tencent\Weixin"),
            DefaultInstallDir
        };

        foreach (var dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            if (File.Exists(Path.Combine(dir, "Weixin.exe")))
                return dir;
        }
        return null;
    }

    /// <summary>启动微信；成功返回 true。</summary>
    public static bool Launch()
    {
        try
        {
            var dir = FindInstallDir();
            if (dir == null) return false;
            var exe = Path.Combine(dir, "Weixin.exe");
            if (!File.Exists(exe)) return false;
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true
            });
            return true;
        }
        catch { return false; }
    }

    /// <summary>通过微信注册的协议唤起已有实例；协议不可用时回退到窗口或启动程序。</summary>
    public static bool ActivateOrLaunch()
    {
        var processes = Process.GetProcessesByName(ProcessName);
        try
        {
            // 微信缩到托盘后，直接 ShowWindow 会绕过微信内部的显示状态，
            // 出现窗口可见却无法单击的情况。协议会让微信自行恢复窗口。
            if (processes.Length > 0 && OpenWeixinProtocol()) return true;

            foreach (var process in processes)
            {
                try
                {
                    var window = process.MainWindowHandle;
                    if (window == IntPtr.Zero) continue;
                    ShowWindowAsync(window, SW_RESTORE);
                    SetForegroundWindow(window);
                    return true;
                }
                catch (Exception) { }
            }
            return Launch();
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static bool OpenWeixinProtocol()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "weixin://",
                UseShellExecute = true
            });
            return process != null;
        }
        catch { return false; }
    }

    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static string? ReadRegistry(RegistryKey root, string path)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            return key?.GetValue("InstallPath") as string;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
