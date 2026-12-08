using System.Drawing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using StickyTodo.Notes.Services;
using Point = Avalonia.Point;

namespace StickyTodo.Notes.Views;

/// <summary>录制预览用的选区：拖出矩形，redo 时要也能取消。</summary>
public sealed record GifPickedRegion(Rectangle Region, bool FullScreen);

/// <summary>
/// GIF 录屏的选屏 / 框选层（Avalonia 版）：点击一块屏幕即整屏录制；
/// 拖动则框出一块区域。Enter 确认当前选区，Esc 取消。
/// </summary>
public partial class GifRegionPickerWindow : Window
{
    private const double MinSize = 8;

    private readonly TaskCompletionSource<GifPickedRegion?> _done = new();
    private readonly Avalonia.Media.Imaging.Bitmap _shot;
    private readonly double _scale;
    private readonly bool _fullScreenMode;

    private Point _origin;
    private Rect _selection;
    private bool _dragging;
    private GifPickedRegion? _result;

    public GifRegionPickerWindow(byte[] png, bool fullScreenMode = false)
    {
        InitializeComponent();

        _fullScreenMode = fullScreenMode;

        _shot = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(png));
        _scale = Math.Max(1e-6, Screens.Primary?.Scaling ?? 1.0);

        var bounds = ScreenCaptureService.GetVirtualScreenBounds();
        Position = new PixelPoint(bounds.Left, bounds.Top);
        Width = Math.Max(1, bounds.Width / _scale);
        Height = Math.Max(1, bounds.Height / _scale);

        Backdrop.Source = _shot;

        Root.PointerPressed += OnPressed;
        Root.PointerMoved += OnMoved;
        Root.PointerReleased += OnReleased;

        HintText.Text = fullScreenMode
            ? "点击要录制的屏幕（整屏）· 也可以拖动框选区域 · Esc 取消"
            : "拖动框选区域 · Enter 确认 · Esc 取消";
        Opened += (_, _) => Focus();
    }

    public async Task<GifPickedRegion?> ShowAsync()
    {
        Show();
        Activate();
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
        else if (e.Key == Key.Enter)
        {
            Confirm();
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Root).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _origin = e.GetPosition(Root);
        _selection = default;
        _dragging = true;
        HintText.Text = "拖动框选区域 · 不拖 = 录制整屏 · Enter 确认 · Esc 取消";
        e.Pointer.Capture(Root);
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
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

        x = Math.Clamp(x, 0, Math.Max(1, Root.Bounds.Width));
        y = Math.Clamp(y, 0, Math.Max(1, Root.Bounds.Height));
        w = Math.Clamp(w, 0, Math.Max(1, Root.Bounds.Width) - x);
        h = Math.Clamp(h, 0, Math.Max(1, Root.Bounds.Height) - y);

        _selection = new Rect(x, y, w, h);
        ApplySelection();
        e.Handled = true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        e.Pointer.Capture(null);
        ApplySelection();

        // 整屏模式：单击（没拖出框）就直接选这块屏幕
        if (_fullScreenMode && (_selection.Width < MinSize || _selection.Height < MinSize))
        {
            Confirm();
        }

        e.Handled = true;
    }

    private void ApplySelection()
    {
        if (_selection.Width < MinSize || _selection.Height < MinSize)
        {
            SelectionBorder.IsVisible = false;
            SizeBadge.IsVisible = false;
            return;
        }

        SelectionBorder.IsVisible = true;
        SelectionBorder.Width = _selection.Width;
        SelectionBorder.Height = _selection.Height;
        Canvas.SetLeft(SelectionBorder, _selection.X);
        Canvas.SetTop(SelectionBorder, _selection.Y);

        var width = Math.Round(_selection.Width * _scale);
        var height = Math.Round(_selection.Height * _scale);
        SizeText.Text = (int)width + " × " + (int)height;
        SizeBadge.IsVisible = true;
        Canvas.SetLeft(SizeBadge, _selection.X);
        Canvas.SetTop(SizeBadge, Math.Max(0, _selection.Y - 26));
    }

    private void Confirm()
    {
        if (_selection.Width >= MinSize && _selection.Height >= MinSize)
        {
            var x = (int)Math.Round(_selection.X * _scale);
            var y = (int)Math.Round(_selection.Y * _scale);
            var w = (int)Math.Round(_selection.Width * _scale);
            var h = (int)Math.Round(_selection.Height * _scale);
            _result = new GifPickedRegion(
                new Rectangle(Position.X + x, Position.Y + y, w, h),
                FullScreen: false);
        }
        else if (_fullScreenMode)
        {
            // 整屏模式：选鼠标所在的那块屏幕（多屏时不是整个虚拟桌面）
            var px = new PixelPoint(
                Position.X + (int)Math.Round(_origin.X * _scale),
                Position.Y + (int)Math.Round(_origin.Y * _scale));
            var screen = Screens.ScreenFromPoint(px) ?? Screens.Primary;
            var bounds = screen?.Bounds ?? new PixelRect(0, 0, 1920, 1080);
            _result = new GifPickedRegion(
                new Rectangle(bounds.X, bounds.Y, bounds.Width, bounds.Height),
                FullScreen: true);
        }
        else
        {
            // 没拖：录整个虚拟桌面
            _result = new GifPickedRegion(
                new Rectangle(Position.X, Position.Y,
                    _shot.PixelSize.Width, _shot.PixelSize.Height),
                FullScreen: true);
        }

        Close();
    }
}