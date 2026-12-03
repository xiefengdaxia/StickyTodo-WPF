using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using StickyTodo.Core.Services;

namespace StickyTodo.App.Services;

/// <summary>
/// 全局快捷键（RegisterHotKey）。绑在管理窗口的 HWND 上，窗口隐藏时依然有效。
///
/// <para>快捷键文本存在设置里（<see cref="AppSettingsService.HotKeySnip"/> 等），
/// 设置一变就整体重注册；被别的程序占用时记一条警告并列出失败项，界面可以提示。</para>
/// </summary>
public sealed class HotKeyService : IDisposable
{
    private const int WmHotKey = 0x0312;

    private const int IdNewTodo = 0x6101;
    private const int IdToggleBoards = 0x6102;
    private const int IdLockActive = 0x6103;
    private const int IdSnip = 0x6104;
    private const int IdPinAgain = 0x6105;
    private const int IdRecordGif = 0x6106;
    private const int IdStopRecord = 0x6107;

    /// <summary>F10：临时关闭/恢复其它快捷键（自己始终注册着，不然关了就打不开）。</summary>
    private const int IdToggleHotkeys = 0x6108;

    private const uint VkF10 = 0x79;

    private const uint ModNoRepeat = 0x4000;

    private readonly AppSettingsService _settings;
    private readonly List<(int Id, string Name)> _registered = new();
    private readonly List<string> _failed = new();

    private HwndSource? _source;
    private nint _handle;
    private bool _suspended;

    private Action? _onNewTodo;
    private Action? _onToggleBoards;
    private Action? _onLockActive;
    private Action? _onSnip;
    private Action? _onPinAgain;
    private Action? _onRecordGif;
    private Action? _onStopRecord;

    public HotKeyService(AppSettingsService settings)
    {
        _settings = settings;
        _settings.SettingChanged += OnSettingChanged;
    }

    /// <summary>快捷键当前是否启用（F10 切换；只影响本次运行，不写设置）。</summary>
    public bool Enabled => !_suspended;

    /// <summary>F10 切换后触发，参数 = 切换后的 Enabled。</summary>
    public event Action<bool>? EnabledChanged;

    /// <summary>最近一次注册失败的项（"截图（F1）：已被其它程序占用" 这种），界面用来提示。</summary>
    public IReadOnlyList<string> FailedActions => _failed;

    /// <summary>当前设置里的快捷键文本（托盘菜单 / 设置页显示用）。</summary>
    public string TextOf(string action) => action switch
    {
        "newTodo" => _settings.HotKeyNewTodo,
        "toggleBoards" => _settings.HotKeyToggleBoards,
        "lockActive" => _settings.HotKeyLockActive,
        "snip" => _settings.HotKeySnip,
        "pinAgain" => _settings.HotKeyPinAgain,
        "recordGif" => _settings.HotKeyRecordGif,
        "stopRecord" => _settings.HotKeyStopRecord,
        _ => string.Empty,
    };

    public int Attach(
        Window window,
        Action onNewTodo,
        Action onToggleBoards,
        Action onLockActive,
        Action? onSnip = null,
        Action? onPinAgain = null,
        Action? onRecordGif = null,
        Action? onStopRecord = null)
    {
        // 主窗体可能一直没显示过（上次有看板时我们不弹它），这时
        // PresentationSource.FromVisual 是 null，直接 return 会让所有全局快捷键静默失效。
        // 用 EnsureHandle 拿到真实 HWND，再取它的 HwndSource。
        var handle = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
        var source = HwndSource.FromHwnd(handle);

        if (source is null)
        {
            Serilog.Log.Warning("[hotkey] 拿不到窗口消息源，全局快捷键没有注册");
            return 0;
        }

        _source = source;
        _handle = handle;
        source.AddHook(WndProc);

        _onNewTodo = onNewTodo;
        _onToggleBoards = onToggleBoards;
        _onLockActive = onLockActive;
        _onSnip = onSnip;
        _onPinAgain = onPinAgain;
        _onRecordGif = onRecordGif;
        _onStopRecord = onStopRecord;

        if (!RegisterHotKey(_handle, IdToggleHotkeys, ModNoRepeat, VkF10))
        {
            Serilog.Log.Warning("[hotkey] F10（暂停快捷键）注册失败，可能已被其它程序占用");
        }

        return RegisterAll();
    }

    /// <summary>
    /// 捕获新快捷键时临时注销全部热键：否则按一下 F2 会真的开始录屏。
    /// 捕获结束后调 <see cref="Reload"/> 恢复。
    /// </summary>
    public void Suspend() => UnregisterAll();

    /// <summary>按当前设置整体重注册（设置页改完快捷键后调用；失败项见 <see cref="FailedActions"/>）。</summary>
    public int Reload()
    {
        if (_handle == nint.Zero || _suspended)
        {
            return 0; // 暂停期间改设置只落库，等 F10 恢复时再按新值注册
        }

        UnregisterAll();
        return RegisterAll();
    }

    /// <summary>F10：临时关闭 / 恢复其它快捷键。返回切换后的状态（true = 已启用）。</summary>
    public bool ToggleEnabled()
    {
        if (_handle == nint.Zero)
        {
            return !_suspended;
        }

        if (_suspended)
        {
            _suspended = false;
            RegisterAll();
        }
        else
        {
            _suspended = true;
            UnregisterAll();
        }

        Serilog.Log.Information(_suspended ? "[hotkey] 已暂停全局快捷键（F10 恢复）" : "[hotkey] 已恢复全局快捷键");
        EnabledChanged?.Invoke(!_suspended);
        return !_suspended;
    }

    private int RegisterAll()
    {
        _failed.Clear();

        var registered = 0;
        registered += TryRegister(IdNewTodo, "新建待办", _settings.HotKeyNewTodo);
        registered += TryRegister(IdToggleBoards, "显示/隐藏", _settings.HotKeyToggleBoards);
        registered += TryRegister(IdLockActive, "锁定看板", _settings.HotKeyLockActive);
        registered += TryRegister(IdSnip, "截图", _settings.HotKeySnip);
        registered += TryRegister(IdPinAgain, "再贴一张", _settings.HotKeyPinAgain);
        registered += TryRegister(IdRecordGif, "录 GIF", _settings.HotKeyRecordGif);
        registered += TryRegister(IdStopRecord, "停止录制", _settings.HotKeyStopRecord);
        return registered;
    }

    private int TryRegister(int id, string name, string text)
    {
        if (!HotKeyGesture.TryParse(text, out var gesture))
        {
            _failed.Add($"{name}（{text}）：格式不合法");
            Serilog.Log.Warning("[hotkey] {Name} 的快捷键文本无法解析：{Text}", name, text);
            return 0;
        }

        var ok = RegisterHotKey(_handle, id, (uint)gesture.Modifiers | ModNoRepeat, (uint)gesture.VirtualKey);
        if (ok)
        {
            _registered.Add((id, name));
            return 1;
        }

        var error = Marshal.GetLastWin32Error();
        _failed.Add($"{name}（{gesture.Text}）：已被其它程序占用");
        Serilog.Log.Warning("[hotkey] {Name}（{Text}）注册失败（win32={Error}），通常是已被其它程序占用", name, gesture.Text, error);
        return 0;
    }

    private void OnSettingChanged(string key)
    {
        if (!key.StartsWith("hotkey.", StringComparison.Ordinal))
        {
            return;
        }

        var dispatcher = _source?.Dispatcher ?? Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            Reload();
        }
        else
        {
            dispatcher.BeginInvoke(Reload);
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != WmHotKey)
        {
            return nint.Zero;
        }

        switch ((int)wParam)
        {
            case IdNewTodo:
                _onNewTodo?.Invoke();
                handled = true;
                break;
            case IdToggleBoards:
                _onToggleBoards?.Invoke();
                handled = true;
                break;
            case IdLockActive:
                _onLockActive?.Invoke();
                handled = true;
                break;
            case IdSnip:
                _onSnip?.Invoke();
                handled = true;
                break;
            case IdPinAgain:
                _onPinAgain?.Invoke();
                handled = true;
                break;
            case IdRecordGif:
                _onRecordGif?.Invoke();
                handled = true;
                break;
            case IdStopRecord:
                _onStopRecord?.Invoke();
                handled = true;
                break;
            case IdToggleHotkeys:
                ToggleEnabled();
                handled = true;
                break;
        }

        return nint.Zero;
    }

    private void UnregisterAll()
    {
        if (_handle == nint.Zero)
        {
            _registered.Clear();
            return;
        }

        foreach (var (id, _) in _registered)
        {
            UnregisterHotKey(_handle, id);
        }

        _registered.Clear();
    }

    public void Dispose()
    {
        _settings.SettingChanged -= OnSettingChanged;

        if (_handle == nint.Zero)
        {
            return;
        }

        UnregisterAll();
        _source?.RemoveHook(WndProc);
        _source = null;
        _handle = nint.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);
}
