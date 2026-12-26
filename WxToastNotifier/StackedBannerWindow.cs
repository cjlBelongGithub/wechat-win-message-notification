using System.Runtime.InteropServices;
using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage.Streams;
using WxToastNotifier.Models;
using WxToastNotifier.Services;

namespace WxToastNotifier;

/// <summary>管理独立的玻璃横幅，最新消息位于顶部。</summary>
internal sealed class StackedBannerWindow
{
    private const int MaxCards = 4;
    private readonly List<GlassBanner> _cards = new();

    public void Add(NewMessage message, string? avatarPath)
    {
        var card = new GlassBanner(message, avatarPath, Remove);
        _cards.Insert(0, card);
        if (_cards.Count > MaxCards) Remove(_cards[^1]);
        Arrange();
        card.Enter();
    }

    private void Remove(GlassBanner card)
    {
        if (!_cards.Remove(card)) return;
        card.Exit();
        Arrange();
    }

    private void Arrange()
    {
        var work = DisplayArea.Primary.WorkArea;
        var scale = GlassBanner.GetScale();
        int Px(int n) => (int)Math.Round(n * scale);
        var bottom = work.Y + work.Height - Px(18);
        for (var i = _cards.Count - 1; i >= 0; i--)
        {
            bottom -= Px(GlassBanner.Height);
            _cards[i].Place(new RectInt32(work.X + work.Width - Px(GlassBanner.Width) - Px(18),
                bottom, Px(GlassBanner.Width), Px(GlassBanner.Height)));
            bottom -= Px(8);
        }
    }

    public void Clear()
    {
        var cards = _cards.ToArray();
        _cards.Clear();
        foreach (var card in cards) card.Exit();
    }
}

/// <summary>使用 Windows 自带桌面亚克力和 XAML 动画。</summary>
internal sealed class GlassBanner : Window
{
    public const int Width = 370;
    public const int Height = 88;
    private readonly Border _root;
    private readonly CompositeTransform _transform = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly DispatcherTimer _slideTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly Stopwatch _slideClock = new();
    private readonly Action<GlassBanner> _dismiss;
    private Storyboard? _animation;
    private bool _exiting;
    private RectInt32 _bounds;
    private bool _sliding;
    private bool _slideEntering;

    public GlassBanner(NewMessage message, string? avatarPath, Action<GlassBanner> dismiss)
    {
        _dismiss = dismiss;
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsMinimizable = false;
        presenter.IsMaximizable = false;
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        // 避免通知抢占正在输入的窗口。
        var exStyle = GetWindowLong(hwnd, -20);
        SetWindowLong(hwnd, -20, (exStyle | 0x08000000 | 0x00000080) & ~0x00040000);
        var corner = 2;
        _ = DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int));

        var glass = MicaController.IsSupported();
        if (glass)
        {
            try { SystemBackdrop = new BannerBackdrop(); }
            catch { glass = false; }
        }
        var dark = Application.Current.RequestedTheme == ApplicationTheme.Dark;

        var avatar = new Border
        {
            Width = 44, Height = 44, CornerRadius = new CornerRadius(22),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(ColorHelper.FromArgb(255, 68, 91, 82)),
            Child = new TextBlock { Text = "微", FontSize = 18, Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        if (!string.IsNullOrEmpty(avatarPath)) _ = LoadAvatarAsync(avatar, avatarPath);

        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = message.GroupName == null ? message.DisplayName : message.DisplayName + " · " + message.GroupName,
            FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(dark ? Colors.White : ColorHelper.FromArgb(255, 25, 25, 25)),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        text.Children.Add(new TextBlock
        {
            Text = message.Content.Replace('\n', ' ').Replace('\r', ' '), FontSize = 13,
            Foreground = new SolidColorBrush(dark ? ColorHelper.FromArgb(255, 210, 210, 210) : ColorHelper.FromArgb(255, 70, 70, 70)),
            MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis
        });
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(avatar);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        _root = new Border
        {
            RequestedTheme = ElementTheme.Default,
            CornerRadius = new CornerRadius(20), BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(dark ? ColorHelper.FromArgb(45, 255, 255, 255) : ColorHelper.FromArgb(45, 0, 0, 0)),
            Background = new SolidColorBrush(glass ? Colors.Transparent :
                dark ? ColorHelper.FromArgb(255, 32, 32, 32) : ColorHelper.FromArgb(255, 243, 243, 243)),
            Padding = new Thickness(14, 8, 16, 8),
            Child = row, Opacity = 0, RenderTransform = _transform,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };
        _root.Tapped += (_, _) =>
        {
            _dismiss(this);
            WeChatProcessService.ActivateOrLaunch();
        };
        _root.RightTapped += (_, _) => _dismiss(this);
        Content = _root;
        _timer.Tick += (_, _) => { _timer.Stop(); _dismiss(this); };
        _slideTimer.Tick += (_, _) => UpdateSlide();
        Closed += (_, _) => { _timer.Stop(); _slideTimer.Stop(); _animation?.Stop(); };
    }

    public static double GetScale()
    {
        var display = DisplayArea.Primary;
        // 使用主显示器的有效 DPI，尺寸以物理像素传给 AppWindow。
        var point = new PointInt32(display.WorkArea.X + 1, display.WorkArea.Y + 1);
        var monitor = MonitorFromPoint(point, 2);
        return GetDpiForMonitor(monitor, 0, out var x, out _) == 0 && x > 0 ? x / 96.0 : 1;
    }

    public void Place(RectInt32 bounds)
    {
        _bounds = bounds;
        AppWindow.MoveAndResize(bounds);
        if (_sliding) UpdateSlide();
    }

    public void Enter()
    {
        StartSlide(true);
        AppWindow.Show(false);
        Animate(true, null);
        _timer.Start();
    }

    public void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        _timer.Stop();
        StartSlide(false);
        Animate(false, Close);
    }

    private void StartSlide(bool entering)
    {
        _slideEntering = entering;
        _sliding = true;
        _slideClock.Restart();
        UpdateSlide();
        _slideTimer.Start();
    }

    private void UpdateSlide()
    {
        var duration = _slideEntering ? 320.0 : 210.0;
        var t = Math.Clamp(_slideClock.Elapsed.TotalMilliseconds / duration, 0, 1);
        var amount = _slideEntering ? Math.Pow(1 - t, 3) : Math.Pow(t, 3);
        var offset = (int)Math.Round(20 * (_bounds.Width / (double)Width) * amount);
        AppWindow.Move(new PointInt32(_bounds.X + offset, _bounds.Y));
        if (t < 1) return;
        _sliding = false;
        _slideTimer.Stop();
        _slideClock.Stop();
    }

    private void Animate(bool entering, Action? completed)
    {
        _animation?.Stop();
        var duration = new Duration(TimeSpan.FromMilliseconds(entering ? 320 : 210));
        var story = new Storyboard();
        void AddAnimation(DependencyObject target, string property, double from, double to)
        {
            var animation = new DoubleAnimation
            {
                From = from, To = to, Duration = duration,
                EasingFunction = new CubicEase { EasingMode = entering ? EasingMode.EaseOut : EasingMode.EaseIn }
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            story.Children.Add(animation);
        }
        AddAnimation(_root, "Opacity", entering ? 0 : 1, entering ? 1 : 0);
        AddAnimation(_transform, "ScaleX", entering ? 0.96 : 1, entering ? 1 : 0.97);
        AddAnimation(_transform, "ScaleY", entering ? 0.96 : 1, entering ? 1 : 0.97);
        if (completed != null) story.Completed += (_, _) => completed();
        _animation = story;
        story.Begin();
    }

    private static async Task LoadAvatarAsync(Border border, string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var bytes = File.ReadAllBytes(path);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            border.Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        }
        catch { }
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(PointInt32 point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
}

/// <summary>使用与主窗口相同的 Mica 材质，保持非激活横幅的背景效果。</summary>
internal sealed class BannerBackdrop : SystemBackdrop
{
    private MicaController? _controller;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        var config = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        config.IsInputActive = true;
        config.Theme = SystemBackdropTheme.Default;
        _controller = new MicaController { Kind = MicaKind.Base };
        _controller.AddSystemBackdropTarget(target);
        _controller.SetSystemBackdropConfiguration(config);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        _controller?.RemoveSystemBackdropTarget(target);
        _controller?.Dispose();
        _controller = null;
        base.OnTargetDisconnected(target);
    }
}

