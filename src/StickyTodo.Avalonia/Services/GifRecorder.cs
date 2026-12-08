using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace StickyTodo.Notes.Services;

/// <summary>
/// GIF 录屏引擎（Avalonia 版）：定时抓一块屏幕区域，保存 BGR 帧，
/// 结束后统一调色板量化 + 帧差分 + 可选缩放，用 GIF89a 手工编码。
///
/// 学自 WPF 版的做法：帧差分只写变化区域、相同帧合并延时、每帧 256 色局部调色板，
/// 小文件、肉眼够用；不引入任何图像库。
/// </summary>
public sealed class GifRecorder : IDisposable
{
    public const int MaxFrames = 300;
    public static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(30);
    public const long MaxBufferBytes = 320L * 1024 * 1024;
    public const int MaxGifPixels = 1600 * 1200;

    private readonly List<Frame> _frames = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Rectangle _region;
    private int _intervalMs;
    private int _colors;
    private int _maxDimension;
    private long _bytes;

    private sealed record Frame(byte[] Bgr, int Width, int Height, int DelayMs);

    /// <summary>这一段本来准备录多久（用于 <see cref="LastDuration"/>）。</summary>
    public TimeSpan MaxDurationOfRecording { get; private set; } = TimeSpan.Zero;

    public bool IsRecording => _cts is not null && !_cts.IsCancellationRequested;

    public bool IsBusy => _cts is not null;

    public int FrameCount => _frames.Count;

    public TimeSpan LastDuration { get; private set; }

    public Size? LastSize { get; private set; }

    /// <summary>开始录制；已经录着就不重复开始。</summary>
    public bool Start(Rectangle region, string? quality)
    {
        if (_cts is not null || region.Width < 8 || region.Height < 8)
        {
            return false;
        }

        var preset = GifQualityPresets.Resolve(quality);
        _region = region;
        _intervalMs = preset.IntervalMs;
        _colors = preset.Colors;
        _maxDimension = preset.MaxDimension;

        _frames.Clear();
        _bytes = 0;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => CaptureLoopAsync(_cts.Token));
        return true;
    }

    /// <summary>
    /// 停止并编码。抓帧循环一看到取消就退出，并且**先**把帧快照下来再清空 _frames，
    /// 所以这里要等循环真正结束再取帧（否则会拿到空表）。
    /// </summary>
    public async Task<byte[]?> StopAsync()
    {
        var cts = _cts;
        var loop = _loop;
        if (cts is null)
        {
            return null;
        }

        cts.Cancel();
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn("[gif] 抓帧循环异常退出：" + ex.Message);
            }
        }

        cts.Dispose();
        _cts = null;
        _loop = null;

        var frames = _frames.ToList();
        _frames.Clear();
        _bytes = 0;
        if (frames.Count == 0)
        {
            return null;
        }

        Log.Info("[gif] 编码 " + frames.Count + " 帧（" + frames[0].Width + "x" + frames[0].Height + "）");
        return await Task.Run(() => Encode(frames)).ConfigureAwait(false);
    }

    public void Dispose()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (Exception)
        {
            // 退出阶段忽略
        }
    }

    private async Task CaptureLoopAsync(CancellationToken token)
    {
        var started = DateTime.UtcNow;
        while (!token.IsCancellationRequested)
        {
            if (DateTime.UtcNow - started > MaxDuration)
            {
                break;
            }

            try
            {
                // PowerShell 反射测试没有 Avalonia 的 Display，CopyFromScreen 会抛；正式运行时不会。
                var frame = CaptureFrame();
                if (frame is not null)
                {
                    if (_frames.Count < MaxFrames && _bytes + frame.Bgr.Length <= MaxBufferBytes)
                    {
                        _frames.Add(frame);
                        _bytes += frame.Bgr.Length;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("[gif] 抓帧失败：" + ex.Message);
            }

            try
            {
                await Task.Delay(_intervalMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        LastDuration = DateTime.UtcNow - started;
    }

    /// <summary>抓一帧（RGB 24 位、A 位不算），超过上限就先等比缩小。</summary>
    private Frame? CaptureFrame()
    {
        var width = _region.Width;
        var height = _region.Height;
        var scale = 1.0;
        var longest = Math.Max(width, height);

        if (_maxDimension > 0 && longest > _maxDimension)
        {
            scale = (double)_maxDimension / longest;
        }

        var pixels = (long)(width * scale) * (long)(height * scale);
        if (pixels > MaxGifPixels)
        {
            scale *= Math.Sqrt(MaxGifPixels / (double)pixels);
        }

        var outWidth = Math.Max(1, (int)Math.Round(width * scale));
        var outHeight = Math.Max(1, (int)Math.Round(height * scale));

        using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(_region.Left, _region.Top, 0, 0, new System.Drawing.Size(width, height), CopyPixelOperation.SourceCopy);
            if (outWidth != width || outHeight != height)
            {
                using var resized = new Bitmap(outWidth, outHeight, PixelFormat.Format24bppRgb);
                using var rg = Graphics.FromImage(resized);
                rg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                rg.DrawImage(bitmap, 0, 0, outWidth, outHeight);
                return ReadFrame(resized, _intervalMs);
            }
        }

        LastSize = new Size(outWidth, outHeight);
        return ReadFrame(bitmap, _intervalMs);
    }

    private static Frame ReadFrame(Bitmap bitmap, int delayMs)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        var bgr = new byte[width * height * 3];
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[width * 3];
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                Buffer.BlockCopy(row, 0, bgr, y * width * 3, row.Length);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return new Frame(bgr, width, height, delayMs);
    }

    // ---------------- 编码 ----------------

    private byte[] Encode(List<Frame> frames)
    {
        var width = frames[0].Width;
        var height = frames[0].Height;

        // 1) 每帧转索引色（统一色表：取第一帧的网格色表，后续帧映射到最近色）
        var palette = BuildPalette(frames, _colors);
        var indexed = frames.Select(f => Quantize(f, palette)).ToList();

        // 2) 帧差分：变更区域 + 相同帧合并延时（GIF 延时单位 10ms）
        var delays = frames.Select(f => Math.Max(2, (int)Math.Round(f.DelayMs / 10.0))).ToArray();
        var merged = new List<(int Index, Rectangle Rect)>();
        var previous = new byte[width * height];
        var first = true;

        for (var i = 0; i < indexed.Count; i++)
        {
            var data = indexed[i];
            Rectangle changed;
            if (first)
            {
                changed = new Rectangle(0, 0, width, height);
                first = false;
            }
            else
            {
                changed = Diff(previous, data, width, height);
                if (changed.IsEmpty)
                {
                    // 没变化：把延时叠加到上一帧，帧本身不再输出
                    delays[merged[^1].Index] += delays[i];
                    continue;
                }
            }

            merged.Add((i, changed));
            Buffer.BlockCopy(data, 0, previous, 0, data.Length);
        }

        Log.Info("[gif] 差分后输出 " + merged.Count + " 帧（原始 " + indexed.Count + " 帧）");

        // 3) 写 GIF89a
        var output = new MemoryStream();
        WriteHeader(output, width, height, palette);

        foreach (var (index, rect) in merged)
        {
            var data = indexed[index];
            WriteFrame(output, width, data, rect, delays[index]);
        }

        output.WriteByte(0x3B); // trailer
        return output.ToArray();
    }

    private static byte[] Quantize(Frame frame, byte[] palette)
    {
        var width = frame.Width;
        var height = frame.Height;
        var result = new byte[width * height];
        var source = frame.Bgr;

        for (var i = 0; i < result.Length; i++)
        {
            var p = i * 3;
            result[i] = Nearest(palette, source[p], source[p + 1], source[p + 2]);
        }

        return result;
    }

    /// <summary>最近色查找表：把 24 位色降到 5-5-5（32768 格）缓存最近索引。</summary>
    private static byte[] BuildPaletteLookup(byte[] palette)
    {
        var lookup = new byte[32768];
        for (var r = 0; r < 32; r++)
        {
            for (var g = 0; g < 32; g++)
            {
                for (var b = 0; b < 32; b++)
                {
                    lookup[(r << 10) | (g << 5) | b] = Nearest(palette, (byte)(r * 8), (byte)(g * 8), (byte)(b * 8));
                }
            }
        }

        return lookup;
    }

    private static byte Nearest(byte[] palette, byte r, byte g, byte b)
    {
        var best = 0;
        var bestDistance = int.MaxValue;
        for (var i = 0; i < palette.Length / 3; i++)
        {
            var p = i * 3;
            var dr = palette[p] - r;
            var dg = palette[p + 1] - g;
            var db = palette[p + 2] - b;
            var distance = dr * dr + dg * dg + db * db;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
                if (distance == 0)
                {
                    break;
                }
            }
        }

        return (byte)best;
    }

    /// <summary>
    /// 网格量化：把每帧缩到 4×4×4 色立方统计出现次数，取前 N 个颜色频次最高的格心做色表。
    /// 够简单，也对截图/界面类画面友好（大面积纯色 + 少量彩色元素）。
    /// </summary>
    private static byte[] BuildPalette(List<Frame> frames, int colors)
    {
        var bins = new int[4096];
        var count = 0;
        foreach (var frame in frames)
        {
            var step = Math.Max(1, frame.Width * frame.Height / 40000);
            for (var i = 0; i < frame.Bgr.Length; i += 3 * step)
            {
                var r = frame.Bgr[i] >> 4;
                var g = frame.Bgr[i + 1] >> 4;
                var b = frame.Bgr[i + 2] >> 4;
                bins[(r << 8) | (g << 4) | b]++;
                count++;
            }
        }

        var ordered = Enumerable.Range(0, 4096).OrderByDescending(i => bins[i]).Take(Math.Max(2, Math.Min(255, colors))).ToList();
        var palette = new List<byte>(ordered.Count * 3);
        foreach (var bin in ordered)
        {
            var r = (byte)(((bin >> 8) & 0xF) * 16 + 8);
            var g = (byte)(((bin >> 4) & 0xF) * 16 + 8);
            var b = (byte)((bin & 0xF) * 16 + 8);
            palette.Add(r);
            palette.Add(g);
            palette.Add(b);
        }

        return palette.ToArray();
    }

    private static Rectangle Diff(byte[] previous, byte[] current, int width, int height)
    {
        var minX = width;
        var minY = height;
        var maxX = -1;
        var maxY = -1;

        for (var y = 0; y < height; y++)
        {
            var row = y * width;
            var changed = false;
            for (var x = 0; x < width; x++)
            {
                if (previous[row + x] != current[row + x])
                {
                    changed = true;
                    if (x < minX)
                    {
                        minX = x;
                    }

                    if (x > maxX)
                    {
                        maxX = x;
                    }
                }
            }

            if (changed)
            {
                if (y < minY)
                {
                    minY = y;
                }

                maxY = y;
            }
        }

        if (maxX < 0)
        {
            return Rectangle.Empty;
        }

        return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
    }

    private static void WriteHeader(MemoryStream output, int width, int height, byte[] palette)
    {
        WriteAscii(output, "GIF89a");
        WriteU16(output, (ushort)widthWrap(width));
        WriteU16(output, (ushort)widthWrap(height));

        // 全局色表：2^(N+1) 个颜色
        var bits = Math.Max(1, Math.Min(8, (int)Math.Ceiling(Math.Log2(Math.Max(2, palette.Length / 3)))));
        output.WriteByte((byte)(0x80 | ((bits - 1) << 4) | (bits - 1)));
        output.WriteByte(0);
        output.WriteByte(0);

        var entries = 1 << bits;
        for (var i = 0; i < entries; i++)
        {
            var p = i * 3;
            output.WriteByte(p < palette.Length ? palette[p] : (byte)0);
            output.WriteByte(p < palette.Length ? palette[p + 1] : (byte)0);
            output.WriteByte(p < palette.Length ? palette[p + 2] : (byte)0);
        }
    }

    private static void WriteFrame(MemoryStream output, int width, byte[] indexed, Rectangle rect, int delay)
    {
        // Graphic Control Extension：延时 + 不处置（保留上一帧）
        output.WriteByte(0x21);
        output.WriteByte(0xF9);
        output.WriteByte(4);
        output.WriteByte(0x04);
        WriteU16(output, (ushort)Math.Max(2, delay));
        output.WriteByte(0);
        output.WriteByte(0);

        // Image Descriptor
        output.WriteByte(0x2C);
        WriteU16(output, (ushort)widthWrap(rect.X));
        WriteU16(output, (ushort)widthWrap(rect.Y));
        WriteU16(output, (ushort)widthWrap(rect.Width));
        WriteU16(output, (ushort)widthWrap(rect.Height));
        output.WriteByte(0); // 无局部色表、非交错

        // 把矩形区裁成连续字节，再做最小 LZW
        var pixels = new byte[rect.Width * rect.Height];
        for (var y = 0; y < rect.Height; y++)
        {
            Buffer.BlockCopy(indexed, (rect.Y + y) * width + rect.X, pixels, y * rect.Width, rect.Width);
        }

        LzwEncode(output, pixels, 8);
    }

    /// <summary>GIF 里所有 16 位字段都是小端无符号；负数（差分矩形不可能有）也只截低 16 位。</summary>
    private static int widthWrap(int value) => value & 0xFFFF;

    private static void WriteAscii(MemoryStream output, string text)
    {
        foreach (var ch in text)
        {
            output.WriteByte((byte)ch);
        }
    }

    private static void WriteU16(MemoryStream output, ushort value)
    {
        output.WriteByte((byte)(value & 0xFF));
        output.WriteByte((byte)(value >> 8));
    }

    /// <summary>标准 GIF LZW：8 位索引、最少 9 位码长，按字节打包成子块输出。</summary>
    private static void LzwEncode(MemoryStream output, byte[] pixels, int minCodeSize)
    {
        output.WriteByte((byte)minCodeSize);

        var clearCode = 1 << minCodeSize;
        var endCode = clearCode + 1;
        var next = endCode + 1;
        var codeSize = minCodeSize + 1;

        var table = new Dictionary<int, int>();
        var block = new byte[255];
        var blockLength = 0;
        var buffer = 0;
        var bufferBits = 0;

        void Flush()
        {
            if (blockLength > 0)
            {
                output.WriteByte((byte)blockLength);
                output.Write(block, 0, blockLength);
                blockLength = 0;
            }
        }

        void WriteCode(int code)
        {
            buffer |= code << bufferBits;
            bufferBits += codeSize;
            while (bufferBits >= 8)
            {
                block[blockLength++] = (byte)(buffer & 0xFF);
                buffer >>= 8;
                bufferBits -= 8;
                if (blockLength == 255)
                {
                    Flush();
                }
            }
        }

        WriteCode(clearCode);
        var prefix = (int)pixels[0];
        for (var i = 1; i < pixels.Length; i++)
        {
            var nextByte = pixels[i];
            var key = (prefix << 8) | nextByte;
            if (table.TryGetValue(key, out var code))
            {
                prefix = code;
                continue;
            }

            WriteCode(prefix);

            if (next >= 4096)
            {
                // 码表满：发 CLEAR 从头开始（前缀仍留在当前字符上）
                WriteCode(clearCode);
                table.Clear();
                next = endCode + 1;
                codeSize = minCodeSize + 1;
                prefix = nextByte;
                continue;
            }

            table[key] = next;
            if (next == (1 << codeSize))
            {
                // 达到当前码宽上限：下一码起改用更宽的码
                codeSize++;
            }

            next++;
            prefix = nextByte;
        }

        WriteCode(prefix);
        WriteCode(endCode);

        if (bufferBits > 0)
        {
            block[blockLength++] = (byte)(buffer & 0xFF);
            if (blockLength == 255)
            {
                Flush();
            }
        }

        Flush();

        // 数据子块序列以 0 长度块结束（不可省，否则解码器会把后面的字节当数据读）
        output.WriteByte(0);
    }
}