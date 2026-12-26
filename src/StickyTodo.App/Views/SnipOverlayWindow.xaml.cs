using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using StickyTodo.Core.Ocr;
using ShapePath = System.Windows.Shapes.Path;

namespace StickyTodo.App.Views;

/// <summary>
/// 覆盖层必须**像素级**贴住整个虚拟屏，否则截图和真实桌面会错开几个像素
/// （任务栏、屏幕右缘被切）。两件事一起做才能对齐：
/// 1) 拦 WM_GETMINMAXINFO —— Windows 默认把普通窗口的「最大跟踪尺寸」限制在单屏，
///    多屏（尤其是横向拼接）时窗口会被悄悄缩小，右侧就被截掉；
/// 2) 用 SetWindowPos 按像素矩形摆位，再按窗口自己的 DPI 折算成 WPF 的 DIP 尺寸。
/// </summary>

/// <summary>
/// 截图覆盖层：铺满整个虚拟桌面，拖拽选区，然后在选区内画画 / 画线 / 框选 / 加文字。
///
/// 截图是在窗口出现**之前**抓好的，所以覆盖层自己不会被抓进去；
/// 选区只是从那张图上裁一块出来提亮。
/// </summary>
public partial class SnipOverlayWindow : Window
{
    private enum Tool
    {
        Select,
        Pen,
        Line,
        Rect,
        Text,
    }

    private readonly BitmapSource _screenshot;
    private readonly List<UIElement> _strokes = new();

    private Tool _tool = Tool.Select;
    private Color _color = Colors.Red;
    private double _thickness = 3;

    private Rect _selection;
    private bool _hasSelection;

    // 选区拖拽（重新框选）
    private bool _dragging;
    private Point _dragOrigin;

    // 选区平移 / 拖角缩放（和微信截图一样）
    private bool _moving;
    private Point _moveOrigin;
    private Rect _moveStart;

    private bool _resizing;
    private string _resizeCorner = string.Empty;
    private Rect _resizeStart;

    /// <summary>选区最小尺寸（DIP）。</summary>
    private const double MinSelectionSize = 8;

    // 点选区外面开始重新框选：如果只是点一下（没拖出框），恢复原选区，
    // 这样第二下双击还能确定截图。
    private Rect _selectionBeforeReframe;
    private bool _hadSelectionBeforeReframe;

    // 当前笔画
    private Shape? _currentShape;
    private Polyline? _currentPolyline;
    private bool _drawing;
    private Point _drawOrigin;
    private TextBox? _editingText;

    /// <summary>回归测试用：不铺满虚拟桌面，按指定尺寸显示。</summary>
    private bool _exactSizeForTest;

    /// <summary>点「贴图」后的成品图；取消时为 null。</summary>
    public BitmapSource? Result { get; private set; }

    public SnipOverlayWindow(BitmapSource screenshot)
    {
        InitializeComponent();

        _screenshot = screenshot;
        Backdrop.Source = screenshot;
        Bright.Source = screenshot;

        // 初始：整屏压暗，没有"亮洞"
        ShowFullDim();
    }

    /// <summary>整屏压暗（无选区）。压暗层自己铺满窗口，这里只把「亮洞」藏掉。</summary>
    private void ShowFullDim()
    {
        Bright.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 用一个矩形 Clip 在压暗层上「挖洞」：压暗层是静态的，拖动时只有这张原图的
    /// 裁剪几何在变，不会像以前那样每帧重排四块矩形、整窗重绘。
    /// </summary>
    private void ShowBrightArea(Rect selection)
    {
        var rect = new Rect(
            Math.Max(0, selection.X),
            Math.Max(0, selection.Y),
            Math.Max(0, selection.Width),
            Math.Max(0, selection.Height));

        Bright.Clip = rect.Width > 0 && rect.Height > 0 ? new RectangleGeometry(rect) : null;
        Bright.Visibility = rect.Width > 0 && rect.Height > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- 上次区域（参考底纹 / 回车沿用） ----------------

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 铺满整个虚拟桌面（多显示器也是一整块）
        if (!_exactSizeForTest)
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
                ApplyVirtualScreenGeometry(hwnd);
            }
        }

        Loaded += (_, _) =>
        {
            Activate();
            Focus();

            // Show 之后 DPI/位置才定型，这里再压一遍像素矩形，避免被 WPF 二次缩放
            if (!_exactSizeForTest)
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    ApplyVirtualScreenGeometry(hwnd);
                }
            }

            // 尺寸定型之后才能把「上次区域」的参考底纹换算到遮罩坐标
        };

        PreviewKeyDown += OnPreviewKeyDown;
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;

        // WPF 在照片加载/布局收尾时可能再改一次窗口尺寸，漂了就压回去
        SizeChanged += (_, _) =>
        {
            if (_exactSizeForTest || !_geometryApplied || _resyncCount >= 3)
            {
                return;
            }

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var bounds = Services.ScreenCaptureService.GetVirtualScreenBounds();
            var scale = GetDpiForWindow(hwnd) / 96.0;
            if (scale <= 0)
            {
                scale = 1;
            }

            if (Math.Abs(ActualWidth * scale - bounds.Width) < 0.5 &&
                Math.Abs(ActualHeight * scale - bounds.Height) < 0.5)
            {
                return;
            }

            _resyncCount++;
            Serilog.Log.Information("[snip] 窗口尺寸漂移 {W}x{H}（DIP，第 {N} 次），重新对齐虚拟屏",
                ActualWidth, ActualHeight, _resyncCount);
            ApplyVirtualScreenGeometry(hwnd);
        };

        // 覆盖层可能跨两块 DPI 不同的屏：DPI 一变就重算像素矩形
        DpiChanged += (_, _) =>
        {
            if (_exactSizeForTest)
            {
                return;
            }

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                ApplyVirtualScreenGeometry(hwnd);
            }
        };
    }

    // ---------------- 铺满虚拟屏（像素级） ----------------

    private const int WmGetMinMaxInfo = 0x0024;
    private const int SwpNoActivate = 0x0010;

    private static readonly IntPtr HwndTopmost = new(-1);

    /// <summary>
    /// Windows 会把普通窗口的最大尺寸限制在「单屏 + 边框」；多屏横向拼接时窗口被缩小，
    /// 截图右侧就缺一条。这里把最大跟踪尺寸直接改成整个虚拟屏。
    /// </summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmGetMinMaxInfo)
        {
            return IntPtr.Zero;
        }

        var bounds = Services.ScreenCaptureService.GetVirtualScreenBounds();
        var info = System.Runtime.InteropServices.Marshal.PtrToStructure<MinMaxInfo>(lParam);
        info.MaxPosition = new NativePoint(bounds.Left, bounds.Top);
        info.MaxSize = new NativePoint(bounds.Width, bounds.Height);
        info.MaxTrackSize = new NativePoint(bounds.Width, bounds.Height);
        System.Runtime.InteropServices.Marshal.StructureToPtr(info, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    /// <summary>像素矩形已经压准过一次（之后才允许尺寸漂移纠正）。</summary>
    private bool _geometryApplied;

    /// <summary>尺寸漂移的纠正次数上限，防止和 WPF 的布局互相拉扯。</summary>
    private int _resyncCount;

    /// <summary>
    /// 按虚拟屏的像素矩形摆窗口。WPF 的 Width/Height 是 DIP，会再用**窗口当时的 DPI**
    /// 换算回像素；如果拿创建时的 DPI 算，窗口跨到另一块缩放不同的屏上就会被二次缩放
    /// （实测 2592px 变成 2160px）。所以：先以当前 DPI 设 DIP，再用 SetWindowPos 定像素，
    /// 最后回读一次 GetWindowRect，不一致就再压一遍。
    /// </summary>
    private void ApplyVirtualScreenGeometry(IntPtr hwnd)
    {
        var bounds = Services.ScreenCaptureService.GetVirtualScreenBounds();
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0)
        {
            scale = 1;
        }

        Left = bounds.Left / scale;
        Top = bounds.Top / scale;
        Width = bounds.Width / scale;
        Height = bounds.Height / scale;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            SetWindowPos(hwnd, HwndTopmost, bounds.Left, bounds.Top, bounds.Width, bounds.Height, SwpNoActivate);

            if (!GetWindowRect(hwnd, out var rect))
            {
                return;
            }

            var actualW = rect.Right - rect.Left;
            var actualH = rect.Bottom - rect.Top;
            if (rect.Left == bounds.Left && rect.Top == bounds.Top &&
                actualW == bounds.Width && actualH == bounds.Height)
            {
                Serilog.Log.Information(
                    "[snip] 覆盖层对齐虚拟屏: 期望 {W}x{H} @ {X},{Y} · 实际 {AW}x{AH} @ {AX},{AY} · dpi={Dpi} · 尝试 {Attempt}",
                    bounds.Width, bounds.Height, bounds.Left, bounds.Top,
                    actualW, actualH, rect.Left, rect.Top, GetDpiForWindow(hwnd), attempt + 1);
                _geometryApplied = true;
                return;
            }

            Serilog.Log.Warning(
                "[snip] 覆盖层尺寸不对: 实际 {AW}x{AH} @ {AX},{AY}，期望 {W}x{H} @ {X},{Y} · dpi={Dpi}",
                actualW, actualH, rect.Left, rect.Top,
                bounds.Width, bounds.Height, bounds.Left, bounds.Top, GetDpiForWindow(hwnd));
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint
    {
        public NativePoint(int x, int y)
        {
            X = x;
            Y = y;
        }

        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // ---------------- 选区 ----------------

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 工具条 / 输入框上的点击留给它们自己
        if (e.OriginalSource is DependencyObject source && IsInsideToolbar(source))
        {
            return;
        }

        var point = e.GetPosition(Root);

        if (CommitText())
        {
            return;
        }

        // 提取文字模式：在选区内按下开始拖选文字（不触发移动/双击复制图）；点选区外退出选字模式，按原逻辑重新框选
        if (_ocrSelector is not null)
        {
            if (!_hasSelection || !_selection.Contains(point))
            {
                ExitOcrMode();
            }
            else
            {
                var local = new Point(point.X - _selection.X, point.Y - _selection.Y);
                _ocrSelecting = true;
                _ocrDragged = false;
                _ocrPressPoint = point;
                _ocrPressHit = _ocrSelector.HitTest((float)local.X, (float)local.Y);
                _ocrSelector.Begin((float)local.X, (float)local.Y);
                RenderOcrHighlight();
                UpdateOcrBar();
                Cursor = Cursors.IBeam;
                return;
            }
        }

        if (_hasSelection && _tool != Tool.Select)
        {
            StartDrawing(point, e);
            return;
        }

        // 有选区时双击 = 确定截图（选区内、选区外都行）
        if (e.ClickCount >= 2 && _hasSelection && _tool == Tool.Select)
        {
            _moving = false;
            CopyOnly();
            return;
        }

        // 选区里按下去：整块平移（微信截图的做法）；拖四角改大小由 Handle_Down 处理
        if (_hasSelection && _tool == Tool.Select && _selection.Contains(point))
        {
            _moving = true;
            _moveOrigin = point;
            _moveStart = _selection;
            HideToolbarWhileAdjusting();
            return;
        }

        // 重新框选：先记住旧选区，点一下没拖动就还原（双击确定要用）
        _hadSelectionBeforeReframe = _hasSelection;
        _selectionBeforeReframe = _selection;

        _dragging = true;
        _dragOrigin = point;
        _hasSelection = false;
        ClearAnnotations();
        Toolbar.Visibility = Visibility.Collapsed;
        SizeBadge.Visibility = Visibility.Collapsed;
        SelectionBorder.Visibility = Visibility.Collapsed;
        HandleLayer.Visibility = Visibility.Collapsed;
        ShowFullDim();
        Hint.Visibility = Visibility.Collapsed;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var point = e.GetPosition(Root);

        if (_ocrSelecting && _ocrSelector is not null)
        {
            if (!_ocrDragged
                && (Math.Abs(point.X - _ocrPressPoint.X) > OcrDragThreshold
                    || Math.Abs(point.Y - _ocrPressPoint.Y) > OcrDragThreshold))
            {
                _ocrDragged = true;
            }

            var local = new Point(point.X - _selection.X, point.Y - _selection.Y);
            _ocrSelector.MoveTo((float)local.X, (float)local.Y);
            RenderOcrHighlight();
            if (_ocrDragged)
            {
                UpdateOcrBar();
            }

            return;
        }

        if (_dragging)
        {
            var rect = Normalize(_dragOrigin, point);
            _selection = rect;
            ApplySelectionVisual(rect, showHandles: false);
            return;
        }

        if (_resizing)
        {
            ApplyResize(point);
            return;
        }

        if (_moving)
        {
            var dx = point.X - _moveOrigin.X;
            var dy = point.Y - _moveOrigin.Y;
            var moved = MoveIntoBounds(new Rect(_moveStart.X + dx, _moveStart.Y + dy,
                _moveStart.Width, _moveStart.Height));
            _selection = moved;
            ApplySelectionVisual(moved, showHandles: true);
            return;
        }

        if (_drawing)
        {
            ContinueDrawing(point);
        }
        else if (_hasSelection && _tool == Tool.Select)
        {
            if (_ocrSelector is not null)
            {
                var local = new Point(point.X - _selection.X, point.Y - _selection.Y);
                Cursor = _selection.Contains(point) && _ocrSelector.HitTest((float)local.X, (float)local.Y) >= 0
                    ? Cursors.IBeam
                    : Cursors.Cross;
            }
            else
            {
                // 选区里显示「可拖动」光标
                Cursor = _selection.Contains(point) ? Cursors.SizeAll : Cursors.Cross;
            }
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_ocrSelecting)
        {
            _ocrSelecting = false;
            if (_ocrSelector is not null)
            {
                // 没拖动 = 单击：选中点到的整行；拖了就保留拖选的字区间
                if (!_ocrDragged)
                {
                    _ocrSelector.SelectLineAt(_ocrPressHit);
                }

                RenderOcrHighlight();
                UpdateOcrBar();
            }

            return;
        }

        if (_dragging)
        {
            _dragging = false;

            if (_selection.Width < MinSelectionSize || _selection.Height < MinSelectionSize)
            {
                // 只是点了一下（没拖出框）：有旧选区就还原，第二下双击还能确定截图
                if (_hadSelectionBeforeReframe && _selectionBeforeReframe.Width >= MinSelectionSize)
                {
                    _selection = _selectionBeforeReframe;
                    _hasSelection = true;
                    _hadSelectionBeforeReframe = false;
                    ApplySelectionVisual(_selection, showHandles: true);
                    ShowToolbar();
                    return;
                }

                // 太小的框当作误点：恢复提示（有建议区域就把参考底纹也画回来）
                _selection = Rect.Empty;
                _hasSelection = false;
                SelectionBorder.Visibility = Visibility.Collapsed;
                HandleLayer.Visibility = Visibility.Collapsed;
                ShowFullDim();
                Hint.Visibility = Visibility.Visible;
                return;
            }

            _hasSelection = true;
            _hadSelectionBeforeReframe = false;
            ApplySelectionVisual(_selection, showHandles: true);
            ShowToolbar();
            return;
        }

        if (_resizing)
        {
            _resizing = false;
            _resizeCorner = string.Empty;
            ShowToolbar();
            return;
        }

        if (_moving)
        {
            _moving = false;
            ShowToolbar();
            Cursor = Cursors.Cross;
            return;
        }

        if (_drawing)
        {
            FinishDrawing();
        }
    }

    /// <summary>拖角缩放：另一侧的边固定，只动这一角；小于最小尺寸就顶住。</summary>
    private void ApplyResize(Point point)
    {
        var left = _resizeStart.Left;
        var top = _resizeStart.Top;
        var right = _resizeStart.Right;
        var bottom = _resizeStart.Bottom;

        if (_resizeCorner.Contains('l'))
        {
            left = Math.Min(point.X, right - MinSelectionSize);
        }
        else
        {
            right = Math.Max(point.X, left + MinSelectionSize);
        }

        if (_resizeCorner.Contains('t'))
        {
            top = Math.Min(point.Y, bottom - MinSelectionSize);
        }
        else
        {
            bottom = Math.Max(point.Y, top + MinSelectionSize);
        }

        var rect = MoveIntoBounds(new Rect(left, top, right - left, bottom - top));
        _selection = rect;
        ApplySelectionVisual(rect, showHandles: true);
    }

    private void Handle_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string corner } || !_hasSelection)
        {
            return;
        }

        ExitOcrMode();
        _resizing = true;
        _resizeCorner = corner;
        _resizeStart = _selection;
        HideToolbarWhileAdjusting();
        e.Handled = true;
    }

    /// <summary>调整选区时先收起工具条，松手再摆出来，避免挡住手柄。</summary>
    private void HideToolbarWhileAdjusting()
    {
        Toolbar.Visibility = Visibility.Collapsed;
        SizeBadge.Visibility = Visibility.Visible;
    }

    /// <summary>把选区整体挪进窗口范围（保持大小，不裁切）。</summary>
    private Rect MoveIntoBounds(Rect rect)
    {
        var x = Math.Min(Math.Max(0, rect.X), Math.Max(0, Width - rect.Width));
        var y = Math.Min(Math.Max(0, rect.Y), Math.Max(0, Height - rect.Height));
        return new Rect(x, y, rect.Width, rect.Height);
    }

    private void ApplySelectionVisual(Rect rect, bool showHandles)
    {
        rect = Clamp(rect);

        ShowBrightArea(rect);

        Canvas.SetLeft(SelectionBorder, rect.X);
        Canvas.SetTop(SelectionBorder, rect.Y);
        SelectionBorder.Width = rect.Width;
        SelectionBorder.Height = rect.Height;
        SelectionBorder.Visibility = Visibility.Visible;

        Canvas.SetLeft(AnnoLayer, rect.X);
        Canvas.SetTop(AnnoLayer, rect.Y);
        AnnoLayer.Width = rect.Width;
        AnnoLayer.Height = rect.Height;

        var px = $"{(int)Math.Round(rect.Width * ScaleX)} × {(int)Math.Round(rect.Height * ScaleY)}";
        if (!string.Equals(SizeText.Text, px, StringComparison.Ordinal))
        {
            SizeText.Text = px;
        }

        SizeBadge.Visibility = Visibility.Visible;
        Canvas.SetLeft(SizeBadge, rect.X);
        Canvas.SetTop(SizeBadge, Math.Max(0, rect.Y - 26));

        // 四角缩放手柄（拖角改大小，和微信截图一样）
        HandleLayer.Visibility = showHandles && rect.Width > 0 && rect.Height > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (HandleLayer.Visibility == Visibility.Visible)
        {
            PositionHandle(HandleTL, rect.Left, rect.Top);
            PositionHandle(HandleTR, rect.Right, rect.Top);
            PositionHandle(HandleBL, rect.Left, rect.Bottom);
            PositionHandle(HandleBR, rect.Right, rect.Bottom);
        }
    }

    private static void PositionHandle(FrameworkElement handle, double x, double y)
    {
        Canvas.SetLeft(handle, x - handle.Width / 2);
        Canvas.SetTop(handle, y - handle.Height / 2);
    }

    private void ShowToolbar()
    {
        Toolbar.Visibility = Visibility.Visible;
        Toolbar.UpdateLayout();

        var width = Toolbar.ActualWidth > 0 ? Toolbar.ActualWidth : 560;
        var height = Toolbar.ActualHeight > 0 ? Toolbar.ActualHeight : 40;

        // 只在「选区所在的那块屏」里摆：覆盖层铺的是整个虚拟桌面，
        // 多屏拼接时另一块的坐标在屏幕上没有像素，工具条会被切掉一截。
        var host = SelectionMonitorBounds();

        var left = Math.Clamp(_selection.X,
            host.Left + 8,
            Math.Max(host.Left + 8, host.Right - width - 8));

        var below = _selection.Y + _selection.Height + 8;
        var top = below + height <= host.Bottom - 8
            ? below
            : Math.Max(host.Top + 8, _selection.Y - height - 8);

        Canvas.SetLeft(Toolbar, left);
        Canvas.SetTop(Toolbar, top);
    }

    /// <summary>
    /// 选区所在的显示器范围，换算成覆盖层的 DIP 坐标。
    /// 覆盖层铺满「整个虚拟桌面」，但多屏拼接时两块屏之间有空隙，
    /// 工具条摆在空隙坐标上就会被切掉一半——所以只能在自己那块屏里摆。
    /// </summary>
    private Rect SelectionMonitorBounds()
    {
        var bounds = Services.ScreenCaptureService.GetVirtualScreenBounds();
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;

        var scale = hwnd == IntPtr.Zero ? 1 : GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0)
        {
            scale = 1;
        }

        var centerX = bounds.Left + (_selection.X + _selection.Width / 2) * scale;
        var centerY = bounds.Top + (_selection.Y + _selection.Height / 2) * scale;

        var monitor = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point((int)centerX, (int)centerY)).Bounds;

        return new Rect(
            (monitor.Left - bounds.Left) / scale,
            (monitor.Top - bounds.Top) / scale,
            monitor.Width / scale,
            monitor.Height / scale);
    }

    private double ScaleX => _screenshot.PixelWidth > 0 && Root.ActualWidth > 0
        ? _screenshot.PixelWidth / Root.ActualWidth
        : 1;

    private double ScaleY => _screenshot.PixelHeight > 0 && Root.ActualHeight > 0
        ? _screenshot.PixelHeight / Root.ActualHeight
        : 1;

    private Rect Clamp(Rect rect)
    {
        var w = Math.Min(rect.Width, Math.Max(0, Width - rect.X));
        var h = Math.Min(rect.Height, Math.Max(0, Height - rect.Y));
        return new Rect(rect.X, rect.Y, Math.Max(1, w), Math.Max(1, h));
    }

    private static Rect Normalize(Point a, Point b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    private bool IsInsideToolbar(DependencyObject source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, Toolbar))
            {
                return true;
            }
        }

        return false;
    }

    // ---------------- 工具条 ----------------

    private void Tool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag)
        {
            return;
        }

        ExitOcrMode();
        _tool = tag switch
        {
            "pen" => Tool.Pen,
            "line" => Tool.Line,
            "rect" => Tool.Rect,
            "text" => Tool.Text,
            _ => Tool.Select,
        };

        // 高亮当前工具
        foreach (var item in new[] { PenButton, LineButton, RectButton, TextButton })
        {
            item.Background = ReferenceEquals(item, button)
                ? new SolidColorBrush(Color.FromArgb(0x55, 0x3F, 0xA9, 0xF5))
                : Brushes.Transparent;
        }
    }

    private void Thickness_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        _thickness = Math.Max(1, e.NewValue);

    private void Color_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex } && ColorConverter.ConvertFromString(hex) is Color color)
        {
            _color = color;
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();

    private void Cancel_Click(object sender, RoutedEventArgs e) => Cancel();

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyOnly();

    private void Ocr_Click(object sender, RoutedEventArgs e) => _ = OcrAsync();

    /// <summary>
    /// 复制文字：先走 TextClipboard（WPF → Win32 两条路都带退让）；还不行就换一条
    /// 新的 STA 线程再试，绕开本线程可能残留的 OLE 剪贴板状态。
    /// </summary>
    private static bool SetTextToClipboard(string text)
    {
        if (Services.TextClipboard.SetText(text))
        {
            return true;
        }

        var copied = false;
        var thread = new Thread(() => copied = Services.TextClipboard.SetText(text))
        {
            IsBackground = true,
            Name = "StickyTodo.Clipboard",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return thread.Join(4000) && copied;
    }

    /// <summary>正在识别：按钮禁用，避免重复点或识别中途再拖选区。</summary>
    private bool _ocrBusy;

    // ---- 提取文字：在图上按原位置拖选文字 ----
    private OcrTextSelector? _ocrSelector;
    private bool _ocrSelecting;
    private bool _ocrDragged;
    private Point _ocrPressPoint;
    private int _ocrPressHit = -1;
    private ShapePath? _ocrHighlight;
    private const double OcrDragThreshold = 3;

    /// <summary>回归用：当前是否处于「提取文字」选字模式。</summary>
    internal bool OcrModeForTest => _ocrSelector is not null;

    /// <summary>
    /// 回归用：给选区加载一份 OCR 结果（坐标是选区图片像素）并进入选字模式，
    /// 返回选字器，测试可直接调用 HitTest/Begin/MoveTo 验证选的字对不对。
    /// </summary>
    internal OcrTextSelector? LoadOcrForTest(OcrDocument document)
    {
        if (!_hasSelection || document.Lines.Count == 0)
        {
            return null;
        }

        EnterOcrMode(document, ScaleX, ScaleY);
        return _ocrSelector;
    }

    /// <summary>回归用：模拟在图上（根坐标 DIP）单击/拖选。</summary>
    internal string SelectOcrForTest(Point from, Point to)
    {
        var selector = _ocrSelector;
        if (selector is null)
        {
            return string.Empty;
        }

        var localFrom = new Point(from.X - _selection.X, from.Y - _selection.Y);
        var localTo = new Point(to.X - _selection.X, to.Y - _selection.Y);
        if (Math.Abs(from.X - to.X) <= OcrDragThreshold && Math.Abs(from.Y - to.Y) <= OcrDragThreshold)
        {
            // 没拖动 = 单击选整行，和鼠标松开时的行为一致
            selector.SelectLineAt(selector.HitTest((float)localFrom.X, (float)localFrom.Y));
        }
        else
        {
            selector.Begin((float)localFrom.X, (float)localFrom.Y);
            selector.MoveTo((float)localTo.X, (float)localTo.Y);
        }

        RenderOcrHighlight();
        UpdateOcrBar();
        return selector.SelectedText;
    }

    /// <summary>回归用：复制当前选中的文字（和 Ctrl+C 同一条路径）。</summary>
    internal string CopyOcrForTest() => CopyOcrSelection(returnText: true);

    /// <summary>回归用：走和「提取文字」按钮完全相同的识别入口。</summary>
    internal Task RunOcrForTestAsync() => OcrAsync();

    private void EnterOcrMode(OcrDocument document, double sx, double sy)
    {
        ExitOcrMode();

        var dip = document.Scale((float)sx, (float)sy);
        _ocrSelector = new OcrTextSelector(dip);
        if (_ocrSelector.Count == 0)
        {
            ExitOcrMode();
            return;
        }

        _ocrSelecting = false;
        _ocrDragged = false;
        _ocrPressHit = -1;
        OcrLayer.Width = Root.ActualWidth > 0 ? Root.ActualWidth : Width;
        OcrLayer.Height = Root.ActualHeight > 0 ? Root.ActualHeight : Height;
        OcrLayer.Visibility = Visibility.Visible;
        RenderOcrLayer();
        Cursor = Cursors.IBeam;
        UpdateOcrBar();
    }

    private void ExitOcrMode()
    {
        if (_ocrSelector is null)
        {
            return;
        }

        _ocrSelector = null;
        _ocrSelecting = false;
        _ocrDragged = false;
        _ocrHighlight = null;
        OcrLayer.Children.Clear();
        OcrLayer.Visibility = Visibility.Collapsed;
        OcrBar.Visibility = Visibility.Collapsed;
        Cursor = Cursors.Cross;
    }

    private void RenderOcrLayer()
    {
        OcrLayer.Children.Clear();
        _ocrHighlight = null;

        var selector = _ocrSelector;
        if (selector is null)
        {
            return;
        }

        var lineFill = new SolidColorBrush(Color.FromArgb(0x10, 0x3F, 0xA9, 0xF5));
        var lineStroke = new SolidColorBrush(Color.FromArgb(0x88, 0x3F, 0xA9, 0xF5));
        lineFill.Freeze();
        lineStroke.Freeze();

        foreach (var line in selector.Document.Lines)
        {
            var points = new PointCollection
            {
                RootPoint(line.Box.X1, line.Box.Y1),
                RootPoint(line.Box.X2, line.Box.Y2),
                RootPoint(line.Box.X3, line.Box.Y3),
                RootPoint(line.Box.X4, line.Box.Y4),
            };
            OcrLayer.Children.Add(new Polygon
            {
                Points = points,
                Fill = lineFill,
                Stroke = lineStroke,
                StrokeThickness = 1,
                IsHitTestVisible = false,
            });
        }

        _ocrHighlight = new ShapePath
        {
            Fill = new SolidColorBrush(Color.FromArgb(0x66, 0x3F, 0xA9, 0xF5)),
            IsHitTestVisible = false,
        };
        OcrLayer.Children.Add(_ocrHighlight);
        RenderOcrHighlight();
    }

    private Point RootPoint(float x, float y) => new(_selection.X + x, _selection.Y + y);

    private void RenderOcrHighlight()
    {
        var path = _ocrHighlight;
        var selector = _ocrSelector;
        if (path is null)
        {
            return;
        }

        if (selector is null || !selector.HasSelection)
        {
            path.Data = null;
            return;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (var i = selector.Start; i <= selector.End; i++)
            {
                var b = selector[i].Box;
                ctx.BeginFigure(RootPoint(b.X1, b.Y1), isFilled: true, isClosed: true);
                ctx.LineTo(RootPoint(b.X2, b.Y2), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(RootPoint(b.X3, b.Y3), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(RootPoint(b.X4, b.Y4), isStroked: false, isSmoothJoin: false);
            }
        }

        geometry.Freeze();
        path.Data = geometry;
    }

    private void UpdateOcrBar(string? message = null)
    {
        var selector = _ocrSelector;
        if (selector is null)
        {
            return;
        }

        var text = message;
        if (string.IsNullOrEmpty(text))
        {
            text = selector.HasSelection
                ? $"已选 {selector.SelectedLength} 字 · Ctrl+C 复制 · 单击选整行 · Esc 退出"
                : "拖选文字（可跨行）· 单击选整行 · Ctrl+C 复制全部 · Esc 退出";
        }

        OcrStatus.Text = text;
        OcrBar.Visibility = Visibility.Visible;
        PositionOcrBar();
    }

    private void PositionOcrBar()
    {
        OcrBar.UpdateLayout();
        var host = SelectionMonitorBounds();
        var width = OcrBar.ActualWidth > 0 ? OcrBar.ActualWidth : 380;
        var height = OcrBar.ActualHeight > 0 ? OcrBar.ActualHeight : 26;
        var toolbarLeft = Canvas.GetLeft(Toolbar);
        var toolbarTop = Canvas.GetTop(Toolbar);
        if (double.IsNaN(toolbarLeft))
        {
            toolbarLeft = _selection.X;
        }

        if (double.IsNaN(toolbarTop))
        {
            toolbarTop = _selection.Y + _selection.Height + 8;
        }

        var toolbarHeight = Toolbar.ActualHeight > 0 ? Toolbar.ActualHeight : 36;
        var left = Math.Clamp(toolbarLeft, host.Left + 8, Math.Max(host.Left + 8, host.Right - width - 8));
        var top = toolbarTop - height - 6;
        if (top < host.Top + 8)
        {
            top = toolbarTop + toolbarHeight + 6;
        }

        Canvas.SetLeft(OcrBar, left);
        Canvas.SetTop(OcrBar, top);
    }

    private string CopyOcrSelection(bool returnText = false)
    {
        var selector = _ocrSelector;
        if (selector is null)
        {
            return string.Empty;
        }

        // 有选区就复制选中的；没选区时 Ctrl+C 复制全部（保留原来「一键全复制」的顺手）
        var text = selector.HasSelection ? selector.SelectedText : selector.Document.Text.Trim();
        if (string.IsNullOrEmpty(text))
        {
            UpdateOcrBar("没有可复制的文字");
            return string.Empty;
        }

        var copied = SetTextToClipboard(text);
        UpdateOcrBar(copied
            ? $"已复制 {text.Length} 字 · 可继续拖选 · Esc 退出"
            : "剪贴板被其它程序占用，按 Ctrl+C 重试");
        return copied ? text : string.Empty;
    }

    /// <summary>
    /// 工具栏「提取文字」：把当前选区（不带标注）交给 PP-OCRv6 Tiny，
    /// 识别完成后留在遮罩上，把每个字的框按原位置铺出来（微蓝底 + 细框），
    /// 用户可以像微信截图那样在图上拖选文字、按 Ctrl+C 复制；Esc 退出选字模式。
    /// </summary>
    private async Task OcrAsync()
    {
        if (_ocrBusy || !_hasSelection || _selection.Width < 1 || _selection.Height < 1)
        {
            return;
        }

        ExitOcrMode();
        _ocrBusy = true;
        var oldContent = OcrButton.Content;
        OcrButton.IsEnabled = false;
        OcrButton.Content = "识别中";
        Hint.Text = "正在识别文字…";
        Hint.Visibility = Visibility.Visible;

        try
        {
            var sx = ScaleX;
            var sy = ScaleY;
            var pxX = (int)Math.Round(_selection.X * sx);
            var pxY = (int)Math.Round(_selection.Y * sy);
            var pxW = Math.Max(1, (int)Math.Round(_selection.Width * sx));
            var pxH = Math.Max(1, (int)Math.Round(_selection.Height * sy));

            var crop = Services.ScreenCaptureService.Crop(
                _screenshot, new Int32Rect(pxX, pxY, pxW, pxH));

            var document = await Services.OcrService.RecognizeLayoutAsync(crop);
            if (document.Lines.Count == 0 || string.IsNullOrWhiteSpace(document.Text))
            {
                Hint.Text = "选区内没认到文字，换一块区域再试";
                return;
            }

            Hint.Visibility = Visibility.Collapsed;
            EnterOcrMode(document, sx, sy);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[ocr] 提取文字失败");
            Hint.Text = "识别失败：" + (ex.Message.Length > 48 ? ex.Message[..48] : ex.Message);
            Hint.Visibility = Visibility.Visible;
        }
        finally
        {
            OcrButton.IsEnabled = true;
            OcrButton.Content = oldContent;
            _ocrBusy = false;
        }
    }

    private void LongShot_Click(object sender, RoutedEventArgs e) => StartLongShot();

    /// <summary>
    /// 长截图：遮罩在这里就关掉（隐藏模态窗等于关闭，之后没法再设 DialogResult），
    /// 选区交给 PinManager 去启动滚动拼接条。
    /// </summary>
    public System.Drawing.Rectangle? LongShotRegion { get; private set; }

    private void StartLongShot()
    {
        if (!_hasSelection || _selection.Width < 1 || _selection.Height < 1)
        {
            return;
        }

        LongShotRegion = SelectionScreenRect();
        DialogResult = true;
    }

    private void Pin_Click(object sender, RoutedEventArgs e) => Pin();

    // ---------------- 绘制 ----------------

    private void StartDrawing(Point point, MouseButtonEventArgs e)
    {
        if (!_selection.Contains(point))
        {
            return;
        }

        _drawing = true;
        _drawOrigin = e.GetPosition(AnnoLayer);
        _currentPolyline = null;
        _currentShape = null;

        switch (_tool)
        {
            case Tool.Pen:
                _currentPolyline = new Polyline
                {
                    Stroke = new SolidColorBrush(_color),
                    StrokeThickness = _thickness,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                };
                _currentPolyline.Points.Add(_drawOrigin);
                AnnoLayer.Children.Add(_currentPolyline);
                _strokes.Add(_currentPolyline);
                break;

            case Tool.Line:
                _currentShape = new Line
                {
                    X1 = _drawOrigin.X, Y1 = _drawOrigin.Y,
                    X2 = _drawOrigin.X, Y2 = _drawOrigin.Y,
                    Stroke = new SolidColorBrush(_color),
                    StrokeThickness = _thickness,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                };
                AnnoLayer.Children.Add(_currentShape);
                _strokes.Add(_currentShape);
                break;

            case Tool.Rect:
                _currentShape = new Rectangle
                {
                    Stroke = new SolidColorBrush(_color),
                    StrokeThickness = _thickness,
                    Fill = Brushes.Transparent,
                };
                Canvas.SetLeft(_currentShape, _drawOrigin.X);
                Canvas.SetTop(_currentShape, _drawOrigin.Y);
                AnnoLayer.Children.Add(_currentShape);
                _strokes.Add(_currentShape);
                break;

            case Tool.Text:
                BeginText(_drawOrigin);
                _drawing = false;
                break;
        }
    }

    private void ContinueDrawing(Point point)
    {
        var local = new Point(point.X - _selection.X, point.Y - _selection.Y);

        if (_currentPolyline is not null)
        {
            _currentPolyline.Points.Add(local);
            return;
        }

        if (_currentShape is Line line)
        {
            line.X2 = local.X;
            line.Y2 = local.Y;
            return;
        }

        if (_currentShape is Rectangle rect)
        {
            var x = Math.Min(_drawOrigin.X, local.X);
            var y = Math.Min(_drawOrigin.Y, local.Y);
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            rect.Width = Math.Abs(local.X - _drawOrigin.X);
            rect.Height = Math.Abs(local.Y - _drawOrigin.Y);
        }
    }

    private void FinishDrawing()
    {
        _drawing = false;
        _currentShape = null;
        _currentPolyline = null;
    }

    private void BeginText(Point local)
    {
        CommitText();

        _editingText = new TextBox
        {
            Background = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0)),
            Foreground = new SolidColorBrush(_color),
            BorderThickness = new Thickness(0),
            FontSize = Math.Max(16, _thickness * 5),
            MinWidth = 80,
            Padding = new Thickness(2),
            AcceptsReturn = false,
        };

        Canvas.SetLeft(_editingText, local.X);
        Canvas.SetTop(_editingText, local.Y);
        AnnoLayer.Children.Add(_editingText);
        _editingText.Focus();
    }

    private bool CommitText()
    {
        if (_editingText is null)
        {
            return false;
        }

        var text = _editingText.Text;
        var left = Canvas.GetLeft(_editingText);
        var top = Canvas.GetTop(_editingText);
        var fontSize = _editingText.FontSize;

        AnnoLayer.Children.Remove(_editingText);
        _editingText = null;

        if (!string.IsNullOrWhiteSpace(text))
        {
            var block = new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(_color),
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
            };

            Canvas.SetLeft(block, left);
            Canvas.SetTop(block, top);
            AnnoLayer.Children.Add(block);
            _strokes.Add(block);
        }

        return true;
    }

    private void Undo()
    {
        if (_strokes.Count == 0)
        {
            return;
        }

        var last = _strokes[^1];
        _strokes.RemoveAt(_strokes.Count - 1);
        AnnoLayer.Children.Remove(last);
    }

    private void ClearAnnotations()
    {
        AnnoLayer.Children.Clear();
        _strokes.Clear();
        _editingText = null;
    }

    // ---------------- 键盘 ----------------

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 提取文字模式：Esc 退出选字（不关遮罩）、Ctrl+C 复制选中文字、Ctrl+A 全选
        if (_ocrSelector is not null)
        {
            if (e.Key == Key.Escape)
            {
                ExitOcrMode();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            {
                CopyOcrSelection();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _ocrSelector.SelectAll();
                RenderOcrHighlight();
                UpdateOcrBar();
                e.Handled = true;
                return;
            }
        }

        switch (e.Key)
        {
            case Key.Escape:
                if (CommitText())
                {
                    e.Handled = true;
                    return;
                }

                Cancel();
                e.Handled = true;
                break;

            case Key.Enter:
                if (CommitText())
                {
                    e.Handled = true;
                    return;
                }

                Pin();
                e.Handled = true;
                break;

            case Key.Z when Keyboard.Modifiers == ModifierKeys.Control:
                Undo();
                e.Handled = true;
                break;

            case Key.C when Keyboard.Modifiers == ModifierKeys.Control:
                CopyOnly();
                e.Handled = true;
                break;

            case Key.T when Keyboard.Modifiers == ModifierKeys.Control:
                _ = OcrAsync();
                e.Handled = true;
                break;

            case Key.L when Keyboard.Modifiers == ModifierKeys.Control:
                StartLongShot();
                e.Handled = true;
                break;
        }
    }

    // ---------------- 输出 ----------------

    private void Cancel()
    {
        Result = null;
        DialogResult = false;
    }

    /// <summary>把「截图 + 标注」合成一张图，然后关掉覆盖层。</summary>
    public void Pin()
    {
        if (!_hasSelection || _selection.Width < 1 || _selection.Height < 1)
        {
            return;
        }

        Result = Compose();

        // 贴图的同时也放进剪贴板：可以直接 Ctrl+V 粘到聊天框
        if (Result is not null)
        {
            CopyToClipboardInBackground(Result);
        }

        DialogResult = true;
    }

    /// <summary>工具栏「截图」：只放进剪贴板，不贴到桌面。</summary>
    public void CopyOnly()
    {
        if (!_hasSelection || _selection.Width < 1 || _selection.Height < 1)
        {
            return;
        }

        Result = Compose();
        CopiedOnly = Result is not null;

        if (Result is not null)
        {
            CopyToClipboardInBackground(Result);
        }

        DialogResult = true;
    }

    /// <summary>用户是不是只选择了「截图」（不要贴到桌面）。</summary>
    public bool CopiedOnly { get; private set; }

    /// <summary>
    /// 工具栏「录 GIF」：把当前框选交给录制流程，遮罩立刻关掉（不然工具条会被录进去）。
    /// 不做合成、不进剪贴板 —— 录制由 <see cref="Services.GifRecordingService"/> 接手。
    /// </summary>

    /// <summary>
    /// 选区换算成屏幕**物理像素**的矩形（GDI 抓屏要的就是这个坐标系）。
    /// 遮罩是铺在整个虚拟屏上的，所以「选区 × 截图/窗口 的像素比」再加虚拟屏原点即可。
    /// </summary>
    private System.Drawing.Rectangle SelectionScreenRect()
    {
        var bounds = Services.ScreenCaptureService.GetVirtualScreenBounds();

        // 选区是 DIP，录制/抓屏只认物理像素；比例拿不到时（覆盖层还没布局完）
        // → 换算那边会退回显示器 DPI，绝不会把 DIP 当像素直接喂给 CopyFromScreen
        var sx = Root.ActualWidth > 0 ? _screenshot.PixelWidth / Root.ActualWidth : 0;
        var sy = Root.ActualHeight > 0 ? _screenshot.PixelHeight / Root.ActualHeight : 0;

        return Services.ScreenCaptureService.SelectionToPixels(_selection, bounds, sx, sy);
    }

    /// <summary>
    /// 把图片放进剪贴板。必须在 WPF UI 线程的 Dispatcher 上做：
    /// Clipboard.SetImage 内部会把 BitmapSource 转成 HBITMAP（BmpBitmapEncoder），
    /// 这条转换链会构造 DispatcherObject；放在没有 Dispatcher 的后台 STA 线程上会
    /// NullReferenceException → FailFast 闪退。用 BeginInvoke 让覆盖层先关，UI 稍后再写。
    /// </summary>
    private static void CopyToClipboardInBackground(BitmapSource image)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher
            ?? System.Windows.Threading.Dispatcher.CurrentDispatcher;
        dispatcher.BeginInvoke(new Action(() =>
        {
            Services.OleThread.Ensure();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Clipboard.SetImage(image);
                    return;
                }
                catch (Exception)
                {
                    // 剪贴板同一时间只能被一个程序占用，被别的程序短暂占着时重试几次
                    if (attempt >= 3)
                    {
                        return;
                    }

                    System.Threading.Thread.Sleep(120);
                }
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// 同步写剪贴板（回归测试用，保证断言时剪贴板已经写完）。
    /// 被别的程序短暂占着时重试几次，别让用户以为没复制上。
    /// </summary>
    private static bool CopyToClipboard(BitmapSource image)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                Clipboard.SetImage(image);
                return true;
            }
            catch (Exception)
            {
                System.Threading.Thread.Sleep(60);
            }
        }

        return false;
    }

    /// <summary>给回归用：把指定图片放进剪贴板（走和「复制」按钮同一条路径）。</summary>
    internal static bool CopyForTest(BitmapSource image) => CopyToClipboard(image);

    /// <summary>给回归用：不走对话框，直接拿到合成结果。</summary>
    internal BitmapSource? ComposeForTest() => Compose();

    /// <summary>把当前选区与标注合成为一张图（像素尺寸 = 截图原生尺寸）。</summary>
    private BitmapSource? Compose()
    {
        if (!_hasSelection || _selection.Width < 1 || _selection.Height < 1)
        {
            return null;
        }

        CommitText();

        var sx = ScaleX;
        var sy = ScaleY;

        var pxX = (int)Math.Round(_selection.X * sx);
        var pxY = (int)Math.Round(_selection.Y * sy);
        var pxW = Math.Max(1, (int)Math.Round(_selection.Width * sx));
        var pxH = Math.Max(1, (int)Math.Round(_selection.Height * sy));

        var crop = Services.ScreenCaptureService.Crop(_screenshot, new Int32Rect(pxX, pxY, pxW, pxH));

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(crop, new Rect(0, 0, pxW, pxH));

            if (_strokes.Count > 0 || _editingText is not null)
            {
                // 标注是在 DIP 坐标系里画的；用放大后的 DPI 渲染，正好落到截图的原生像素上
                var anno = new RenderTargetBitmap(pxW, pxH, 96 * sx, 96 * sy, PixelFormats.Pbgra32);
                anno.Render(AnnoLayer);
                dc.DrawImage(anno, new Rect(0, 0, pxW, pxH));
            }
        }

        var result = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        result.Freeze();

        return result;
    }

    /// <summary>选区的屏幕坐标（DIP），贴图窗口就摆在这个位置。</summary>
    public Point SelectionTopLeft => new(Left + _selection.X, Top + _selection.Y);

    /// <summary>给回归用：覆盖层根元素（读实际尺寸）。</summary>
    internal FrameworkElement RootForTest => Root;

    /// <summary>给回归用：背景图元素。</summary>
    internal System.Windows.Controls.Image BackdropForTest => Backdrop;

    /// <summary>给回归用：把覆盖层固定成指定尺寸（用合成图测试时不必铺满桌面）。</summary>
    internal void UseExactSizeForTest(double width, double height)
    {
        _exactSizeForTest = true;
        Left = 0;
        Top = 0;
        Width = width;
        Height = height;
    }

    /// <summary>给回归用：按像素坐标选一块区域。</summary>
    internal void SelectForTest(Rect dipRect)
    {
        _selection = Clamp(dipRect);
        _hasSelection = true;
        Hint.Visibility = Visibility.Collapsed;
        ApplySelectionVisual(_selection, showHandles: true);
        ShowToolbar();
    }

    /// <summary>给回归用：直接用某个工具画一笔（坐标为选区内的 DIP）。</summary>
    internal void DrawForTest(string tool, Point from, Point to)
    {
        _tool = tool switch
        {
            "pen" => Tool.Pen,
            "line" => Tool.Line,
            "rect" => Tool.Rect,
            "text" => Tool.Text,
            _ => Tool.Select,
        };

        if (_tool == Tool.Pen)
        {
            var polyline = new Polyline
            {
                Stroke = new SolidColorBrush(_color),
                StrokeThickness = _thickness,
                StrokeLineJoin = PenLineJoin.Round,
            };

            for (var t = 0.0; t <= 1.0; t += 0.1)
            {
                polyline.Points.Add(new Point(from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t));
            }

            AnnoLayer.Children.Add(polyline);
            _strokes.Add(polyline);
        }
        else if (_tool == Tool.Line)
        {
            var line = new Line
            {
                X1 = from.X, Y1 = from.Y, X2 = to.X, Y2 = to.Y,
                Stroke = new SolidColorBrush(_color),
                StrokeThickness = _thickness,
            };
            AnnoLayer.Children.Add(line);
            _strokes.Add(line);
        }
        else if (_tool == Tool.Rect)
        {
            var rect = new Rectangle
            {
                Stroke = new SolidColorBrush(_color),
                StrokeThickness = _thickness,
                Width = Math.Abs(to.X - from.X),
                Height = Math.Abs(to.Y - from.Y),
            };
            Canvas.SetLeft(rect, Math.Min(from.X, to.X));
            Canvas.SetTop(rect, Math.Min(from.Y, to.Y));
            AnnoLayer.Children.Add(rect);
            _strokes.Add(rect);
        }
    }

    /// <summary>给回归用：在选区里加一段文字。</summary>
    internal void AddTextForTest(Point at, string text)
    {
        var block = new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(_color),
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
        };

        Canvas.SetLeft(block, at.X);
        Canvas.SetTop(block, at.Y);
        AnnoLayer.Children.Add(block);
        _strokes.Add(block);
    }

    /// <summary>给回归用：改画笔粗细 / 颜色。</summary>
    internal void SetBrushForTest(double thickness, Color color)
    {
        _thickness = thickness;
        _color = color;
    }
}
