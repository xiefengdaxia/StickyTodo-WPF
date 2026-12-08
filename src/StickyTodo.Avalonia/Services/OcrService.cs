using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Sdcb.SimdPaddleOCR;
using Sdcb.SimdPaddleOCR.Models.ChineseV6Tiny;

namespace StickyTodo.Notes.Services;

/// <summary>
/// 截图「提取文字」：PP-OCRv6 Tiny 纯 C# 推理（中英文）。
/// Avalonia 版直接拿抓屏的 PNG 字节，用 GDI+ 解成 BGR24 再喂推理，不引入图片解码包。
/// </summary>
public static class OcrService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static PaddleOcrAll? _ocr;

    public static async Task<string> RecognizeAsync(byte[] png)
    {
        var (bgr, width, height) = ToBgr24(png);
        if (width < 1 || height < 1)
        {
            return string.Empty;
        }

        await Gate.WaitAsync();
        try
        {
            _ocr ??= await PaddleOcrAll.LoadAsync(ChineseV6TinyModels.Default);
            var result = await Task.Run(() => _ocr.Run(bgr, width, height, width * 3));
            return result.Text?.Trim() ?? string.Empty;
        }
        finally
        {
            Gate.Release();
        }
    }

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