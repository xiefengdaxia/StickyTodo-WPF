using System.Runtime.InteropServices;

namespace StickyTodo.Notes.Services;

/// <summary>
/// 全局快捷键（RegisterHotKey）。
///
/// Avalonia 的 Win32 消息循环不会把消息派发给「不是它创建的窗口」，所以把消息窗口
/// 放在自建的专用线程里跑 GetMessage/DispatchMessage 循环；WM_HOTKEY 稳定送达。
/// 回调来自这条线程，调用方自己负责切回 UI 线程（Avalonia 的 Dispatcher.UIThread）。
/// </summary>
public sealed class HotKeyService : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const int WmQuit = 0x0012;

    private const int IdNewTodo = 0x6101;
    private const int IdToggleBoards = 0x6102;
    private const int IdLockActive = 0x6103;
    private const int IdCapture = 0x6104;
    private const int IdRepin = 0x6105;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;

    private const uint VkN = 0x4E;
    private const uint VkH = 0x48;
    private const uint VkL = 0x4C;
    private const uint VkF1 = 0x70;
    private const uint VkF3 = 0x72;

    public static string NewTodoHotKey => "Ctrl+Alt+N";

    public static string ToggleBoardsHotKey => "Ctrl+Alt+H";

    public static string LockActiveHotKey => "Ctrl+Alt+L";

    public static string CaptureHotKey => "F1";

    public static string RepinHotKey => "F3";

    private readonly WndProcDelegate _wndProc;
    private readonly ManualResetEventSlim _ready = new(false);

    private Thread? _thread;
    private uint _threadId;
    private nint _hwnd;

    private Action? _onNewTodo;
    private Action? _onToggleBoards;
    private Action? _onLockActive;
    private Action? _onCapture;
    private Action? _onRepin;

    public HotKeyService()
    {
        // 委托必须存字段，否则会被 GC 回收导致回调崩溃
        _wndProc = HandleMessage;
    }

    /// <summary>注册全局快捷键。重复调用只生效一次。回调在快捷键线程上执行。</summary>
    public void Attach(
        Action onNewTodo,
        Action onToggleBoards,
        Action onLockActive,
        Action onCapture,
        Action onRepin)
    {
        _onNewTodo = onNewTodo;
        _onToggleBoards = onToggleBoards;
        _onLockActive = onLockActive;
        _onCapture = onCapture;
        _onRepin = onRepin;

        if (_thread is { IsAlive: true })
        {
            return;
        }

        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "StickyTodo.HotKeys",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(2000);
    }

    private void ThreadMain()
    {
        _threadId = GetCurrentThreadId();
        _hwnd = CreateMessageWindow(_wndProc);
        if (_hwnd == IntPtr.Zero)
        {
            Log.Warn("[hotkey] 创建消息窗口失败 err=" + Marshal.GetLastWin32Error());
            _ready.Set();
            return;
        }

        Register(IdNewTodo, VkN);
        Register(IdToggleBoards, VkH);
        Register(IdLockActive, VkL);
        RegisterWithNoRepeat(IdCapture, VkF1);
        RegisterWithNoRepeat(IdRepin, VkF3);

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

            if (msg.message == WmHotKey)
            {
                Log.Info("[hotkey] 收到 WM_HOTKEY id=" + msg.wParam);
            }

            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private void Register(int id, uint key)
    {
        var name = key == VkN ? "N" : key == VkH ? "H" : "L";
        RegisterCore(id, ModControl | ModAlt | ModNoRepeat, key, "Ctrl+Alt+" + name);
    }

    private void RegisterWithNoRepeat(int id, uint key)
        => RegisterCore(id, ModNoRepeat, key, key == VkF1 ? "F1" : "F3");

    private void RegisterCore(int id, uint modifiers, uint key, string name)
    {
        // 被别的程序占用时注册失败，静默跳过，不影响其它快捷键
        var ok = RegisterHotKey(_hwnd, id, modifiers, key);
        Log.Info($"[hotkey] {name} 注册={(ok ? "成功" : "失败")} err={Marshal.GetLastWin32Error()}");
    }

    private nint HandleMessage(nint hwnd, int msg, nint wParam, nint lParam)
    {
        if (msg == WmHotKey)
        {
            switch ((int)wParam)
            {
                case IdNewTodo:
                    _onNewTodo?.Invoke();
                    break;
                case IdToggleBoards:
                    _onToggleBoards?.Invoke();
                    break;
                case IdLockActive:
                    _onLockActive?.Invoke();
                    break;
                case IdCapture:
                    _onCapture?.Invoke();
                    break;
                case IdRepin:
                    _onRepin?.Invoke();
                    break;
            }
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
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

        // 已注册过就忽略错误（多实例场景）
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
    private static extern int GetMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}