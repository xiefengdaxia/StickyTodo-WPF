namespace StickyTodo.Core.Services;

/// <summary>
/// 滚动长截图的拼接器：把一帧帧「同一个屏幕区域」的画面拼成一张长图。
///
/// <para>思路：每帧宽高相同，滚动时新一帧的内容相对上一帧整体上移了 d 行。
/// 用每行的灰度签名（按列抽样求平均）在上一帧里找最佳重叠位置，
/// 找到就把新帧底部 d 行接在结果尾部。找不到（滚动太快/页面变了）就跳过这一帧。</para>
///
/// <para>像素格式约定：BGRA32（每像素 4 字节），行跨度 = 宽度 × 4。</para>
/// </summary>
public sealed class ScrollStitcher
{
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;

    private readonly List<byte[]> _bands = new();
    private readonly List<int> _bandHeights = new();

    private double[] _previousSignature;
    private byte[] _previousFrame;

    /// <summary>至少要有这么多行重叠才认为是「同一页滚动」，否则宁可跳过。</summary>
    private const int MinOverlapRows = 24;

    /// <summary>无重叠时可接受的每行平均灰度差（0-255）。</summary>
    private const double MatchTolerance = 4.0;

    /// <summary>与上一帧几乎一样：没滚动。</summary>
    private const double SameFrameTolerance = 1.2;

    public ScrollStitcher(int width, int height, int stride, byte[] firstFrame)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "帧尺寸必须为正");
        }

        if (stride < width * 4)
        {
            throw new ArgumentException("stride 小于 width * 4", nameof(stride));
        }

        if (firstFrame.Length < stride * height)
        {
            throw new ArgumentException("首帧数据长度不足", nameof(firstFrame));
        }

        _width = width;
        _height = height;
        _stride = stride;

        _previousFrame = CopyFrame(firstFrame);
        _previousSignature = Signature(_previousFrame);

        _bands.Add(_previousFrame);
        _bandHeights.Add(height);

        Height = height;
        FrameCount = 1;
    }

    /// <summary>当前拼接结果的高度（像素）。</summary>
    public int Height { get; private set; }

    /// <summary>成功并入的帧数（含首帧）。</summary>
    public int FrameCount { get; private set; }

    /// <summary>总高度上限，超过就拒绝再并（防止页面无限长把内存撑爆）。</summary>
    public int MaxHeight { get; init; } = 30000;

    /// <summary>
    /// 并入一帧。返回新增的行数（0 = 没滚动 / 找不到重叠 / 已到高度上限）。
    /// </summary>
    public int TryAppend(byte[] frame)
    {
        if (frame.Length < _stride * _height || Height >= MaxHeight)
        {
            return 0;
        }

        var signature = Signature(frame);

        var sameDiff = MeanDiff(signature, _previousSignature, 0, signature.Length);
        if (sameDiff < SameFrameTolerance)
        {
            return 0; // 画面没变，用户还没滚动
        }

        var offset = FindScrollOffset(signature);
        if (offset <= 0)
        {
            return 0; // 滚动太快（重叠太少）或页面内容变了
        }

        if (Height + offset > MaxHeight)
        {
            return 0;
        }

        // 新帧底部 offset 行是上一帧没覆盖过的新内容
        var band = new byte[offset * _stride];
        Buffer.BlockCopy(frame, (_height - offset) * _stride, band, 0, band.Length);

        _bands.Add(band);
        _bandHeights.Add(offset);
        Height += offset;
        FrameCount++;

        _previousFrame = CopyFrame(frame);
        _previousSignature = signature;
        return offset;
    }

    /// <summary>拼好的完整像素数据（BGRA32，逐行拼接的各段）。</summary>
    public byte[] Compose()
    {
        var result = new byte[Height * _stride];
        var position = 0;
        for (var i = 0; i < _bands.Count; i++)
        {
            var band = _bands[i];
            Buffer.BlockCopy(band, 0, result, position, band.Length);
            position += band.Length;
        }

        return result;
    }

    private int FindScrollOffset(double[] current)
    {
        var maxOffset = _height - MinOverlapRows;
        var bestOffset = 0;
        var bestScore = double.MaxValue;

        // 至少 2 行：1px 的抖动多半是采集噪声，不值得单独接一段
        for (var offset = 2; offset <= maxOffset; offset++)
        {
            var overlap = _height - offset;
            var score = MeanDiff(_previousSignature, current, offset, overlap);
            if (score < bestScore)
            {
                bestScore = score;
                bestOffset = offset;
            }
        }

        return bestScore <= MatchTolerance ? bestOffset : 0;
    }

    private static double MeanDiff(double[] previous, double[] current, int offset, int count)
    {
        if (count <= 0)
        {
            return double.MaxValue;
        }

        var sum = 0.0;
        for (var i = 0; i < count; i++)
        {
            sum += Math.Abs(previous[i + offset] - current[i]);
        }

        return sum / count;
    }

    /// <summary>每行的灰度签名：按列抽样取平均（宽图也不会慢）。</summary>
    private double[] Signature(byte[] frame)
    {
        var rows = new double[_height];
        var step = Math.Max(1, _width / 48);
        var columns = 0;
        for (var x = 0; x < _width; x += step)
        {
            columns++;
        }

        for (var y = 0; y < _height; y++)
        {
            var rowStart = y * _stride;
            var sum = 0;
            for (var x = 0; x < _width; x += step)
            {
                var index = rowStart + x * 4;
                // BGRA：0.114B + 0.587G + 0.299R（整数近似，够排序用）
                sum += (frame[index] * 29 + frame[index + 1] * 150 + frame[index + 2] * 77) >> 8;
            }

            rows[y] = (double)sum / Math.Max(1, columns);
        }

        return rows;
    }

    private byte[] CopyFrame(byte[] frame)
    {
        var copy = new byte[_stride * _height];
        Buffer.BlockCopy(frame, 0, copy, 0, copy.Length);
        return copy;
    }
}
