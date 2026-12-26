using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel;
using Windows.Storage.Pickers;
using WinRT.Interop;
using WxToastNotifier.Data;
using WxToastNotifier.Models;
using WxToastNotifier.Security;
using WxToastNotifier.Services;

namespace WxToastNotifier;

public sealed partial class MainPage : Page
{
    private const string StartupTaskId = "WxToastStartup";

    private readonly Queue<string> _logLines = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(15) };
    private MessageMonitor? _monitor;
    private readonly ToastService _toast = new();
    private StackedBannerWindow? _bannerWindow;
    private AppConfig _config = new();
    private string _activeDbStorage = "";
    private bool _starting;
    private bool _userStopped;
    private bool _loadingUi = true;
    private DateTime _nextAttempt = DateTime.MinValue;
    private DateTime _nextAccountCheck = DateTime.MinValue;
    private bool _supervising;
    private bool _accountPickerOpen;

    public MainPage()
    {
        InitializeComponent();
        _toast.Diagnostic = Log;
        _toast.ShowStackedBanner = (message, path) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_config.StackedBannersEnabled) return;
            try { (_bannerWindow ??= new StackedBannerWindow()).Add(message, path); }
            catch (Exception ex) { Log("堆叠横幅显示失败（" + ex.GetType().Name + "）"); }
        });
        // 不用 Loaded：开机自启时窗口不显示，Loaded 不会触发
        Initialize();
    }

    private async void Initialize()
    {
        try { _config = AppConfig.Load(); }
        catch (Exception ex) { Log("⚠️ 配置文件损坏，使用默认值（" + ex.GetType().Name + "）"); }

        // 旧版本会把自动检测结果写进配置，导致换账号后读错库；默认位置下的路径视为自动。
        // 明确选择的目录由 SelectedDbStorage 单独保存，不会被清空。
        if (_config.DbStorage.StartsWith(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "xwechat_files"),
                StringComparison.OrdinalIgnoreCase))
            _config.DbStorage = "";

        DbStorageBox.Text = _config.DbStorage;
        PassphraseBox.Password = _config.Passphrase ?? "";
        KeysFileBox.Text = _config.KeysFile ?? "";
        DirectModeBox.SelectedIndex = (int)_config.DirectMode;
        GroupModeBox.SelectedIndex = (int)_config.GroupMode;
        AutoStartSwitch.IsOn = _config.AutoStart;
        if (!Enum.IsDefined(_config.NotificationLayout))
            _config.NotificationLayout = NotificationLayout.GroupFirst;
        NotificationLayoutBox.SelectedIndex = (int)_config.NotificationLayout;
        _toast.Layout = _config.NotificationLayout;
        OverviewSwitch.IsOn = _config.OverviewEnabled;
        _toast.OverviewEnabled = _config.OverviewEnabled;
        StackedBannersSwitch.IsOn = _config.StackedBannersEnabled;
        _toast.StackedBannersEnabled = _config.StackedBannersEnabled;
        _toast.ClearOverview(); // 上次运行的计数已失效
        await EnableBootByDefaultAsync();
        await LoadBootSwitchAsync();
        _loadingUi = false;

        UpdateWeChatStatus();
        _timer.Tick += async (_, _) => await SuperviseAsync();
        _timer.Start();
        await SuperviseAsync();
    }

    /// <summary>每 15 秒检查微信状态，运行中每 60 秒检查账号和新增消息分片。</summary>
    private async Task SuperviseAsync()
    {
        if (_supervising) return;
        _supervising = true;
        try { await SuperviseCoreAsync(); }
        catch (Exception ex) { Log("后台巡检失败（" + ex.GetType().Name + "）"); }
        finally { _supervising = false; }
    }

    private async Task SuperviseCoreAsync()
    {
        UpdateWeChatStatus();
        if (_starting) return;

        if (_monitor is { IsRunning: true } m)
        {
            if (DateTime.Now < _nextAccountCheck) return;
            _nextAccountCheck = DateTime.Now.AddSeconds(60);
            var (dir, rekey) = await Task.Run(() => (ResolveDbStorage(), m.Database.HasUnkeyedMessageDb()));
            var switched = dir.Length > 0 && dir != _activeDbStorage;
            var selectedLost = !string.IsNullOrWhiteSpace(_config.SelectedDbStorage) &&
                               !Directory.Exists(_config.SelectedDbStorage);
            if (!selectedLost && !switched && !rekey) return;
            if (!m.IsRunning || _userStopped || _monitor != m) return;
            Log(selectedLost ? "已选账号的数据目录不可用，请重新选择账号。" :
                switched ? "检测到账号切换，重新连接…" : "检测到新的消息库，重新提取密钥…");
            m.Stop();
        }
        else if (DateTime.Now < _nextAttempt || !_config.AutoStart || _userStopped || !WeChatProcessService.IsRunning())
        {
            return;
        }

        await StartMonitorAsync();
    }

    private string ResolveDbStorage()
    {
        if (!string.IsNullOrWhiteSpace(_config.SelectedDbStorage))
            return Directory.Exists(_config.SelectedDbStorage) ? _config.SelectedDbStorage : "";
        if (!string.IsNullOrWhiteSpace(_config.DbStorage) && Directory.Exists(_config.DbStorage))
            return _config.DbStorage;
        var candidates = AppConfig.DiscoverDbStorageCandidates();
        return candidates.Count == 1 ? candidates[0].Path : "";
    }

    private async Task StartMonitorAsync()
    {
        if (_starting || _monitor is { IsRunning: true }) return;
        _starting = true;
        StartButton.IsEnabled = false;
        _nextAttempt = DateTime.Now.AddSeconds(30);
        try
        {
            var dir = await ResolveDbStorageForStartAsync();
            if (string.IsNullOrWhiteSpace(dir))
            {
                Log("❌ 未找到可用数据库目录，请先登录微信后点击“重新检测”或选择文件夹");
                return;
            }

            // 密钥解析含内存扫描，放到后台线程避免阻塞 UI
            var keys = await Task.Run(() => DbKeyProvider.Resolve(dir, _config, Log));
            if (keys.KeysByRelPath.Count == 0)
            {
                Log("❌ 未解析到数据库密钥（请确认微信已登录），稍后自动重试");
                return;
            }

            var db = new WeChatDatabase(dir, keys, _config);
            await UpdateAccountDisplayAsync(db);

            var monitor = new MessageMonitor(db, _toast, Log)
            {
                DirectMode = _config.DirectMode,
                GroupMode = _config.GroupMode,
            };
            await Task.Run(monitor.Start);
            if (_userStopped) { monitor.Stop(); return; }
            _monitor = monitor;
            _activeDbStorage = dir;
            _nextAccountCheck = DateTime.Now.AddSeconds(60);
        }
        catch (Exception ex)
        {
            Log("❌ 启动失败，稍后自动重试（" + ex.GetType().Name + "）");
        }
        finally
        {
            _starting = false;
            StartButton.IsEnabled = true;
        }
    }

    /// <summary>首次运行默认开启开机自启；用户之后关掉就不再自动打开。</summary>
    private async Task EnableBootByDefaultAsync()
    {
        if (_config.BootConfigured) return;
        try
        {
            var task = await StartupTask.GetAsync(StartupTaskId);
            var state = task.State == StartupTaskState.Disabled ? await task.RequestEnableAsync() : task.State;
            Log(state is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy
                ? "✓ 已开启开机自启（可在上方开关关闭）"
                : "⚠️ 系统未允许开机自启，请到「设置 → 应用 → 启动」里打开");
            _config.BootConfigured = true;
            _config.Save();
        }
        catch (Exception ex) { Log("开启开机自启失败（" + ex.GetType().Name + "）"); }
    }

    private void NotificationLayout_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || NotificationLayoutBox.SelectedIndex < 0) return;
        _config.NotificationLayout = (NotificationLayout)NotificationLayoutBox.SelectedIndex;
        _toast.Layout = _config.NotificationLayout;
        _config.Save();
    }

    private void NotifyMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        _config.DirectMode = (NotifyMode)DirectModeBox.SelectedIndex;
        _config.GroupMode = (NotifyMode)GroupModeBox.SelectedIndex;
        _config.Save();
        if (_monitor == null) return;
        _monitor.DirectMode = _config.DirectMode;
        _monitor.GroupMode = _config.GroupMode;
    }

    private async void MutedButton_Click(object sender, RoutedEventArgs e)
    {
        if (_monitor is not { IsRunning: true })
        {
            Log("请先开始监听");
            return;
        }
        var (direct, groups, unknownDirect, unknownGroups) = _monitor.MutedChats();
        static string Names(List<string> names) => names.Count == 0 ? "无" : string.Join("、", names.OrderBy(n => n));
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = $"单聊（{direct.Count}）\n{Names(direct)}", TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = $"群聊（{groups.Count}）\n{Names(groups)}", TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = $"未识别状态：单聊 {unknownDirect}，群聊 {unknownGroups}。跟随微信模式下仍会提醒这些会话。请在微信中修改勿扰设置。", TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });
        var dialog = new ContentDialog
        {
            Title = "微信勿扰状态", CloseButtonText = "关闭", XamlRoot = XamlRoot,
            Content = new ScrollViewer { Content = content, MaxHeight = 420 }
        };
        await dialog.ShowAsync();
    }

    private async Task LoadBootSwitchAsync()
    {
        try
        {
            var task = await StartupTask.GetAsync(StartupTaskId);
            BootSwitch.IsOn = task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        }
        catch (Exception) { BootSwitch.IsEnabled = false; }
    }

    private async void BootSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        try
        {
            var task = await StartupTask.GetAsync(StartupTaskId);
            if (!BootSwitch.IsOn) { task.Disable(); return; }

            var state = await task.RequestEnableAsync();
            if (state is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy) return;
            Log("⚠️ 系统未允许开机自启，请到「设置 → 应用 → 启动」里打开");
            _loadingUi = true;
            BootSwitch.IsOn = false;
            _loadingUi = false;
        }
        catch (Exception ex) { Log("设置开机自启失败（" + ex.GetType().Name + "）"); }
    }

    private void AutoStartSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _config.AutoStart = AutoStartSwitch.IsOn;
        _config.Save();
    }

    private void OverviewSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _config.OverviewEnabled = OverviewSwitch.IsOn;
        _toast.OverviewEnabled = _config.OverviewEnabled;
        if (!_config.OverviewEnabled) _toast.ClearOverview();
        _config.Save();
    }

    private void StackedBannersSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _config.StackedBannersEnabled = StackedBannersSwitch.IsOn;
        _toast.StackedBannersEnabled = _config.StackedBannersEnabled;
        if (!_config.StackedBannersEnabled) _bannerWindow?.Clear();
        _config.Save();
    }

    private void ClearOverview_Click(object sender, RoutedEventArgs e)
    {
        _toast.ClearOverview();
        Log(_toast.LastOverviewError == null ? "已清空消息概览" : "清空概览失败：" + _toast.LastOverviewError);
    }

    private void PreviewOverview_Click(object sender, RoutedEventArgs e)
    {
        var error = _toast.ShowOverviewPreview();
        Log(error == null ? "测试概览已静默发送，请打开通知中心查看" : "测试概览失败：" + error);
    }

    private async void TestButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var preview = _monitor is { IsRunning: true } monitor ? await monitor.FindAvatarPreviewAsync() : null;
            if (preview != null)
            {
                _toast.Show(new NewMessage("test", "头像测试", "临时副本 · 左侧", 0),
                    preview.Value.Path, diagnostics: true, stageImage: true);
            }
            else
            {
                var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "Square44x44Logo.scale-200.png");
                _toast.Show(new NewMessage("test", "图片显示测试", "安装包图片 · 临时副本", 0),
                    icon, diagnostics: true, stageImage: true);
            }
            Log(_toast.LastError == null
                ? preview != null ? "已提交临时副本头像测试通知" : "已提交内置图片测试通知，未找到可用微信头像"
                : "通知发送失败：" + _toast.LastError);
        }
        catch (OperationCanceledException) { Log("测试已取消。"); }
        catch (Exception ex) { Log("测试通知失败（" + ex.GetType().Name + "）"); }
    }

    private async void RefreshAvatars_Click(object sender, RoutedEventArgs e)
    {
        if (_monitor is not { IsRunning: true } monitor) { Log("请先开始监听"); return; }
        var button = sender as Button;
        if (button != null) button.IsEnabled = false;
        try
        {
            Log("正在刷新最近 50 个会话的头像…");
            var (found, total) = await monitor.RefreshAvatarsAsync();
            Log($"头像刷新完成：成功 {found}/{total}。失败原因见前面的日志。");
        }
        catch (OperationCanceledException) { Log("头像刷新已取消。"); }
        catch (Exception ex) { Log("头像刷新失败（" + ex.GetType().Name + "）"); }
        finally { if (button != null) button.IsEnabled = true; }
    }

    private async Task UpdateAccountDisplayAsync(WeChatDatabase db)
    {
        try
        {
            var selfName = await Task.Run(() => db.ReadSelfDisplayName());
            if (string.IsNullOrWhiteSpace(selfName)) return;

            AccountText.Text = "当前账户：" + selfName;
            AccountText.Visibility = Visibility.Visible;
            Log("✓ 当前账户已识别");
        }
        catch (Exception ex)
        {
            Log("读取当前账户信息失败（" + ex.GetType().Name + "）");
        }
    }

    private void UpdateWeChatStatus()
    {
        var running = WeChatProcessService.IsRunning();
        WeChatStatusText.Text = running ? "✓ 微信已运行" : "⚠️ 微信未启动";
        OpenWeChatButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenWeChatButton_Click(object sender, RoutedEventArgs e)
    {
        Log("正在启动微信…");
        if (WeChatProcessService.Launch())
        {
            Log("✓ 已拉起微信，登录后会自动开始监听");
        }
        else
        {
            Log("❌ 未找到微信安装路径，请手动启动微信");
        }
        UpdateWeChatStatus();
    }

    private async Task<string> ResolveDbStorageForStartAsync()
    {
        var selected = ResolveDbStorage();
        if (!string.IsNullOrWhiteSpace(selected)) return selected;

        var candidates = await Task.Run(AppConfig.DiscoverDbStorageCandidates);
        if (!string.IsNullOrWhiteSpace(_config.SelectedDbStorage))
            return candidates.Count > 0 ? await ChooseAccountAsync(candidates) : "";
        if (candidates.Count == 1) return candidates[0].Path;
        if (candidates.Count > 1) return await ChooseAccountAsync(candidates);
        return "";
    }

    private async Task<string> ChooseAccountAsync(IReadOnlyList<AppConfig.DbStorageCandidate> candidates)
    {
        if (_accountPickerOpen) return "";
        _accountPickerOpen = true;
        try
        {
            var box = new ComboBox { ItemsSource = candidates, DisplayMemberPath = nameof(AppConfig.DbStorageCandidate.DisplayName), MinWidth = 440 };
            box.SelectedIndex = 0;
            var dialog = new ContentDialog
            {
                Title = "选择要监听的微信账号",
                Content = box,
                PrimaryButtonText = "使用此账号",
                CloseButtonText = "稍后选择",
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || box.SelectedItem is not AppConfig.DbStorageCandidate choice)
                return "";
            _config.SelectedDbStorage = choice.Path;
            _config.Save();
            Log("✓ 已选择监听账号");
            return choice.Path;
        }
        finally { _accountPickerOpen = false; }
    }

    private async void RetryDetectButton_Click(object sender, RoutedEventArgs e)
    {
        await StartMonitorAsync();
    }

    private async void PickFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            var appWindow = (Application.Current as App)?.MainWindow;
            if (appWindow == null) return;
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(appWindow));
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;
            var path = folder.Path;
            var valid = await Task.Run(() => AppConfig.IsValidDbStorage(path));
            if (!valid)
            {
                Log("❌ 所选文件夹不是可用的微信数据库目录");
                return;
            }
            _config.SelectedDbStorage = path;
            _config.Save();
            Log("✓ 已选择微信数据目录");
            await StartMonitorAsync();
        }
        catch (Exception ex) { Log("选择微信数据目录失败（" + ex.GetType().Name + "）"); }
    }

    private async void SwitchAccountButton_Click(object sender, RoutedEventArgs e)
    {
        _config.SelectedDbStorage = "";
        _config.Save();
        _monitor?.Stop();
        await StartMonitorAsync();
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        _config = BuildConfigFromUi();
        _config.Save();
        Log("✓ 配置已保存");
        if (_monitor is { IsRunning: true })
        {
            _monitor.Stop();
            await StartMonitorAsync();
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        _userStopped = false;
        _config = BuildConfigFromUi();
        _config.Save();
        await StartMonitorAsync();
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _userStopped = true;
        _monitor?.Stop();
    }

    private AppConfig BuildConfigFromUi() => new()
    {
        DbStorage = DbStorageBox.Text.Trim(),
        SelectedDbStorage = _config.SelectedDbStorage,
        Passphrase = string.IsNullOrWhiteSpace(PassphraseBox.Password) ? null : PassphraseBox.Password.Trim(),
        KeysFile = string.IsNullOrWhiteSpace(KeysFileBox.Text) ? null : KeysFileBox.Text.Trim(),
        AutoStart = AutoStartSwitch.IsOn,
        NotificationLayout = (NotificationLayout)NotificationLayoutBox.SelectedIndex,
        OverviewEnabled = OverviewSwitch.IsOn,
        StackedBannersEnabled = StackedBannersSwitch.IsOn,
        DirectMode = (NotifyMode)DirectModeBox.SelectedIndex,
        GroupMode = (NotifyMode)GroupModeBox.SelectedIndex,
        BootConfigured = _config.BootConfigured,
    };

    private static readonly string LogFilePath = Path.Combine(Path.GetTempPath(), "WxToastNotifier.log");

    private void Log(string line)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        var entry = $"[{stamp}] {line}";
        try { File.AppendAllText(LogFilePath, entry + Environment.NewLine); } catch { }
        DispatcherQueue.TryEnqueue(() =>
        {
            _logLines.Enqueue(entry);
            while (_logLines.Count > 300) _logLines.Dequeue();
            LogText.Text = string.Join(Environment.NewLine, _logLines);
            LogText.UpdateLayout();
        });
    }
}
