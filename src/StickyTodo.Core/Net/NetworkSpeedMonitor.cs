using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace StickyTodo.Core.Net;

/// <summary>
/// 网速采样：读 Windows IP Helper 的接口表（<c>GetIfTable2</c>），把各网卡的收发字节累计值做差分，
/// 得到「所有网卡合计」的每秒下载/上传字节数。
///
/// 为什么不用性能计数器（<c>"Network Interface"</c> 类别）：
///   * 首次枚举该类别要 2.4 秒（进程内一次性初始化），放在启动路径上会把窗口卡住；
///   * 每次 <c>PerformanceCounter.NextValue</c> 约 10ms，读 4 个计数器就是 40ms，
///     桌面时钟每 3 秒采一次也会有 ~1.3% 的常驻 CPU；
///   * <c>GetIfTable2</c> 单次调用不到 1ms，累计字节自己差分即可（不依赖系统算好的速率）。
///
/// 接口表里同一个网卡会同时出现底层实例和若干 WFP/QoS/驱动过滤层，计数完全重复；
/// 过滤层带 <c>FilterInterface</c> 标记，这里只保留非过滤层、并排除回环接口。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NetworkSpeedMonitor : IDisposable
{
    // MIB_IF_ROW2（x64/x86 布局一致，无指针成员，总长 1352 字节）；
    // MIB_IF_TABLE2 的 Table[] 在偏移 8（NumEntries 后按 8 字节对齐）。
    private const int TableOffset = 8;
    private const int RowSize = 1352;
    private const int OffInterfaceLuid = 0;
    private const int OffType = 1128;
    private const int OffFlags = 1152;
    private const int OffInOctets = 1208;
    private const int OffOutOctets = 1280;
    private const uint IfTypeSoftwareLoopback = 24;
    private const byte FilterInterfaceFlag = 0x02;
    private const int MaxRows = 1024;

    private readonly object _gate = new();
    private Dictionary<ulong, (ulong In, ulong Out)>? _previous;
    private long _previousAt;
    private bool _available;
    private bool _disposed;

    public NetworkSpeedMonitor()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            // 探测一次（首次加载 iphlpapi 约几毫秒）：API 不可用就整块隐藏
            if (GetIfTable2(out var table) != 0 || table == IntPtr.Zero)
            {
                return;
            }

            FreeMibTable(table);
            _available = true;
        }
        catch (Exception)
        {
            _available = false;
        }
    }

    /// <summary>计数器是否可用（不可用时界面隐藏网速行）。</summary>
    public bool IsAvailable => _available;

    /// <summary>当前每秒下载/上传的字节数（两次调用之间的平均速率，所有网卡合计）。</summary>
    public (double Received, double Sent) ReadBytesPerSecond()
    {
        if (!_available)
        {
            return (0, 0);
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return (0, 0);
            }

            try
            {
                if (!TrySnapshot(out var current))
                {
                    return (0, 0);
                }

                var now = Stopwatch.GetTimestamp();
                double received = 0, sent = 0;

                if (_previous is not null)
                {
                    var seconds = (now - _previousAt) / (double)Stopwatch.Frequency;

                    // 两次采样间隔太短（同毫秒内重入）或太离谱（休眠唤醒）就不算速率
                    if (seconds > 0.005 && seconds < 3600)
                    {
                        double rx = 0, tx = 0;
                        foreach (var item in current)
                        {
                            if (!_previous.TryGetValue(item.Key, out var before))
                            {
                                continue; // 新出现的网卡：从下一次采样开始参与差分
                            }

                            if (item.Value.In >= before.In)
                            {
                                rx += item.Value.In - before.In;
                            }

                            if (item.Value.Out >= before.Out)
                            {
                                tx += item.Value.Out - before.Out;
                            }
                        }

                        received = rx / seconds;
                        sent = tx / seconds;
                    }
                }

                _previous = current;
                _previousAt = now;

                return (received, sent);
            }
            catch (Exception)
            {
                // 读表失败（网卡热插拔瞬间等）：本轮按 0 处理，下次采样自愈
                return (0, 0);
            }
        }
    }

    /// <summary>把字节速率格式化成人类可读文本，单位自动换档（KB/s / MB/s / GB/s）。</summary>
    public static string Format(double bytesPerSecond) => Format(bytesPerSecond, precise: false);

    /// <summary>
    /// 把字节速率格式化成人类可读文本，单位自动换档（KB/s / MB/s / GB/s）。
    /// <paramref name="precise"/> 为 true 时 1 MB/s 以下保留 1 位小数
    /// （上传速率通常很小，整数精度会全部显示成 0 KB/s）。
    /// </summary>
    public static string Format(double bytesPerSecond, bool precise)
    {
        if (bytesPerSecond < 0 || double.IsNaN(bytesPerSecond))
        {
            return precise ? "0.0 KB/s" : "0 KB/s";
        }

        const double kb = 1024;
        const double mb = kb * 1024;
        const double gb = mb * 1024;

        if (bytesPerSecond >= gb)
        {
            return $"{bytesPerSecond / gb:0.0} GB/s";
        }

        if (bytesPerSecond >= mb)
        {
            return $"{bytesPerSecond / mb:0.0} MB/s";
        }

        return precise
            ? $"{bytesPerSecond / kb:0.0} KB/s"
            : $"{bytesPerSecond / kb:0} KB/s";
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _previous = null;
            _available = false;
        }
    }

    /// <summary>拍一张「网卡 LUID → 收发累计字节」的快照。</summary>
    private static bool TrySnapshot(out Dictionary<ulong, (ulong In, ulong Out)> snapshot)
    {
        snapshot = null!;
        if (GetIfTable2(out var table) != 0 || table == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var count = Marshal.ReadInt32(table);
            if (count < 0 || count > MaxRows)
            {
                return false;
            }

            var map = new Dictionary<ulong, (ulong In, ulong Out)>(count);
            for (var i = 0; i < count; i++)
            {
                var row = IntPtr.Add(table, TableOffset + (i * RowSize));

                var type = (uint)Marshal.ReadInt32(row, OffType);
                if (type == IfTypeSoftwareLoopback)
                {
                    continue;
                }

                // 过滤层与它下面的网卡字节数完全重复，只留底层接口
                var flags = Marshal.ReadByte(row, OffFlags);
                if ((flags & FilterInterfaceFlag) != 0)
                {
                    continue;
                }

                var luid = (ulong)Marshal.ReadInt64(row, OffInterfaceLuid);
                var inOctets = (ulong)Marshal.ReadInt64(row, OffInOctets);
                var outOctets = (ulong)Marshal.ReadInt64(row, OffOutOctets);
                map[luid] = (inOctets, outOctets);
            }

            snapshot = map;
            return true;
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIfTable2(out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr table);
}
