using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using StickyTodo.App.Services;
using StickyTodo.App.ViewModels;
using StickyTodo.Core.Localization;
using StickyTodo.Core.Services;

namespace StickyTodo.App.Views;

/// <summary>独立设置页：外观、快捷键、数据。无边框自绘标题栏。</summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;

    public SettingsWindow(SettingsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        Closed += (_, _) =>
        {
            // 捕获到一半就关窗：把挂起的热键恢复回来
            if (_capturingAction is not null)
            {
                _capturingAction = null;
                _viewModel.EndCapture();
            }
        };

        Loaded += async (_, _) =>
        {
            await _viewModel.RefreshStatsAsync();
            // MCP 服务的实际状态（端口顺延/令牌）在每次打开设置页时重算一遍
            _viewModel.RefreshMcpState();
            Motion.FadeInWindow(this);
        };
    }

    /// <summary>正在等待用户按键的动作（null = 没在捕获）。</summary>
    private string? _capturingAction;

    /// <summary>点快捷键按钮：进入捕获状态（热键先挂起，避免按 F2 真的开录）。</summary>
    private void Shortcut_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string action })
        {
            return;
        }

        _capturingAction = action;
        _viewModel.ShowCapturePrompt();
        e.Handled = true;
    }

    private void ShortcutReset_Click(object sender, RoutedEventArgs e)
    {
        _capturingAction = null;
        _viewModel.ResetShortcuts();
    }

    /// <summary>
    /// 捕获阶段：按下的键直接变成一个快捷键文本。Esc 取消；只按修饰键时继续等主键。
    /// </summary>
    private void OnShortcutPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingAction is null)
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = true;

        if (key == Key.Escape)
        {
            _capturingAction = null;
            _viewModel.EndCapture();
            return;
        }

        // 只按了 Ctrl/Alt/Shift/Win：还在等主键
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        var modifiers = ConvertModifiers(Keyboard.Modifiers);
        var text = HotKeyGesture.FormatFromVirtualKey(modifiers, virtualKey);
        if (text is null)
        {
            _viewModel.ShowShortcutError(Loc.F("settings.scInvalid", key.ToString()));
            return;
        }

        var action = _capturingAction;
        _capturingAction = null;
        _viewModel.SetShortcut(action, text);
    }

    private static HotKeyModifiers ConvertModifiers(ModifierKeys modifiers)
    {
        var result = HotKeyModifiers.None;
        if (modifiers.HasFlag(ModifierKeys.Control)) { result |= HotKeyModifiers.Control; }
        if (modifiers.HasFlag(ModifierKeys.Alt)) { result |= HotKeyModifiers.Alt; }
        if (modifiers.HasFlag(ModifierKeys.Shift)) { result |= HotKeyModifiers.Shift; }
        if (modifiers.HasFlag(ModifierKeys.Windows)) { result |= HotKeyModifiers.Win; }
        return result;
    }

    /// <summary>MCP 端口框失焦时提交。</summary>
    private void McpPortBox_LostFocus(object sender, RoutedEventArgs e) => _viewModel.CommitMcpPort();

    /// <summary>回车也当提交，顺便把焦点移开。</summary>
    private void McpPortBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        _viewModel.CommitMcpPort();
        Keyboard.ClearFocus();
        e.Handled = true;
    }

    private void Skin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SkinOptionViewModel option })
        {
            _viewModel.SelectSkin(option);
        }
    }

    private void EyePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string hex })
        {
            _viewModel.SetEyePreset(hex);
        }
    }

    private void EyeCustomBox_LostFocus(object sender, RoutedEventArgs e) =>
        _viewModel.CommitEyeCustomColor(EyeCustomBox.Text);

    private void EyeCustomBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.CommitEyeCustomColor(EyeCustomBox.Text);
            EyeCustomBox.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next));
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>语言下拉框：选中项的变更由 ViewModel 处理，这里只把焦点移开。</summary>
    private void LanguageBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (LanguageBox.SelectedItem is not null)
        {
            Keyboard.ClearFocus();
        }
    }

    /// <summary>
    /// 关闭时只隐藏、不销毁。
    /// 之前没拦这一下：窗口被 Close() 后仍是 DI 单例，下次 ShowSettings 再 Show() 会抛
    /// InvalidOperationException（不能对已关闭的窗口调用 Show），当时也没有全局异常处理，
    /// 表现就是卡一下然后进程直接退出。
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        Hide();
    }

    private bool _allowClose;

    /// <summary>真正销毁（退出程序时用）。</summary>
    public void RequestClose()
    {
        _allowClose = true;
        Close();
    }
}
