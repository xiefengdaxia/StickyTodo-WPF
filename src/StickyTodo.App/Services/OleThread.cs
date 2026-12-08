using System.Runtime.InteropServices;

namespace StickyTodo.App.Services;

/// <summary>
/// OLE 剪贴板初始化。WPF 的 <see cref="System.Windows.Clipboard"/> 走 OleSetClipboard，
/// 但本应用没有先调 OleInitialize，于是 OpenClipboard 报 CLIPBRD_E_CANT_OPEN（还会把
/// 剪贴板留在「已打开」状态，连 Win32 兜底也一起失败）。
///
/// 每一条会用剪贴板的线程（UI 线程、复制图片的 STA 线程）都要先调一次；
/// 同线程重复调用返回 S_FALSE，不算错误。
/// </summary>
public static class OleThread
{
    [ThreadStatic]
    private static bool _initialized;

    public static void Ensure()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        try
        {
            var hr = OleInitialize(IntPtr.Zero);
            if (hr < 0)
            {
                Serilog.Log.Warning("[clip] OleInitialize 失败 hr=0x" + hr.ToString("X8"));
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[clip] OleInitialize 抛异常");
        }
    }

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(IntPtr reserved);
}