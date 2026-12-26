using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Sdcb.SimdPaddleOCR;
using Sdcb.SimdPaddleOCR.Models.ChineseV6Tiny;
using StickyTodo.Core.Ocr;

namespace StickyTodo.Notes.Services;

/// <summary>
/// 截图「提取文字」：PP-OCRv6 Tiny 纯 C# 推理（中英文）。
/// Avalonia 版直接拿抓屏的 PNG 字节，用 GDI+ 解成 BGR24 再喂推理，不引入图片解码包。
/// <see cref="RecognizeLayoutAsync"/> 额外返回每行/每字的框（像素坐标），遮罩据此按原位置画可拖选的文字。
/// </summary>
public static class OcrService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static PaddleOcrAll? _ocr;

    /// <summary>识别一张图（PNG），返回按阅读顺序拼好的纯文本。</summary>
    public static async Task<string> RecognizeAsync(byte[] png)
    {
        var document = await RecognizeLayoutAsync(png);
        return document.Text.Trim();
    }

    /// <summary>识别一张图（PNG），返回带位置（行/字四边形框，像素坐标）的结果。</summary>
    public static async Task<OcrDocument> RecognizeLayoutAsync(byte[] png)
    {
        var (bgr, width, height) = ToBgr24(png);
        if (width < 1 || height < 1)
        {
            return OcrDocument.Empty;
        }

        await Gate.WaitAsync();
        try
        {
            _ocr ??= await PaddleOcrAll.LoadAsync(ChineseV6TinyModels.Default);

            // returnCtcAlignment: 记录每个字的 CTC 列区间，字符框才能投影回原图
            var result = await Task.Run(
                () => _ocr.Run(bgr, width, height, returnCtcAlignment: true, sourceStride: width * 3));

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
                // 没带对齐信息时按行宽均分，至少还能按行/按字拖选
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

    private static (byte[] Bgr, int Width, int Height) ToBgr24(byte[] png)
    {
        using var stream = new MemoryStream(png);
        using var bitmap = new Bitmap(stream);
        var width = bitmap.Width;
        var height = bitmap.Height;

        var data = bitmap.LockBits(
            new Rectangle(0, 0, width, height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format24bppRgb);
        try
        {
            var bgr = new byte[width * height * 3];
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, bgr, y * width * 3, width * 3);
            }

            return (bgr, width, height);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
