using System.Collections.ObjectModel;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using StickyTodo.Core.Entitlements;
using StickyTodo.Core.Localization;
using StickyTodo.Core.Services;
using StickyTodo.Infrastructure;
using StickyTodo.Notes;
using StickyTodo.Notes.Services;

namespace StickyTodo.Notes.ViewModels;

/// <summary>
/// 独立设置页：外观（皮肤 / 背景透明度 / 整窗透明度）+ 数据 + 快捷键说明。
/// 所有改动即时生效并写入本地数据库。
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly SkinService _skin;
    private readonly AppSettingsService _settings;
    private readonly TodoService _todos;
    private readonly IEntitlementService _entitlement;
    private readonly WindowManager _windows;
    private readonly AutoStartService _autoStart;
    private readonly LocalizationService _localization;
    private readonly EyeCareFilter _eyeCare;
    private readonly EyeGammaService _eyeGamma;
    private readonly StickyTodo.Mcp.McpService _mcp;
    private readonly HotKeyService _hotKeys;

    private bool _suppressSync;
    private bool _suppressEyeSync;
    private bool _suppressMcpSync;

    public SettingsViewModel(
        SkinService skin,
        AppSettingsService settings,
        TodoService todos,
        IEntitlementService entitlement,
        WindowManager windows,
        AutoStartService autoStart,
        LocalizationService localization,
        EyeCareFilter eyeCare,
        EyeGammaService eyeGamma,
        StickyTodo.Mcp.McpService mcp,
        HotKeyService hotKeys)
    {
        _skin = skin;
        _settings = settings;
        _todos = todos;
        _entitlement = entitlement;
        _windows = windows;
        _autoStart = autoStart;
        _localization = localization;
        _eyeCare = eyeCare;
        _eyeGamma = eyeGamma;
        _mcp = mcp;
        _hotKeys = hotKeys;

        BuildSkinOptions();
        BuildLanguageOptions();
        LoadStartupSettings();
        LoadEyeFilterSettings();
        LoadMcpSettings();

        _suppressSync = true;
        _backgroundOpacity = Math.Round(_skin.Opacity * 100);
        _windowOpacity = Math.Round(_skin.WindowOpacity * 100);
        _suppressSync = false;

        RefreshText();
    }

    public ObservableCollection<SkinOptionViewModel> Skins { get; } = new();

    /// <summary>可选语言（原生名称，不翻译——用户永远能认出自己的母语）。</summary>
    public ObservableCollection<LanguageInfo> Languages { get; } = new();

    [ObservableProperty]
    private LanguageInfo? _selectedLanguage;

    private bool _suppressLanguageSync;

    private void BuildLanguageOptions()
    {
        _suppressLanguageSync = true;
        try
        {
            Languages.Clear();
            foreach (var info in AppLanguages.All)
            {
                Languages.Add(info);
            }

            SelectedLanguage = AppLanguages.Resolve(_settings.Language);
        }
        finally
        {
            _suppressLanguageSync = false;
        }
    }

    /// <summary>下拉框选中语言：立即落库、立即切换界面文案。</summary>
    partial void OnSelectedLanguageChanged(LanguageInfo? value)
    {
        if (_suppressLanguageSync || value is null)
        {
            return;
        }

        _localization.SetLanguage(value);

        // 语言一变，这里所有由 C# 拼出来的文案都要重算
        RefreshText();
        StatusText = Loc.T("settings.language");
    }

    /// <summary>会员档位的显示名。</summary>
    private string EntitlementName =>
        Loc.T(_entitlement.Tier == PlanTier.Lifetime ? "entitlement.lifetime" : "entitlement.free");

    public string EntitlementText =>
        _entitlement.Tier == PlanTier.Lifetime
            ? Loc.F("settings.entitlementLifetime", EntitlementName)
            : Loc.F("settings.entitlementLimited", EntitlementName);

    public string DataPathText => AppPaths.DataDirectory;

    public string ShortcutNewTodo => _hotKeys.TextOf("newTodo");

    public string ShortcutToggleBoards => _hotKeys.TextOf("toggleBoards");

    public string ShortcutLockActive => _hotKeys.TextOf("lockActive");

    public string ShortcutSnip => _hotKeys.TextOf("snip");

    public string ShortcutPinAgain => _hotKeys.TextOf("pinAgain");

    public string ShortcutRecordGif => _hotKeys.TextOf("recordGif");

    public string ShortcutStopRecord => _hotKeys.TextOf("stopRecord");

    /// <summary>快捷键的提示/错误（无效、重复、注册失败），空 = 没消息。</summary>
    [ObservableProperty]
    private string? _shortcutError;

    /// <summary>进入「等待按键」时的提示（同时把全局热键挂起，免得按 F2 真的开录）。</summary>
    public void ShowCapturePrompt()
    {
        ShortcutError = Loc.T("settings.scPress");
        _hotKeys.Suspend();
    }

    /// <summary>取消捕获 / 窗口关闭：恢复热键注册并清掉提示。</summary>
    public void EndCapture()
    {
        ShortcutError = null;
        _hotKeys.Reload();
    }

    /// <summary>捕获到不支持的键时给个明确提示。</summary>
    public void ShowShortcutError(string text) => ShortcutError = text;

    /// <summary>设置一个快捷键。格式非法、与其它动作重复、被别的程序占用都会写进 ShortcutError。</summary>
    public bool SetShortcut(string action, string text)
    {
        if (!HotKeyGesture.TryParse(text, out var gesture))
        {
            ShortcutError = Loc.F("settings.scInvalid", text);
            return false;
        }

        foreach (var (otherAction, otherText) in ShortcutPairs())
        {
            if (!string.Equals(otherAction, action, StringComparison.Ordinal) &&
                string.Equals(otherText, gesture.Text, StringComparison.OrdinalIgnoreCase))
            {
                ShortcutError = Loc.F("settings.scDuplicate", gesture.Text);
                return false;
            }
        }

        switch (action)
        {
            case "newTodo": _settings.HotKeyNewTodo = gesture.Text; break;
            case "toggleBoards": _settings.HotKeyToggleBoards = gesture.Text; break;
            case "lockActive": _settings.HotKeyLockActive = gesture.Text; break;
            case "snip": _settings.HotKeySnip = gesture.Text; break;
            case "pinAgain": _settings.HotKeyPinAgain = gesture.Text; break;
            case "recordGif": _settings.HotKeyRecordGif = gesture.Text; break;
            case "stopRecord": _settings.HotKeyStopRecord = gesture.Text; break;
            default: return false;
        }

        RefreshShortcuts();
        _hotKeys.Reload();

        ShortcutError = _hotKeys.FailedActions.Count > 0
            ? Loc.F("settings.scTaken", string.Join("；", _hotKeys.FailedActions))
            : null;
        return ShortcutError is null;
    }

    /// <summary>全部恢复默认。</summary>
    public void ResetShortcuts()
    {
        _settings.HotKeyNewTodo = HotKeyGesture.Defaults.NewTodo;
        _settings.HotKeyToggleBoards = HotKeyGesture.Defaults.ToggleBoards;
        _settings.HotKeyLockActive = HotKeyGesture.Defaults.LockActive;
        _settings.HotKeySnip = HotKeyGesture.Defaults.Snip;
        _settings.HotKeyPinAgain = HotKeyGesture.Defaults.PinAgain;
        _settings.HotKeyRecordGif = HotKeyGesture.Defaults.RecordGif;
        _settings.HotKeyStopRecord = HotKeyGesture.Defaults.StopRecord;

        RefreshShortcuts();
        _hotKeys.Reload();
        ShortcutError = _hotKeys.FailedActions.Count > 0
            ? Loc.F("settings.scTaken", string.Join("；", _hotKeys.FailedActions))
            : null;
    }

    /// <summary>快捷键被外部（托盘/直接改设置）改了之后刷新界面。</summary>
    public void RefreshShortcuts()
    {
        OnPropertyChanged(nameof(ShortcutNewTodo));
        OnPropertyChanged(nameof(ShortcutToggleBoards));
        OnPropertyChanged(nameof(ShortcutLockActive));
        OnPropertyChanged(nameof(ShortcutSnip));
        OnPropertyChanged(nameof(ShortcutPinAgain));
        OnPropertyChanged(nameof(ShortcutRecordGif));
        OnPropertyChanged(nameof(ShortcutStopRecord));
    }

    private IEnumerable<(string Action, string Text)> ShortcutPairs()
    {
        yield return ("newTodo", _settings.HotKeyNewTodo);
        yield return ("toggleBoards", _settings.HotKeyToggleBoards);
        yield return ("lockActive", _settings.HotKeyLockActive);
        yield return ("snip", _settings.HotKeySnip);
        yield return ("pinAgain", _settings.HotKeyPinAgain);
        yield return ("recordGif", _settings.HotKeyRecordGif);
        yield return ("stopRecord", _settings.HotKeyStopRecord);
    }

    /// <summary>背景透明度，0-100 的百分比（滑块绑定）。</summary>
    [ObservableProperty]
    private double _backgroundOpacity;

    /// <summary>整窗透明度，0-100 的百分比（滑块绑定）。</summary>
    [ObservableProperty]
    private double _windowOpacity;

    [ObservableProperty]
    private string _backgroundOpacityText = string.Empty;

    [ObservableProperty]
    private string _windowOpacityText = string.Empty;

    [ObservableProperty]
    private string _statsText = string.Empty;

    /// <summary>开机自启。改这个会立即写注册表。</summary>
    [ObservableProperty]
    private bool _launchAtStartup;

    /// <summary>启动时恢复上次打开的看板。</summary>
    [ObservableProperty]
    private bool _restoreSession = true;

    /// <summary>开机自启时把看板/时钟沉到桌面底层，不压着别的窗口。</summary>
    [ObservableProperty]
    private bool _startupDesktopLevel = true;

    private bool _suppressStartupSync;

    /// <summary>把存的值读进 UI（构造后调用一次）。</summary>
    private void LoadStartupSettings()
    {
        _suppressStartupSync = true;
        try
        {
            // 以注册表实际状态为准：用户可能在别处删过启动项
            LaunchAtStartup = _autoStart.IsEnabled();
            RestoreSession = _settings.RestoreSession;
            StartupDesktopLevel = _settings.StartupDesktopLevel;
            _settings.AutoStart = LaunchAtStartup;
        }
        finally
        {
            _suppressStartupSync = false;
        }
    }

    partial void OnLaunchAtStartupChanged(bool value)
    {
        if (_suppressStartupSync)
        {
            return;
        }

        _settings.AutoStart = value;

        if (_autoStart.SetEnabled(value, out var error))
        {
            ErrorText = null;
            StatusText = value ? Loc.T("settings.autoStartOn") : Loc.T("settings.autoStartOff");
        }
        else
        {
            ErrorText = Loc.F("settings.autoStartFailed", error);

            // 写失败就把开关拨回去，避免显示与实际不符
            _suppressStartupSync = true;
            LaunchAtStartup = _autoStart.IsEnabled();
            _suppressStartupSync = false;
        }
    }

    partial void OnRestoreSessionChanged(bool value)
    {
        if (_suppressStartupSync)
        {
            return;
        }

        _settings.RestoreSession = value;
        StatusText = value ? Loc.T("settings.restoreOn") : Loc.T("settings.restoreOff");
    }

    partial void OnStartupDesktopLevelChanged(bool value)
    {
        if (_suppressStartupSync)
        {
            return;
        }

        _settings.StartupDesktopLevel = value;
        StatusText = value ? Loc.T("settings.desktopLevelOn") : Loc.T("settings.desktopLevelOff");
    }

    [ObservableProperty]
    private string? _statusText;

    [ObservableProperty]
    private string? _errorText;

    // ---------------- 护眼 ----------------

    /// <summary>豆沙绿护眼（显卡 gamma 校色，屏幕纯白 → #C7EDCC）。</summary>
    [ObservableProperty]
    private bool _eyeGammaEnabled;

    /// <summary>防蓝光滤镜开关。</summary>
    [ObservableProperty]
    private bool _eyeFilterEnabled;

    /// <summary>滤镜强度，10-50 的百分比（滑块绑定）。</summary>
    [ObservableProperty]
    private double _eyeFilterStrength;

    /// <summary>自定义颜色输入框的内容（#RRGGBB，回车/失焦提交）。</summary>
    [ObservableProperty]
    private string _eyeFilterColorText = AppSettingsService.DefaultEyeFilterColor;

    [ObservableProperty]
    private string _eyeStrengthText = string.Empty;

    /// <summary>色温护眼：只按色温压通道，不叠色层。</summary>
    [ObservableProperty]
    private bool _eyeTempEnabled;

    /// <summary>色温滑块（1900-6500K，100K 一档）。</summary>
    [ObservableProperty]
    private double _eyeTempKelvin = AppSettingsService.DefaultEyeTempKelvin;

    [ObservableProperty]
    private string _eyeTempText = string.Empty;

    /// <summary>三种护眼方式共用整块屏幕，同时开只会互相打架，所以互相排斥。</summary>
    private enum EyeMode
    {
        None,
        Temp,
        Gamma,
        Filter,
    }

    /// <summary>关掉除 keep 以外的护眼方式，并同步界面勾选。</summary>
    private void TurnOffOtherEyeModes(EyeMode keep)
    {
        _suppressEyeSync = true;
        try
        {
            if (keep != EyeMode.Temp)
            {
                EyeTempEnabled = false;
                _settings.EyeTempEnabled = false;
            }

            if (keep != EyeMode.Gamma)
            {
                EyeGammaEnabled = false;
                _settings.EyeGammaEnabled = false;
            }

            if (keep != EyeMode.Filter)
            {
                EyeFilterEnabled = false;
                _settings.EyeFilterEnabled = false;
            }
        }
        finally
        {
            _suppressEyeSync = false;
        }
    }

    /// <summary>右对齐显示当前生效的预设名（跟随 EyeFilterColor）。</summary>
    public string EyePresetText
    {
        get
        {
            var color = _settings.EyeFilterColor;
            var preset = EyeCareFilter.PresetList.FirstOrDefault(p =>
                string.Equals(p.Hex, color, StringComparison.OrdinalIgnoreCase));
            return preset.Key is null ? Loc.T("settings.eyeCustomColor") : Loc.T(preset.Key);
        }
    }

    private void LoadEyeFilterSettings()
    {
        _suppressEyeSync = true;
        try
        {
            EyeGammaEnabled = _settings.EyeGammaEnabled;
            EyeFilterEnabled = _settings.EyeFilterEnabled;
            EyeFilterStrength = _settings.EyeFilterStrength;
            EyeFilterColorText = _settings.EyeFilterColor;
            EyeStrengthText = $"{EyeFilterStrength}%";
            EyeTempEnabled = _settings.EyeTempEnabled;
            EyeTempKelvin = _settings.EyeTempKelvin;
            EyeTempText = $"{_settings.EyeTempKelvin}K";
        }
        finally
        {
            _suppressEyeSync = false;
        }
    }

    partial void OnEyeGammaEnabledChanged(bool value)
    {
        if (_suppressEyeSync)
        {
            return;
        }

        if (value)
        {
            TurnOffOtherEyeModes(EyeMode.Gamma);
            _eyeCare.ApplyFromSettings();
        }

        _settings.EyeGammaEnabled = value;
        _eyeGamma.ApplyFromSettings();
        StatusText = value ? Loc.T("settings.eyeGammaOn") : Loc.T("settings.eyeGammaOff");
    }

    partial void OnEyeFilterEnabledChanged(bool value)
    {
        if (_suppressEyeSync)
        {
            return;
        }

        if (value)
        {
            TurnOffOtherEyeModes(EyeMode.Filter);
            _eyeGamma.ApplyFromSettings();
        }

        _settings.EyeFilterEnabled = value;
        _eyeCare.ApplyFromSettings();
        StatusText = value ? Loc.T("settings.eyeFilterOn") : Loc.T("settings.eyeFilterOff");
    }

    partial void OnEyeTempEnabledChanged(bool value)
    {
        if (_suppressEyeSync)
        {
            return;
        }

        if (value)
        {
            TurnOffOtherEyeModes(EyeMode.Temp);
            _eyeCare.ApplyFromSettings();
        }

        _settings.EyeTempEnabled = value;
        _eyeGamma.ApplyFromSettings();
        StatusText = value ? Loc.T("settings.eyeTempOn") : Loc.T("settings.eyeTempOff");
    }

    partial void OnEyeTempKelvinChanged(double value)
    {
        var kelvin = Math.Clamp(
            (int)Math.Round(value),
            AppSettingsService.MinEyeTempKelvin,
            AppSettingsService.MaxEyeTempKelvin);

        EyeTempText = $"{kelvin}K";

        if (_suppressEyeSync)
        {
            return;
        }

        _settings.EyeTempKelvin = kelvin;

        if (_settings.EyeTempEnabled)
        {
            _eyeGamma.ApplyFromSettings();
        }
    }

    partial void OnEyeFilterStrengthChanged(double value)
    {
        EyeStrengthText = $"{Math.Round(value)}%";

        if (_suppressEyeSync)
        {
            return;
        }

        _settings.EyeFilterStrength = (int)Math.Round(value);
        _eyeCare.ApplyFromSettings();
    }

    /// <summary>点了预设色板：写颜色、顺手把滤镜打开。</summary>
    public void SetEyePreset(string hex)
    {
        _settings.EyeFilterColor = hex;
        _settings.EyeFilterEnabled = true;
        TurnOffOtherEyeModes(EyeMode.Filter);
        _eyeGamma.ApplyFromSettings();

        _suppressEyeSync = true;
        try
        {
            EyeFilterColorText = hex;
            EyeFilterEnabled = true;
        }
        finally
        {
            _suppressEyeSync = false;
        }

        OnPropertyChanged(nameof(EyePresetText));
        _eyeCare.ApplyFromSettings();
    }

    /// <summary>自定义颜色提交：只认 #RRGGBB，不合法就拨回原值。</summary>
    public void CommitEyeCustomColor(string? text)
    {
        var clean = (text ?? string.Empty).Trim();

        if (!System.Text.RegularExpressions.Regex.IsMatch(clean, "^#[0-9A-Fa-f]{6}$"))
        {
            EyeFilterColorText = _settings.EyeFilterColor;
            OnPropertyChanged(nameof(EyePresetText));
            return;
        }

        _settings.EyeFilterColor = clean;
        _settings.EyeFilterEnabled = true;
        TurnOffOtherEyeModes(EyeMode.Filter);
        _eyeGamma.ApplyFromSettings();

        _suppressEyeSync = true;
        try
        {
            EyeFilterColorText = clean;
            EyeFilterEnabled = true;
        }
        finally
        {
            _suppressEyeSync = false;
        }

        OnPropertyChanged(nameof(EyePresetText));
        _eyeCare.ApplyFromSettings();
    }

    private void BuildSkinOptions()
    {
        Skins.Clear();
        foreach (var skin in NoteSkins.All)
        {
            var option = new SkinOptionViewModel(skin)
            {
                IsSelected = string.Equals(skin.Key, _skin.Current.Key, StringComparison.OrdinalIgnoreCase),
            };
            Skins.Add(option);
        }
    }

    public void SelectSkin(SkinOptionViewModel option)
    {
        if (option is null)
        {
            return;
        }

        foreach (var item in Skins)
        {
            item.IsSelected = ReferenceEquals(item, option);
        }

        _skin.SetSkin(option.Skin.Key);
        _windows.ApplySkin();
        RefreshText();
    }

    partial void OnBackgroundOpacityChanged(double value)
    {
        if (_suppressSync)
        {
            return;
        }

        var clamped = Math.Clamp(value, AppSettingsService.MinOpacity * 100, 100);
        _skin.SetOpacity(clamped / 100d);
        _windows.ApplySkin();
        BackgroundOpacityText = $"{Math.Round(clamped)}%";
    }

    partial void OnWindowOpacityChanged(double value)
    {
        if (_suppressSync)
        {
            return;
        }

        var clamped = Math.Clamp(value, AppSettingsService.MinWindowOpacity * 100, 100);
        _skin.SetWindowOpacity(clamped / 100d);
        _windows.ApplySkin();
        WindowOpacityText = $"{Math.Round(clamped)}%";
    }

    public void RefreshText()
    {
        BackgroundOpacityText = $"{Math.Round(BackgroundOpacity)}%";
        WindowOpacityText = $"{Math.Round(WindowOpacity)}%";

        // 这些文案是在 C# 里拼的，语言切换后必须重算，否则页面上会中英混杂
        OnPropertyChanged(nameof(EntitlementText));
        OnPropertyChanged(nameof(StatsText));
    }

    /// <summary>从数据库重新统计，避免设置页显示旧数字。</summary>
    public async Task RefreshStatsAsync()
    {
        var (boards, pending, done, tags) = await Task.Run(() =>
        {
            var all = _todos.GetBoards();
            var todos = all.SelectMany(b => _todos.GetTodos(b.Id)).ToList();
            return (
                all.Count,
                todos.Count(t => !t.IsDone),
                todos.Count(t => t.IsDone),
                _todos.GetTags().Count);
        });

        StatsText = Loc.F("settings.statsLine", boards, pending, done, tags);
    }

    // ---------------- MCP 接入 ----------------

    [ObservableProperty]
    private bool _mcpEnabled;

    /// <summary>端口文本框的原始内容（失焦/回车时提交，见 CommitMcpPort）。</summary>
    [ObservableProperty]
    private string _mcpPortText = string.Empty;

    [ObservableProperty]
    private string _mcpTokenText = string.Empty;

    /// <summary>实际监听地址（端口被占会顺延）。</summary>
    [ObservableProperty]
    private string _mcpEndpointText = string.Empty;

    /// <summary>可直接复制给 AI 客户端的接入配置片段。</summary>
    [ObservableProperty]
    private string _mcpConfigText = string.Empty;

    private void LoadMcpSettings()
    {
        _suppressMcpSync = true;
        try
        {
            McpEnabled = _settings.McpEnabled;
            McpPortText = _settings.McpPort.ToString();
        }
        finally
        {
            _suppressMcpSync = false;
        }

        RefreshMcpState();
    }

    /// <summary>服务状态/令牌/配置片段重算（窗口打开、启停、改端口后都调）。</summary>
    public void RefreshMcpState()
    {
        McpEndpointText = _mcp.Server.Endpoint ?? Loc.T("settings.mcpOff");
        McpTokenText = _mcp.PeekToken() ?? string.Empty;
        McpConfigText = _mcp.BuildClientConfigSnippet();
    }

    /// <summary>启用开关：写设置并同步启停 MCP 服务。</summary>
    partial void OnMcpEnabledChanged(bool value)
    {
        if (_suppressMcpSync)
        {
            return;
        }

        _settings.McpEnabled = value;
        _mcp.ApplyFromSettings();
        RefreshMcpState();
        StatusText = value ? Loc.T("settings.mcpOn") : Loc.T("settings.mcpOff");
    }

    /// <summary>端口文本框提交（代码后置在 LostFocus/回车时调）。</summary>
    public void CommitMcpPort()
    {
        if (_suppressMcpSync)
        {
            return;
        }

        if (!int.TryParse(McpPortText?.Trim(), out var port))
        {
            McpPortText = _settings.McpPort.ToString();
            return;
        }

        _settings.McpPort = port;
        _mcp.ApplyFromSettings();
        RefreshMcpState();
        StatusText = _mcp.Server.IsRunning ? Loc.T("settings.mcpOn") : Loc.T("settings.mcpOff");
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CopyMcpToken()
    {
        if (_mcp.PeekToken() is not { } token)
        {
            // 还没启用过就点复制：顺手生成一个令牌落盘
            token = _mcp.EnsureToken();
            RefreshMcpState();
        }

        CopyToClipboard(token);
        StatusText = Loc.T("settings.mcpCopied");
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CopyMcpConfig()
    {
        CopyToClipboard(McpConfigText);
        StatusText = Loc.T("settings.mcpCopied");
    }

    /// <summary>把文本放进剪贴板（Avalonia 要从存活的窗口拿 Clipboard；管理面板常驻）。</summary>
    private void CopyToClipboard(string text)
    {
        try
        {
            var owner = App.Services?.Manager;
            if (owner is null)
            {
                return;
            }

            var clipboard = TopLevel.GetTopLevel(owner)?.Clipboard;
            _ = clipboard?.SetTextAsync(text);
        }
        catch (Exception)
        {
        }
    }
}
