using Windows.ApplicationModel.Activation;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using WxToastNotifier.Services;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WxToastNotifier;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    private MainWindow? _window;
    public MainWindow? MainWindow => _window;
    
    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        // 单实例：再次启动时激活已有实例并退出本进程，避免双进程重复推送
        var keyInstance = AppInstance.FindOrRegisterForKey("Main");
        if (!keyInstance.IsCurrent)
        {
            // 通知启动的新进程拥有前台激活权，重定向前交给已有实例。
            AllowSetForegroundWindow((uint)keyInstance.ProcessId);
            await keyInstance.RedirectActivationToAsync(activation);
            Environment.Exit(0);
            return;
        }

        keyInstance.Activated += (_, activated) =>
        {
            if (HandleSilentActivation(activated)) return;
            _window?.DispatcherQueue.TryEnqueue(() => _window.Restore());
        };

        _window = new MainWindow();
        // 开机启动和通知点击均不显示助手窗口。
        if (!HandleSilentActivation(activation)) _window.Activate();
    }

    private static bool HandleSilentActivation(AppActivationArguments activation)
    {
        if (activation.Kind == ExtendedActivationKind.StartupTask) return true;
        if (activation.Kind != ExtendedActivationKind.Protocol) return false;
        if (activation.Data is IProtocolActivatedEventArgs protocol &&
            string.Equals(protocol.Uri.Scheme, "wx-notifier-wechat", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(protocol.Uri.Host, "open", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (!WeChatProcessService.ActivateOrLaunch()) LogActivationFailure("未找到或无法启动微信");
            }
            catch (Exception ex) { LogActivationFailure(ex.GetType().Name); }
        }
        return true;
    }

    private static void LogActivationFailure(string message)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "WxToastNotifier.log");
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] 打开微信失败：{message}{Environment.NewLine}");
        }
        catch { }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
