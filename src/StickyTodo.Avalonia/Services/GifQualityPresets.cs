namespace StickyTodo.Notes.Services;

/// <summary>一档清晰度：帧率 / 单帧最长边上限 / 色数。</summary>
public readonly record struct GifQualityPreset(int Fps, int MaxDimension, int Colors)
{
    public int IntervalMs => Math.Max(16, 1000 / Math.Max(1, Fps));
}

/// <summary>清晰度档位（与设置里 gif.quality 的取值一一对应）。</summary>
public static class GifQualityPresets
{
    public const string Low = "low";
    public const string Medium = "medium";
    public const string High = "high";

    public static string Normalize(string? quality) => quality?.Trim().ToLowerInvariant() switch
    {
        Low => Low,
        High => High,
        _ => Medium,
    };

    public const int OriginalSize = 0;

    /// <summary>档位只在需要压体积时缩小，绝不放大。</summary>
    public static GifQualityPreset Resolve(string? quality) => Normalize(quality) switch
    {
        Low => new GifQualityPreset(8, 960, 64),
        High => new GifQualityPreset(20, OriginalSize, 256),
        _ => new GifQualityPreset(12, 1280, 128),
    };
}