using System.Drawing;
using Avalonia.Threading;
using StickyTodo.Core.Services;
using StickyTodo.Notes.Views;

namespace StickyTodo.Notes.Services;

/// <summary>
/// GIF 录屏流程（Avalonia 版）：F4 选屏/框选 → 开录 → 浮窗计时 + 红框 → 停止后编码 → 写临时文件
/// 并把预览图放进剪贴板（Avalonia 11 的剪贴板不接受位图，所以以 GIF 文件 + 路径为准）。
/// </summary>
public sealed class GifRecordingService : IDisposable
{
    private readonly AppSettingsService _settings;
    private GifRecorder? _recorder;
    private GifRecorderOverlayWindow? _overlay;
    private Task? _flow;

    public GifRecordingService(AppSettingsService settings)
    {
        _settings = settings;
    }

    /// <summary>最近一次录制区域（再次录制时作为默认）。</summary>
    public Rectangle LastRegion { get; private set; }

    public bool IsRecording => _recorder is { IsRecording: true };

    public bool IsBusy => _flow is { IsCompleted: false } || _recorder is not null;

    /// <summary>F4：没在录就开录，正在录就停。</summary>
    public void ToggleRecording()
    {
        if (IsRecording)
        {
            _ = RequestStopAsync();
            return;
        }

        if (IsBusy)
        {
            return;
        }

        _flow = RunAsync();
    }

    /// <summary>F6 / 浮窗停止：停止录制并编码。</summary>
    public Task RequestStopAsync()
    {
        var overlay = _overlay;
        if (overlay is not null)
        {
            Dispatcher.UIThread.Post(overlay.Close);
        }

        return _flow ?? Task.CompletedTask;
    }

    /// <summary>框选遮罩直接给一块区域（截图遮罩里「录 GIF」之类）。</summary>
    public async Task StartRegionAsync(Rectangle regionPx)
    {
        if (IsBusy)
        {
            return;
        }

        LastRegion = regionPx;
        await RecordAsync(regionPx, null, _settings.GifQuality);
    }

    private async Task RunAsync()
    {
        try
        {
            // 1) 设置卡：区域/整屏、倒计时、清晰度
            var setup = await new GifSetupWindow(_settings).ShowAsync();
            if (setup is null)
            {
                return;
            }

            // 2) 抓屏给框选层（整屏模式下单击选屏，拖动仍可框区域）
            var png = await Task.Run(ScreenCaptureService.CaptureVirtualScreenPng);
            if (png is null)
            {
                Log.Warn("[gif] 抓屏失败");
                return;
            }

            var fullScreenMode = string.Equals(setup.Mode, AppSettingsService.GifModeFullScreen, StringComparison.OrdinalIgnoreCase);
            var picker = new GifRegionPickerWindow(png, fullScreenMode);
            var picked = await picker.ShowAsync();
            if (picked is null)
            {
                return;   // 取消
            }

            // 3) 倒计时（默认 3 秒，方便切窗口）
            if (setup.Countdown)
            {
                await new GifCountdownWindow(picked.Region, 3).WaitAsync();
            }

            await RecordAsync(picked.Region, picked.FullScreen ? "整屏录制" : null, setup.Quality);
        }
        catch (Exception ex)
        {
            Log.Error("[gif] 录屏流程失败：" + ex);
        }
    }

    private async Task RecordAsync(Rectangle region, string? regionKind, string quality)
    {
        LastRegion = region;

        var recorder = new GifRecorder();
        if (!recorder.Start(region, quality))
        {
            Log.Warn("[gif] 录制没能开始");
            return;
        }

        _recorder = recorder;

        var overlay = new GifRecorderOverlayWindow(
            recorder,
            region,
            (regionKind is null ? "区域录制" : regionKind + " · ")
            + region.Width + " × " + region.Height + " · " + quality);
        _overlay = overlay;

        // 立刻重绘一次，让红框先上屏，别被录进去（浮窗本身在选区外）
        await Task.Delay(400);

        var keep = await overlay.WaitAsync();

        byte[]? gif = null;
        if (keep)
        {
            Log.Info("[gif] 停止录制，开始编码…");
            gif = await recorder.StopAsync();
        }
        else
        {
            recorder.Dispose();
        }

        _overlay = null;
        _recorder = null;

        if (gif is null || gif.Length == 0)
        {
            Log.Info("[gif] 没有录到帧");
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".gif");
        await File.WriteAllBytesAsync(path, gif);
        Log.Info("[gif] 已保存：" + path + "（" + gif.Length / 1024 + " KB）");

        GifClipboard.Publish(gif, path);

        var toast = new ToastWindow("GIF 录屏", "已保存：" + path + "\n" + (gif.Length / 1024) + " KB，已复制到剪贴板");
        toast.Show();
    }

    public void Dispose()
    {
        _recorder?.Dispose();
        _recorder = null;
    }
}