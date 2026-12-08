using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Point = Avalonia.Point;

namespace StickyTodo.Notes.Views;

/// <summary>
/// 贴图窗（Avalonia 版）：独立置顶小窗，拖动移动、双击 / Esc 关闭。
/// Win7 上只支持不透明直角（Avalonia 已知限制）；Win8+ 走圆角与半透明。
/// </summary>
public partial class PinWindow : Window
{
    private readonly Bitmap _shot;
    private readonly double _scale;

    private Point _dragOrigin;
    private PixelPoint _windowOrigin;
    private bool _dragging;

    public PinWindow(byte[] png)
    {
        InitializeComponent();

        _shot = new Bitmap(new MemoryStream(png));
        Shot.Source = _shot;

        _scale = Math.Max(1e-6, Screens.Primary?.Scaling ?? 1.0);
        Width = Math.Max(1, _shot.PixelSize.Width / _scale);
        Height = Math.Max(1, _shot.PixelSize.Height / _scale);

        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        DoubleTapped += (_, _) => Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _shot.Dispose();
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragging = true;
            _dragOrigin = e.GetPosition(this);
            _windowOrigin = Position;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
        else if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            Close();
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var point = e.GetPosition(this);
        Position = new PixelPoint(
            _windowOrigin.X + (int)Math.Round((point.X - _dragOrigin.X) * _scale),
            _windowOrigin.Y + (int)Math.Round((point.Y - _dragOrigin.Y) * _scale));
        e.Handled = true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }
}