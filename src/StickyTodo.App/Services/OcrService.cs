using System.Windows;
using System.Windows.Media.Imaging;
using Sdcb.SimdPaddleOCR;
using Sdcb.SimdPaddleOCR.Models.ChineseV6Tiny;
using StickyTodo.Core.Ocr;

namespace StickyTodo.App.Services;

/// <summary>
/// 截图「提取文字」：PP-OCRv6 Tiny 纯 C# 推理（中英文，自带行方向分类）。
///
/// 模型第一次用时才加载（约 180ms、6MB），之后常驻进程，单张 1080p 约 1~1.5 秒。
/// 调用方把裁剪好的选区图传进来即可，这里负责转成 BGR24 交错像素并跑 DET+REC。
///
/// <see cref="RecognizeLayoutAsync"/> 会带上 CTC 对齐信息，返回每一行、每个字的框
/// （像素坐标，相对传入图片左上角），截图遮罩用它按原位置画出可拖选的文字。
/// </summary>
public static class OcrService
{
    /// <summary>同一时间只跑一个（推理器不是线程安全的，遮罩也只有一个）。</summary>
    private static readonly System.Threading.SemaphoreSlim Gate = new(1, 1);

    private static PaddleOcrAll? _ocr;

    /// <summary>识别一张图里的文字，返回按阅读顺序拼好的文本（行间用 \n）。</summary>
    public static async Task<string> RecognizeAsync(BitmapSource image, CancellationToken cancellationToken = default)
    {
        var document = await RecognizeLayoutAsync(image, cancellationToken);
        return document.Text.Trim();
    }

    /// <summary>识别一张图，返回带位置（每行、每字四边形框，像素坐标）的结果。</summary>
    public static async Task<OcrDocument> RecognizeLayoutAsync(BitmapSource image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);

        var (bgr, width, height) = ToBgr24(image);
        if (width < 1 || height < 1)
        {
            return OcrDocument.Empty;
        }

        await Gate.WaitAsync(cancellationToken);
        try
        {
            _ocr ??= await PaddleOcrAll.LoadAsync(ChineseV6TinyModels.Default);

            // returnCtcAlignment: 记录每个字对应的 CTC 列区间，EstimateCharacterBoxes 才能投影回原图
            var result = await Task.Run(
                () => _ocr.Run(bgr, width, height, returnCtcAlignment: true, sourceStride: width * 3),
                cancellationToken);

            return MapResult(result);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static OcrDocument MapResult(PaddleOcrResult result)
    {
        var lines = new List<OcrLine>();
        foreach (var line in result.Lines)
        {
            var text = line.Text ?? string.Empty;
            if (text.Length == 0)
            {
                continue;
            }

            var box = ToBox(line.Box);
            IReadOnlyList<OcrChar> chars;
            try
            {
                var estimated = line.EstimateCharacterBoxes();
                if (estimated.Length > 0)
                {
                    chars = estimated.Select(c => new OcrChar(c.Text ?? string.Empty, ToBox(c))).ToList();
                }
                else
                {
                    chars = OcrCharLayout.Distribute(text, box);
                }
            }
            catch (Exception)
            {
                // 没带对齐信息（旧结果/异常输入）就按行宽均分，至少还能按行/按字拖选
                chars = OcrCharLayout.Distribute(text, box);
            }

            lines.Add(new OcrLine(text, box, chars));
        }

        return OcrDocument.Create(lines);
    }

    private static OcrBox ToBox(PaddleOcrDetectionBox b) =>
        new(b.X1, b.Y1, b.X2, b.Y2, b.X3, b.Y3, b.X4, b.Y4);

    private static OcrBox ToBox(PaddleOcrCharacterBox b) =>
        new(b.X1, b.Y1, b.X2, b.Y2, b.X3, b.Y3, b.X4, b.Y4);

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
