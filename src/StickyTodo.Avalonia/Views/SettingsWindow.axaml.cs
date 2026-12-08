using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using StickyTodo.Core.Localization;
using StickyTodo.Core.Services;
using StickyTodo.Notes.ViewModels;

namespace StickyTodo.Notes.Views;

/// <summary>设置页：外观 / 启动 / Token / 快捷键 / 数据。</summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;

    public SettingsWindow(SettingsViewModel viewModel)
    {
        _viewModel = viewModel;

        InitializeComponent();
        DataContext = viewModel;

        TitleBar.PointerPressed += OnTitleBarPressed;

        KeyDown += OnShortcutPreviewKeyDown;
        Closed += (_, _) =>
        {
            if (_capturingAction is not null)
            {
                _capturingAction = null;
                _viewModel.EndCapture();
            }
        };

        Opened += async (_, _) =>
        {
            await _viewModel.RefreshStatsAsync();
            SkinList.ItemsSource = _viewModel.Skins;
            // MCP 服务的实际状态（端口顺延/令牌）在每次打开设置页时重算一遍
            _viewModel.RefreshMcpState();
        };
        Chrome.Apply(this, Shell, 14, 12);
    }

    /// <summary>正在等待用户按键的动作（null = 没在捕获）。</summary>
    private string? _capturingAction;

    /// <summary>点快捷键按钮：进入捕获状态（热键先挂起，避免按 F2 真的开始录）。</summary>
    private void Shortcut_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action })
        {
            return;
        }

        _capturingAction = action;
        _viewModel.ShowCapturePrompt();
        Focus();
        e.Handled = true;
    }

    private void ShortcutReset_Click(object? sender, RoutedEventArgs e)
    {
        _capturingAction = null;
        _viewModel.ResetShortcuts();
    }

    /// <summary>捕获阶段：按下的键直接变成一个快捷键文本。Esc 取消；只按修饰键时继续等主键。</summary>
    private void OnShortcutPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_capturingAction is null)
        {
            return;
        }

        e.Handled = true;

        if (e.Key == Key.Escape)
        {
            _capturingAction = null;
            _viewModel.EndCapture();
            return;
        }

        var keyName = KeyNameOf(e.Key);
        if (keyName is null)
        {
            // 只按了 Ctrl/Alt/Shift/Win：继续等主键
            _viewModel.ShowShortcutError(Loc.F("settings.scInvalid", e.Key.ToString()));
            return;
        }

        var modifiers = ModifiersOf(e.KeyModifiers);
        var text = string.Join("+",
            new[]
            {
                Has(modifiers, HotKeyModifiers.Control) ? "Ctrl" : null,
                Has(modifiers, HotKeyModifiers.Alt) ? "Alt" : null,
                Has(modifiers, HotKeyModifiers.Shift) ? "Shift" : null,
                Has(modifiers, HotKeyModifiers.Win) ? "Win" : null,
                keyName,
            }.Where(x => x is not null));

        var action = _capturingAction;
        _capturingAction = null;
        _viewModel.SetShortcut(action, text);
    }

    private static bool Has(HotKeyModifiers value, HotKeyModifiers flag) => (value & flag) == flag;

    private static HotKeyModifiers ModifiersOf(KeyModifiers modifiers)
    {
        var result = HotKeyModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Control)) { result |= HotKeyModifiers.Control; }
        if (modifiers.HasFlag(KeyModifiers.Alt)) { result |= HotKeyModifiers.Alt; }
        if (modifiers.HasFlag(KeyModifiers.Shift)) { result |= HotKeyModifiers.Shift; }
        if (modifiers.HasFlag(KeyModifiers.Meta)) { result |= HotKeyModifiers.Win; }
        return result;
    }

    /// <summary>Avalonia 的键名 → 快捷键文本里的规范键名；null = 只按了修饰键。</summary>
    private static string? KeyNameOf(Key key) => key switch
    {
        >= Key.A and <= Key.Z => key.ToString(),
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => ((char)('0' + (key - Key.NumPad0))).ToString(),
        >= Key.F1 and <= Key.F24 => key.ToString(),
        Key.Space => "Space",
        Key.Tab => "Tab",
        Key.Insert => "Insert",
        Key.Delete => "Delete",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Right => "ArrowRight",
        Key.Left => "ArrowLeft",
        Key.Up => "ArrowUp",
        Key.Down => "ArrowDown",
        _ => null,
    };

    /// <summary>MCP 端口框失焦时提交。</summary>
    private void McpPortBox_LostFocus(object? sender, RoutedEventArgs e) => _viewModel.CommitMcpPort();

    /// <summary>回车也当提交。</summary>
    private void McpPortBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _viewModel.CommitMcpPort();
        }
    }

    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        try
        {
            BeginMoveDrag(e);
        }
        catch (Exception)
        {
            // 忽略
        }
    }

    private void Skin_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: SkinOptionViewModel option })
        {
            _viewModel.SelectSkin(option);
        }
    }

    private void EyePreset_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string hex })
        {
            _viewModel.SetEyePreset(hex);
        }
    }

    private void EyeCustomBox_LostFocus(object? sender, RoutedEventArgs e) =>
        _viewModel.CommitEyeCustomColor(EyeCustomBox.Text);

    private void EyeCustomBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _viewModel.CommitEyeCustomColor(EyeCustomBox.Text);
        }
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
