using System.Runtime.InteropServices;

namespace StickyTodo.Notes.Services;

/// <summary>
/// 把 GIF 放进剪贴板：GIF 本体（"GIF" 格式）+ 文件路径（CF_HDROP）。
/// Avalonia 11 的 IClipboard 不支持位图，所以这里用 Win32 直写；写到 CanOpen 失败就重试。
/// 贴到聊天框通常取 CF_HDROP，贴到支持 GIF 的编辑器会取 "GIF" 格式。
/// </summary>
public static class GifClipboard
{
    private const uint CfHDrop = 15;
    private const uint GmemMoveable = 0x0042;
    private const uint DropFiles = 0x00000020;

    public static void Publish(byte[] gif, string? path)
    {
        try
        {
            if (OpenClipboardWithRetry())
            {
                try
                {
                    EmptyClipboard();

                    if (path is not null && File.Exists(path))
                    {
                        var drop = BuildFileDrop(path);
                        if (drop != IntPtr.Zero && SetClipboardData(CfHDrop, drop) == IntPtr.Zero)
                        {
                            GlobalFree(drop);
                        }
                    }

                    var gifHandle = CopyToGlobal(gif);
                    if (gifHandle != IntPtr.Zero && SetClipboardData(RegisterClipboardFormat("GIF"), gifHandle) == IntPtr.Zero)
                    {
                        GlobalFree(gifHandle);
                    }
                }
                finally
                {
                    CloseClipboard();
                }

                Log.Info("[gif] 已放入剪贴板：" + (gif.Length / 1024) + " KB" + (path is null ? "" : " + " + path));
                return;
            }

            Log.Warn("[gif] 剪贴板被占用，GIF 只写到了 " + path);
        }
        catch (Exception ex)
        {
            Log.Warn("[gif] 写剪贴板失败：" + ex.Message);
        }
    }

    private static bool OpenClipboardWithRetry()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                return true;
            }

            Thread.Sleep(100);
        }

        return false;
    }

    /// <summary>CF_HDROP：DROPFILES 头 + 以 \0\0 结尾的宽字符串路径。</summary>
    private static IntPtr BuildFileDrop(string path)
    {
        var size = Marshal.SizeOf<DropFilesHeader>();
        var chars = (path.Length + 2);
        var bytes = size + chars * 2;
        var handle = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
        if (handle == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var target = GlobalLock(handle);
        if (target == IntPtr.Zero)
        {
            GlobalFree(handle);
            return IntPtr.Zero;
        }

        try
        {
            var header = new DropFilesHeader
            {
                pFiles = (uint)size,
                fNC = false,
                fWide = true,
            };

            Marshal.StructureToPtr(header, target, false);
            Marshal.Copy(path.ToCharArray(), 0, target + size, path.Length);
            Marshal.WriteInt16(target, size + path.Length * 2, 0);
            Marshal.WriteInt16(target, size + (path.Length + 1) * 2, 0);
        }
        finally
        {
            GlobalUnlock(handle);
        }

        return handle;
    }

    private static IntPtr CopyToGlobal(byte[] data)
    {
        var handle = GlobalAlloc(GmemMoveable, (UIntPtr)data.Length);
        if (handle == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var target = GlobalLock(handle);
        if (target == IntPtr.Zero)
        {
            GlobalFree(handle);
            return IntPtr.Zero;
        }

        try
        {
            Marshal.Copy(data, 0, target, data.Length);
        }
        finally
        {
            GlobalUnlock(handle);
        }

        return handle;
    }


    [StructLayout(LayoutKind.Sequential)]
    private struct DropFilesHeader
    {
        public uint pFiles;
        public int ptX;
        public int ptY;
        [MarshalAs(UnmanagedType.Bool)] public bool fNC;
        [MarshalAs(UnmanagedType.Bool)] public bool fWide;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string format);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr handle);
}