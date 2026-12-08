using System.Drawing;
using System.Drawing.Imaging;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using StickyTodo.Notes.Services;
using Point = Avalonia.Point;

namespace StickyTodo.Notes.Views;

/// <summary>框选结果：裁好的 PNG + 选区屏幕物理左上角；长截图时 Png 为空、带上滚动区域。</summary>
public sealed record SnipResult(
    byte[]? Png,
    PixelPoint TopLeft,
    System.Drawing.Rectangle? LongShotRegion);

/// <summary>
/// 截图遮罩（Avalonia 版）：整屏截图铺底，拖动框选。
/// 亮区 + 压暗背景靠两张同源图叠加（选中区用 Clip 切出来），Win7 不支持逐像素透明也能用。
/// </summary>
public partial class SnipOverlayWindow : Window
{
    private const double MinSize = 8;

    private readonly Avalonia.Media.Imaging.Bitmap _shot;
    private readonly byte[] _png;
    private readonly TaskCompletionSource<SnipResult?> _done = new();
    private readonly double _scale;

    private Point _origin;
    private Rect _selection;
    private bool _dragging;
    private bool _busy;
    private SnipResult? _result;

    public SnipOverlayWindow(byte[] png)
    {
        InitializeComponent();

        _png = png;
        _shot = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(png));
        _scale = Math.Max(1e-6, Screens.Primary?.Scaling ?? 1.0);

        var bounds = ScreenCaptureService.GetVirtualScreenBounds();
        Position = new PixelPoint(bounds.Left, bounds.Top);
        Width = Math.Max(1, bounds.Width / _scale);
        Height = Math.Max(1, bounds.Height / _scale);

        Backdrop.Source = _shot;
        BrightShot.Source = _shot;

        Cursor = new Cursor(StandardCursorType.Cross);

        Root.PointerPressed += Root_PointerPressed;
        Root.PointerMoved += Root_PointerMoved;
        Root.PointerReleased += Root_PointerReleased;
    }

    /// <summary>显示遮罩并等用户操作；取消返回 null。</summary>
    public async Task<SnipResult?> ShowAsync()
    {
        Show();
        Activate();
        Focus();
        return await _done.Task;
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _done.TrySetResult(_result);
        _shot.Dispose();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _result = null;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && HasSelection)
        {
            Pin_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.T && e.KeyModifiers.HasFlag(KeyModifiers.Control) && HasSelection)
        {
            Ocr_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.L && e.KeyModifiers.HasFlag(KeyModifiers.Control) && HasSelection)
        {
            LongShot_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    private bool HasSelection => _selection.Width >= MinSize && _selection.Height >= MinSize;

    private void Root_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_busy || !e.GetCurrentPoint(Root).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // 点在工具条上不开始框选
        if (Toolbar.IsVisible &&
            Toolbar.Bounds.Width > 0 &&
            Toolbar.Bounds.Contains(e.GetPosition(Toolbar)))
        {
            return;
        }

        _origin = e.GetPosition(Root);
        _selection = default;
        _dragging = true;
        HideSelection();
        e.Pointer.Capture(Root);
        e.Handled = true;
    }

    private void Root_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var point = e.GetPosition(Root);
        var x = Math.Min(_origin.X, point.X);
        var y = Math.Min(_origin.Y, point.Y);
        var w = Math.Abs(point.X - _origin.X);
        var h = Math.Abs(point.Y - _origin.Y);

        var maxW = Math.Max(1, Root.Bounds.Width);
        var maxH = Math.Max(1, Root.Bounds.Height);
        x = Math.Clamp(x, 0, maxW);
        y = Math.Clamp(y, 0, maxH);
        w = Math.Clamp(w, 0, maxW - x);
        h = Math.Clamp(h, 0, maxH - y);

        _selection = new Rect(x, y, w, h);
        ApplySelection();
        e.Handled = true;
    }

    private void Root_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        e.Pointer.Capture(null);
        ApplySelection();
        e.Handled = true;
    }

    private void ApplySelection()
    {
        if (!HasSelection)
        {
            HideSelection();
            return;
        }

        SelectionBorder.IsVisible = true;
        SelectionBorder.Width = _selection.Width;
        SelectionBorder.Height = _selection.Height;
        Canvas.SetLeft(SelectionBorder, _selection.X);
        Canvas.SetTop(SelectionBorder, _selection.Y);

        BrightShot.IsVisible = true;
        BrightShot.Clip = new RectangleGeometry(_selection);

        Toolbar.IsVisible = true;
        HintBox.IsVisible = false;
    }

    private void HideSelection()
    {
        SelectionBorder.IsVisible = false;
        BrightShot.IsVisible = false;
        BrightShot.Clip = null;
        Toolbar.IsVisible = false;
        HintBox.IsVisible = true;
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Cancel();

    private void Cancel()
    {
        _result = null;
        Close();
    }

    private void Pin_Click(object? sender, RoutedEventArgs e)
    {
        if (!HasSelection || _busy)
        {
            return;
        }

        var crop = CropSelection(out var pixelRect);
        if (crop is null)
        {
            return;
        }

        _result = new SnipResult(
            crop,
            new PixelPoint(Position.X + pixelRect.X, Position.Y + pixelRect.Y),
            null);
        Close();
    }

    /// <summary>工具条「长图」：把选区交给 PinManager 的滚动拼接条，遮罩立刻关掉。</summary>
    private void LongShot_Click(object? sender, RoutedEventArgs e)
    {
        if (!HasSelection || _busy)
        {
            return;
        }

        _ = CropSelection(out var pixelRect);
        if (pixelRect.Width < 8 || pixelRect.Height < 8)
        {
            return;
        }

        _result = new SnipResult(
            null,
            default,
            new System.Drawing.Rectangle(
                Position.X + pixelRect.X,
                Position.Y + pixelRect.Y,
                pixelRect.Width,
                pixelRect.Height));
        Close();
    }

    private async void Ocr_Click(object? sender, RoutedEventArgs e)
    {
        if (!HasSelection || _busy)
        {
            return;
        }

        var crop = CropSelection(out _);
        if (crop is null)
        {
            return;
        }

        _busy = true;
        HintText.Text = "正在识别文字…";
        HintBox.IsVisible = true;

        try
        {
            var text = await OcrService.RecognizeAsync(crop);
            if (string.IsNullOrWhiteSpace(text))
            {
                HintText.Text = "选区内没认到文字，换一块区域再试";
                _busy = false;
                return;
            }

            if (!TextClipboard.SetText(text))
            {
                HintText.Text = $"已识别 {text.Length} 字，但剪贴板被其它程序占用，稍后重试";
                _busy = false;
                return;
            }

            HintText.Text = $"已识别 {text.Length} 字，已复制到剪贴板";
            await Task.Delay(700);

            _result = null;
            Close();
        }
        catch (Exception ex)
        {
            Log.Warn("[ocr] 提取文字失败：" + ex.Message);
            HintText.Text = "识别失败：" + ex.Message;
            _busy = false;
        }
    }

    /// <summary>按选区裁图；坐标用「PNG 像素 / 窗口 DIP」的实际比例换算，多屏缩放也准。</summary>
    private byte[]? CropSelection(out Rectangle pixelRect)
    {
        pixelRect = Rectangle.Empty;
        if (!HasSelection)
        {
            return null;
        }

        var sx = _shot.PixelSize.Width / Math.Max(1.0, Bounds.Width);
        var sy = _shot.PixelSize.Height / Math.Max(1.0, Bounds.Height);

        var x = (int)Math.Round(_selection.X * sx);
        var y = (int)Math.Round(_selection.Y * sy);
        var w = Math.Max(1, (int)Math.Round(_selection.Width * sx));
        var h = Math.Max(1, (int)Math.Round(_selection.Height * sy));

        x = Math.Clamp(x, 0, Math.Max(0, _shot.PixelSize.Width - 1));
        y = Math.Clamp(y, 0, Math.Max(0, _shot.PixelSize.Height - 1));
        w = Math.Clamp(w, 1, _shot.PixelSize.Width - x);
        h = Math.Clamp(h, 1, _shot.PixelSize.Height - y);
        pixelRect = new Rectangle(x, y, w, h);

        try
        {
            using var stream = new MemoryStream(_png);
            using var bitmap = new Bitmap(stream);
            using var crop = bitmap.Clone(pixelRect, PixelFormat.Format32bppArgb);
            using var output = new MemoryStream();
            crop.Save(output, ImageFormat.Png);
            return output.ToArray();
        }
        catch (Exception ex)
        {
            Log.Warn("[pin] 裁剪失败：" + ex.Message);
            return null;
        }
    }
}