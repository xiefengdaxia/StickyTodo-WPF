using System.Runtime.InteropServices;

namespace StickyTodo.Notes.Services;

/// <summary>
/// 文字进剪贴板（Avalonia 版）：直接走 Win32 CF_UNICODETEXT。
/// Avalonia 的 IClipboard 在部分环境下同样会撞 OLE 的 CLIPBRD_E_CANT_OPEN，
/// 这条路径不依赖 OLE，截图 OCR、引导窗复制话术都用它。
/// </summary>
public static class TextClipboard
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0042;

    public static bool SetText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (TryWin32(text, 15, out var error))
        {
            Log.Info("[clip] 写文字成功");
            return true;
        }

        // 本线程可能被别的剪贴板句柄占着（err=5），换一条全新 STA 线程再试
        var copied = false;
        var thread = new Thread(() => copied = TryWin32(text, 15, out _))
        {
            IsBackground = true,
            Name = "StickyTodo.Clipboard",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (thread.Join(4000) && copied)
        {
            Log.Info("[clip] 写文字成功（新线程）");
            return true;
        }

        Log.Warn("[clip] 写文字失败：" + error);
        return false;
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

                    handle = IntPtr.Zero;   // 所有权交给系统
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
            Thread.Sleep(120);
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