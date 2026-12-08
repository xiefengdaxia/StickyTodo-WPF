using System.Runtime.InteropServices;

namespace StickyTodo.App.Services;

/// <summary>
/// 文字进剪贴板。WPF 的 Clipboard 在「剪贴板被占」时会抛 CLIPBRD_E_CANT_OPEN；
/// 这里先走 WPF，再退回 Win32 CF_UNICODETEXT，两条路都带退让重试。
///
/// 截图提取文字必须把文字送出去，不能因为剪贴板一时被占就把识别结果丢掉。
/// </summary>
public static class TextClipboard
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0042;

    /// <summary>把文字放进剪贴板；成功返回 true。</summary>
    public static bool SetText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        // 必须先用 Win32：本进程里 WPF 的 Clipboard.SetText（OleSetClipboard）会失败并
        // 把剪贴板留在「已打开」状态，之后连 Win32 也报 ACCESS_DENIED。
        // 反过来先走 Win32 一次成功，不碰 OLE，就没有这个污染。
        if (TryWin32(text, 10, out var win32Error))
        {
            Serilog.Log.Information("[clip] Win32 写文字成功");
            return true;
        }

        Serilog.Log.Warning("[clip] Win32 写文字失败：" + win32Error);
        return false;
    }

    /// <summary>--clip-probe 用：把本进程能否打开剪贴板的结果写成一段文本。</summary>
    public static string Probe()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("thread=" + Environment.CurrentManagedThreadId
                      + " apartment=" + System.Threading.Thread.CurrentThread.GetApartmentState());

        var opened = OpenClipboard(IntPtr.Zero);
        var error = Marshal.GetLastWin32Error();
        sb.AppendLine("raw OpenClipboard=" + opened + " err=" + error);
        if (opened)
        {
            CloseClipboard();
        }

        try
        {
            var ok = TryWin32("clip-probe-win32", 3, out var win32Error);
            sb.AppendLine("Win32 SetText(first)=" + ok + " " + win32Error);
        }
        catch (Exception ex)
        {
            sb.AppendLine("Win32 SetText(first) ex=" + ex.Message);
        }

        try
        {
            System.Windows.Clipboard.SetText("clip-probe-wpf");
            sb.AppendLine("WPF SetText=OK");
        }
        catch (Exception ex)
        {
            sb.AppendLine("WPF SetText=" + ex.Message);
        }

        try
        {
            var opened2 = OpenClipboard(IntPtr.Zero);
            var err2 = Marshal.GetLastWin32Error();
            sb.AppendLine("after WPF raw OpenClipboard=" + opened2 + " err=" + err2);
            if (opened2)
            {
                CloseClipboard();
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("after WPF raw ex=" + ex.Message);
        }

        try
        {
            var ok = TryWin32("clip-probe-win32", 3, out var win32Error);
            sb.AppendLine("Win32 SetText=" + ok + " " + win32Error);
        }
        catch (Exception ex)
        {
            sb.AppendLine("Win32 SetText ex=" + ex.Message);
        }

        return sb.ToString();
    }


    private static bool TryWin32(string text, int attempts, out string error)
    {
        error = string.Empty;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                var handle = IntPtr.Zero;
                try
                {
                    EmptyClipboard();
                    var bytes = (text.Length + 1) * 2;
                    handle = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
                    if (handle == IntPtr.Zero)
                    {
                        error = "GlobalAlloc 失败 err=" + Marshal.GetLastWin32Error();
                        continue;
                    }

                    var target = GlobalLock(handle);
                    if (target == IntPtr.Zero)
                    {
                        error = "GlobalLock 失败 err=" + Marshal.GetLastWin32Error();
                        continue;
                    }

                    try
                    {
                        var chars = text.ToCharArray();
                        Marshal.Copy(chars, 0, target, chars.Length);
                        Marshal.WriteInt16(target, chars.Length * 2, 0);
                    }
                    finally
                    {
                        GlobalUnlock(handle);
                    }

                    if (SetClipboardData(CfUnicodeText, handle) == IntPtr.Zero)
                    {
                        error = "SetClipboardData 失败 err=" + Marshal.GetLastWin32Error();
                        continue;
                    }

                    handle = IntPtr.Zero;   // 所有权已交给系统
                    return true;
                }
                finally
                {
                    if (handle != IntPtr.Zero)
                    {
                        GlobalFree(handle);
                    }

                    CloseClipboard();
                }
            }

            error = "OpenClipboard 失败 err=" + Marshal.GetLastWin32Error();
            System.Threading.Thread.Sleep(120);
        }

        return false;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr handle);
}