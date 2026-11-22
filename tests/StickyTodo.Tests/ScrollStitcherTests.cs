using StickyTodo.Core.Services;

namespace StickyTodo.Tests;

/// <summary>
/// 滚动长截图的拼接：给一串「同一个区域、内容整体上移」的帧，
/// 应该只把新出现的底部几行接上，重复帧和无关帧不能污染结果。
/// </summary>
public sealed class ScrollStitcherTests
{
    private const int Width = 32;
    private const int Height = 100;
    private const int Stride = Width * 4;
    private const int SourceHeight = 400;

    /// <summary>造一张足够长的「网页」：每行亮度固定，滚动后行内容可预测。</summary>
    private static byte[] MakeSource()
    {
        // 每行一个伪随机亮度（线性取模会有模运算别名，出现假的匹配位置）
        var rowValues = new byte[SourceHeight];
        var random = new Random(20261122);
        random.NextBytes(rowValues);

        var bytes = new byte[Stride * SourceHeight];
        for (var y = 0; y < SourceHeight; y++)
        {
            var value = rowValues[y];
            for (var x = 0; x < Width; x++)
            {
                var i = y * Stride + x * 4;
                bytes[i] = value;      // B
                bytes[i + 1] = value;  // G
                bytes[i + 2] = value;  // R
                bytes[i + 3] = 255;
            }
        }

        return bytes;
    }

    private static byte[] Frame(byte[] source, int scroll)
    {
        var bytes = new byte[Stride * Height];
        Buffer.BlockCopy(source, scroll * Stride, bytes, 0, bytes.Length);
        return bytes;
    }

    [Fact]
    public void AppendsOnlyNewRows()
    {
        var source = MakeSource();
        var stitcher = new ScrollStitcher(Width, Height, Stride, Frame(source, 0));

        Assert.Equal(0, stitcher.TryAppend(Frame(source, 0)));   // 没滚动
        Assert.Equal(30, stitcher.TryAppend(Frame(source, 30)));
        Assert.Equal(130, stitcher.Height);
        Assert.Equal(2, stitcher.FrameCount);

        Assert.Equal(30, stitcher.TryAppend(Frame(source, 60)));
        Assert.Equal(160, stitcher.Height);

        var composed = stitcher.Compose();
        Assert.Equal(Stride * 160, composed.Length);

        // 拼出来的每一行都应该和源图对应行一致
        for (var y = 0; y < 160; y++)
        {
            Assert.Equal(source[y * Stride + 2], composed[y * Stride + 2]);
        }
    }

    [Fact]
    public void IgnoresUnrelatedFrame()
    {
        var source = MakeSource();
        var stitcher = new ScrollStitcher(Width, Height, Stride, Frame(source, 0));

        var noise = new byte[Stride * Height];
        var random = new Random(42);
        random.NextBytes(noise);

        Assert.Equal(0, stitcher.TryAppend(noise));
        Assert.Equal(100, stitcher.Height);
    }

    [Fact]
    public void StopsAtMaxHeight()
    {
        var source = MakeSource();
        var stitcher = new ScrollStitcher(Width, Height, Stride, Frame(source, 0))
        {
            MaxHeight = 130,
        };

        Assert.Equal(30, stitcher.TryAppend(Frame(source, 30)));
        Assert.Equal(0, stitcher.TryAppend(Frame(source, 60))); // 130 + 30 > 130
        Assert.Equal(130, stitcher.Height);
    }

    [Fact]
    public void IgnoresTinyScroll()
    {
        var source = MakeSource();
        var stitcher = new ScrollStitcher(Width, Height, Stride, Frame(source, 0));

        // 1px 抖动：重叠 99 行，和原帧几乎一样，视为没滚动
        Assert.Equal(0, stitcher.TryAppend(Frame(source, 1)));
        Assert.Equal(100, stitcher.Height);
    }
}
