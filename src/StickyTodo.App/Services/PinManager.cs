using System.Windows;
using System.Windows.Media.Imaging;
using Serilog;
using StickyTodo.App.Views;

namespace StickyTodo.App.Services;

/// <summary>
/// 贴图管理：F1 截图 → 编辑 → 贴到桌面；F3 把上一次的截图再贴一张。
///
/// 贴图是独立的置顶小窗（不是看板），可以同时存在很多张，
/// 关掉最后一张不影响程序，也不会进「会话恢复」。
/// </summary>
public sealed class PinManager
{
    private readonly List<PinWindow> _pins = new();

    /// <summary>GIF 录屏：F1 正在录 GIF 时不要再弹截图遮罩（会把压暗层录进去）。</summary>
    private readonly GifRecordingService? _gifs;

    private BitmapSource? _lastImage;
    private Point? _lastTopLeft;

    /// <summary>正在抓屏：F1 连按两次不要叠出两个覆盖层。</summary>
    private bool _capturing;

    /// <summary>当前贴着的图片数量。</summary>
    public int Count => _pins.Count;

    /// <summary>有没有「上一次的截图」可以直接再贴一张（F3 用）。</summary>
    public bool HasLastImage => _lastImage is not null;

    public PinManager(GifRecordingService? gifs = null)
    {
        _gifs = gifs;
    }

    /// <summary>
    /// F1：截取整个屏幕 → 让用户框选/标注 → 贴到桌面。
    /// 返回贴出来的窗口；用户取消则返回 null。
    /// </summary>
    public async Task<PinWindow?> CaptureAndPinAsync()
    {
        if (IsRecordingGif())
        {
            return null;
        }

        // 记下截图前的前台窗口：遮罩是模态窗，关掉时 Windows/WPF 会去激活
        // 本进程里上一次活跃的窗口（往往是某个看板），看板就被顶到前面了。
        // 截完（或取消）后把前台还原回去，看板的层级也就不会被改变。
        var previousForeground = GetForegroundWindow();

        try
        {
            var overlay = await ShowOverlayAsync();
            if (overlay is null)
            {
                return null;
            }

            return ShowOverlayAndPin(overlay);
        }
        finally
        {
            RestoreForeground(previousForeground);
        }
    }

    /// <summary>把前台还给截图前的那个窗口（还活着才还）。</summary>
    private static void RestoreForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            return;
        }

        try
        {
            _ = SetForegroundWindow(hwnd);
        }
        catch (Exception)
        {
            // 前台切换失败不影响截图结果
        }
    }

    /// <summary>
    /// 抓屏 → 弹遮罩 → 等用户确认。返回遮罩窗口（已确认），取消/在抓屏返回 null。
    /// 整屏 BitBlt 在这台机器上约 100ms：放后台线程抓，UI 不会先冻一下才出遮罩。
    /// </summary>
    private async Task<SnipOverlayWindow?> ShowOverlayAsync()
    {
        if (_capturing)
        {
            return null;
        }

        _capturing = true;
        try
        {
            var screenshot = await Task.Run(ScreenCaptureService.CaptureVirtualScreen);
            if (screenshot is null)
            {
                Log.Warning("[pin] 抓屏失败");
                return null;
            }

            var overlay = new SnipOverlayWindow(screenshot)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
            };

            return overlay.ShowDialog() == true ? overlay : null;
        }
        finally
        {
            _capturing = false;
        }
    }

    /// <summary>正在录 GIF：此时弹截图遮罩只会把压暗层录进去。</summary>
    private bool IsRecordingGif()
    {
        if (_gifs is not { IsRecording: true })
        {
            return false;
        }

        Log.Information("[pin] 正在录 GIF，先不开截图遮罩");
        return true;
    }


    private PinWindow? ShowOverlayAndPin(SnipOverlayWindow overlay)
    {
        // 长截图：遮罩已经关了，这里开拼接条，完成后照常贴出来
        if (overlay.LongShotRegion is { } longShotRegion)
        {
            return PinLongShot(overlay, longShotRegion);
        }

        var result = overlay.Result;

        if (result is null)
        {
            return null;
        }

        _lastImage = result;
        _lastTopLeft = overlay.SelectionTopLeft;

        // 「复制」按钮：图已经进剪贴板了，不用再贴一张
        if (overlay.CopiedOnly)
        {
            Log.Information("[pin] 已复制到剪贴板：{Width}x{Height}（未贴到桌面）",
                result.PixelWidth, result.PixelHeight);
            return null;
        }

        Log.Information("[pin] 截图已贴出：{Width}x{Height}（同时已复制到剪贴板）",
            result.PixelWidth, result.PixelHeight);
        return Pin(result, _lastTopLeft);
    }

    /// <summary>长截图收尾：滚动拼接条关掉后，和普通截图一样贴到桌面 + 进剪贴板。</summary>
    private PinWindow? PinLongShot(SnipOverlayWindow overlay, System.Drawing.Rectangle region)
    {
        var bar = new Views.LongShotBarWindow(region);
        if (bar.ShowDialog() != true || bar.Result is not { } image)
        {
            Log.Information("[pin] 长截图取消");
            return null;
        }

        _lastImage = image;
        _lastTopLeft = overlay.SelectionTopLeft;
        CopyImageToClipboard(image);

        Log.Information("[pin] 长截图已贴出：{Width}x{Height}", image.PixelWidth, image.PixelHeight);
        return Pin(image, _lastTopLeft);
    }

    /// <summary>
    /// 剪贴板写入必须在 WPF UI 线程的 Dispatcher 上：Clipboard.SetImage 内部的
    /// BmpBitmapEncoder 是 DispatcherObject，放到没有 Dispatcher 的后台线程会
    /// NullReferenceException → FailFast 闪退。
    /// </summary>
    private static void CopyImageToClipboard(System.Windows.Media.Imaging.BitmapSource image)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher
            ?? System.Windows.Threading.Dispatcher.CurrentDispatcher;
        dispatcher.BeginInvoke(new Action(() =>
        {
            OleThread.Ensure();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    System.Windows.Clipboard.SetImage(image);
                    return;
                }
                catch (Exception)
                {
                    if (attempt >= 3)
                    {
                        return;
                    }

                    System.Threading.Thread.Sleep(120);
                }
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>F3：把上一次的截图再贴一张（每次错开一点，避免完全重叠）。</summary>
    public PinWindow? PinLast()
    {
        if (_lastImage is null)
        {
            // 没有截图记录就试试剪贴板里的图片
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } clipboardImage)
            {
                _lastImage = clipboardImage;
                _lastTopLeft = null;
            }
            else
            {
                Log.Information("[pin] 没有可贴的截图");
                return null;
            }
        }

        var offset = (_pins.Count % 6) * 24;
        var origin = _lastTopLeft;

        Point? position = origin is null
            ? null
            : new Point(origin.Value.X + offset, origin.Value.Y + offset);

        Log.Information("[pin] 再贴一张（当前 {Count} 张）", _pins.Count + 1);
        return Pin(_lastImage, position);
    }

    /// <summary>贴出一张图。</summary>
    public PinWindow Pin(BitmapSource image, Point? topLeft)
    {
        var window = new PinWindow(image, topLeft);
        window.PinClosed += (_, _) => _pins.Remove(window);

        _pins.Add(window);
        window.Show();

        return window;
    }

    /// <summary>解锁所有贴图（锁定时窗口是鼠标穿透的，托盘菜单留个总开关）。</summary>
    public int UnlockAll()
    {
        var count = 0;

        foreach (var pin in _pins.ToList())
        {
            if (pin.IsLockedPin)
            {
                pin.SetLocked(false);
                count++;
            }
        }

        return count;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);

    /// <summary>关掉所有贴图。</summary>
    public int CloseAll()
    {
        var count = _pins.Count;

        foreach (var pin in _pins.ToList())
        {
            pin.Close();
        }

        _pins.Clear();
        return count;
    }
}
