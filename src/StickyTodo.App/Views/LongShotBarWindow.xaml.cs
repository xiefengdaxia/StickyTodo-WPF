using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using StickyTodo.Core.Services;

namespace StickyTodo.App.Views;

/// <summary>
/// 滚动长截图：盯住一块屏幕区域，用户往下滚页面，这里每 180ms 抓一帧，
/// 用 <see cref="ScrollStitcher"/> 找出重叠并只把新出现的行接上去。
///
/// <para>条本身用 WDA_EXCLUDEFROMCAPTURE 排除在抓屏之外，压在选区上也不会被拼进去。</para>
/// </summary>
public partial class LongShotBarWindow : Window
{
    private const uint WdaExcludeFromCapture = 0x11;

    private readonly System.Drawing.Rectangle _region;
    private readonly DispatcherTimer _timer;

    private ScrollStitcher? _stitcher;
    private int _frameWidth;
    private int _frameHeight;
    private bool _busy;
    private bool _finishing;

    /// <summary>拼好的长图；取消时为 null。</summary>
    public BitmapSource? Result { get; private set; }

    public LongShotBarWindow(System.Drawing.Rectangle region)
    {
        InitializeComponent();

        _region = region;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _timer.Tick += (_, _) => CaptureTick();

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                // 自己也别出现在截图里
                _ = SetWindowDisplayAffinity(handle, WdaExcludeFromCapture);
            }
        };

        Loaded += (_, _) =>
        {
            PlaceBar();
            Activate();
            Focus();
            _timer.Start();
        };

        Closed += (_, _) => _timer.Stop();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                Finish();
                e.Handled = true;
            }
        };

        // 拖条本身可以挪位置（按钮上的点击留给按钮）
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is System.Windows.Controls.Button)
            {
                return;
            }

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // 鼠标已经松开
            }
        };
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

            var stride = frame.PixelWidth * 4;
            var bytes = ToBgra(frame);

            if (_stitcher is null)
            {
                _frameWidth = frame.PixelWidth;
                _frameHeight = frame.PixelHeight;
                _stitcher = new ScrollStitcher(_frameWidth, _frameHeight, stride, bytes);
                UpdateStatus();
                return;
            }

            var added = _stitcher.TryAppend(bytes);
            if (added > 0)
            {
                Serilog.Log.Debug("[longshot] 接上 {Rows} 行 → {Height}px", added, _stitcher.Height);
                UpdateStatus();
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "[longshot] 抓帧失败");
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

    private static byte[] ToBgra(BitmapSource source)
    {
        var converted = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        var stride = converted.PixelWidth * 4;
        var bytes = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(bytes, stride, 0);
        return bytes;
    }

    private BitmapSource? CaptureRegion()
    {
        try
        {
            using var bitmap = new System.Drawing.Bitmap(
                _region.Width, _region.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);

            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(
                    _region.Left, _region.Top, 0, 0,
                    new System.Drawing.Size(_region.Width, _region.Height),
                    System.Drawing.CopyPixelOperation.SourceCopy);
            }

            var handle = bitmap.GetHbitmap();
            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(
                    handle, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                _ = DeleteObject(handle);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "[longshot] 区域抓屏失败");
            return null;
        }
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Finish();

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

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
            // 一帧都没滚动：不值得生成，直接按取消处理
            DialogResult = false;
            return;
        }

        var bytes = _stitcher.Compose();
        var image = BitmapSource.Create(
            _frameWidth, _stitcher.Height, 96, 96, PixelFormats.Bgra32, null, bytes, _frameWidth * 4);
        image.Freeze();

        Serilog.Log.Information("[longshot] 完成：{Width}x{Height}，{Frames} 帧", image.PixelWidth, image.PixelHeight, _stitcher.FrameCount);
        Result = image;
        DialogResult = true;
    }

    /// <summary>
    /// 摆在选区下方；下方放不下就放上方，左右不出所在显示器。
    /// 窗口是按 DIP 定位的，而选区和显示器是物理像素，先按本窗口 DPI 折算。
    /// </summary>
    private void PlaceBar()
    {
        // WPF 的 Left/Top 是 96 DPI 的逻辑单位，屏幕上还要再乘显示器缩放：
        // 取选区所在显示器的真实比例（GetDpiForWindow 在这个窗口上会返回 96，不可靠）
        var scale = Services.ScreenCaptureService.DpiScaleFor(_region);
        if (scale <= 0)
        {
            scale = 1;
        }

        var toDip = 1 / scale;

        var monitor = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point(_region.Left + _region.Width / 2, _region.Top + _region.Height / 2)).WorkingArea;


        var monitorLeft = monitor.Left * toDip;
        var monitorTop = monitor.Top * toDip;
        var monitorRight = monitor.Right * toDip;
        var monitorBottom = monitor.Bottom * toDip;

        var regionTop = _region.Top * toDip;
        var regionRight = _region.Right * toDip;
        var regionBottom = _region.Bottom * toDip;

        Left = Math.Clamp(regionRight - Width,
            monitorLeft + 8,
            Math.Max(monitorLeft + 8, monitorRight - Width - 8));

        Top = regionBottom + 10;
        if (Top + Height > monitorBottom - 8)
        {
            Top = regionTop - Height - 10;
        }

        Top = Math.Max(monitorTop + 8, Top);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);


    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}