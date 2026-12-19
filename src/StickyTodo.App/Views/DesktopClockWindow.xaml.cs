using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StickyTodo.App.Services;
using StickyTodo.App.ViewModels;
using StickyTodo.Core.Entities;


namespace StickyTodo.App.Views;

/// <summary>桌面悬浮时钟窗口：阳历 + 农历 + 时间，天气就绪时轮播天气。</summary>
public partial class DesktopClockWindow : Window
{
    private readonly DesktopClockViewModel _viewModel;
    private readonly WindowGeometryMemory _geometry;

    public DesktopClockWindow(DesktopClockViewModel viewModel, Board board, WindowManager windows)
    {
        _viewModel = viewModel;
        _geometry = WindowGeometryMemory.Attach(this, board, windows, restoreSize: false, trackSize: false);
        InitializeComponent();
        DataContext = viewModel;

        // 置顶 / 锁定 / 看板管理与其它看板同一套（🔒 锁上就是整窗鼠标穿透）
        _pinned = App.Settings is { } clockSettings
                  && clockSettings.HasBoardTopmost(board.Id)
                  && clockSettings.GetBoardTopmost(board.Id);
        ToolBoardChrome.Attach(this, board, PinButton, LockButton, ManageButton, OnTopmostChanged);

        // 点天气/日历要把看板贴到这个窗口旁边，所以得知道自己是谁
        viewModel.AttachWindow(this);

        // 位置要在窗口"可见之前"就摆好：SourceInitialized 时句柄已建好但还没画出来，
        // 放到 ContentRendered 里会先闪一下默认位置（右下角）再跳过去。
        SourceInitialized += (_, _) =>
        {
            if (_geometry.Restore())
            {
                // 上次的位置在库里有记录：摆回去，别再自动贴右下角
                _userMoved = true;
            }
            else
            {
                MoveToBottomRight();
            }

            _geometry.Arm();
        };

        // 嵌入桌面层要等布局完成（知道真实高度）再挂
        ContentRendered += (_, _) => EmbedIntoDesktop();
        Loaded += (_, _) => App.ApplyToolWindowOpacity(this);

        Loaded += (_, _) => viewModel.Start();

        // SizeToContent 会随内容（天气轮播文案）改变高度：每次变了都重新贴右下角，
        // 直到用户自己拖动过为止
        SizeChanged += (_, _) => MoveToBottomRight();

        // 点一下会被系统抬到普通窗口带顶部：失焦后重新沉回桌面层
        Deactivated += (_, _) => EmbedIntoDesktop();

        Closed += (_, _) => viewModel.Stop();
    }

    /// <summary>
    /// 挂到桌面层；挂不上（没有 WorkerW 桌面层 / 句柄异常）就退回置顶，
    /// 否则窗口沉到最底下用户会以为"时钟没了"。
    /// </summary>
    private void EmbedIntoDesktop()
    {
        // 用户手动点了 📌 置顶：就别再把它嵌回桌面层，否则一失焦"置顶"就失效
        if (_pinned)
        {
            Topmost = true;
            return;
        }

        // 先脱离置顶带，再插到桌面层后面；反过来会被 SetWindowPos 抬回非置顶带顶部
        if (Topmost)
        {
            Topmost = false;
        }

        if (!DesktopEmbed.Embed(this))
        {
            Topmost = true;
        }
    }

    private void MoveToBottomRight()
    {
        if (_userMoved)
        {
            return;
        }

        // SourceInitialized 时还没布局：等 SizeChanged 再贴，否则会先贴到屏幕外
        if (ActualWidth < 1 || ActualHeight < 1)
        {
            return;
        }

        var screen = System.Windows.SystemParameters.WorkArea;
        Left = screen.Right - ActualWidth - 24;
        Top = screen.Bottom - ActualHeight - 24;
    }

    /// <summary>用户手动拖过之后不再自动贴角。</summary>
    private bool _userMoved;

    /// <summary>用户把时钟置顶了：此时不再往桌面层里嵌（嵌进去就压不到别的窗口上面）。</summary>
    private bool _pinned;

    private void OnTopmostChanged(bool pinned)
    {
        _pinned = pinned;

        // 取消置顶时重新按原来的方式沉回桌面层
        if (!pinned)
        {
            EmbedIntoDesktop();
        }
    }

    /// <summary>回归用：把挂件当前内容收成一行日志。</summary>
    internal string DescribeForTest() =>
        $"农历={_viewModel.LunarText} | 天气={_viewModel.WeatherLine} | 天气细节={_viewModel.WeatherDetail} " +
        $"| 日程={_viewModel.AgendaLine} | 日程细节={_viewModel.AgendaDetail}";

    /// <summary>回归用：当前取数用的城市（验证"改默认城市后立刻换"）。</summary>
    internal string LoadedCityForTest => _viewModel.LoadedCityForTest;

    /// <summary>回归用：模拟点"今日日程"。</summary>
    internal void OpenCalendarForTest() => _viewModel.ToggleCalendarBoard();

    /// <summary>回归用：模拟点天气行。</summary>
    internal void OpenWeatherForTest() => _viewModel.ToggleWeatherBoard();

    /// <summary>回归用：模拟点某个区域（calendar / clock / weather / todo / token）。</summary>
    internal void ClickAreaForTest(string tag) => Activate(tag);

    // ---------- 单击 / 拖动：按下先"待定"，移动超过阈值才算拖，否则松开时按区域触发 ----------

    private const double DragThreshold = 4;   // DIP

    private bool _pressed;
    private bool _dragging;
    private Point _lastPoint;
    private string? _pressedTag;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        // 点在按钮上不处理
        if (e.OriginalSource is DependencyObject source)
        {
            var current = source;
            while (current is not null)
            {
                if (current is System.Windows.Controls.Button)
                {
                    return;
                }

                current = System.Windows.Media.VisualTreeHelper.GetParent(current);
            }
        }

        _pressed = true;
        _dragging = false;
        _lastPoint = e.GetPosition(this);
        _pressedTag = FindTag(e.OriginalSource as DependencyObject);
        (sender as UIElement)?.CaptureMouse();
        e.Handled = true;
    }

    private void Root_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_pressed)
        {
            return;
        }

        var now = e.GetPosition(this);

        if (!_dragging)
        {
            if (Math.Abs(now.X - _lastPoint.X) < DragThreshold && Math.Abs(now.Y - _lastPoint.Y) < DragThreshold)
            {
                return;
            }

            _dragging = true;
            _userMoved = true;   // 真的拖了才关掉自动贴角
            BeginFastDrag();
        }

        // 用"指针的屏幕坐标差"算位移：e.GetPosition 是相对窗口的，窗口一动它也跟着变，
        // 拿它做增量会来回震荡（就是抖动）。这里换算成屏幕坐标，再用按下时的窗口位置 + 总位移，
        // 不做累积，所以不会有误差累积/来回抖。
        var screen = PointToScreen(now);
        var scale = DpiScale;
        var left = _pressLeft + ((screen.X - _pressScreen.X) / scale);
        var top = _pressTop + ((screen.Y - _pressScreen.Y) / scale);

        // 不足 1 个物理像素的位移不设置窗口：透明窗口每次 SetWindowPos 都要重组图层，
        // 亚像素级的连续设置正是"看着在抖"的来源
        if (Math.Abs(left - Left) * scale < 1 && Math.Abs(top - Top) * scale < 1)
        {
            return;
        }

        Left = left;
        Top = top;
    }

    /// <summary>当前窗口的 DPI 缩放（物理像素 / DIP）。</summary>
    private double DpiScale
    {
        get
        {
            var source = PresentationSource.FromVisual(this);
            var scale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            return scale > 0 ? scale : 1.0;
        }
    }

    /// <summary>拖动期间先摘掉投影：分层窗口（AllowsTransparency）带 Effect 时每次移动都要重绘阴影，很容易掉帧发飘。</summary>
    private void BeginFastDrag()
    {
        if (NoteShadow.Effect is not null)
        {
            _parkedEffect = NoteShadow.Effect;
            NoteShadow.Effect = null;
        }

        _pressScreen = PointToScreen(_lastPoint);
        _pressLeft = Left;
        _pressTop = Top;
    }

    private System.Windows.Media.Effects.Effect? _parkedEffect;
    private Point _pressScreen;
    private double _pressLeft;
    private double _pressTop;

    private void EndFastDrag()
    {
        if (_parkedEffect is not null)
        {
            NoteShadow.Effect = _parkedEffect;
            _parkedEffect = null;
        }
    }

    /// <summary>右键：在鼠标位置弹出托盘菜单（和任务栏图标右键同一个菜单、同一套皮肤）。</summary>
    private void Root_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        (System.Windows.Application.Current as App)?.ShowTrayMenu();
        e.Handled = true;
    }

    private void Root_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressed)
        {
            return;
        }

        _pressed = false;
        (sender as UIElement)?.ReleaseMouseCapture();

        // 没拖动 = 单击：按按下时所在的区域触发
        if (!_dragging)
        {
            Activate(_pressedTag);
        }
        else
        {
            EndFastDrag();
        }

        _dragging = false;
        _pressedTag = null;
    }

    /// <summary>单击区域 → 对应看板（开着就关）。</summary>
    private void Activate(string? tag)
    {
        switch (tag)
        {
            case "calendar":
                _viewModel.ToggleCalendarBoard();
                break;
            case "clock":
                _viewModel.ToggleWorldClockBoard();
                break;
            case "weather":
                _viewModel.ToggleWeatherBoard();
                break;
            case "todo":
                _viewModel.ToggleAgendaBoard();
                break;
            case "token":
                _viewModel.ToggleTokenBoard();
                break;
            case "network":
                _viewModel.ToggleNetworkSpeedBoard();
                break;
        }
    }

    /// <summary>从被点中的元素往上找第一个带字符串 Tag 的元素。</summary>
    private static string? FindTag(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is FrameworkElement { Tag: string tag })
            {
                return tag;
            }

            current = current is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(current) : null;
        }

        return null;
    }

    // ---------- 标题栏按钮 ----------

    private void Appearance_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is App app)
        {
            app.ShowWeatherAppearanceMenu(this, sender as FrameworkElement);
        }
    }

    private void Manage_Click(object sender, RoutedEventArgs e) => OpenManager();

    private static void OpenManager() =>
        (System.Windows.Application.Current.MainWindow as ManagerWindow)?.ShowAndActivate();

    // ---------- 左侧快捷入口 ----------

    /// <summary>点快捷入口里的图标：便签/性能/AI 看板打开对应看板，番茄时钟开番茄窗。</summary>
    private void QuickItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClockQuickItem item })
        {
            _viewModel.OpenQuickItem(item);
        }
    }

    private void QuickManage_Click(object sender, RoutedEventArgs e) => OpenManager();

    private void QuickSettings_Click(object sender, RoutedEventArgs e) =>
        (System.Windows.Application.Current as App)?.ShowSettings();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
