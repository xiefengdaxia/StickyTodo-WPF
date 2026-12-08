using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using StickyTodo.Core.Localization;
using StickyTodo.Notes.Services;

namespace StickyTodo.Notes.Views;

/// <summary>
/// 「AI 看板」引导窗：AI 看板的 HTML 与取数脚本本来就该由 AI 通过 MCP 写，
/// 这里把「开 MCP → 把配置交给 AI → 说一句想要什么」讲清楚，示例话术可一键复制；
/// 不想配 MCP 也可以直接去逛看板市场装一个现成的。
/// </summary>
public sealed class AiBoardGuideWindow : Window
{
    private static readonly IBrush Paper = new SolidColorBrush(Color.Parse("#FFFDFCFA"));
    private static readonly IBrush Ink = new SolidColorBrush(Color.Parse("#FF2F3A30"));
    private static readonly IBrush InkSoft = new SolidColorBrush(Color.Parse("#FF6B7A6E"));
    private static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#FF3E7B4F"));
    private static readonly IBrush Line = new SolidColorBrush(Color.Parse("#22000000"));
    private static readonly IBrush Chip = new SolidColorBrush(Color.Parse("#0F3E7B4F"));

    private readonly string _sample;
    private readonly TextBlock _status;

    /// <summary>点「逛看板市场」时由管理面板处理（市场的单例和 owner 都在它手上）。</summary>
    public Action? OpenMarket { get; init; }

    public AiBoardGuideWindow()
    {
        Title = Loc.T("manager.aiGuideTitle");
        Width = 470;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        SystemDecorations = SystemDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        ShowInTaskbar = false;
        Topmost = true;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _sample = Loc.T("manager.aiGuideSample");
        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = Accent,
            IsVisible = false,
            Margin = new Thickness(0, 6, 0, 0),
        };

        Content = BuildContent();

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };
    }

    private Control BuildContent()
    {
        var title = new TextBlock
        {
            Text = "🤖 " + Loc.T("manager.aiGuideTitle"),
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = Ink,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var close = new Button
        {
            Content = "✕",
            FontSize = 11,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = InkSoft,
            Padding = new Thickness(8, 2, 8, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        close.Click += (_, _) => Close();

        var titleBar = new Grid { Children = { title, close } };
        titleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                try
                {
                    BeginMoveDrag(e);
                }
                catch (InvalidOperationException)
                {
                    // 鼠标已松开
                }
            }
        };

        var body = new TextBlock
        {
            Text = Loc.T("manager.aiGuideBody"),
            Margin = new Thickness(0, 10, 0, 0),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Foreground = InkSoft,
        };

        var steps = new StackPanel { Spacing = 7 };
        steps.Children.Add(StepText(Loc.T("manager.aiGuideStep1"), 0));
        steps.Children.Add(StepText(Loc.T("manager.aiGuideStep2"), 0));
        steps.Children.Add(StepText(Loc.T("manager.aiGuideStep3"), 0));

        var stepsBox = new Border
        {
            Margin = new Thickness(0, 12, 0, 0),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(12, 10, 12, 10),
            Background = Chip,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            Child = steps,
        };

        var sampleBox = new TextBox
        {
            Text = _sample,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = 12,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Foreground = Ink,
        };

        var copy = new Button
        {
            Content = Loc.T("manager.aiGuideCopy"),
            Margin = new Thickness(10, 0, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Background = Brushes.White,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            Foreground = Accent,
            FontSize = 12,
        };
        copy.Click += (_, _) => CopySample();

        var sampleGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        sampleGrid.Children.Add(sampleBox);
        Grid.SetColumn(copy, 1);
        sampleGrid.Children.Add(copy);

        var sampleBorder = new Border
        {
            Margin = new Thickness(0, 10, 0, 0),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 8, 10, 8),
            Background = Brushes.White,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            Child = sampleGrid,
        };

        var market = new Button
        {
            Content = Loc.T("manager.aiGuideMarket"),
            Padding = new Thickness(12, 5, 12, 5),
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Accent,
            FontSize = 12.5,
        };
        market.Click += (_, _) => OpenMarketFromGuide();

        var ok = new Button
        {
            Content = Loc.T("manager.aiGuideClose"),
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(14, 5, 14, 5),
            CornerRadius = new CornerRadius(6),
            Background = Accent,
            BorderThickness = new Thickness(0),
            Foreground = Brushes.White,
            FontSize = 12.5,
        };
        ok.Click += (_, _) => Close();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        buttons.Children.Add(market);
        buttons.Children.Add(ok);

        var panel = new StackPanel { Margin = new Thickness(18, 15, 18, 15) };
        panel.Children.Add(titleBar);
        panel.Children.Add(body);
        panel.Children.Add(stepsBox);
        panel.Children.Add(sampleBorder);
        panel.Children.Add(_status);
        panel.Children.Add(buttons);

        return new Border
        {
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(12),
            Background = Paper,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            Child = panel,
        };
    }

    private static TextBlock StepText(string text, double top)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, top, 0, 0),
            Foreground = Ink,
        };
    }

    private void CopySample()
    {
        if (TextClipboard.SetText(_sample))
        {
            _status.Text = "示例话术已复制";
            _status.IsVisible = true;
            return;
        }

        _status.Text = "复制失败：剪贴板被其它程序占用";
        _status.IsVisible = true;
    }

    private void OpenMarketFromGuide()
    {
        var open = OpenMarket;
        Close();
        open?.Invoke();
    }
}