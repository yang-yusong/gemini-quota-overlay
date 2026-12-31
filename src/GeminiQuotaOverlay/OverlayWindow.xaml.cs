using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace GeminiQuotaOverlay;

public partial class OverlayWindow : Window
{
    private const double PillWidthDip = 111.0;
    private const double PillHeightDip = 34.0;
    private const double MenuShadowMarginDip = 10.0;
    private const double MenuGapFromPillDip = 7.0;
    private const int ToggleVisibilityHotKeyId = 0x4751;
    private const double FiveHourWindowSeconds = 5.0 * 3600.0;
    private const double WeeklyWindowSeconds = 7.0 * 86400.0;
    private static readonly Duration MenuOpenAnimDuration = new(TimeSpan.FromMilliseconds(100));
    private static readonly Duration PillHoverTransitionDuration = new(TimeSpan.FromMilliseconds(120));
    private static readonly TimeSpan AttachedPollInterval = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromMilliseconds(2500);

    private readonly OverlayConfig _config;
    private readonly DetailCardWindow _detailCard;
    private readonly Action<bool, bool> _onGeminiStateChanged;
    private readonly Action _onMenuOpening;
    private readonly Action _onManualRefresh;
    private readonly Action _onTogglePillVisibility;
    private readonly Action<ThemePreference> _onSelectTheme;
    private readonly Action<string> _onSelectAccentPreset;
    private readonly Action<string> _onSelectAnchorPreset;
    private readonly Action<bool> _onTogglePacingTick;
    private readonly Action<bool> _onToggleNotifyReset;
    private readonly Action _onOpenLogin;
    private readonly Action<bool> _onToggleStartup;
    private readonly Action _onOpenUpdateRelease;
    private readonly Action _onExitRequested;

    private readonly NativeMethods.WinEventDelegate _winEventProc;
    private readonly NativeMethods.LowLevelMouseProc _menuMouseHookProc;
    private IntPtr _foregroundHook;
    private IntPtr _menuMouseHook;
    private readonly List<IntPtr> _targetProcessHooks = new();
    private uint _hookedTargetPid;
    private readonly DispatcherTimer _rebindTimer;
    private readonly DispatcherTimer _hoverShowTimer;
    private readonly DispatcherTimer _hoverCheckTimer;
    private readonly DispatcherTimer _hoverHideTimer;
    private readonly DispatcherTimer _postRefreshHideTimer;
    private readonly DispatcherTimer _menuEscPollTimer;
    private bool _wasEscapePressed;
    private bool _isMenuOpenedBelow;
    private int _menuAnimGeneration;

    private IntPtr _overlayHwnd;
    private IntPtr _targetHwnd;
    private bool _hotKeyRegistered;
    private bool _isGeminiProcessRunning;
    private bool _wasGeminiForeground;
    private bool _hasReportedGeminiState;
    private bool _lastReportedRunning;
    private bool _lastReportedForeground;
    private bool _isOverlayVisible;
    private bool _isHiddenByUser;
    private bool _isContextMenuOpen;

    private int _lastWinX = int.MinValue;
    private int _lastWinY = int.MinValue;
    private int _lastWinW = int.MinValue;
    private int _lastWinH = int.MinValue;
    private bool _wasOverlayVisibleAtLastPos;
    private bool _needsTopmostAssertion = true;

    private ThemePalette _palette = ThemePalette.Light;
    private readonly SolidColorBrush _pillBgBrush = new();
    private readonly SolidColorBrush _pillBorderBrush = new();
    private bool _isPillPointerHovered;
    private bool _isPillElevatedVisual;
    private QuotaSnapshot _snapshot = QuotaSnapshot.Initial;
    private double? _lastObserved5hRemainingRatio;
    private int _pulseGeneration;

    private bool _isDragging;
    private bool _isApplyingPosition;
    private bool _dpiChangedDuringPosition;
    private NativeMethods.POINT _dragStartCursorPx;
    private double _dragStartOffsetXDip;
    private double _dragStartOffsetYDip;
    private double _dragScale = 1.0;

    public bool IsAttachedToGemini => _targetHwnd != IntPtr.Zero;

    public bool HasAttachedVisibleGemini =>
        _targetHwnd != IntPtr.Zero &&
        GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out _);

    public OverlayWindow(
        OverlayConfig config,
        DetailCardWindow detailCard,
        Action<bool, bool> onGeminiStateChanged,
        Action onMenuOpening,
        Action onManualRefresh,
        Action onTogglePillVisibility,
        Action<ThemePreference> onSelectTheme,
        Action<string> onSelectAccentPreset,
        Action<string> onSelectAnchorPreset,
        Action<bool> onTogglePacingTick,
        Action<bool> onToggleNotifyReset,
        Action onOpenLogin,
        Action<bool> onToggleStartup,
        Action onOpenUpdateRelease,
        Action onExitRequested)
    {
        _config = config;
        _detailCard = detailCard;
        _onGeminiStateChanged = onGeminiStateChanged;
        _onMenuOpening = onMenuOpening;
        _onManualRefresh = onManualRefresh;
        _onTogglePillVisibility = onTogglePillVisibility;
        _onSelectTheme = onSelectTheme;
        _onSelectAccentPreset = onSelectAccentPreset;
        _onSelectAnchorPreset = onSelectAnchorPreset;
        _onTogglePacingTick = onTogglePacingTick;
        _onToggleNotifyReset = onToggleNotifyReset;
        _onOpenLogin = onOpenLogin;
        _onToggleStartup = onToggleStartup;
        _onOpenUpdateRelease = onOpenUpdateRelease;
        _onExitRequested = onExitRequested;

        InitializeComponent();

        PillRoot.Background = _pillBgBrush;
        PillRoot.BorderBrush = _pillBorderBrush;

        PillContextMenu.PlacementTarget = PillRoot;
        PillContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom;
        PillContextMenu.CustomPopupPlacementCallback = PlacePillContextMenu;

        _winEventProc = OnWinEvent;
        _menuMouseHookProc = MenuMouseHookCallback;

        _menuEscPollTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(35)
        };
        _menuEscPollTimer.Tick += MenuEscPollTimer_Tick;

        _rebindTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = IdlePollInterval
        };
        _rebindTimer.Tick += (_, _) => RebindAndSync();

        // A 档极速跟手：悬停 150ms 后弹出详情浮卡
        _hoverShowTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _hoverShowTimer.Tick += HoverShowTimer_Tick;

        // 浮卡显示期间每 35ms 结合 GetCursorPos 联合命中检测（完全隐藏后自动停止，空闲零开销）
        _hoverCheckTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(35)
        };
        _hoverCheckTimer.Tick += HoverCheckTimer_Tick;

        // 移开组合区域满 150ms 后启动 100ms 轻柔淡出隐藏
        _hoverHideTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _hoverHideTimer.Tick += HoverHideTimer_Tick;

        // 刷新完成后若光标在联合命中区外，延迟 800ms 再启动 100ms 淡出隐藏
        _postRefreshHideTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(800)
        };
        _postRefreshHideTimer.Tick += PostRefreshHideTimer_Tick;

        _detailCard.CardFullyHidden += DetailCard_CardFullyHidden;
        _detailCard.RefreshingStateChanged += DetailCard_RefreshingStateChanged;

        SourceInitialized += OverlayWindow_SourceInitialized;
        Loaded += OverlayWindow_Loaded;
        Closed += OverlayWindow_Closed;
    }

    private void OverlayWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _overlayHwnd = new WindowInteropHelper(this).Handle;

        // 工具窗 + 永不激活扩展样式（保留 Alt+左键拖动与右键菜单）
        var exStyle = NativeMethods.GetWindowLongPtr(_overlayHwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtr(_overlayHwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        if (HwndSource.FromHwnd(_overlayHwnd) is HwndSource source)
        {
            source.AddHook(WndProc);
        }

        // 注册全局隐身快捷键 Alt + Shift + Q；若被其他程序占用则静默跳过
        try
        {
            _hotKeyRegistered = NativeMethods.RegisterHotKey(
                _overlayHwnd,
                ToggleVisibilityHotKeyId,
                NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT,
                NativeMethods.VK_Q);
        }
        catch
        {
            _hotKeyRegistered = false;
        }
    }

    private void OverlayWindow_Loaded(object sender, RoutedEventArgs e)
    {
        HideOverlayNative(force: true);
        ApplyTheme(_palette);
        UpdateSnapshot(_snapshot);
        InstallWinEventHooks();
        _rebindTimer.Start();
        RebindAndSync();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);

        if (_isApplyingPosition)
        {
            _dpiChangedDuringPosition = true;
            return;
        }

        _needsTopmostAssertion = true;
        SyncOverlayVisibilityAndPosition();
    }

    private void OverlayWindow_Closed(object? sender, EventArgs e)
    {
        if (_hotKeyRegistered && _overlayHwnd != IntPtr.Zero)
        {
            try
            {
                NativeMethods.UnregisterHotKey(_overlayHwnd, ToggleVisibilityHotKeyId);
            }
            catch
            {
                // 忽略热键释放异常
            }

            _hotKeyRegistered = false;
        }

        _rebindTimer.Stop();
        StopMenuDismissMonitors();
        CloseContextMenuIfOpen();
        _detailCard.CardFullyHidden -= DetailCard_CardFullyHidden;
        _detailCard.RefreshingStateChanged -= DetailCard_RefreshingStateChanged;
        StopAllHoverTimers();
        _detailCard.HideCardNative(force: true);
        UninstallWinEventHooks();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(NativeMethods.MA_NOACTIVATE);
        }

        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == ToggleVisibilityHotKeyId)
        {
            handled = true;
            _onTogglePillVisibility();
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    public void ApplyTheme(ThemePalette palette)
    {
        _palette = palette;

        TopHighlightLine.Background = palette.TopHighlight;
        UpdatePillBackdropVisual(animate: false, forceUpdate: true);

        Txt5hLabel.Foreground = palette.LabelForeground;
        Txt5hPct.Foreground = palette.ValueForeground;
        Track5h.Background = palette.TrackBackground;
        PacingTick5h.Background = palette.PacingTickBrush;

        Txt7dLabel.Foreground = palette.LabelForeground;
        Txt7dPct.Foreground = palette.ValueForeground;
        Track7d.Background = palette.TrackBackground;
        PacingTick7d.Background = palette.PacingTickBrush;

        ApplyThemeToContextMenu(palette);
        UpdateQuotaVisuals();
    }

    private void UpdatePillBackdropVisual(bool animate, bool forceUpdate = false)
    {
        var shouldElevate = _isPillPointerHovered || _detailCard.IsCardVisible || _isContextMenuOpen || _isDragging;
        if (!forceUpdate && shouldElevate == _isPillElevatedVisual)
        {
            return;
        }

        _isPillElevatedVisual = shouldElevate;

        var targetBg = shouldElevate ? _palette.PillHoverBackground.Color : _palette.PillBackground.Color;
        var targetBorder = shouldElevate ? _palette.PillHoverBorder.Color : _palette.PillBorder.Color;

        if (!animate || !_isOverlayVisible)
        {
            _pillBgBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            _pillBorderBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            _pillBgBrush.Color = targetBg;
            _pillBorderBrush.Color = targetBorder;
            return;
        }

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var bgAnim = new ColorAnimation
        {
            To = targetBg,
            Duration = PillHoverTransitionDuration,
            EasingFunction = easeOut
        };
        var borderAnim = new ColorAnimation
        {
            To = targetBorder,
            Duration = PillHoverTransitionDuration,
            EasingFunction = easeOut
        };

        _pillBgBrush.BeginAnimation(SolidColorBrush.ColorProperty, bgAnim, HandoffBehavior.SnapshotAndReplace);
        _pillBorderBrush.BeginAnimation(SolidColorBrush.ColorProperty, borderAnim, HandoffBehavior.SnapshotAndReplace);
    }

    private void ApplyThemeToContextMenu(ThemePalette palette)
    {
        var res = PillContextMenu.Resources;
        res["MenuCardBackground"] = palette.CardBackground;
        res["MenuBorderBrush"] = palette.OuterBorder;
        res["MenuTopHighlightBrush"] = palette.TopHighlight;
        res["MenuForegroundBrush"] = palette.ValueForeground;
        res["MenuMutedForegroundBrush"] = palette.MutedForeground;
        res["MenuHoverBackgroundBrush"] = palette.MenuItemHoverBackground;
        res["MenuAccentBrush"] = palette.RefreshBannerForeground;
        res["MenuDividerBrush"] = palette.DividerBrush;
        res["MenuShadowColor"] = palette.ShadowColor;
    }

    public void UpdateSnapshot(QuotaSnapshot snapshot)
    {
        SolidColorBrush? pulseBrush = null;
        if (snapshot.FiveHourly is QuotaPoolSnapshot p5)
        {
            var curr = Math.Clamp(p5.RemainingRatio, 0.0, 1.0);
            if (_lastObserved5hRemainingRatio is double prev &&
                snapshot.Status != QuotaStateStatus.LoginRequired)
            {
                if (prev >= 0.15 && curr < 0.15)
                {
                    pulseBrush = _palette.FillCritical;
                }
                else if (prev < 0.15 && curr >= 0.99)
                {
                    pulseBrush = _palette.RefreshBannerForeground;
                }
            }

            _lastObserved5hRemainingRatio = curr;
        }

        _snapshot = snapshot;
        UpdateQuotaVisuals();

        if (pulseBrush is not null && _isOverlayVisible && !_isHiddenByUser)
        {
            TriggerPillBorderPulse(pulseBrush);
        }
    }

    private void TriggerPillBorderPulse(SolidColorBrush pulseBrush)
    {
        var gen = ++_pulseGeneration;
        PulseBorder.BorderBrush = pulseBrush;
        PulseBorder.BeginAnimation(OpacityProperty, null);
        PulseBorder.Opacity = 0.0;

        var anim = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromMilliseconds(600)),
            FillBehavior = FillBehavior.Stop
        };
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(
            0.82,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(
            0.0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(600)),
            new CubicEase { EasingMode = EasingMode.EaseInOut }));

        anim.Completed += (_, _) =>
        {
            if (gen != _pulseGeneration)
            {
                return;
            }

            PulseBorder.BeginAnimation(OpacityProperty, null);
            PulseBorder.Opacity = 0.0;
        };

        PulseBorder.BeginAnimation(OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    public void SetHiddenByUser(bool hidden)
    {
        _isHiddenByUser = hidden;
        if (_isHiddenByUser)
        {
            CloseContextMenuIfOpen();
            HideDetailCardImmediately();
            HideOverlayNative();
        }
        else
        {
            SyncOverlayVisibilityAndPosition();
        }
    }

    public void UpdateContextMenuState(
        string statusSummary,
        bool isHiddenByUser,
        ThemePreference themePreference,
        string accentPreset,
        string anchorPreset,
        bool showPacingTick,
        bool notifyOnQuotaReset,
        bool isStartupEnabled,
        AvailableUpdateInfo? availableUpdate)
    {
        var normalizedAccent = OverlayConfig.NormalizeAccentPreset(accentPreset);
        var normalizedAnchor = OverlayConfig.NormalizeAnchorPreset(anchorPreset);

        MenuStatusItem.Header = statusSummary;
        MenuToggleVisibleItem.Header = isHiddenByUser ? "显示微胶囊 (Alt+Shift+Q)" : "隐藏微胶囊 (Alt+Shift+Q)";
        MenuThemeSystem.IsChecked = themePreference == ThemePreference.System;
        MenuThemeLight.IsChecked = themePreference == ThemePreference.Light;
        MenuThemeDark.IsChecked = themePreference == ThemePreference.Dark;
        MenuAccentBlue.IsChecked = normalizedAccent == OverlayConfig.AccentBlue;
        MenuAccentSlate.IsChecked = normalizedAccent == OverlayConfig.AccentSlate;
        MenuAccentMint.IsChecked = normalizedAccent == OverlayConfig.AccentMint;
        MenuAccentClassic.IsChecked = normalizedAccent == OverlayConfig.AccentClassic;
        MenuAnchorBottomLeft.IsChecked = normalizedAnchor == OverlayConfig.AnchorBottomLeft;
        MenuAnchorTopLeft.IsChecked = normalizedAnchor == OverlayConfig.AnchorTopLeft;
        MenuAnchorTopRight.IsChecked = normalizedAnchor == OverlayConfig.AnchorTopRight;
        MenuPacingTickItem.IsChecked = showPacingTick;
        MenuNotifyResetItem.IsChecked = notifyOnQuotaReset;
        MenuStartupItem.IsChecked = isStartupEnabled;

        if (availableUpdate is not null)
        {
            MenuUpdateItem.Header = $"发现新版本 {availableUpdate.DisplayVersionTag}";
            MenuUpdateSeparator.Visibility = Visibility.Visible;
            MenuUpdateItem.Visibility = Visibility.Visible;
        }
        else
        {
            MenuUpdateSeparator.Visibility = Visibility.Collapsed;
            MenuUpdateItem.Visibility = Visibility.Collapsed;
        }
    }

    public void ApplyAnchorPresetAndSync(string preset)
    {
        _config.ApplyAnchorPreset(preset);
        _config.Save();
        _needsTopmostAssertion = true;
        SyncOverlayVisibilityAndPosition();
    }

    public void ResetToDefaultPosition()
    {
        _config.ResetPositionToDefault();
        _config.Save();
        _needsTopmostAssertion = true;
        SyncOverlayVisibilityAndPosition();
    }

    public void RefreshPacingTicks()
    {
        UpdatePacingTicks();
    }

    private void UpdateQuotaVisuals()
    {
        if (_snapshot.Status == QuotaStateStatus.LoginRequired)
        {
            Txt5hPct.Text = "登录";
            Txt7dPct.Text = _snapshot.HasAnyData ? "失效" : "--%";
            Txt5hPct.Foreground = _palette.FillLow;
            Txt7dPct.Foreground = _palette.MutedForeground;

            if (_snapshot.FiveHourly is QuotaPoolSnapshot stale5)
            {
                var pct5 = Math.Clamp(stale5.RemainingRatio * 100.0, 0.0, 100.0);
                Col5hFill.Width = new GridLength(pct5, GridUnitType.Star);
                Col5hEmpty.Width = new GridLength(Math.Max(0.0, 100.0 - pct5), GridUnitType.Star);
                Fill5h.Background = _palette.MutedForeground;
            }
            else
            {
                Col5hFill.Width = new GridLength(0, GridUnitType.Star);
                Col5hEmpty.Width = new GridLength(100, GridUnitType.Star);
                Fill5h.Background = _palette.MutedForeground;
            }

            if (_snapshot.Weekly is QuotaPoolSnapshot stale7)
            {
                var pct7 = Math.Clamp(stale7.RemainingRatio * 100.0, 0.0, 100.0);
                Col7dFill.Width = new GridLength(pct7, GridUnitType.Star);
                Col7dEmpty.Width = new GridLength(Math.Max(0.0, 100.0 - pct7), GridUnitType.Star);
                Fill7d.Background = _palette.MutedForeground;
            }
            else
            {
                Col7dFill.Width = new GridLength(0, GridUnitType.Star);
                Col7dEmpty.Width = new GridLength(100, GridUnitType.Star);
                Fill7d.Background = _palette.MutedForeground;
            }

            UpdatePacingTicks();
            return;
        }

        Txt5hPct.Foreground = _palette.ValueForeground;
        Txt7dPct.Foreground = _palette.ValueForeground;

        if (_snapshot.FiveHourly is QuotaPoolSnapshot p5)
        {
            var pct = Math.Clamp(p5.RemainingRatio * 100.0, 0.0, 100.0);
            Txt5hPct.Text = $"{(int)Math.Round(pct, MidpointRounding.AwayFromZero)}%";
            Col5hFill.Width = new GridLength(pct, GridUnitType.Star);
            Col5hEmpty.Width = new GridLength(Math.Max(0.0, 100.0 - pct), GridUnitType.Star);
            Fill5h.Background = _palette.GetFillBrush(p5.RemainingRatio);
        }
        else
        {
            Txt5hPct.Text = "--%";
            Col5hFill.Width = new GridLength(0, GridUnitType.Star);
            Col5hEmpty.Width = new GridLength(100, GridUnitType.Star);
            Fill5h.Background = _palette.FillHealthy;
        }

        if (_snapshot.Weekly is QuotaPoolSnapshot p7)
        {
            var pct = Math.Clamp(p7.RemainingRatio * 100.0, 0.0, 100.0);
            Txt7dPct.Text = $"{(int)Math.Round(pct, MidpointRounding.AwayFromZero)}%";
            Col7dFill.Width = new GridLength(pct, GridUnitType.Star);
            Col7dEmpty.Width = new GridLength(Math.Max(0.0, 100.0 - pct), GridUnitType.Star);
            Fill7d.Background = _palette.GetFillBrush(p7.RemainingRatio);
        }
        else
        {
            Txt7dPct.Text = "--%";
            Col7dFill.Width = new GridLength(0, GridUnitType.Star);
            Col7dEmpty.Width = new GridLength(100, GridUnitType.Star);
            Fill7d.Background = _palette.FillHealthy;
        }

        UpdatePacingTicks();
    }

    private void UpdatePacingTicks()
    {
        UpdateSinglePacingTick(
            pool: _snapshot.FiveHourly,
            totalWindowSeconds: FiveHourWindowSeconds,
            host: PacingTick5hHost,
            leftCol: Col5hTickLeft,
            rightCol: Col5hTickRight);

        UpdateSinglePacingTick(
            pool: _snapshot.Weekly,
            totalWindowSeconds: WeeklyWindowSeconds,
            host: PacingTick7dHost,
            leftCol: Col7dTickLeft,
            rightCol: Col7dTickRight);
    }

    private void UpdateSinglePacingTick(
        QuotaPoolSnapshot? pool,
        double totalWindowSeconds,
        FrameworkElement host,
        System.Windows.Controls.ColumnDefinition leftCol,
        System.Windows.Controls.ColumnDefinition rightCol)
    {
        if (!_config.ShowPacingTick ||
            _snapshot.Status == QuotaStateStatus.LoginRequired ||
            pool?.WindowRefreshesAtLocal is not DateTimeOffset resetLocal)
        {
            host.Visibility = Visibility.Collapsed;
            return;
        }

        var remainingSeconds = (resetLocal.ToUniversalTime() - DateTimeOffset.UtcNow).TotalSeconds;
        var expectedRemaining = Math.Clamp(remainingSeconds / totalWindowSeconds, 0.0, 1.0);
        if (expectedRemaining <= 0.03 || expectedRemaining >= 0.97)
        {
            host.Visibility = Visibility.Collapsed;
            return;
        }

        leftCol.Width = new GridLength(expectedRemaining, GridUnitType.Star);
        rightCol.Width = new GridLength(1.0 - expectedRemaining, GridUnitType.Star);
        host.Visibility = Visibility.Visible;
    }

    private void InstallWinEventHooks()
    {
        const uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;

        // 待机期仅挂载极低频的全局前台切换钩子，避免全系统鼠标移动/子控件变化频繁唤醒 UI 线程
        if (_foregroundHook == IntPtr.Zero)
        {
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                flags);
        }
    }

    private void EnsureTargetProcessHooks(uint targetPid)
    {
        if (targetPid == 0)
        {
            UninstallTargetProcessHooks();
            return;
        }

        if (targetPid == _hookedTargetPid && _targetProcessHooks.Count > 0)
        {
            return;
        }

        UninstallTargetProcessHooks();

        const uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;
        _hookedTargetPid = targetPid;

        AddTargetHook(NativeMethods.EVENT_SYSTEM_MOVESIZESTART, NativeMethods.EVENT_SYSTEM_MOVESIZEEND, targetPid, flags);
        AddTargetHook(NativeMethods.EVENT_SYSTEM_MINIMIZESTART, NativeMethods.EVENT_SYSTEM_MINIMIZEEND, targetPid, flags);
        AddTargetHook(NativeMethods.EVENT_OBJECT_DESTROY, NativeMethods.EVENT_OBJECT_HIDE, targetPid, flags);
        AddTargetHook(NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, targetPid, flags);
    }

    private void AddTargetHook(uint eventMin, uint eventMax, uint targetPid, uint flags)
    {
        var hook = NativeMethods.SetWinEventHook(
            eventMin,
            eventMax,
            IntPtr.Zero,
            _winEventProc,
            targetPid,
            0,
            flags);

        if (hook != IntPtr.Zero)
        {
            _targetProcessHooks.Add(hook);
        }
    }

    private void UninstallTargetProcessHooks()
    {
        foreach (var hook in _targetProcessHooks)
        {
            NativeMethods.UnhookWinEvent(hook);
        }

        _targetProcessHooks.Clear();
        _hookedTargetPid = 0;
    }

    private void UninstallWinEventHooks()
    {
        UninstallTargetProcessHooks();

        if (_foregroundHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
    }

    private void AttachTargetWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            DetachTargetWindow();
            return;
        }

        var changed = _targetHwnd != hwnd;
        _targetHwnd = hwnd;
        _isGeminiProcessRunning = true;

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        EnsureTargetProcessHooks(pid);
        UpdateRebindTimerInterval();

        if (changed)
        {
            _needsTopmostAssertion = true;
        }
    }

    private void DetachTargetWindow()
    {
        _targetHwnd = IntPtr.Zero;
        _wasGeminiForeground = false;
        UninstallTargetProcessHooks();
        UpdateRebindTimerInterval();
    }

    private void UpdateRebindTimerInterval()
    {
        var desired = _targetHwnd != IntPtr.Zero ? AttachedPollInterval : IdlePollInterval;
        if (_rebindTimer.Interval != desired)
        {
            _rebindTimer.Interval = desired;
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_overlayHwnd == IntPtr.Zero)
        {
            return;
        }

        if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
        {
            if (hwnd != _targetHwnd &&
                GeminiWindowLocator.CanForegroundWindowTakeOver(hwnd, _targetHwnd))
            {
                AttachTargetWindow(hwnd);
            }
            else if (hwnd == _targetHwnd && hwnd != IntPtr.Zero)
            {
                _needsTopmostAssertion = true;
            }

            SyncOverlayVisibilityAndPosition();
            return;
        }

        if (idObject != NativeMethods.OBJID_WINDOW || idChild != NativeMethods.CHILDID_SELF)
        {
            return;
        }

        if (eventType == NativeMethods.EVENT_OBJECT_DESTROY)
        {
            if (hwnd == _targetHwnd)
            {
                DetachTargetWindow();
                HideDetailCardImmediately();
                HideOverlayNative();
                var stillRunning = GeminiWindowLocator.IsGeminiProcessRunning();
                _isGeminiProcessRunning = stillRunning;
                NotifyGeminiState(stillRunning, false);
            }
            return;
        }

        if (eventType == NativeMethods.EVENT_OBJECT_SHOW && _targetHwnd == IntPtr.Zero)
        {
            if (GeminiWindowLocator.IsValidTargetWindow(hwnd) &&
                GeminiWindowLocator.IsTargetDisplayable(hwnd, out _))
            {
                AttachTargetWindow(hwnd);
                SyncOverlayVisibilityAndPosition();
            }
            return;
        }

        if (hwnd != _targetHwnd)
        {
            return;
        }

        if (eventType is NativeMethods.EVENT_SYSTEM_MINIMIZESTART or NativeMethods.EVENT_OBJECT_HIDE)
        {
            _wasGeminiForeground = false;
            HideDetailCardImmediately();
            HideOverlayNative();
            NotifyGeminiState(_isGeminiProcessRunning, false);
            return;
        }

        SyncOverlayVisibilityAndPosition();
    }

    private void RebindAndSync()
    {
        // 已附着态：优先用极轻量的 IsWindow + PID 校验，避免每 600ms 调用 Process.GetProcessesByName 全系统枚举
        if (_targetHwnd != IntPtr.Zero)
        {
            if (NativeMethods.IsWindow(_targetHwnd))
            {
                NativeMethods.GetWindowThreadProcessId(_targetHwnd, out var pid);
                if (pid != 0 && (_hookedTargetPid == 0 || pid == _hookedTargetPid))
                {
                    _isGeminiProcessRunning = true;
                    EnsureTargetProcessHooks(pid);
                    UpdateRebindTimerInterval();

                    if (!GeminiWindowLocator.IsValidTargetWindow(_targetHwnd) ||
                        !GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out _))
                    {
                        var candidate = GeminiWindowLocator.FindMainWindow();
                        if (candidate != IntPtr.Zero && candidate != _targetHwnd)
                        {
                            AttachTargetWindow(candidate);
                        }
                    }

                    SyncOverlayVisibilityAndPosition();
                    return;
                }
            }

            // 原目标句柄已销毁，卸载目标进程钩子并回退检查进程是否完全退出
            DetachTargetWindow();
        }

        // 未附着态（2500ms 兜底轮询）：检查 Gemini 是否启动
        var running = GeminiWindowLocator.IsGeminiProcessRunning();
        _isGeminiProcessRunning = running;

        if (!running)
        {
            HideDetailCardImmediately();
            HideOverlayNative();
            NotifyGeminiState(false, false);
            return;
        }

        var mainHwnd = GeminiWindowLocator.FindMainWindow();
        if (mainHwnd != IntPtr.Zero)
        {
            AttachTargetWindow(mainHwnd);
        }

        SyncOverlayVisibilityAndPosition();
    }

    private void SyncOverlayVisibilityAndPosition()
    {
        if (_overlayHwnd == IntPtr.Zero)
        {
            return;
        }

        if (!GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out var targetBounds))
        {
            _wasGeminiForeground = false;
            CloseContextMenuIfOpen();
            HideDetailCardImmediately();
            HideOverlayNative();
            NotifyGeminiState(_isGeminiProcessRunning, false);
            return;
        }

        var foreground = NativeMethods.GetForegroundWindow();
        var isGeminiFg = foreground == _targetHwnd;
        var isOwnMenuFg = _isContextMenuOpen && IsOwnMenuPopupHandle(foreground);
        if (isGeminiFg && !_wasGeminiForeground)
        {
            _needsTopmostAssertion = true;
        }

        _wasGeminiForeground = isGeminiFg;

        var allowInteractiveException = _isDragging || isOwnMenuFg;
        var shouldShow = !_isHiddenByUser && (isGeminiFg || allowInteractiveException);

        NotifyGeminiState(true, isGeminiFg);

        if (!shouldShow)
        {
            CloseContextMenuIfOpen();
            HideDetailCardImmediately();
            HideOverlayNative();
            return;
        }

        ApplyOverlayPosition(targetBounds);
        ShowOverlayNative();

        // 若详情浮卡当前可见，随主窗移动实时同步其相对位置
        if (_detailCard.IsCardVisible)
        {
            if (NativeMethods.GetWindowRect(_overlayHwnd, out var pillRect))
            {
                _detailCard.PositionAndShowAbove(pillRect, GetTargetScale(_targetHwnd));
            }
        }
    }

    private void NotifyGeminiState(bool isRunning, bool isForeground)
    {
        if (_hasReportedGeminiState &&
            _lastReportedRunning == isRunning &&
            _lastReportedForeground == isForeground)
        {
            return;
        }

        _hasReportedGeminiState = true;
        _lastReportedRunning = isRunning;
        _lastReportedForeground = isForeground;
        _onGeminiStateChanged(isRunning, isForeground);
    }

    private void ApplyOverlayPosition(NativeMethods.RECT targetBounds)
    {
        var scale = GetTargetScale(_targetHwnd);
        var (overlayWidthPx, overlayHeightPx) = GetOverlayPhysicalSize(scale);

        var maxOffsetXDip = Math.Max(0.0, (targetBounds.Width - overlayWidthPx) / scale);
        var maxOffsetYDip = Math.Max(0.0, (targetBounds.Height - overlayHeightPx) / scale);

        var clampedX = Math.Clamp(_config.OffsetXFromLeftDip, 0.0, maxOffsetXDip);
        var clampedY = Math.Clamp(_config.OffsetYFromBottomDip, 0.0, maxOffsetYDip);

        int x;
        int y;
        switch (_config.NormalizedAnchorPreset)
        {
            case OverlayConfig.AnchorTopLeft:
                x = targetBounds.Left + (int)Math.Round(clampedX * scale);
                y = targetBounds.Top + (int)Math.Round(clampedY * scale);
                break;
            case OverlayConfig.AnchorTopRight:
                x = targetBounds.Right - (int)Math.Round(clampedX * scale) - overlayWidthPx;
                y = targetBounds.Top + (int)Math.Round(clampedY * scale);
                break;
            default:
                x = targetBounds.Left + (int)Math.Round(clampedX * scale);
                y = targetBounds.Bottom - (int)Math.Round(clampedY * scale) - overlayHeightPx;
                break;
        }

        x = Math.Clamp(x, targetBounds.Left, Math.Max(targetBounds.Left, targetBounds.Right - overlayWidthPx));
        y = Math.Clamp(y, targetBounds.Top, Math.Max(targetBounds.Top, targetBounds.Bottom - overlayHeightPx));

        // 钳制到显示器工作区 rcWork，避免 Gemini 拖至屏幕底边时微胶囊覆盖 Windows 任务栏
        if (NativeMethods.TryGetWorkAreaForRect(targetBounds, out var workArea))
        {
            var minX = Math.Max(targetBounds.Left, workArea.Left);
            var maxX = Math.Min(targetBounds.Right - overlayWidthPx, workArea.Right - overlayWidthPx);
            x = maxX >= minX
                ? Math.Clamp(x, minX, maxX)
                : Math.Clamp(x, workArea.Left, Math.Max(workArea.Left, workArea.Right - overlayWidthPx));

            var minY = Math.Max(targetBounds.Top, workArea.Top);
            var maxY = Math.Min(targetBounds.Bottom - overlayHeightPx, workArea.Bottom - overlayHeightPx);
            y = maxY >= minY
                ? Math.Clamp(y, minY, maxY)
                : Math.Clamp(y, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - overlayHeightPx));
        }

        // 坐标、尺寸与可见性未变化且无需重新声明置顶时，跳过重复 SetWindowPos，避免周期性穿透其他置顶工具窗
        var sameGeometry =
            _wasOverlayVisibleAtLastPos &&
            _isOverlayVisible &&
            x == _lastWinX &&
            y == _lastWinY &&
            overlayWidthPx == _lastWinW &&
            overlayHeightPx == _lastWinH;

        if (sameGeometry && !_needsTopmostAssertion)
        {
            return;
        }

        _isApplyingPosition = true;
        _dpiChangedDuringPosition = false;
        try
        {
            NativeMethods.SetWindowPos(
                _overlayHwnd,
                NativeMethods.HWND_TOPMOST,
                x,
                y,
                0,
                0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

            if (_dpiChangedDuringPosition)
            {
                NativeMethods.SetWindowPos(
                    _overlayHwnd,
                    NativeMethods.HWND_TOPMOST,
                    x,
                    y,
                    0,
                    0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }

            _lastWinX = x;
            _lastWinY = y;
            _lastWinW = overlayWidthPx;
            _lastWinH = overlayHeightPx;
            _wasOverlayVisibleAtLastPos = true;
            _needsTopmostAssertion = false;
        }
        finally
        {
            _isApplyingPosition = false;
        }
    }

    private (int WidthPx, int HeightPx) GetOverlayPhysicalSize(double targetScale)
    {
        // 优先基于微胶囊固定逻辑尺寸乘以目标屏幕缩放比计算，避免跨异构 DPI 显示器瞬间读取旧屏幕物理尺寸导致偏移
        var safeScale = targetScale > 0 ? targetScale : 1.0;
        var dipW = PillRoot.Width > 0 && !double.IsNaN(PillRoot.Width)
            ? PillRoot.Width
            : (ActualWidth > 0 ? ActualWidth : PillWidthDip);
        var dipH = PillRoot.Height > 0 && !double.IsNaN(PillRoot.Height)
            ? PillRoot.Height
            : (ActualHeight > 0 ? ActualHeight : PillHeightDip);

        return (
            Math.Max(1, (int)Math.Round(dipW * safeScale)),
            Math.Max(1, (int)Math.Round(dipH * safeScale)));
    }

    private static double GetTargetScale(IntPtr targetHwnd)
    {
        var dpi = targetHwnd != IntPtr.Zero ? NativeMethods.GetDpiForWindow(targetHwnd) : 96u;
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private void ShowOverlayNative()
    {
        if (_overlayHwnd == IntPtr.Zero || _isOverlayVisible)
        {
            return;
        }

        NativeMethods.ShowWindow(_overlayHwnd, NativeMethods.SW_SHOWNOACTIVATE);
        _isOverlayVisible = true;
    }

    private void HideOverlayNative(bool force = false)
    {
        CloseContextMenuIfOpen();
        _isPillPointerHovered = false;
        UpdatePillBackdropVisual(animate: false);

        if (_overlayHwnd == IntPtr.Zero || (!force && !_isOverlayVisible))
        {
            return;
        }

        NativeMethods.ShowWindow(_overlayHwnd, NativeMethods.SW_HIDE);
        _isOverlayVisible = false;
        _wasOverlayVisibleAtLastPos = false;
        _needsTopmostAssertion = true;
    }

    // ===== 方案 A 悬停详情浮卡：150ms 弹出 + 35ms 联合命中 + 150ms 延迟触发 100ms 淡出 =====

    private void DetailCard_CardFullyHidden()
    {
        _hoverCheckTimer.Stop();
        _hoverHideTimer.Stop();
        _postRefreshHideTimer.Stop();
        UpdatePillBackdropVisual(animate: true);
    }

    private void DetailCard_RefreshingStateChanged(bool isRefreshing)
    {
        // 仅在浮卡已打开时生效；后台静默刷新绝不主动弹出浮卡
        if (!_detailCard.IsCardVisible)
        {
            return;
        }

        if (isRefreshing)
        {
            // 刷新期间锁定保持显示，暂停移出隐藏计时器
            _hoverHideTimer.Stop();
            _postRefreshHideTimer.Stop();
            if (_detailCard.IsFadingOut)
            {
                _detailCard.CancelFadeOutAndRestore();
            }
            return;
        }

        // 刷新结束：若光标不在联合命中区内，启动 800ms 读数缓冲后再常规淡出
        if (!IsCursorInsidePillOrCardRegion())
        {
            _hoverHideTimer.Stop();
            _postRefreshHideTimer.Stop();
            _postRefreshHideTimer.Start();
        }
    }

    private void PillRoot_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isPillPointerHovered = true;
        UpdatePillBackdropVisual(animate: true);

        if (_isDragging || _isContextMenuOpen || _isHiddenByUser || !_isOverlayVisible)
        {
            return;
        }

        _hoverHideTimer.Stop();
        _postRefreshHideTimer.Stop();

        if (_detailCard.IsCardVisible)
        {
            if (_detailCard.IsFadingOut)
            {
                // 淡出中途鼠标移回微胶囊：立即打断淡出并丝滑接续淡入
                _detailCard.CancelFadeOutAndRestore();
            }
            return;
        }

        _hoverShowTimer.Stop();
        _hoverShowTimer.Start();
    }

    private void PillRoot_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isPillPointerHovered = false;
        UpdatePillBackdropVisual(animate: true);
    }

    private void HoverShowTimer_Tick(object? sender, EventArgs e)
    {
        _hoverShowTimer.Stop();

        if (_isDragging || _isContextMenuOpen || _isHiddenByUser || !_isOverlayVisible)
        {
            return;
        }

        if (!GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out _) ||
            NativeMethods.GetForegroundWindow() != _targetHwnd)
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out var pt) ||
            !NativeMethods.GetWindowRect(_overlayHwnd, out var pillRect) ||
            !pillRect.Contains(pt))
        {
            return;
        }

        _detailCard.PositionAndShowAbove(pillRect, GetTargetScale(_targetHwnd));
        UpdatePillBackdropVisual(animate: true);
        _hoverHideTimer.Stop();
        _hoverCheckTimer.Start();
    }

    private void HoverCheckTimer_Tick(object? sender, EventArgs e)
    {
        if (!_detailCard.IsCardVisible)
        {
            _hoverCheckTimer.Stop();
            _hoverHideTimer.Stop();
            return;
        }

        // 即时隐藏例外：失去前台、最小化、关闭或开始拖动/右键菜单（刷新期间同样 0ms 即时隐藏）
        if (_isDragging ||
            _isContextMenuOpen ||
            _isHiddenByUser ||
            !_isOverlayVisible ||
            !GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out _) ||
            NativeMethods.GetForegroundWindow() != _targetHwnd)
        {
            HideDetailCardImmediately();
            return;
        }

        // 刷新期间保持浮卡持续显示，暂停移出隐藏
        if (_detailCard.IsRefreshing)
        {
            _hoverHideTimer.Stop();
            _postRefreshHideTimer.Stop();
            if (_detailCard.IsFadingOut)
            {
                _detailCard.CancelFadeOutAndRestore();
            }
            return;
        }

        if (IsCursorInsidePillOrCardRegion())
        {
            if (_hoverHideTimer.IsEnabled)
            {
                _hoverHideTimer.Stop();
            }

            if (_postRefreshHideTimer.IsEnabled)
            {
                // 800ms 读数缓冲内光标重新移入：取消 800ms 计时，恢复常规 150ms 移出逻辑
                _postRefreshHideTimer.Stop();
            }

            if (_detailCard.IsFadingOut)
            {
                // 淡出中途鼠标重新移入胶囊或浮卡：立即取消隐藏并接续淡入
                _detailCard.CancelFadeOutAndRestore();
            }
        }
        else
        {
            if (!_hoverHideTimer.IsEnabled && !_postRefreshHideTimer.IsEnabled && !_detailCard.IsFadingOut)
            {
                _hoverHideTimer.Start();
            }
        }
    }

    private void HoverHideTimer_Tick(object? sender, EventArgs e)
    {
        _hoverHideTimer.Stop();

        if (_detailCard.IsRefreshing || IsCursorInsidePillOrCardRegion())
        {
            return;
        }

        // 启动 100ms 轻柔淡出动画；期间保持 35ms 命中检测以便中途移回时无缝打断恢复
        _detailCard.HideCardWithFadeOut();
    }

    private void PostRefreshHideTimer_Tick(object? sender, EventArgs e)
    {
        _postRefreshHideTimer.Stop();

        if (!_detailCard.IsCardVisible || _detailCard.IsRefreshing || IsCursorInsidePillOrCardRegion())
        {
            return;
        }

        _detailCard.HideCardWithFadeOut();
    }

    private bool IsCursorInsidePillOrCardRegion()
    {
        if (!NativeMethods.GetCursorPos(out var pt))
        {
            return false;
        }

        if (_overlayHwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(_overlayHwnd, out var pillRect))
        {
            return false;
        }

        if (pillRect.Contains(pt))
        {
            return true;
        }

        var scale = GetTargetScale(_targetHwnd);
        if (!_detailCard.TryGetVisualBoundsPx(scale, out var cardRect))
        {
            return false;
        }

        if (cardRect.Contains(pt))
        {
            return true;
        }

        // 胶囊与浮卡之间的 8 DIP 过渡缝隙命中区，避免鼠标上移途中误判离开
        var bridgeLeft = Math.Min(pillRect.Left, cardRect.Left);
        var bridgeRight = Math.Max(pillRect.Right, cardRect.Right);
        var bridgeTop = Math.Min(pillRect.Bottom, cardRect.Bottom);
        var bridgeBottom = Math.Max(pillRect.Top, cardRect.Top);

        var bridgeRect = new NativeMethods.RECT
        {
            Left = bridgeLeft,
            Top = Math.Min(bridgeTop, bridgeBottom),
            Right = bridgeRight,
            Bottom = Math.Max(bridgeTop, bridgeBottom)
        };

        return bridgeRect.Contains(pt);
    }

    private void HideDetailCardImmediately()
    {
        StopAllHoverTimers();
        _detailCard.HideCardNative();
    }

    private void StopAllHoverTimers()
    {
        _hoverShowTimer.Stop();
        _hoverCheckTimer.Stop();
        _hoverHideTimer.Stop();
        _postRefreshHideTimer.Stop();
    }

    // ===== Alt + 左键无抖动拖动微调 =====

    private void PillRoot_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != ModifierKeys.Alt)
        {
            return;
        }

        if (!GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out var targetBounds))
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out var cursorPx))
        {
            return;
        }

        CloseContextMenuIfOpen();
        HideDetailCardImmediately();

        _isDragging = true;
        UpdatePillBackdropVisual(animate: true);
        _dragStartCursorPx = cursorPx;
        _dragScale = GetTargetScale(_targetHwnd);
        var (overlayWidthPx, overlayHeightPx) = GetOverlayPhysicalSize(_dragScale);
        var maxOffsetXDip = Math.Max(0.0, (targetBounds.Width - overlayWidthPx) / _dragScale);
        var maxOffsetYDip = Math.Max(0.0, (targetBounds.Height - overlayHeightPx) / _dragScale);
        _dragStartOffsetXDip = Math.Clamp(_config.OffsetXFromLeftDip, 0.0, maxOffsetXDip);
        _dragStartOffsetYDip = Math.Clamp(_config.OffsetYFromBottomDip, 0.0, maxOffsetYDip);

        PillRoot.CaptureMouse();
        e.Handled = true;
    }

    private void PillRoot_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDragAndSave();
            return;
        }

        if (!GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out var targetBounds))
        {
            FinishDragAndSave();
            return;
        }

        if (!NativeMethods.GetCursorPos(out var currentCursorPx))
        {
            return;
        }

        var dxDip = (currentCursorPx.X - _dragStartCursorPx.X) / _dragScale;
        var dyDip = (currentCursorPx.Y - _dragStartCursorPx.Y) / _dragScale;

        double rawX;
        double rawY;
        switch (_config.NormalizedAnchorPreset)
        {
            case OverlayConfig.AnchorTopLeft:
                rawX = _dragStartOffsetXDip + dxDip;
                rawY = _dragStartOffsetYDip + dyDip;
                break;
            case OverlayConfig.AnchorTopRight:
                rawX = _dragStartOffsetXDip - dxDip;
                rawY = _dragStartOffsetYDip + dyDip;
                break;
            default:
                rawX = _dragStartOffsetXDip + dxDip;
                rawY = _dragStartOffsetYDip - dyDip;
                break;
        }

        var (overlayWidthPx, overlayHeightPx) = GetOverlayPhysicalSize(_dragScale);
        var maxOffsetXDip = Math.Max(0.0, (targetBounds.Width - overlayWidthPx) / _dragScale);
        var maxOffsetYDip = Math.Max(0.0, (targetBounds.Height - overlayHeightPx) / _dragScale);

        _config.OffsetXFromLeftDip = Math.Clamp(rawX, 0.0, maxOffsetXDip);
        _config.OffsetYFromBottomDip = Math.Clamp(rawY, 0.0, maxOffsetYDip);

        ApplyOverlayPosition(targetBounds);
        e.Handled = true;
    }

    private void PillRoot_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        FinishDragAndSave();
        e.Handled = true;
    }

    private void PillRoot_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isDragging)
        {
            FinishDragAndSave();
        }
    }

    private void FinishDragAndSave()
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        UpdatePillBackdropVisual(animate: true);
        if (PillRoot.IsMouseCaptured)
        {
            PillRoot.ReleaseMouseCapture();
        }

        _config.Save();
        SyncOverlayVisibilityAndPosition();
    }

    // ===== 右键菜单交互（方案 1 锚定胶囊正上方 + 双主题动效 + 不激活微胶囊前提下外部点击与 Esc 即时关闭） =====

    private System.Windows.Controls.Primitives.CustomPopupPlacement[] PlacePillContextMenu(
        System.Windows.Size popupSize,
        System.Windows.Size targetSize,
        System.Windows.Point offset)
    {
        // CustomPopupPlacementCallback 坐标单位与 targetSize 一致（WPF PerMonitorV2 下为物理像素），
        // 通过 targetSize / PillWidthDip 自适应提取单位缩放比，保证多屏异构 DPI 严丝合缝
        var unitScale = targetSize.Width > 0 ? (targetSize.Width / PillWidthDip) : GetTargetScale(_targetHwnd);
        var shadowUnits = MenuShadowMarginDip * unitScale;
        var gapUnits = MenuGapFromPillDip * unitScale;
        var edgePadUnits = 6.0 * unitScale;

        var visualWidth = Math.Max(1.0, popupSize.Width - (shadowUnits * 2.0));
        var visualHeight = Math.Max(1.0, popupSize.Height - (shadowUnits * 2.0));

        // 默认可见左边缘与微胶囊左边缘对齐、可见底边位于微胶囊顶边上方 7 DIP
        var popupX = -shadowUnits;
        var openBelow = false;

        if (_overlayHwnd != IntPtr.Zero &&
            NativeMethods.GetWindowRect(_overlayHwnd, out var pillRectPx) &&
            pillRectPx.Width > 0 &&
            NativeMethods.TryGetWorkAreaForRect(pillRectPx, out var workArea))
        {
            var screenToUnit = targetSize.Width / pillRectPx.Width;
            var workLeft = workArea.Left * screenToUnit;
            var workTop = workArea.Top * screenToUnit;
            var workRight = workArea.Right * screenToUnit;
            var workBottom = workArea.Bottom * screenToUnit;
            var pillLeft = pillRectPx.Left * screenToUnit;
            var pillTop = pillRectPx.Top * screenToUnit;
            var pillBottom = pillRectPx.Bottom * screenToUnit;

            // 左右防裁切钳制在当前显示器工作区内
            var desiredVisualLeft = pillLeft;
            var maxVisualLeft = Math.Max(workLeft + edgePadUnits, workRight - visualWidth - edgePadUnits);
            var clampedVisualLeft = Math.Clamp(desiredVisualLeft, workLeft + edgePadUnits, maxVisualLeft);
            popupX = (clampedVisualLeft - pillLeft) - shadowUnits;

            // 顶部空间不足且下方空间充足时，自动翻转至微胶囊正下方（保持同等 7 DIP 视觉净间距）
            var canFitAbove = (pillTop - gapUnits - visualHeight) >= (workTop + edgePadUnits);
            var canFitBelow = (pillBottom + gapUnits + visualHeight) <= (workBottom - edgePadUnits);
            if (!canFitAbove && canFitBelow)
            {
                openBelow = true;
            }
        }

        _isMenuOpenedBelow = openBelow;

        var popupY = openBelow
            ? (targetSize.Height + gapUnits) - shadowUnits
            : -(popupSize.Height - shadowUnits) - gapUnits;

        return
        [
            new System.Windows.Controls.Primitives.CustomPopupPlacement(
                new System.Windows.Point(popupX, popupY),
                System.Windows.Controls.Primitives.PopupPrimaryAxis.None)
        ];
    }

    private void PillContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        _isContextMenuOpen = true;
        UpdatePillBackdropVisual(animate: true);
        HideDetailCardImmediately();
        _onMenuOpening();
        PlayContextMenuOpenAnimation();
        StartMenuDismissMonitors();
    }

    private void PillContextMenu_Closed(object sender, RoutedEventArgs e)
    {
        _isContextMenuOpen = false;
        UpdatePillBackdropVisual(animate: true);
        ResetContextMenuAnimation();
        StopMenuDismissMonitors();
        SyncOverlayVisibilityAndPosition();
    }

    private void PlayContextMenuOpenAnimation()
    {
        _menuAnimGeneration++;
        PillContextMenu.ApplyTemplate();

        if (PillContextMenu.Template?.FindName("PART_MenuAnimHost", PillContextMenu) is not FrameworkElement animHost ||
            PillContextMenu.Template?.FindName("PART_MenuTranslate", PillContextMenu) is not TranslateTransform translate)
        {
            return;
        }

        var fromY = _isMenuOpenedBelow ? -4.0 : 4.0;
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        animHost.BeginAnimation(OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        animHost.Opacity = 0.0;
        translate.Y = fromY;

        var opacityAnim = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = MenuOpenAnimDuration,
            EasingFunction = easeOut
        };
        var translateAnim = new DoubleAnimation
        {
            From = fromY,
            To = 0.0,
            Duration = MenuOpenAnimDuration,
            EasingFunction = easeOut
        };

        animHost.BeginAnimation(OpacityProperty, opacityAnim, HandoffBehavior.SnapshotAndReplace);
        translate.BeginAnimation(TranslateTransform.YProperty, translateAnim, HandoffBehavior.SnapshotAndReplace);
    }

    private void ResetContextMenuAnimation()
    {
        _menuAnimGeneration++;

        if (PillContextMenu.Template?.FindName("PART_MenuAnimHost", PillContextMenu) is FrameworkElement animHost)
        {
            animHost.BeginAnimation(OpacityProperty, null);
            animHost.Opacity = 0.0;
        }

        if (PillContextMenu.Template?.FindName("PART_MenuTranslate", PillContextMenu) is TranslateTransform translate)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = _isMenuOpenedBelow ? -4.0 : 4.0;
        }
    }

    private void CloseContextMenuIfOpen()
    {
        if (PillContextMenu.IsOpen)
        {
            PillContextMenu.IsOpen = false;
        }
        else if (_isContextMenuOpen)
        {
            _isContextMenuOpen = false;
            StopMenuDismissMonitors();
        }
    }

    private void StartMenuDismissMonitors()
    {
        InstallMenuMouseHook();
        _wasEscapePressed = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_ESCAPE) & 0x8000) != 0;
        _menuEscPollTimer.Start();
    }

    private void StopMenuDismissMonitors()
    {
        _menuEscPollTimer.Stop();
        _wasEscapePressed = false;
        UninstallMenuMouseHook();
    }

    private void InstallMenuMouseHook()
    {
        if (_menuMouseHook != IntPtr.Zero)
        {
            return;
        }

        var hMod = NativeMethods.GetModuleHandle(null);
        _menuMouseHook = NativeMethods.SetWindowsHookEx(
            NativeMethods.WH_MOUSE_LL,
            _menuMouseHookProc,
            hMod,
            0);
    }

    private void UninstallMenuMouseHook()
    {
        if (_menuMouseHook == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.UnhookWindowsHookEx(_menuMouseHook);
        _menuMouseHook = IntPtr.Zero;
    }

    private IntPtr MenuMouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && _isContextMenuOpen)
            {
                var msg = wParam.ToInt32();
                if (msg is NativeMethods.WM_LBUTTONDOWN
                    or NativeMethods.WM_RBUTTONDOWN
                    or NativeMethods.WM_MBUTTONDOWN
                    or NativeMethods.WM_NCLBUTTONDOWN
                    or NativeMethods.WM_NCRBUTTONDOWN)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    if (!IsPointInsideOwnMenuPopup(info.pt))
                    {
                        Dispatcher.BeginInvoke(CloseContextMenuIfOpen);
                    }
                }
            }
        }
        catch
        {
            // 低级鼠标钩子绝不抛异常，避免影响系统鼠标消息链
        }

        return NativeMethods.CallNextHookEx(_menuMouseHook, nCode, wParam, lParam);
    }

    private void MenuEscPollTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isContextMenuOpen || !PillContextMenu.IsOpen)
        {
            StopMenuDismissMonitors();
            return;
        }

        var isEscapeDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_ESCAPE) & 0x8000) != 0;
        if (isEscapeDown && !_wasEscapePressed)
        {
            _wasEscapePressed = true;
            CloseContextMenuIfOpen();
            return;
        }

        _wasEscapePressed = isEscapeDown;
    }

    private bool IsPointInsideOwnMenuPopup(NativeMethods.POINT pt)
    {
        var hitHwnd = NativeMethods.WindowFromPoint(pt);
        if (hitHwnd == IntPtr.Zero)
        {
            return false;
        }

        var rootHwnd = NativeMethods.GetAncestor(hitHwnd, NativeMethods.GA_ROOT);
        if (rootHwnd == IntPtr.Zero)
        {
            rootHwnd = hitHwnd;
        }

        if (!IsOwnMenuPopupHandle(rootHwnd))
        {
            return false;
        }

        // 精确排除 10 DIP 透明/阴影外缘：仅点击到主菜单或二级子菜单可见卡片本体内才视为菜单内部点击
        if (HwndSource.FromHwnd(rootHwnd)?.RootVisual is Visual rootVisual &&
            FindMenuCardBorder(rootVisual) is FrameworkElement cardBorder &&
            cardBorder.ActualWidth > 0 &&
            cardBorder.ActualHeight > 0)
        {
            try
            {
                var topLeft = cardBorder.PointToScreen(new System.Windows.Point(0, 0));
                var bottomRight = cardBorder.PointToScreen(
                    new System.Windows.Point(cardBorder.ActualWidth, cardBorder.ActualHeight));

                var cardRect = new NativeMethods.RECT
                {
                    Left = (int)Math.Round(topLeft.X),
                    Top = (int)Math.Round(topLeft.Y),
                    Right = (int)Math.Round(bottomRight.X),
                    Bottom = (int)Math.Round(bottomRight.Y)
                };

                if (cardRect.Width > 0 && cardRect.Height > 0)
                {
                    return cardRect.Contains(pt);
                }
            }
            catch
            {
                // 视觉树瞬态异常时回退下方几何收缩判定
            }
        }

        if (NativeMethods.GetWindowRect(rootHwnd, out var winRect) && winRect.Width > 0 && winRect.Height > 0)
        {
            var dpi = NativeMethods.GetDpiForWindow(rootHwnd);
            var scale = dpi > 0 ? dpi / 96.0 : GetTargetScale(_targetHwnd);
            var shadowPx = (int)Math.Round(MenuShadowMarginDip * scale);
            var insetRect = new NativeMethods.RECT
            {
                Left = winRect.Left + shadowPx,
                Top = winRect.Top + shadowPx,
                Right = Math.Max(winRect.Left + shadowPx, winRect.Right - shadowPx),
                Bottom = Math.Max(winRect.Top + shadowPx, winRect.Bottom - shadowPx)
            };
            return insetRect.Contains(pt);
        }

        return true;
    }

    private static FrameworkElement? FindMenuCardBorder(DependencyObject root)
    {
        if (root is FrameworkElement fe &&
            (string.Equals(fe.Name, "PART_MenuCardBorder", StringComparison.Ordinal) ||
             string.Equals(fe.Name, "SubmenuCardBorder", StringComparison.Ordinal)))
        {
            return fe;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindMenuCardBorder(VisualTreeHelper.GetChild(root, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private bool IsOwnMenuPopupHandle(IntPtr rootHwnd)
    {
        if (rootHwnd == IntPtr.Zero || rootHwnd == _overlayHwnd)
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(rootHwnd, out var pid);
        if (pid != (uint)Environment.ProcessId)
        {
            return false;
        }

        if (HwndSource.FromHwnd(rootHwnd)?.RootVisual is not Visual rootVisual || rootVisual is Window)
        {
            return false;
        }

        // WPF ContextMenu 及其「外观主题」等二级子菜单均承载在独立顶层 PopupRoot 弹窗中
        if (string.Equals(rootVisual.GetType().Name, "PopupRoot", StringComparison.Ordinal))
        {
            return true;
        }

        return ContainsMenuVisual(rootVisual);
    }

    private static bool ContainsMenuVisual(DependencyObject root)
    {
        if (root is System.Windows.Controls.ContextMenu
            or System.Windows.Controls.Primitives.MenuBase
            or System.Windows.Controls.MenuItem
            or System.Windows.Controls.Primitives.Popup)
        {
            return true;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (ContainsMenuVisual(child))
            {
                return true;
            }
        }

        return false;
    }

    private void MenuRefresh_Click(object sender, RoutedEventArgs e) => _onManualRefresh();

    private void MenuToggleVisible_Click(object sender, RoutedEventArgs e) => _onTogglePillVisibility();

    private void MenuThemeSystem_Click(object sender, RoutedEventArgs e) => _onSelectTheme(ThemePreference.System);

    private void MenuThemeLight_Click(object sender, RoutedEventArgs e) => _onSelectTheme(ThemePreference.Light);

    private void MenuThemeDark_Click(object sender, RoutedEventArgs e) => _onSelectTheme(ThemePreference.Dark);

    private void MenuAccentBlue_Click(object sender, RoutedEventArgs e) => _onSelectAccentPreset(OverlayConfig.AccentBlue);

    private void MenuAccentSlate_Click(object sender, RoutedEventArgs e) => _onSelectAccentPreset(OverlayConfig.AccentSlate);

    private void MenuAccentMint_Click(object sender, RoutedEventArgs e) => _onSelectAccentPreset(OverlayConfig.AccentMint);

    private void MenuAccentClassic_Click(object sender, RoutedEventArgs e) => _onSelectAccentPreset(OverlayConfig.AccentClassic);

    private void MenuAnchorBottomLeft_Click(object sender, RoutedEventArgs e) => _onSelectAnchorPreset(OverlayConfig.AnchorBottomLeft);

    private void MenuAnchorTopLeft_Click(object sender, RoutedEventArgs e) => _onSelectAnchorPreset(OverlayConfig.AnchorTopLeft);

    private void MenuAnchorTopRight_Click(object sender, RoutedEventArgs e) => _onSelectAnchorPreset(OverlayConfig.AnchorTopRight);

    private void MenuPacingTick_Click(object sender, RoutedEventArgs e) => _onTogglePacingTick(MenuPacingTickItem.IsChecked);

    private void MenuNotifyReset_Click(object sender, RoutedEventArgs e) => _onToggleNotifyReset(MenuNotifyResetItem.IsChecked);

    private void MenuLogin_Click(object sender, RoutedEventArgs e) => _onOpenLogin();

    private void MenuResetPosition_Click(object sender, RoutedEventArgs e) => ResetToDefaultPosition();

    private void MenuStartup_Click(object sender, RoutedEventArgs e) => _onToggleStartup(MenuStartupItem.IsChecked);

    private void MenuUpdate_Click(object sender, RoutedEventArgs e) => _onOpenUpdateRelease();

    private void MenuExit_Click(object sender, RoutedEventArgs e) => _onExitRequested();
}
