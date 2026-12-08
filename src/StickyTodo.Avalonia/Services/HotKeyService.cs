using System.Runtime.InteropServices;
using StickyTodo.Core.Services;

namespace StickyTodo.Notes.Services;

/// <summary>
/// 全局快捷键（RegisterHotKey）。
///
/// 消息窗口建在专用线程并跑 GetMessage/DispatchMessage 循环 —— Avalonia 自己的
/// 消息循环不会给「不是它创建的窗口」派发消息，直接挂在 UI 线程上快捷键会静默失效。
///
/// 快捷键文本存在设置里（hotkey.*），改设置后按新值整体重注册；
/// F10 临时暂停/恢复其它快捷键（只影响本次运行，不写设置）。
/// </summary>
public sealed class HotKeyService : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const int WmQuit = 0x0012;
    private const int WmExecute = 0x8001;

    private const int IdNewTodo = 0x6101;
    private const int IdToggleBoards = 0x6102;
    private const int IdLockActive = 0x6103;
    private const int IdSnip = 0x6104;
    private const int IdPinAgain = 0x6105;
    private const int IdRecordGif = 0x6106;
    private const int IdStopRecord = 0x6107;
    private const int IdToggleHotkeys = 0x6108;

    private const uint ModNoRepeat = 0x4000;

    private const uint VkF10 = 0x79;

    private readonly AppSettingsService _settings;
    private readonly WndProcDelegate _wndProc;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly List<(int Id, string Name)> _registered = new();
    private readonly List<string> _failed = new();
    private readonly object _gate = new();
    private readonly object _execGate = new();

    private Thread? _thread;
    private uint _threadId;
    private int _managedThreadId;
    private nint _hwnd;
    private volatile bool _suspended;

    private Func<object?>? _pending;
    private ManualResetEventSlim? _pendingDone;
    private object? _pendingResult;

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

        // 委托必须存字段，否则会被 GC 回收导致回调崩溃
        _wndProc = HandleMessage;
    }

    /// <summary>快捷键当前是否启用（F10 切换）。</summary>
    public bool Enabled => !_suspended;

    /// <summary>F10 切换后触发，参数 = 切换后的 Enabled（在快捷键线程上抛）。</summary>
    public event Action<bool>? EnabledChanged;

    /// <summary>最近一次注册失败的项，界面用来提示。</summary>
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

    /// <summary>注册全部快捷键。重复调用只生效一次。回调在快捷键线程上执行。</summary>
    public int Attach(
        Action onNewTodo,
        Action onToggleBoards,
        Action onLockActive,
        Action? onSnip = null,
        Action? onPinAgain = null,
        Action? onRecordGif = null,
        Action? onStopRecord = null)
    {
        _onNewTodo = onNewTodo;
        _onToggleBoards = onToggleBoards;
        _onLockActive = onLockActive;
        _onSnip = onSnip;
        _onPinAgain = onPinAgain;
        _onRecordGif = onRecordGif;
        _onStopRecord = onStopRecord;

        if (_thread is { IsAlive: true } && _hwnd != IntPtr.Zero)
        {
            return Reload();
        }

        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "StickyTodo.HotKeys",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(2000);

        if (_hwnd == IntPtr.Zero)
        {
            Log.Warn("[hotkey] 消息窗口建不起来，全局快捷键没有注册");
            return 0;
        }

        var registered = (int)(ExecuteOnHotKeyThread(() =>
        {
            if (!RegisterHotKey(_hwnd, IdToggleHotkeys, ModNoRepeat, VkF10))
            {
                Log.Warn("[hotkey] F10（暂停快捷键）注册失败，可能已被其它程序占用");
            }

            return RegisterAll();
        }) ?? 0);

        Log.Info("[hotkey] 首次注册：" + registered + "/7");
        return registered;
    }

    /// <summary>捕获新快捷键时临时注销全部热键（否则按一下 F2 会真的开始录）。</summary>
    public void Suspend()
    {
        ExecuteOnHotKeyThread(() =>
        {
            lock (_gate)
            {
                UnregisterAll();
            }

            return null;
        });
    }

    /// <summary>按当前设置整体重注册（设置页改完 / 捕获结束后调用）。</summary>
    public int Reload()
    {
        var count = (int)(ExecuteOnHotKeyThread(() =>
        {
            lock (_gate)
            {
                if (_hwnd == IntPtr.Zero || _suspended)
                {
                    return 0;
                }

                UnregisterAll();
                var registered = RegisterAll();
                Log.Info("[hotkey] 按当前设置重载：" + registered + "/7");
                return registered;
            }
        }) ?? 0);

        return count;
    }

    /// <summary>F10：临时关闭 / 恢复其它快捷键。返回切换后的状态。</summary>
    public bool ToggleEnabled()
    {
        var enabled = (bool)(ExecuteOnHotKeyThread(() =>
        {
            lock (_gate)
            {
                if (_hwnd == IntPtr.Zero)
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

                Log.Info(_suspended ? "[hotkey] 已暂停全局快捷键（F10 恢复）" : "[hotkey] 已恢复全局快捷键");
                return !_suspended;
            }
        }) ?? !_suspended);

        EnabledChanged?.Invoke(enabled);
        return enabled;
    }

    /// <summary>
    /// 在快捷键线程上跑一段代码（Register/UnregisterHotKey 只能由注册它的线程调用）。
    /// 自己就是那条线程时直接执行；否则投递 WM_EXECUTE 并等结果。
    /// </summary>
    private object? ExecuteOnHotKeyThread(Func<object?> action)
    {
        if (_threadId == 0)
        {
            return null;
        }

        if (Environment.CurrentManagedThreadId == _managedThreadId)
        {
            return action();
        }

        var done = new ManualResetEventSlim(false);
        lock (_execGate)
        {
            if (_pending is not null)
            {
                return null;
            }

            _pending = action;
            _pendingDone = done;
            _pendingResult = null;
        }

        if (!PostThreadMessage(_threadId, WmExecute, IntPtr.Zero, IntPtr.Zero))
        {
            lock (_execGate)
            {
                _pending = null;
                _pendingDone = null;
            }

            return null;
        }

        done.Wait(3000);

        lock (_execGate)
        {
            var result = _pendingResult;
            _pending = null;
            _pendingDone = null;
            return result;
        }
    }

    private int RegisterAll()
    {
        _failed.Clear();
        _registered.Clear();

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
            Log.Warn("[hotkey] " + name + " 的快捷键文本无法解析：" + text);
            return 0;
        }

        if (!RegisterHotKey(_hwnd, id, (uint)gesture.Modifiers | ModNoRepeat, (uint)gesture.VirtualKey))
        {
            var error = Marshal.GetLastWin32Error();
            _failed.Add($"{name}（{gesture.Text}）：已被其它程序占用");
            Log.Warn($"[hotkey] {name}（{gesture.Text}）注册失败（win32={error}），通常是已被其它程序占用");
            return 0;
        }

        _registered.Add((id, name));
        return 1;
    }

    private void UnregisterAll()
    {
        foreach (var (id, _) in _registered)
        {
            UnregisterHotKey(_hwnd, id);
        }

        _registered.Clear();
    }

    private void OnSettingChanged(string key)
    {
        if (!key.StartsWith("hotkey.", StringComparison.Ordinal))
        {
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() => Reload());
    }

    private void ThreadMain()
    {
        _managedThreadId = Environment.CurrentManagedThreadId;
        _threadId = GetCurrentThreadId();
        _hwnd = CreateMessageWindow(_wndProc);
        if (_hwnd == IntPtr.Zero)
        {
            Log.Warn("[hotkey] 创建消息窗口失败 err=" + Marshal.GetLastWin32Error());
            _ready.Set();
            return;
        }

        Log.Info("[hotkey] 消息窗口 hwnd=0x" + _hwnd.ToString("X") + "，线程 " + _threadId);
        _ready.Set();

        while (true)
        {
            var ret = GetMessage(out var msg, IntPtr.Zero, 0, 0);
            if (ret <= 0)
            {
                Log.Info("[hotkey] 消息循环结束 ret=" + ret + " err=" + Marshal.GetLastWin32Error());
                break;
            }

            if (msg.message == WmExecute)
            {
                RunPending();
                continue;
            }

            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    /// <summary>快捷键线程上执行 UI 线程投递的操作（注册/注销热键）。</summary>
    private void RunPending()
    {
        Func<object?>? action;
        ManualResetEventSlim? done;
        lock (_execGate)
        {
            action = _pending;
            done = _pendingDone;
            _pendingResult = null;
        }

        object? result = null;
        try
        {
            result = action?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warn("[hotkey] 注册/注销失败：" + ex.Message);
        }

        lock (_execGate)
        {
            _pendingResult = result;
        }

        done?.Set();
    }

    private nint HandleMessage(nint hwnd, int msg, nint wParam, nint lParam)
    {
        if (msg != WmHotKey)
        {
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        switch ((int)wParam)
        {
            case IdToggleHotkeys:
                ToggleEnabled();
                break;
            case IdNewTodo:
                _onNewTodo?.Invoke();
                break;
            case IdToggleBoards:
                _onToggleBoards?.Invoke();
                break;
            case IdLockActive:
                _onLockActive?.Invoke();
                break;
            case IdSnip:
                _onSnip?.Invoke();
                break;
            case IdPinAgain:
                _onPinAgain?.Invoke();
                break;
            case IdRecordGif:
                _onRecordGif?.Invoke();
                break;
            case IdStopRecord:
                _onStopRecord?.Invoke();
                break;
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        _settings.SettingChanged -= OnSettingChanged;

        var thread = _thread;
        _thread = null;
        if (thread is null)
        {
            return;
        }

        try
        {
            if (_threadId != 0)
            {
                PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            }

            thread.Join(2000);
        }
        catch (Exception)
        {
            // 退出阶段忽略
        }

        _threadId = 0;
        _hwnd = IntPtr.Zero;
    }

    // ---------------- 专用线程 + message-only 窗口 ----------------

    private const string ClassName = "StickyTodoHotKeyWindow";

    private static nint CreateMessageWindow(WndProcDelegate wndProc)
    {
        var module = GetModuleHandle(null);

        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            hInstance = module,
            lpszClassName = ClassName,
        };

        RegisterClassEx(ref wc);

        // -3 = HWND_MESSAGE：只收消息、不显示
        return CreateWindowEx(0, ClassName, "StickyTodoHotKey", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, module, IntPtr.Zero);
    }

    private delegate nint WndProcDelegate(nint hwnd, int msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
        public uint lPrivate;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProc(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}