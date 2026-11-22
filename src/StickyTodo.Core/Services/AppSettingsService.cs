using System.Globalization;
using StickyTodo.Core.Abstractions;
using StickyTodo.Core.Calendar;

namespace StickyTodo.Core.Services;

/// <summary>
/// 外观与窗口偏好。存在通用的 setting 键值表里，加开关不需要改表结构。
/// </summary>
public sealed class AppSettingsService
{
    public const string SkinKey = "appearance.skin";
    public const string LanguageKey = "appearance.language";
    public const string OpacityKey = "appearance.opacity";
    public const string WindowOpacityKey = "appearance.windowOpacity";

    public const string DefaultSkin = "sticky-yellow";
    public const double DefaultOpacity = 0.92;

    /// <summary>最低 10%（与设置页 10 档滑块一致）。</summary>
    public const double MinOpacity = 0.10;

    public const double MaxOpacity = 1.0;

    /// <summary>整窗不透明度（连文字一起），默认 100%。</summary>
    public const double DefaultWindowOpacity = 1.0;

    /// <summary>最低 10%（与设置页 10 档滑块一致）。</summary>
    public const double MinWindowOpacity = 0.10;

    private readonly ITodoRepository _repository;

    /// <summary>
    /// 设置的进程内缓存：设置读得比写得勤（桌面时钟每 5 秒就要比对一轮默认城市），
    /// 不能每读一个属性都全表 SELECT 一遍。写操作走 <see cref="SetSetting"/> 同步更新缓存。
    /// 库里这一张表的写入方只有本服务，所以缓存不会与数据库脱节。
    /// </summary>
    private readonly object _settingsLock = new();
    private Dictionary<string, string>? _settingsCache;

    public AppSettingsService(ITodoRepository repository)
    {
        _repository = repository;
    }

    /// <summary>
    /// 某条设置刚被写进库，参数是设置的完整键（<c>board.{id}.icon</c> 这类）。
    /// 只给「改完别处要跟着重画」的场景用（比如桌面时钟列的图标），
    /// 订阅方自己按 key 前缀过滤，别在这里做重活。
    /// </summary>
    public event Action<string>? SettingChanged;

    public static string BoardTopmostKey(string boardId) => $"board.{boardId}.topmost";

    public static string BoardLockedKey(string boardId) => $"board.{boardId}.locked";

    /// <summary>开机自启（HKCU Run 项）。</summary>
    public const string AutoStartKey = "startup.autoStart";

    /// <summary>上次打开着的看板 id 列表（逗号分隔）。</summary>
    public const string OpenBoardsKey = "session.openBoards";

    /// <summary>启动时是否恢复上次会话。</summary>
    public const string RestoreSessionKey = "session.restore";

    /// <summary>开机自启时把看板/时钟沉到桌面底层（不压着别的窗口）。</summary>
    public const string StartupDesktopLevelKey = "startup.desktopLevel";


    /// <summary>管理面板看板列表的展示形式：list（行，默认）/ grid（图标网格）。</summary>
    public const string ManagerViewModeKey = "manager.viewMode";

    /// <summary>Token 面板自动刷新间隔（秒），只允许 5 / 15 / 30。</summary>
    public const string TokenRefreshSecondsKey = "token.refreshSeconds";

    /// <summary>Token 面板上次选的统计范围（天）。</summary>
    public const string TokenRangeDaysKey = "token.rangeDays";

    /// <summary>番茄钟今日完成个数。</summary>
    public const string PomodoroCountTodayKey = "pomodoro.count";

    /// <summary>天气看板的城市列表（逗号分隔，第一个为默认城市）。</summary>
    public const string WeatherCitiesKey = "weather.cities";

    /// <summary>番茄钟计数对应的日期（用来跨天清零）。</summary>
    public const string PomodoroCountDateKey = "pomodoro.countDate";

    // ---------------- 全局快捷键 ----------------

    public const string HotKeyNewTodoKey = "hotkey.newTodo";

    public const string HotKeyToggleBoardsKey = "hotkey.toggleBoards";

    public const string HotKeyLockActiveKey = "hotkey.lockActive";

    public const string HotKeySnipKey = "hotkey.snip";

    public const string HotKeyPinAgainKey = "hotkey.pinAgain";

    public const string HotKeyRecordGifKey = "hotkey.recordGif";

    public const string HotKeyStopRecordKey = "hotkey.stopRecord";

    /// <summary>新建待办（默认 Ctrl+Alt+N）。</summary>
    public string HotKeyNewTodo
    {
        get => ReadHotKey(HotKeyNewTodoKey, HotKeyGesture.Defaults.NewTodo);
        set => SetSetting(HotKeyNewTodoKey, HotKeyGesture.Normalize(value, HotKeyGesture.Defaults.NewTodo));
    }

    /// <summary>显示/隐藏看板（默认 Ctrl+Alt+H）。</summary>
    public string HotKeyToggleBoards
    {
        get => ReadHotKey(HotKeyToggleBoardsKey, HotKeyGesture.Defaults.ToggleBoards);
        set => SetSetting(HotKeyToggleBoardsKey, HotKeyGesture.Normalize(value, HotKeyGesture.Defaults.ToggleBoards));
    }

    /// <summary>锁定当前看板（默认 Ctrl+Alt+L）。</summary>
    public string HotKeyLockActive
    {
        get => ReadHotKey(HotKeyLockActiveKey, HotKeyGesture.Defaults.LockActive);
        set => SetSetting(HotKeyLockActiveKey, HotKeyGesture.Normalize(value, HotKeyGesture.Defaults.LockActive));
    }

    /// <summary>截图（默认 F1）。</summary>
    public string HotKeySnip
    {
        get => ReadHotKey(HotKeySnipKey, HotKeyGesture.Defaults.Snip);
        set => SetSetting(HotKeySnipKey, HotKeyGesture.Normalize(value, HotKeyGesture.Defaults.Snip));
    }

    /// <summary>再贴一张（默认 F3）。</summary>
    public string HotKeyPinAgain
    {
        get => ReadHotKey(HotKeyPinAgainKey, HotKeyGesture.Defaults.PinAgain);
        set => SetSetting(HotKeyPinAgainKey, HotKeyGesture.Normalize(value, HotKeyGesture.Defaults.PinAgain));
    }

    /// <summary>开始/停止录 GIF（默认 F2）。</summary>
    public string HotKeyRecordGif
    {
        get => ReadHotKey(HotKeyRecordGifKey, HotKeyGesture.Defaults.RecordGif);
        set => SetSetting(HotKeyRecordGifKey, HotKeyGesture.Normalize(value, HotKeyGesture.Defaults.RecordGif));
    }

    /// <summary>立即停止录制（默认 F4）。</summary>
    public string HotKeyStopRecord
    {
        get => ReadHotKey(HotKeyStopRecordKey, HotKeyGesture.Defaults.StopRecord);
        set => SetSetting(HotKeyStopRecordKey, HotKeyGesture.Normalize(value, HotKeyGesture.Defaults.StopRecord));
    }

    private string ReadHotKey(string key, string fallback) =>
        HotKeyGesture.Normalize(GetString(key, null), fallback);

    // ---------------- GIF 录屏 ----------------

    /// <summary>GIF 清晰度：low / medium / high。帧率、分辨率、色数一起决定文件大小。</summary>
    public const string GifQualityKey = "gif.quality";

    /// <summary>开始录制前是否走 3 秒倒计时（默认开，方便先切到要录的窗口）。</summary>
    public const string GifCountdownKey = "gif.countdown";

    /// <summary>上次用的录制范围：fullscreen / region（F2 直接沿用；没记过按 region）。</summary>
    public const string GifLastModeKey = "gif.lastMode";

    /// <summary>上次录制的区域（屏幕物理像素，x,y,w,h），region 模式下 F2 沿用。</summary>
    public const string GifLastRegionKey = "gif.lastRegion";

    public const string GifQualityLow = "low";

    public const string GifQualityMedium = "medium";

    public const string GifQualityHigh = "high";

    public const string DefaultGifQuality = GifQualityMedium;

    /// <summary>录整块屏幕（单屏直接录，多屏先选屏）。</summary>
    public const string GifModeFullScreen = "fullscreen";

    /// <summary>录用户框选的一块区域。</summary>
    public const string GifModeRegion = "region";

    /// <summary>
    /// 默认区域录制：录整屏出来的 GIF 太大也没重点，所以 F2 和托盘的默认入口都先让用户框选。
    /// </summary>
    public const string DefaultGifMode = GifModeRegion;

    /// <summary>GIF 清晰度档位（低/中/高）。认不出的值一律回落中档。</summary>
    public string GifQuality
    {
        get => GetString(GifQualityKey, null).Trim().ToLowerInvariant() switch
        {
            GifQualityLow => GifQualityLow,
            GifQualityHigh => GifQualityHigh,
            _ => DefaultGifQuality,
        };
        set => SetSetting(GifQualityKey, ResolveGifQuality(value));
    }

    /// <summary>录制前 3 秒倒计时，默认开。</summary>
    public bool GifCountdown
    {
        get => GetBool(GifCountdownKey, true);
        set => SetSetting(GifCountdownKey, value ? "1" : "0");
    }

    /// <summary>上次的录制范围（fullscreen / region），没记过按 <see cref="DefaultGifMode"/>（region）。</summary>
    public string GifLastMode
    {
        get => ResolveGifMode(GetString(GifLastModeKey, null));
        set => SetSetting(GifLastModeKey, ResolveGifMode(value));
    }

    /// <summary>上次录制的区域，"x,y,w,h"（屏幕物理像素）。没记录或格式不对返回 null。</summary>
    public string? GifLastRegion
    {
        get
        {
            var raw = GetString(GifLastRegionKey, null);
            return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        }
        set => SetSetting(GifLastRegionKey, value?.Trim() ?? string.Empty);
    }

    /// <summary>清晰度取值归一化。</summary>
    public static string ResolveGifQuality(string? quality) => quality?.Trim().ToLowerInvariant() switch
    {
        GifQualityLow => GifQualityLow,
        GifQualityHigh => GifQualityHigh,
        _ => DefaultGifQuality,
    };

    /// <summary>
    /// 录制范围归一化：只认 fullscreen / region。
    /// 键缺省（首次使用、老版本升级上来）一律返回 region —— 默认先框选，不再一上屏就录。
    /// </summary>
    public static string ResolveGifMode(string? mode) =>
        string.Equals(mode?.Trim(), GifModeFullScreen, StringComparison.OrdinalIgnoreCase)
            ? GifModeFullScreen
            : DefaultGifMode;

    /// <summary>
    /// 界面语言（存储键如 zh-CN / en / ja / ko）。无法识别时回落简体中文。
    /// </summary>
    public string Language
    {
        get => Localization.AppLanguages.Resolve(GetString(LanguageKey, null)).Key;
        set => SetSetting(LanguageKey, Localization.AppLanguages.Resolve(value).Key);
    }

    /// <summary>背景色方案。</summary>
    public string Skin
    {
        get => GetString(SkinKey, DefaultSkin);
        set => SetSetting(SkinKey, value);
    }

    /// <summary>背景不透明度（只作用于背景层，文字始终保持清晰）。</summary>
    public double Opacity
    {
        get
        {
            var raw = GetString(OpacityKey, null);
            if (raw is null || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                return DefaultOpacity;
            }

            return ClampOpacity(value);
        }
        set => SetSetting(
            OpacityKey,
            ClampOpacity(value).ToString("0.###", CultureInfo.InvariantCulture));
    }

    /// <summary>整窗不透明度：连文字一起变淡，更像贴在屏幕上的便签。</summary>
    public double WindowOpacity
    {
        get
        {
            var raw = GetString(WindowOpacityKey, null);
            if (raw is null || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                return DefaultWindowOpacity;
            }

            return ClampWindowOpacity(value);
        }
        set => SetSetting(
            WindowOpacityKey,
            ClampWindowOpacity(value).ToString("0.###", CultureInfo.InvariantCulture));
    }

    /// <summary>上次在看板上选中的标签胶囊：返回 "all" / "none" / 标签 id；没记录返回 null。</summary>
    public static string BoardChipKey(string boardId) => $"board.{boardId}.chip";
    public string? GetBoardChip(string boardId)
    {
        var raw = GetString(BoardChipKey(boardId), null);
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    public void SetBoardChip(string boardId, string chipKey) =>
        SetSetting(BoardChipKey(boardId), chipKey);

    // ---------------- 自定义（AI）看板的图标 ----------------

    /// <summary>AI 看板图标存在这个键下：<c>board.{id}.icon</c>（只存设置，不动数据库表结构）。</summary>
    public static string BoardIconKey(string boardId) => $"board.{boardId}.icon";

    /// <summary>缺省图标的 key（没设过、值被清掉、存了认不出的值都用它）。</summary>
    public const string DefaultBoardIcon = "star";

    /// <summary>
    /// AI 看板可换的预设图标 key（18 个）。这里只存 key，不存字符：
    /// 字符与字体由 App 侧的 <c>BoardIcons</c> 统一映射，
    /// 同一个 key 在管理面板、桌面时钟列画出来的是同一个字形。
    /// （旧版本存过 emoji，<c>BoardIcons.Resolve</c> 会把它们折算回 key。）
    /// </summary>
    public static readonly IReadOnlyList<string> BoardIconPresets =
    [
        "star", "grid", "chart", "trend", "bulb", "target", "gear", "palette", "bell",
        "rocket", "doc", "clock", "heart", "flag", "book", "music", "sun", "moon",
    ];

    /// <summary>取某个 AI 看板的图标 key：没设过或存了空值都回落 <see cref="DefaultBoardIcon"/>。</summary>
    public string GetBoardIcon(string boardId)
    {
        var raw = GetString(BoardIconKey(boardId), null);
        return string.IsNullOrWhiteSpace(raw) ? DefaultBoardIcon : raw.Trim();
    }

    /// <summary>设某个 AI 看板的图标（传空串等于恢复缺省）。</summary>
    public void SetBoardIcon(string boardId, string icon) =>
        SetSetting(BoardIconKey(boardId), icon?.Trim() ?? string.Empty);

    /// <summary>看板上次用的是列表还是四象限视图。</summary>
    public static string BoardViewKey(string boardId) => $"board.{boardId}.view";

    public string GetBoardView(string boardId) => GetString(BoardViewKey(boardId), "list");

    public void SetBoardView(string boardId, string view) =>
        SetSetting(BoardViewKey(boardId), view);

    // ---------------- 每个窗口自己的透明度 ----------------
    /// <summary>某个窗口单独的整窗透明度存在这个 key 下。</summary>
    public static string WindowOpacityKeyFor(string windowKey) => $"window.{windowKey}.opacity";

    /// <summary>
    /// 取某个窗口的整窗透明度：单独设过就用它自己的，否则跟随全局设置。
    /// <paramref name="windowKey"/> 用看板 id，工具窗用 <c>tool.weather</c> 这类固定 key。
    /// </summary>
    public double GetWindowOpacity(string windowKey)
    {
        var raw = GetString(WindowOpacityKeyFor(windowKey), null);
        if (string.IsNullOrWhiteSpace(raw)
            || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return WindowOpacity;
        }

        return ClampWindowOpacity(value);
    }

    /// <summary>这个窗口有没有单独设过透明度（false = 跟随全局）。</summary>
    public bool HasWindowOpacity(string windowKey) =>
        !string.IsNullOrWhiteSpace(GetString(WindowOpacityKeyFor(windowKey), null));

    public void SetWindowOpacity(string windowKey, double value) =>
        SetSetting(
            WindowOpacityKeyFor(windowKey),
            ClampWindowOpacity(value).ToString("0.###", CultureInfo.InvariantCulture));

    /// <summary>清除单独设置，回到跟随全局。</summary>
    public void ClearWindowOpacity(string windowKey) =>
        SetSetting(WindowOpacityKeyFor(windowKey), string.Empty);

    // ---------------- 每个看板自己的背景透明度 ----------------
    /// <summary>某个看板单独的背景透明度存在这个 key 下（纸面颜色深浅，不影响整窗）。</summary>
    public static string BoardBgOpacityKey(string boardId) => $"board.{boardId}.bgOpacity";

    /// <summary>
    /// 取某个看板的背景透明度：单独设过就用它自己的，否则用调用方给的回退值
    /// （一般是全局滑块的值）。取值范围同全局（0.10 - 1.00）。
    /// </summary>
    public double GetBoardBgOpacity(string boardId, double fallback)
    {
        var raw = GetString(BoardBgOpacityKey(boardId), null);
        if (string.IsNullOrWhiteSpace(raw)
            || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return fallback;
        }

        return ClampOpacity(value);
    }

    /// <summary>这个看板有没有单独设过背景透明度（false = 跟随全局）。</summary>
    public bool HasBoardBgOpacity(string boardId) =>
        !string.IsNullOrWhiteSpace(GetString(BoardBgOpacityKey(boardId), null));

    public void SetBoardBgOpacity(string boardId, double value) =>
        SetSetting(
            BoardBgOpacityKey(boardId),
            ClampOpacity(value).ToString("0.###", CultureInfo.InvariantCulture));

    /// <summary>清除单独设置，回到跟随全局。</summary>
    public void ClearBoardBgOpacity(string boardId) =>
        SetSetting(BoardBgOpacityKey(boardId), string.Empty);

    /// <summary>便签默认置顶，符合“贴纸感”。</summary>
    public bool GetBoardTopmost(string boardId) => GetBool(BoardTopmostKey(boardId), true);

    /// <summary>
    /// 这个看板的置顶状态有没有被用户显式设过。
    /// 工具窗原先没有置顶概念，靠它区分"没设过（保持原样）"和"用户点过 📌"。
    /// </summary>
    public bool HasBoardTopmost(string boardId) =>
        !string.IsNullOrWhiteSpace(GetString(BoardTopmostKey(boardId), null));

    public void SetBoardTopmost(string boardId, bool value) =>
        SetSetting(BoardTopmostKey(boardId), value ? "1" : "0");

    public bool GetBoardLocked(string boardId) => GetBool(BoardLockedKey(boardId), false);

    public void SetBoardLocked(string boardId, bool value) =>
        SetSetting(BoardLockedKey(boardId), value ? "1" : "0");

    /// <summary>是否开机自启（这里只存"用户期望值"，注册表由 App 层同步）。</summary>
    public bool AutoStart
    {
        get => GetBool(AutoStartKey, false);
        set => SetSetting(AutoStartKey, value ? "1" : "0");
    }

    /// <summary>启动时是否恢复上次打开的看板，默认开。</summary>
    public bool RestoreSession
    {
        get => GetBool(RestoreSessionKey, true);
        set => SetSetting(RestoreSessionKey, value ? "1" : "0");
    }

    /// <summary>
    /// 开机自启时把恢复出来的看板/时钟沉到桌面底层（默认开）：
    /// 开机后它们不压着别的窗口，也不抢焦点；手动启动时保持原来的置顶设置。
    /// </summary>
    public bool StartupDesktopLevel
    {
        get => GetBool(StartupDesktopLevelKey, true);
        set => SetSetting(StartupDesktopLevelKey, value ? "1" : "0");
    }

    /// <summary>管理面板用图标网格显示看板（默认 false = 行列表）。</summary>
    public bool ManagerGridMode
    {
        get => string.Equals(GetString(ManagerViewModeKey, null), "grid", StringComparison.OrdinalIgnoreCase);
        set => SetSetting(ManagerViewModeKey, value ? "grid" : "list");
    }

    /// <summary>Token 面板自动刷新间隔（秒）。只允许 5 / 15 / 30，其它值归一到 15。</summary>
    public int TokenRefreshSeconds
    {
        get
        {
            var raw = GetString(TokenRefreshSecondsKey, null);
            if (!int.TryParse(raw, out var seconds))
            {
                return 15;
            }

            return seconds is 5 or 15 or 30 ? seconds : 15;
        }
        set => SetSetting(TokenRefreshSecondsKey, (value is 5 or 15 or 30 ? value : 15).ToString());
    }

    /// <summary>Token 面板上次选的统计范围（天）：0=今天，3/7/30。</summary>
    public int TokenRangeDays
    {
        get
        {
            var raw = GetString(TokenRangeDaysKey, null);
            if (!int.TryParse(raw, out var days))
            {
                return 0;
            }

            return days is 0 or 3 or 7 or 30 ? days : 0;
        }
        set => SetSetting(TokenRangeDaysKey, (value is 0 or 3 or 7 or 30 ? value : 0).ToString());
    }

    /// <summary>Token 面板上次选的客户端（agent id），空 = 全部。</summary>
    public const string TokenAgentKey = "token.agent";

    public string TokenAgent
    {
        get => (GetString(TokenAgentKey, null) ?? string.Empty).Trim();
        set => SetSetting(TokenAgentKey, value.Trim());
    }

    /// <summary>番茄钟今天完成几个（跨天自动归零）。</summary>
    public int PomodoroCountToday
    {
        get
        {
            var raw = GetString(PomodoroCountTodayKey, null);
            return int.TryParse(raw, out var count) && count > 0 ? count : 0;
        }
        set => SetSetting(PomodoroCountTodayKey, Math.Max(0, value).ToString());
    }

    /// <summary>番茄钟计数对应的日期。</summary>
    public DateOnly? PomodoroCountDate
    {
        get
        {
            var raw = GetString(PomodoroCountDateKey, null);
            return DateOnly.TryParse(raw, out var date) ? date : null;
        }
        set => SetSetting(PomodoroCountDateKey, value?.ToString("yyyy-MM-dd") ?? string.Empty);
    }

    /// <summary>上次开着哪些看板。用逗号拼接，看板数量很少，不需要建表。</summary>
    public IReadOnlyList<string> OpenBoards
    {
        get
        {
            var raw = GetString(OpenBoardsKey, null);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return [];
            }

            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        set => SetSetting(OpenBoardsKey, string.Join(",", value));
    }

    /// <summary>天气看板的城市列表（中文城市名）。默认【双峰、岳麓、芙蓉、苏州、炎陵、杭州】。</summary>
    public IReadOnlyList<string> WeatherCities
    {
        get
        {
            var raw = GetString(WeatherCitiesKey, null);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return DefaultWeatherCities;
            }

            var cities = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return cities.Length > 0 ? cities : DefaultWeatherCities;
        }
        set => SetSetting(WeatherCitiesKey, string.Join(",", value));
    }

    public const string WeatherDefaultCityKey = "weather.defaultCity";

    // ---------------- 护眼（防蓝光滤镜） ----------------

    /// <summary>防蓝光滤镜开关。</summary>
    public const string EyeFilterEnabledKey = "eye.filter.enabled";

    /// <summary>滤镜颜色（#RRGGBB）。预设四档和自定义共用这一个键。</summary>
    public const string EyeFilterColorKey = "eye.filter.color";

    /// <summary>滤镜强度（10-50，步进 5）。</summary>
    public const string EyeFilterStrengthKey = "eye.filter.strength";

    public const string DefaultEyeFilterColor = "#FF9F45";

    public const int DefaultEyeFilterStrength = 25;

    /// <summary>
    /// 豆沙绿护眼（显卡 gamma 校色）：把屏幕上的纯白映射成 #C7EDCC。
    /// 记事本 / Word 这类白底程序的背景跟着变绿，系统级的，不是本应用的窗口。
    /// </summary>
    public const string EyeGammaEnabledKey = "eye.gamma.enabled";

    /// <summary>
    /// 色温护眼：按开尔文色温压 R/G/B 三个通道，
    /// 只改颜色不动对比度，所以没有「蒙一层灰」的雾感。
    /// </summary>
    public const string EyeTempEnabledKey = "eye.temp.enabled";

    public const string EyeTempKelvinKey = "eye.temp.kelvin";

    /// <summary>
    /// 色温改用 DWM 合成层的乘法色矩阵（默认 false：走显卡 gamma，截图/录屏不带色偏）。
    /// 有些环境（虚拟显示器、远程桌面、HDR）会「收下 gamma 表但不生效」，那种情况才需要这个。
    /// </summary>
    public const string EyeTempCompositorKey = "eye.temp.compositor";

    /// <summary>默认色温：3400K（日落档）。</summary>
    public const int DefaultEyeTempKelvin = 3400;

    public const int MinEyeTempKelvin = 1900;
    public const int MaxEyeTempKelvin = 6500;

    public bool EyeTempEnabled
    {
        get => GetBool(EyeTempEnabledKey, false);
        set => SetSetting(EyeTempEnabledKey, value ? "1" : "0");
    }

    public int EyeTempKelvin
    {
        get
        {
            var raw = GetString(EyeTempKelvinKey, null);
            return int.TryParse(raw, out var value)
                ? Math.Clamp(value, MinEyeTempKelvin, MaxEyeTempKelvin)
                : DefaultEyeTempKelvin;
        }
        set => SetSetting(EyeTempKelvinKey, Math.Clamp(value, MinEyeTempKelvin, MaxEyeTempKelvin).ToString());
    }

    public bool EyeTempCompositor
    {
        get => GetBool(EyeTempCompositorKey, false);
        set => SetSetting(EyeTempCompositorKey, value ? "1" : "0");
    }

    public bool EyeGammaEnabled
    {
        get => GetBool(EyeGammaEnabledKey, false);
        set => SetSetting(EyeGammaEnabledKey, value ? "1" : "0");
    }

    public bool EyeFilterEnabled
    {
        get => GetBool(EyeFilterEnabledKey, false);
        set => SetSetting(EyeFilterEnabledKey, value ? "1" : "0");
    }

    public string EyeFilterColor
    {
        get
        {
            var raw = GetString(EyeFilterColorKey, null);
            return string.IsNullOrWhiteSpace(raw) ? DefaultEyeFilterColor : raw.Trim();
        }
        set => SetSetting(EyeFilterColorKey, value.Trim());
    }

    public int EyeFilterStrength
    {
        get
        {
            var raw = GetString(EyeFilterStrengthKey, null);
            return int.TryParse(raw, out var value)
                ? (int)Math.Clamp(Math.Round(value / 5d) * 5, 10, 50)
                : DefaultEyeFilterStrength;
        }
        set => SetSetting(EyeFilterStrengthKey, ((int)Math.Clamp(Math.Round(value / 5d) * 5, 10, 50)).ToString());
    }

    // ---------------- MCP 接入（AI 客户端通过 MCP 控制本应用） ----------------

    /// <summary>MCP 服务开关。默认关闭，用户在设置页显式打开。</summary>
    public const string McpEnabledKey = "mcp.enabled";

    public const string McpPortKey = "mcp.port";

    public const int DefaultMcpPort = 52700;

    public const int MinMcpPort = 1024;

    public const int MaxMcpPort = 65535;

    public bool McpEnabled
    {
        get => GetBool(McpEnabledKey, false);
        set => SetSetting(McpEnabledKey, value ? "1" : "0");
    }

    /// <summary>MCP 本地端口。只绑 127.0.0.1；被占用时服务端会顺延端口并回报实际值。</summary>
    public int McpPort
    {
        get
        {
            var raw = GetString(McpPortKey, null);
            return int.TryParse(raw, out var value)
                ? Math.Clamp(value, MinMcpPort, MaxMcpPort)
                : DefaultMcpPort;
        }
        set => SetSetting(McpPortKey, Math.Clamp(value, MinMcpPort, MaxMcpPort).ToString());
    }

    /// <summary>
    /// 默认城市：桌面时钟优先显示它，天气看板打开时也默认选中它。
    /// null = 用城市列表的第一个；设过的城市被删掉后自动作废（返回 null）。
    /// </summary>
    public string? WeatherDefaultCity
    {
        get
        {
            var raw = GetString(WeatherDefaultCityKey, null);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var clean = raw.Trim();
            return WeatherCities.Contains(clean, StringComparer.Ordinal) ? clean : null;
        }
        set => SetSetting(WeatherDefaultCityKey, value?.Trim() ?? string.Empty);
    }

    /// <summary>实际生效的默认城市：没设置（或已失效）就是列表第一个。</summary>
    public string? EffectiveWeatherDefaultCity =>
        WeatherDefaultCity ?? WeatherCities.FirstOrDefault();

    /// <summary>
    /// 默认城市列表（与参考 UI 一致）。
    /// 这些名字都收录在天气模块的内置坐标表里，所以即便 Open-Meteo 的中文地理编码
    /// 查不到（「岳麓」「炎陵」）或会命中同名异地（「双峰」在浙江），也能定位到正确城市。
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultWeatherCities =
    [
        "双峰", "岳麓", "芙蓉", "苏州", "炎陵", "杭州",
    ];

    /// <summary>
    /// 导入的节假日/调休（AI 通过 MCP 的 import_holidays 写入，键 <see cref="HolidayImportStore.SettingKey"/>）。
    /// 覆盖 <see cref="ChineseHolidays"/> 内置数据里同日期区间的条目；写入时立刻装进
    /// <see cref="ChineseHolidays"/>，日历下次重画就用上新数据。
    /// </summary>
    public IReadOnlyList<ImportedHoliday> HolidayImports
    {
        get => HolidayImportStore.Parse(GetString(HolidayImportStore.SettingKey, null));
        set
        {
            SetSetting(HolidayImportStore.SettingKey, HolidayImportStore.Serialize(value));
            ChineseHolidays.SetImported(value);
        }
    }

    /// <summary>
    /// 把库里已经导入的节假日装进 <see cref="ChineseHolidays"/>（进程启动时调一次）。
    /// 不做在构造函数里：构造时数据库可能还没初始化，读表会抛。
    /// </summary>
    public void LoadHolidayImports() => ChineseHolidays.SetImported(HolidayImports);

    public static double ClampOpacity(double value)
    {
        if (double.IsNaN(value))
        {
            return DefaultOpacity;
        }

        return Math.Min(MaxOpacity, Math.Max(MinOpacity, value));
    }

    public static double ClampWindowOpacity(double value)
    {
        if (double.IsNaN(value))
        {
            return DefaultWindowOpacity;
        }

        return Math.Min(MaxOpacity, Math.Max(MinWindowOpacity, value));
    }

    private string GetString(string key, string? fallback)
    {
        lock (_settingsLock)
        {
            var cache = _settingsCache ??= new Dictionary<string, string>(_repository.GetSettings(), StringComparer.Ordinal);
            return cache.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : fallback ?? string.Empty;
        }
    }

    /// <summary>写库并同步缓存。设成空串表示「清掉该项」，缓存里也留着这个空值，语义一致。</summary>
    private void SetSetting(string key, string value)
    {
        _repository.SetSetting(key, value);
        lock (_settingsLock)
        {
            if (_settingsCache is not null)
            {
                _settingsCache[key] = value;
            }
        }

        // 缓存已经更新完，订阅方这时候读到的就是新值；放在锁外，避免订阅方读设置时自我死锁
        SettingChanged?.Invoke(key);
    }

    private bool GetBool(string key, bool fallback)
    {
        var value = GetString(key, null);
        return string.IsNullOrEmpty(value) ? fallback : value == "1";
    }
}