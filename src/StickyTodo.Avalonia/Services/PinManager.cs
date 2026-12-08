using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using StickyTodo.Notes.Views;

namespace StickyTodo.Notes.Services;

/// <summary>
/// 截图 → 框选 → 贴图 / 提取文字。<see cref="ScreenCaptureService"/> 抓的是整个虚拟桌面，
/// 遮罩层只负责框选；贴出来的图是独立的置顶小窗（Avalonia 版没有 OLE 剪贴板位图，
/// 所以这里只做「贴到桌面」，文字另走 OCR）。
/// </summary>
public sealed class PinManager
{
    private readonly List<PinWindow> _pins = new();

    private byte[]? _lastPng;
    private PixelPoint _lastTopLeft;

    /// <summary>当前贴出来的图窗数量（托盘用）。</summary>
    public int Count => _pins.Count;

    /// <summary>F1：抓屏 → 弹遮罩 → 用户框选 → 贴图或提取文字。</summary>
    public async Task CaptureAndPinAsync()
    {
        Log.Info("[pin] F1 触发");
        try
        {
            var png = await Task.Run(ScreenCaptureService.CaptureVirtualScreenPng);
            if (png is null)
            {
                Log.Warn("[pin] 抓屏失败");
                return;
            }

            var overlay = new SnipOverlayWindow(png);
            var result = await overlay.ShowAsync();
            if (result is null)
            {
                return;
            }

            if (result.LongShotRegion is { } region)
            {
                var bar = new LongShotBarWindow(region);
                var longShot = await bar.ShowAsync();
                if (longShot is null)
                {
                    return;
                }

                _lastPng = longShot;
                _lastTopLeft = new PixelPoint(region.X, region.Y);
                Pin(longShot, _lastTopLeft);
                return;
            }

            if (result.Png is not { Length: > 0 } image)
            {
                return;
            }

            _lastPng = image;
            _lastTopLeft = result.TopLeft;
            Pin(image, result.TopLeft);
        }
        catch (Exception ex)
        {
            Log.Error("[pin] 截图流程失败：" + ex);
        }
    }

    /// <summary>F3：把上一张截图再贴一张（位置同上次）。</summary>
    public void PinLast()
    {
        if (_lastPng is { Length: > 0 } png)
        {
            Pin(png, _lastTopLeft);
        }
    }

    private void Pin(byte[] png, PixelPoint topLeft)
    {
        var window = new PinWindow(png)
        {
            Position = topLeft,
        };

        window.Closed += (_, _) =>
        {
            _pins.Remove(window);
            Log.Info("[pin] 贴图窗关闭，剩余 " + _pins.Count);
        };

        _pins.Add(window);
        window.Show();
        window.Activate();
        _ = CopyImageToClipboardAsync(window, png);
        Log.Info("[pin] 贴图已贴出：" + window.Width + "x" + window.Height);
    }

    /// <summary>
    /// 把截图放进剪贴板。Avalonia 的 SetBitmapAsync 是延迟渲染：必须 FlushAsync()
    /// 把数据立刻交给系统，之后才能释放 Bitmap（见 Avalonia issue #21334）。
    /// </summary>
    private static async Task CopyImageToClipboardAsync(Window owner, byte[] png)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(owner)?.Clipboard;
            if (clipboard is null)
            {
                return;
            }

            using var bitmap = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(png));
            await clipboard.SetBitmapAsync(bitmap);
            await clipboard.FlushAsync();
            Log.Info("[pin] 图片已复制到剪贴板");
        }
        catch (Exception ex)
        {
            Log.Warn("[pin] 复制图片到剪贴板失败：" + ex.Message);
        }
    }

    /// <summary>关掉所有贴图。</summary>
    public int CloseAll()
    {
        var all = _pins.ToArray();
        foreach (var window in all)
        {
            window.Close();
        }

        return all.Length;
    }
}