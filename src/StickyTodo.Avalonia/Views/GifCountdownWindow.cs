using System.Drawing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace StickyTodo.Notes.Views;

/// <summary>录制前的 3 秒倒计时：浮在录制区域中央，数字每秒变化。</summary>
public sealed class GifCountdownWindow : Window
{
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _text;
    private readonly TaskCompletionSource<bool> _done = new();
    private int _remaining;

    public GifCountdownWindow(Rectangle region, int seconds = 3)
    {
        _remaining = Math.Max(1, seconds);

        Width = 180;
        Height = 120;
        CanResize = false;
        SystemDecorations = SystemDecorations.None;
        Background = Avalonia.Media.Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        ShowInTaskbar = false;
        Topmost = true;

        _text = new TextBlock
        {
            Text = _remaining.ToString(),
            FontSize = 64,
            FontWeight = FontWeight.Bold,
            Foreground = Avalonia.Media.Brushes.White,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };

        Content = new Border
        {
            Background = new SolidColorBrush(Avalonia.Media.Color.Parse("#B3000000")),
            CornerRadius = new CornerRadius(16),
            BorderBrush = new SolidColorBrush(Avalonia.Media.Color.Parse("#FFFF3A3A")),
            BorderThickness = new Thickness(3),
            Child = _text,
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _remaining--;
            if (_remaining <= 0)
            {
                _timer.Stop();
                _done.TrySetResult(true);
                Close();
                return;
            }

            _text.Text = _remaining.ToString();
        };

        Opened += (_, _) =>
        {
            var scale = Screens.Primary?.Scaling ?? 1.0;
            var width = (int)Math.Round(Width * scale);
            var height = (int)Math.Round(Height * scale);
            Position = new PixelPoint(
                region.Left + (region.Width - width) / 2,
                region.Top + (region.Height - height) / 2);
            _timer.Start();
        };
    }

    public async Task WaitAsync()
    {
        Show();
        await _done.Task;
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _done.TrySetResult(true);
        base.OnClosed(e);
    }
}