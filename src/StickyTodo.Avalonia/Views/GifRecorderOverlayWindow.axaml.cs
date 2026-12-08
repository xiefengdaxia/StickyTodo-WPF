using System.Drawing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using StickyTodo.Notes.Services;

namespace StickyTodo.Notes.Views;

/// <summary>录制中的浮窗：计时、帧数、停止/取消；附近有一圈红框标出录制范围。</summary>
public partial class GifRecorderOverlayWindow : Window
{
    private const double BorderDip = 2;

    private readonly GifRecorder _recorder;
    private readonly Rectangle _region;
    private readonly DispatcherTimer _timer;
    private readonly TaskCompletionSource<bool> _done = new();
    private readonly List<Window> _borderParts = new();

    private DateTime _started;
    private bool _cancelled;

    public GifRecorderOverlayWindow(GifRecorder recorder, Rectangle region, string? regionText)
    {
        InitializeComponent();

        _recorder = recorder;
        _region = region;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => Tick();

        Opened += (_, _) =>
        {
            _started = DateTime.UtcNow;
            PlaceOverlay();
            DrawBorder();
            Activate();
            Focus();
            _timer.Start();
            DetailText.Text = regionText ?? string.Empty;
        };

        PointerPressed += (_, e) =>
        {
            try
            {
                if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                {
                    BeginMoveDrag(e);
                }
            }
            catch (InvalidOperationException)
            {
                // 鼠标已松开
            }
        };
    }

    /// <summary>等用户点停止（true）或取消（false）。</summary>
    public async Task<bool> WaitAsync()
    {
        Show();
        return await _done.Task;
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        CloseBorder();
        base.OnClosed(e);
        _done.TrySetResult(!_cancelled);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _cancelled = true;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            Close();
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    private void Stop_Click(object? sender, RoutedEventArgs e) => Close();

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        _cancelled = true;
        Close();
    }

    private void Tick()
    {
        var elapsed = DateTime.UtcNow - _started;
        TimerText.Text = ((int)elapsed.TotalMinutes).ToString("00") + ":" + elapsed.Seconds.ToString("00");
        FrameText.Text = _recorder.FrameCount + " 帧";
        DetailText.Text = "最多 30 秒，F4 / F6 或「停止」结束";

        if (elapsed > GifRecorder.MaxDuration)
        {
            Close();
        }
    }

    /// <summary>浮窗摆在录制区域右上外侧（放不下就塞进去），一直置顶。</summary>
    private void PlaceOverlay()
    {
        var scale = Screens.ScreenFromPoint(new PixelPoint(_region.Left, _region.Top))?.Scaling ?? 1.0;
        var barWidth = (int)Math.Round(Math.Max(1, Bounds.Width) * scale);
        var barHeight = (int)Math.Round(Math.Max(1, Bounds.Height) * scale);
        var bounds = ScreenCaptureService.GetVirtualScreenBounds();

        var x = _region.Right - barWidth;
        var y = _region.Bottom + (int)Math.Round(10 * scale);
        if (y + barHeight > bounds.Bottom - 8)
        {
            y = _region.Top - barHeight - (int)Math.Round(10 * scale);
        }

        x = Math.Max(bounds.Left + 8, Math.Min(x, bounds.Right - barWidth - 8));
        y = Math.Max(bounds.Top + 8, Math.Min(y, bounds.Bottom - barHeight - 8));
        Position = new PixelPoint(x, y);
    }

    /// <summary>四条 2px 红边（用四个无背景小窗画，不挡鼠标点击）。</summary>
    private void DrawBorder()
    {
        var convert = Avalonia.Media.Brush.Parse("#FFFF3A3A");
        var parts = new (int X, int Y, int W, int H)[]
        {
            (_region.Left, _region.Top, _region.Width, (int)BorderDip),
            (_region.Left, _region.Bottom - (int)BorderDip, _region.Width, (int)BorderDip),
            (_region.Left, _region.Top, (int)BorderDip, _region.Height),
            (_region.Right - (int)BorderDip, _region.Top, (int)BorderDip, _region.Height),
        };

        foreach (var (x, y, w, h) in parts)
        {
            var part = new Window
            {
                SystemDecorations = SystemDecorations.None,
                CanResize = false,
                ShowInTaskbar = false,
                Topmost = true,
                Background = convert,
                Position = new PixelPoint(x, y),
                Width = Math.Max(1, w),
                Height = Math.Max(1, h),
                IsHitTestVisible = false,
            };

            part.Show();
            _borderParts.Add(part);
        }
    }

    private void CloseBorder()
    {
        foreach (var part in _borderParts)
        {
            part.Close();
        }

        _borderParts.Clear();
    }
}