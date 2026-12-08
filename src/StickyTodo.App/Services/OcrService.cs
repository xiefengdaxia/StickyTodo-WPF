using System.Windows;
using System.Windows.Media.Imaging;
using Sdcb.SimdPaddleOCR;
using Sdcb.SimdPaddleOCR.Models.ChineseV6Tiny;

namespace StickyTodo.App.Services;

/// <summary>
/// 截图「提取文字」：PP-OCRv6 Tiny 纯 C# 推理（中英文，自带行方向分类）。
///
/// 模型第一次用时才加载（约 180ms、6MB），之后常驻进程，单张 1080p 约 1~1.5 秒。
/// 调用方把裁剪好的选区图传进来即可，这里负责转成 BGR24 交错像素并跑 DET+REC。
/// </summary>
public static class OcrService
{
    /// <summary>同一时间只跑一个（推理器不是线程安全的，遮罩也只有一个）。</summary>
    private static readonly System.Threading.SemaphoreSlim Gate = new(1, 1);

    private static PaddleOcrAll? _ocr;

    /// <summary>识别一张图里的文字，返回按阅读顺序拼好的文本（行间用 \n）。</summary>
    public static async Task<string> RecognizeAsync(BitmapSource image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);

        var (bgr, width, height) = ToBgr24(image);

        await Gate.WaitAsync(cancellationToken);
        try
        {
            _ocr ??= await PaddleOcrAll.LoadAsync(ChineseV6TinyModels.Default);

            var result = await Task.Run(
                () => _ocr.Run(bgr, width, height, width * 3),
                cancellationToken);

            return result.Text?.Trim() ?? string.Empty;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// 位图 → BGR24 交错字节。取原生格式的 CopyPixels（Bgra32 内存排布是 B,G,R,A），
    /// 丢掉 alpha 就是 OCR 默认的 BGR 排布；不引入图片解码包，也不再编码一次。
    /// </summary>
    private static (byte[] Bgr, int Width, int Height) ToBgr24(BitmapSource source)
    {
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        if (width < 1 || height < 1)
        {
            return (Array.Empty<byte>(), 0, 0);
        }

        var bgra = new byte[width * height * 4];
        source.CopyPixels(new Int32Rect(0, 0, width, height), bgra, width * 4, 0);

        var bgr = new byte[width * height * 3];
        for (int i = 0, j = 0; j < bgr.Length; i += 4, j += 3)
        {
            bgr[j] = bgra[i];
            bgr[j + 1] = bgra[i + 1];
            bgr[j + 2] = bgra[i + 2];
        }

        return (bgr, width, height);
    }
}