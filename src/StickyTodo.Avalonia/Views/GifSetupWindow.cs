using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using StickyTodo.Core.Services;

namespace StickyTodo.Notes.Views;

/// <summary>GIF 录屏设置卡：区域/整屏、3 秒倒计时、清晰度。结果交给录制流程。</summary>
public sealed record GifSetupResult(string Mode, bool Countdown, string Quality);

/// <summary>
/// 开始录制前的设置卡（Avalonia 版）。默认值来自上次设置，确认后写回。
/// </summary>
public sealed class GifSetupWindow : Window
{
    private readonly AppSettingsService _settings;
    private readonly TaskCompletionSource<GifSetupResult?> _done = new();

    private readonly RadioButton _region;
    private readonly RadioButton _fullScreen;
    private readonly CheckBox _countdown;
    private readonly ComboBox _quality;

    public GifSetupWindow(AppSettingsService settings)
    {
        _settings = settings;

        Title = "GIF 录屏";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        SystemDecorations = SystemDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        var isRegion = !string.Equals(settings.GifLastMode, AppSettingsService.GifModeFullScreen, StringComparison.OrdinalIgnoreCase);
        _region = new RadioButton { Content = "区域录制（拖框选择）", IsChecked = isRegion, GroupName = "gif-mode" };
        _fullScreen = new RadioButton { Content = "整屏录制（点击选择屏幕）", IsChecked = !isRegion, GroupName = "gif-mode" };

        _countdown = new CheckBox { Content = "开始前 3 秒倒计时", IsChecked = settings.GifCountdown };

        _quality = new ComboBox
        {
            ItemsSource = new[] { "低（8fps / 960 / 64 色）", "中（12fps / 1280 / 128 色）", "高（20fps / 原尺寸 / 256 色）" },
            SelectedIndex = settings.GifQuality switch
            {
                AppSettingsService.GifQualityLow => 0,
                AppSettingsService.GifQualityHigh => 2,
                _ => 1,
            },
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var start = new Button
        {
            Content = "开始录制",
            Padding = new Thickness(16, 5, 16, 5),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.Parse("#FFFF3A3A")),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
        };
        start.Click += (_, _) => Submit();

        var cancel = new Button
        {
            Content = "取消",
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(14, 5, 14, 5),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.Parse("#26FFFFFF")),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
        };
        cancel.Click += (_, _) => Dismiss(null);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        buttons.Children.Add(start);
        buttons.Children.Add(cancel);

        var panel = new StackPanel { Margin = new Thickness(18, 14, 18, 14), Spacing = 9 };
        panel.Children.Add(new TextBlock
        {
            Text = "GIF 录屏",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
        });
        panel.Children.Add(_region);
        panel.Children.Add(_fullScreen);
        panel.Children.Add(_countdown);
        panel.Children.Add(new TextBlock
        {
            Text = "清晰度",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#B0FFFFFF")),
            Margin = new Thickness(0, 4, 0, 0),
        });
        panel.Children.Add(_quality);
        panel.Children.Add(buttons);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F0202124")),
            CornerRadius = new CornerRadius(10),
            BorderBrush = new SolidColorBrush(Color.Parse("#40FFFFFF")),
            BorderThickness = new Thickness(1),
            Child = panel,
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape)
            {
                Dismiss(null);
                e.Handled = true;
            }
        };
    }

    public async Task<GifSetupResult?> ShowAsync()
    {
        Show();
        Activate();
        return await _done.Task;
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _done.TrySetResult(null);
    }

    private void Submit()
    {
        var mode = _fullScreen.IsChecked == true
            ? AppSettingsService.GifModeFullScreen
            : AppSettingsService.GifModeRegion;
        var quality = _quality.SelectedIndex switch
        {
            0 => AppSettingsService.GifQualityLow,
            2 => AppSettingsService.GifQualityHigh,
            _ => AppSettingsService.GifQualityMedium,
        };

        _settings.GifLastMode = mode;
        _settings.GifCountdown = _countdown.IsChecked == true;
        _settings.GifQuality = quality;

        var result = new GifSetupResult(mode, _countdown.IsChecked == true, quality);
        _done.TrySetResult(result);
        Close();
    }

    private void Dismiss(GifSetupResult? result)
    {
        _done.TrySetResult(result);
        Close();
    }
}