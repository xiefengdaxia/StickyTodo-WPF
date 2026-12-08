using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using StickyTodo.Core.Services;
using StickyTodo.Notes.Services;
using Point = Avalonia.Point;

namespace StickyTodo.Notes.Views;

/// <summary>
/// 贴图窗（Avalonia 版）：独立置顶小窗。
/// 交互：拖动移动、滚轮等比缩放、右键菜单（置顶 / 锁定穿透 / 原始大小 / 复制 / 另存为 / 关闭）、
/// 双击或 Esc 关闭；锁定后窗口鼠标穿透，只留一个解锁徽标。
/// </summary>
public partial class PinWindow : Window
{
    private readonly Bitmap _shot;
    private readonly byte[] _png;
    private readonly double _scale;
    private readonly double _baseWidth;
    private readonly double _baseHeight;

    private Point _dragOrigin;
    private PixelPoint _windowOrigin;
    private bool _dragging;
    private bool _locked;
    private double _zoom = 1;
    private UnlockChipWindow? _unlockChip;
    private ContextMenu? _menu;

    public PinWindow(byte[] png)
    {
        InitializeComponent();

        _png = png;
        _shot = new Bitmap(new MemoryStream(png));
        Shot.Source = _shot;

        _scale = Math.Max(1e-6, Screens.Primary?.Scaling ?? 1.0);
        _baseWidth = Math.Max(1, _shot.PixelSize.Width / _scale);
        _baseHeight = Math.Max(1, _shot.PixelSize.Height / _scale);
        Width = _baseWidth;
        Height = _baseHeight;

        try
        {
            Opacity = App.Services?.Settings.GetWindowOpacity("pin") ?? 1.0;
        }
        catch (Exception)
        {
            // 设置读不到就用不透明
        }

        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerWheelChanged += OnPointerWheelChanged;
        DoubleTapped += (_, _) =>
        {
            if (!_locked)
            {
                Close();
            }
        };

        Opened += (_, _) =>
        {
            ClickThrough.HideFromAltTab(this);
            FitToScreen();
            BuildMenu();
        };

        Closed += (_, _) =>
        {
            _unlockChip?.Close();
            _unlockChip = null;
        };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_locked)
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
        if (_locked || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _dragging = true;
        _dragOrigin = e.GetPosition(this);
        _windowOrigin = Position;
        e.Pointer.Capture(this);
        e.Handled = true;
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

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_locked)
        {
            return;
        }

        var factor = e.Delta.Y > 0 ? 1.1 : 1 / 1.1;
        SetZoom(_zoom * factor);
        e.Handled = true;
    }

    private void SetZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, 0.1, 5);
        Width = Math.Max(1, _baseWidth * _zoom);
        Height = Math.Max(1, _baseHeight * _zoom);
    }

    /// <summary>图片比屏幕工作区还大时先缩到 92%（长截图常见）。</summary>
    private void FitToScreen()
    {
        var screen = Screens.ScreenFromPoint(Position) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }

        var area = screen.WorkingArea;
        var maxW = area.Width / _scale * 0.92;
        var maxH = area.Height / _scale * 0.92;
        var fit = Math.Min(1, Math.Min(maxW / _baseWidth, maxH / _baseHeight));
        if (fit < 0.999)
        {
            SetZoom(fit);
        }
    }

    private void BuildMenu()
    {
        _menu = new ContextMenu();
        _menu.Opening += (_, _) => RefreshMenuHeaders();

        var topmost = new MenuItem();
        topmost.Click += (_, _) => Topmost = !Topmost;
        topmost.Tag = "topmost";

        var locked = new MenuItem();
        locked.Click += (_, _) => SetLocked(!_locked);
        locked.Tag = "locked";

        var original = new MenuItem { Header = "原始大小" };
        original.Click += (_, _) => SetZoom(1);

        var copy = new MenuItem { Header = "复制图片" };
        copy.Click += async (_, _) => await CopyImageAsync();

        var save = new MenuItem { Header = "另存为…" };
        save.Click += async (_, _) => await SaveAsAsync();

        var close = new MenuItem { Header = "关闭" };
        close.Click += (_, _) => Close();

        _menu.Items.Add(topmost);
        _menu.Items.Add(locked);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(original);
        _menu.Items.Add(copy);
        _menu.Items.Add(save);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(close);

        ContextMenu = _menu;
        RefreshMenuHeaders();
    }

    private void RefreshMenuHeaders()
    {
        if (_menu is null)
        {
            return;
        }

        foreach (var item in _menu.Items.OfType<MenuItem>())
        {
            if (Equals(item.Tag, "topmost"))
            {
                item.Header = (Topmost ? "✓ " : "") + "置顶";
            }
            else if (Equals(item.Tag, "locked"))
            {
                item.Header = (_locked ? "✓ " : "") + "锁定（鼠标穿透）";
            }
        }
    }

    private void SetLocked(bool locked)
    {
        _locked = locked;
        ClickThrough.Apply(this, locked);

        if (locked)
        {
            _unlockChip?.Close();
            _unlockChip = new UnlockChipWindow(this, Shot, () => SetLocked(false));
            _unlockChip.Show();
        }
        else
        {
            _unlockChip?.Close();
            _unlockChip = null;
        }

        RefreshMenuHeaders();
    }

    private async Task CopyImageAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                return;
            }

            using var bitmap = new Bitmap(new MemoryStream(_png));
            await clipboard.SetBitmapAsync(bitmap);
            await clipboard.FlushAsync();
            Log.Info("[pin] 图片已复制到剪贴板");
        }
        catch (Exception ex)
        {
            Log.Warn("[pin] 复制图片失败：" + ex.Message);
        }
    }

    private async Task SaveAsAsync()
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存贴图",
                SuggestedFileName = DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png",
                DefaultExtension = "png",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("PNG 图片") { Patterns = new[] { "*.png" } },
                },
            });

            if (file is null)
            {
                return;
            }

            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(_png);
            Log.Info("[pin] 已另存为：" + file.Path.LocalPath);
        }
        catch (Exception ex)
        {
            Log.Warn("[pin] 另存为失败：" + ex.Message);
        }
    }
}