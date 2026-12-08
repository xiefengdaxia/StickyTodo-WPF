using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using StickyTodo.Core.Services;
using StickyTodo.Notes.Services;

namespace StickyTodo.Notes.Views;

/// <summary>
/// 滚动长截图（Avalonia 版）：盯住一块屏幕区域，每 180ms 抓一帧，
/// 用 <see cref="ScrollStitcher"/> 找重叠，只把新出现的行接到结果尾部。
/// 条摆在选区下方（放不下就上方），不在选区里，所以不会被拼进去。
/// </summary>
public partial class LongShotBarWindow : Window
{
    private readonly Rectangle _region;
    private readonly DispatcherTimer _timer;
    private readonly TaskCompletionSource<byte[]?> _done = new();

    private ScrollStitcher? _stitcher;
    private int _frameWidth;
    private int _frameHeight;
    private bool _busy;
    private bool _finishing;
    private byte[]? _result;

    public LongShotBarWindow(Rectangle region)
    {
        InitializeComponent();

        _region = region;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _timer.Tick += (_, _) => CaptureTick();

        Opened += (_, _) =>
        {
            PlaceBar();
            Activate();
            Focus();
            _timer.Start();
            Log.Info("[longshot] 拼接条就位，开始抓帧 region="
                     + _region.Left + "," + _region.Top + " " + _region.Width + "x" + _region.Height);
        };
    }

    public async Task<byte[]?> ShowAsync()
    {
        Show();
        return await _done.Task;
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _done.TrySetResult(_result);
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _timer.Stop();
            _result = null;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            Finish();
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    private void Done_Click(object? sender, RoutedEventArgs e) => Finish();

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _result = null;
        Close();
    }

    private void CaptureTick()
    {
        if (_busy || _finishing || _region.Width < 8 || _region.Height < 8)
        {
            return;
        }

        _busy = true;
        try
        {
            var frame = CaptureRegion();
            if (frame is null)
            {
                return;
            }

            if (_stitcher is null)
            {
                _frameWidth = _region.Width;
                _frameHeight = _region.Height;
                _stitcher = new ScrollStitcher(_frameWidth, _frameHeight, _frameWidth * 4, frame);
                Log.Info("[longshot] 首帧 " + _frameWidth + "x" + _frameHeight);
                UpdateStatus();
                return;
            }

            var added = _stitcher.TryAppend(frame);
            if (added > 0)
            {
                Log.Info($"[longshot] 接上 {added} 行 → {_stitcher.Height}px");
                UpdateStatus();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("[longshot] 抓帧失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private void UpdateStatus() =>
        Status.Text = _stitcher is null
            ? "正在等待滚动…"
            : $"已拼接 {_stitcher.Height} px · {_stitcher.FrameCount} 帧，慢慢往下滚";

    /// <summary>抓选区的一帧，转成 BGRA32（A 一律 255，避免 PNG 成全透明）。</summary>
    private byte[]? CaptureRegion()
    {
        try
        {
            var width = _region.Width;
            var height = _region.Height;

            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(
                    _region.Left, _region.Top, 0, 0,
                    new System.Drawing.Size(width, height),
                    CopyPixelOperation.SourceCopy);
            }

            var bgra = new byte[width * height * 4];
            var data = bitmap.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.ReadOnly,
                PixelFormat.Format32bppRgb);
            try
            {
                var row = new byte[width * 4];
                for (var y = 0; y < height; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                    var dst = y * width * 4;
                    for (var x = 0; x < width; x++)
                    {
                        var src = x * 4;
                        bgra[dst + x * 4] = row[src];
                        bgra[dst + x * 4 + 1] = row[src + 1];
                        bgra[dst + x * 4 + 2] = row[src + 2];
                        bgra[dst + x * 4 + 3] = 255;
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            return bgra;
        }
        catch (Exception ex)
        {
            Log.Warn("[longshot] 区域抓屏失败：" + ex.Message);
            return null;
        }
    }

    private void Finish()
    {
        if (_finishing)
        {
            return;
        }

        _finishing = true;
        _timer.Stop();

        if (_stitcher is null || _stitcher.Height <= _frameHeight)
        {
            // 一帧都没滚动：不值得生成
            _result = null;
            Close();
            return;
        }

        try
        {
            var bytes = _stitcher.Compose();
            var width = _frameWidth;
            var height = _stitcher.Height;

            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            var data = bitmap.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                for (var y = 0; y < height; y++)
                {
                    Marshal.Copy(bytes, y * width * 4, data.Scan0 + y * data.Stride, width * 4);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            _result = stream.ToArray();

            Log.Info($"[longshot] 完成：{width}x{height}，{_stitcher.FrameCount} 帧");
            Close();
        }
        catch (Exception ex)
        {
            Log.Warn("[longshot] 生成失败：" + ex.Message);
            _result = null;
            Close();
        }
    }

    /// <summary>摆在选区下方（放不下就上方），不出整个虚拟屏。</summary>
    private void PlaceBar()
    {
        var scale = Screens.ScreenFromPoint(new PixelPoint(_region.Left, _region.Top))?.Scaling ?? 1.0;
        var bounds = ScreenCaptureService.GetVirtualScreenBounds();

        var barWidth = (int)Math.Round(Math.Max(1, Bounds.Width) * scale);
        var barHeight = (int)Math.Round(Math.Max(1, Bounds.Height) * scale);
        var gap = (int)Math.Round(10 * scale);

        var x = _region.Right - barWidth;
        var y = _region.Bottom + gap;

        if (y + barHeight > bounds.Bottom - 8)
        {
            y = _region.Top - barHeight - gap;
        }

        x = Math.Max(bounds.Left + 8, Math.Min(x, bounds.Right - barWidth - 8));
        y = Math.Max(bounds.Top + 8, Math.Min(y, bounds.Bottom - barHeight - 8));

        Position = new PixelPoint(x, y);

        Log.Info("[longshot] 条位置 " + x + "," + y + " 屏 " + bounds.Left + "," + bounds.Top
                 + " " + bounds.Width + "x" + bounds.Height + " scale=" + scale);
    }
}