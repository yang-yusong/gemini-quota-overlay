using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace GeminiQuotaOverlay;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\GeminiQuotaOverlay_SingleInstance";

    private Mutex? _singleInstanceMutex;
    private OverlayConfig _config = null!;
    private ThemeService? _themeService;
    private HiddenQuotaEngine? _quotaEngine;
    private UpdateChecker? _updateChecker;
    private DetailCardWindow? _detailCard;
    private OverlayWindow? _overlayWindow;
    private TrayHost? _trayHost;
    private LoginWindow? _activeLoginWindow;
    private DispatcherTimer? _localTickTimer;
    private DispatcherTimer? _firstRunHintTimer;

    private bool _isGeminiRunning;
    private bool _isHiddenByUser;
    private bool _isStartupEnabled;
    private bool _firstRunHintShown;
    private bool _isExiting;
    private AvailableUpdateInfo? _availableUpdate;
    private double? _prevObserved5hRatio;
    private double? _prevObserved7dRatio;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 单实例互斥锁：防止多次双击产生多个微胶囊
        _singleInstanceMutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        DispatcherUnhandledException += App_DispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        SessionEnding += App_SessionEnding;

        _config = OverlayConfig.Load();
        _isStartupEnabled = StartupManager.IsEnabled();
        _themeService = new ThemeService(_config.ThemePreference, _config.NormalizedAccentPreset);
        _themeService.PaletteChanged += OnThemePaletteChanged;

        _quotaEngine = new HiddenQuotaEngine(Dispatcher, _config.EffectiveUsageUrl);
        _quotaEngine.SnapshotChanged += OnQuotaSnapshotChanged;

        _detailCard = new DetailCardWindow(OnDetailCardManualRefresh);

        _overlayWindow = new OverlayWindow(
            config: _config,
            detailCard: _detailCard,
            onGeminiStateChanged: OnGeminiStateChanged,
            onMenuOpening: RefreshStartupStateAndSyncMenus,
            onManualRefresh: () => OnMenuManualRefresh(),
            onTogglePillVisibility: OnTogglePillVisibility,
            onSelectTheme: OnSelectTheme,
            onSelectAccentPreset: OnSelectAccentPreset,
            onSelectAnchorPreset: OnSelectAnchorPreset,
            onTogglePacingTick: OnTogglePacingTick,
            onToggleNotifyReset: OnToggleNotifyReset,
            onOpenLogin: OnOpenLoginWindow,
            onToggleStartup: OnToggleStartup,
            onOpenUpdateRelease: OnOpenUpdateRelease,
            onExitRequested: ExitApplication);

        _trayHost = new TrayHost(
            onMenuOpening: () => Dispatcher.Invoke(RefreshStartupStateAndSyncMenus),
            onDoubleClick: () => Dispatcher.Invoke(OnTrayDoubleClick),
            onManualRefresh: () => Dispatcher.Invoke(OnMenuManualRefresh),
            onTogglePillVisibility: () => Dispatcher.Invoke(OnTogglePillVisibility),
            onSelectTheme: pref => Dispatcher.Invoke(() => OnSelectTheme(pref)),
            onSelectAccentPreset: preset => Dispatcher.Invoke(() => OnSelectAccentPreset(preset)),
            onSelectAnchorPreset: preset => Dispatcher.Invoke(() => OnSelectAnchorPreset(preset)),
            onToggleNotifyReset: enable => Dispatcher.Invoke(() => OnToggleNotifyReset(enable)),
            onOpenLogin: () => Dispatcher.Invoke(OnOpenLoginWindow),
            onResetPosition: () => Dispatcher.Invoke(OnResetPosition),
            onToggleStartup: enable => Dispatcher.Invoke(() => OnToggleStartup(enable)),
            onOpenUpdateRelease: () => Dispatcher.Invoke(OnOpenUpdateRelease),
            onExit: () => Dispatcher.Invoke(ExitApplication));

        ApplyPaletteToAll(_themeService.CurrentPalette);
        SyncMenus();

        // 仅用于建立隐藏 HWND 与初始化事件钩子；窗口 Loaded 后立即保持隐藏直到 Gemini 前台可见
        MainWindow = _overlayWindow;
        _detailCard.Show();
        _overlayWindow.Show();

        // 每 60 秒本地刷新托盘悬停倒计时与微胶囊配速刻度（零网络请求）
        _localTickTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(60)
        };
        _localTickTimer.Tick += (_, _) => OnLocalMinuteTick();
        _localTickTimer.Start();

        // 首启零迷茫轻提示：延迟 2 秒检查，仅当尚无数据且未附着可见 Gemini 主窗时提示一次
        _firstRunHintTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _firstRunHintTimer.Tick += FirstRunHintTimer_Tick;
        _firstRunHintTimer.Start();

        // 24h 极克制新版检查（启动延迟 15s 首次静默检查，绝不弹窗）
        _updateChecker = new UpdateChecker();
        _updateChecker.UpdateAvailable += OnUpdateAvailable;
        _updateChecker.Start();
    }

    private void OnLocalMinuteTick()
    {
        if (_isExiting)
        {
            return;
        }

        SyncTrayTooltip();
        _overlayWindow?.RefreshPacingTicks();
    }

    private void FirstRunHintTimer_Tick(object? sender, EventArgs e)
    {
        _firstRunHintTimer?.Stop();

        if (_isExiting || _firstRunHintShown)
        {
            return;
        }

        var snap = _quotaEngine?.CurrentSnapshot ?? QuotaSnapshot.Initial;
        var hasVisibleGemini = _overlayWindow?.HasAttachedVisibleGemini == true;
        if (!snap.HasAnyData && !hasVisibleGemini)
        {
            _firstRunHintShown = true;
            _trayHost?.ShowBalloonTip(
                title: "Gemini 额度",
                text: "已在后台就绪，打开 Gemini 自动贴附；双击托盘可显隐或登录",
                timeoutMs: 4000);
        }
    }

    private void OnUpdateAvailable(AvailableUpdateInfo info)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isExiting)
            {
                return;
            }

            _availableUpdate = info;
            SyncMenus();
        });
    }

    private void OnGeminiStateChanged(bool isRunning, bool isForeground)
    {
        _isGeminiRunning = isRunning;
        _quotaEngine?.UpdateGeminiState(isRunning, isForeground);
        SyncMenus();
    }

    private void OnQuotaSnapshotChanged(QuotaSnapshot snapshot)
    {
        Dispatcher.Invoke(() =>
        {
            CheckAndNotifyQuotaReset(snapshot);
            _overlayWindow?.UpdateSnapshot(snapshot);
            _detailCard?.UpdateSnapshot(snapshot);
            SyncMenus();
        });
    }

    private void CheckAndNotifyQuotaReset(QuotaSnapshot snapshot)
    {
        if (snapshot.Status == QuotaStateStatus.LoginRequired)
        {
            return;
        }

        var reset5h = false;
        if (snapshot.FiveHourly is QuotaPoolSnapshot p5)
        {
            var curr5 = Math.Clamp(p5.RemainingRatio, 0.0, 1.0);
            if (_prevObserved5hRatio is double prev5 &&
                _config.NotifyOnQuotaReset &&
                prev5 < 0.15 &&
                curr5 >= 0.99)
            {
                reset5h = true;
            }

            _prevObserved5hRatio = curr5;
        }

        var reset7d = false;
        if (snapshot.Weekly is QuotaPoolSnapshot p7)
        {
            var curr7 = Math.Clamp(p7.RemainingRatio, 0.0, 1.0);
            if (_prevObserved7dRatio is double prev7 &&
                _config.NotifyOnQuotaReset &&
                prev7 < 0.15 &&
                curr7 >= 0.99)
            {
                reset7d = true;
            }

            _prevObserved7dRatio = curr7;
        }

        if (reset5h && reset7d)
        {
            _trayHost?.ShowBalloonTip("Gemini 额度", "Gemini 5h 与 7d 额度已重置恢复至 100%", 4000);
        }
        else if (reset5h)
        {
            _trayHost?.ShowBalloonTip("Gemini 额度", "Gemini 5h 额度已重置恢复至 100%", 4000);
        }
        else if (reset7d)
        {
            _trayHost?.ShowBalloonTip("Gemini 额度", "Gemini 7d 额度已重置恢复至 100%", 4000);
        }
    }

    private void OnThemePaletteChanged(ThemePalette palette)
    {
        Dispatcher.Invoke(() => ApplyPaletteToAll(palette));
    }

    private void ApplyPaletteToAll(ThemePalette palette)
    {
        _overlayWindow?.ApplyTheme(palette);
        _detailCard?.ApplyTheme(palette);
    }

    private (bool Started, string? Feedback) OnDetailCardManualRefresh()
    {
        if (_quotaEngine is null)
        {
            return (false, null);
        }

        var started = _quotaEngine.RequestManualRefresh(out var feedback);
        return (started, feedback);
    }

    private void OnMenuManualRefresh()
    {
        _quotaEngine?.RequestManualRefresh(out _);
    }

    private void OnTogglePillVisibility()
    {
        _isHiddenByUser = !_isHiddenByUser;
        _overlayWindow?.SetHiddenByUser(_isHiddenByUser);
        SyncMenus();
    }

    private void OnSelectTheme(ThemePreference preference)
    {
        _config.ThemePreference = preference;
        _config.Save();
        _themeService?.SetPreference(preference);
        if (_themeService is not null)
        {
            ApplyPaletteToAll(_themeService.CurrentPalette);
        }
        SyncMenus();
    }

    private void OnSelectAccentPreset(string preset)
    {
        var normalized = OverlayConfig.NormalizeAccentPreset(preset);
        _config.AccentPreset = normalized;
        _config.Save();
        _themeService?.SetAccentPreset(normalized);
        if (_themeService is not null)
        {
            ApplyPaletteToAll(_themeService.CurrentPalette);
        }
        SyncMenus();
    }

    private void OnSelectAnchorPreset(string preset)
    {
        _overlayWindow?.ApplyAnchorPresetAndSync(preset);
        SyncMenus();
    }

    private void OnResetPosition()
    {
        _overlayWindow?.ResetToDefaultPosition();
        SyncMenus();
    }

    private void OnTogglePacingTick(bool enable)
    {
        _config.ShowPacingTick = enable;
        _config.Save();
        _overlayWindow?.RefreshPacingTicks();
        SyncMenus();
    }

    private void OnToggleNotifyReset(bool enable)
    {
        _config.NotifyOnQuotaReset = enable;
        _config.Save();
        SyncMenus();
    }

    private void OnOpenUpdateRelease()
    {
        var url = _availableUpdate?.ReleaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // 打开浏览器失败时静默忽略
        }
    }

    private void OnTrayDoubleClick()
    {
        var status = _quotaEngine?.CurrentSnapshot.Status ?? QuotaStateStatus.Idle;
        if (status == QuotaStateStatus.LoginRequired)
        {
            OnOpenLoginWindow();
            return;
        }

        OnTogglePillVisibility();
    }

    private void OnToggleStartup(bool enable)
    {
        // 仅用户主动勾选/取消时才读写 HKCU\Software\Microsoft\Windows\CurrentVersion\Run
        StartupManager.SetEnabled(enable);
        RefreshStartupStateAndSyncMenus();
    }

    private void RefreshStartupStateAndSyncMenus()
    {
        _isStartupEnabled = StartupManager.IsEnabled();
        SyncMenus();
    }

    private void OnOpenLoginWindow()
    {
        if (_activeLoginWindow is not null)
        {
            if (_activeLoginWindow.WindowState == WindowState.Minimized)
            {
                _activeLoginWindow.WindowState = WindowState.Normal;
            }

            _activeLoginWindow.Activate();
            return;
        }

        // 暂停隐藏宿主抓取并复用同一 CoreWebView2Environment 打开登录窗口，消除进程锁竞态
        _quotaEngine?.PrepareForLoginWindow();

        var loginWin = new LoginWindow(
            getSharedEnvironmentAsync: _quotaEngine is not null
                ? ct => _quotaEngine.GetOrCreateSharedEnvironmentAsync(ct)
                : null,
            onControllerReady: () => _quotaEngine?.NotifyLoginControllerReady(),
            onControllerDisposed: () => _quotaEngine?.NotifyLoginControllerDisposed(),
            onSyncHttpSessionAsync: _quotaEngine is not null
                ? (webView, url) => _quotaEngine.SyncHttpSessionFromWebViewAsync(webView, url)
                : null,
            initialUsageUrl: _config.EffectiveUsageUrl);
        _activeLoginWindow = loginWin;
        loginWin.Closed += (_, _) =>
        {
            var succeeded = loginWin.LoginSucceeded;
            var extractedPools = loginWin.ExtractedPools;
            var detectedUsageUrl = loginWin.DetectedUsageUrl;
            _activeLoginWindow = null;

            if (!string.IsNullOrWhiteSpace(detectedUsageUrl) && HiddenQuotaEngine.IsUsagePagePath(detectedUsageUrl))
            {
                var normalized = HiddenQuotaEngine.NormalizeUsageUrl(detectedUsageUrl);
                if (!string.Equals(_config.EffectiveUsageUrl, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    _config.UsageUrl = string.Equals(normalized, OverlayConfig.DefaultUsageUrl, StringComparison.OrdinalIgnoreCase)
                        ? null
                        : normalized;
                    _config.Save();
                }

                _quotaEngine?.SetUsageUrl(normalized);
            }

            _quotaEngine?.ResumeAfterLoginWindow(succeeded, extractedPools, detectedUsageUrl);
            SyncMenus();
        };
        loginWin.Show();
        loginWin.Activate();
    }

    private void SyncMenus()
    {
        var summary = BuildStatusSummary();

        _overlayWindow?.UpdateContextMenuState(
            statusSummary: summary,
            isHiddenByUser: _isHiddenByUser,
            themePreference: _config.ThemePreference,
            accentPreset: _config.NormalizedAccentPreset,
            anchorPreset: _config.NormalizedAnchorPreset,
            showPacingTick: _config.ShowPacingTick,
            notifyOnQuotaReset: _config.NotifyOnQuotaReset,
            isStartupEnabled: _isStartupEnabled,
            availableUpdate: _availableUpdate);

        _trayHost?.UpdateMenuState(
            statusSummary: summary,
            isHiddenByUser: _isHiddenByUser,
            themePreference: _config.ThemePreference,
            accentPreset: _config.NormalizedAccentPreset,
            anchorPreset: _config.NormalizedAnchorPreset,
            notifyOnQuotaReset: _config.NotifyOnQuotaReset,
            isStartupEnabled: _isStartupEnabled,
            availableUpdate: _availableUpdate);

        SyncTrayTooltip();
    }

    private void SyncTrayTooltip()
    {
        _trayHost?.UpdateTooltip(BuildTrayTooltip());
    }

    private string BuildTrayTooltip()
    {
        var snap = _quotaEngine?.CurrentSnapshot ?? QuotaSnapshot.Initial;

        if (snap.Status == QuotaStateStatus.LoginRequired)
        {
            return "Gemini 额度 | 需重新登录";
        }

        if (snap.HasAnyData)
        {
            var now = DateTimeOffset.Now;
            var part5 = FormatTrayPool5h(snap.FiveHourly, now);
            var part7 = FormatTrayPool7d(snap.Weekly);
            return $"Gemini 额度 | {part5} · {part7}";
        }

        if (!_isGeminiRunning)
        {
            return "Gemini 额度 | 等待 Gemini 启动";
        }

        if (snap.Status is QuotaStateStatus.Loading or QuotaStateStatus.Refreshing)
        {
            return "Gemini 额度 | 正在同步额度...";
        }

        if (snap.Status == QuotaStateStatus.CachedWithError)
        {
            return "Gemini 额度 | 更新失败，等待重试";
        }

        return "Gemini 额度 | 等待同步";
    }

    private static string FormatTrayPool5h(QuotaPoolSnapshot? pool, DateTimeOffset nowLocal)
    {
        if (pool is null)
        {
            return "5h --%";
        }

        var pct = (int)Math.Round(Math.Clamp(pool.RemainingRatio * 100.0, 0.0, 100.0), MidpointRounding.AwayFromZero);
        if (pool.WindowRefreshesAtLocal is not DateTimeOffset resetAt)
        {
            return $"5h {pct}%";
        }

        var diff = resetAt - nowLocal;
        if (diff <= TimeSpan.Zero)
        {
            return $"5h {pct}%";
        }

        var totalHours = (int)diff.TotalHours;
        var minutes = diff.Minutes;
        string countdown;
        if (totalHours > 0 && minutes > 0)
        {
            countdown = $"{totalHours}h{minutes}m";
        }
        else if (totalHours > 0)
        {
            countdown = $"{totalHours}h";
        }
        else if (diff.TotalMinutes >= 1.0)
        {
            countdown = $"{(int)diff.TotalMinutes}m";
        }
        else
        {
            countdown = "<1m";
        }

        return $"5h {pct}%({countdown})";
    }

    private static string FormatTrayPool7d(QuotaPoolSnapshot? pool)
    {
        if (pool is null)
        {
            return "7d --%";
        }

        var pct = (int)Math.Round(Math.Clamp(pool.RemainingRatio * 100.0, 0.0, 100.0), MidpointRounding.AwayFromZero);
        return $"7d {pct}%";
    }

    private string BuildStatusSummary()
    {
        var snap = _quotaEngine?.CurrentSnapshot ?? QuotaSnapshot.Initial;

        if (!_isGeminiRunning)
        {
            return snap.Status == QuotaStateStatus.LoginRequired
                ? "哨兵待机中 · 需重新登录"
                : "哨兵待机中（等待 Gemini 启动）";
        }

        var prefix = _overlayWindow?.IsAttachedToGemini == true ? "已附着 Gemini" : "Gemini 运行中";

        if (snap.HasAnyData)
        {
            var p5 = snap.FiveHourly is not null
                ? $"{(int)Math.Round(snap.FiveHourly.RemainingRatio * 100.0, MidpointRounding.AwayFromZero)}%"
                : "--%";
            var p7 = snap.Weekly is not null
                ? $"{(int)Math.Round(snap.Weekly.RemainingRatio * 100.0, MidpointRounding.AwayFromZero)}%"
                : "--%";

            return snap.Status == QuotaStateStatus.LoginRequired
                ? $"{prefix} · 5h {p5} / 7d {p7} · 需重新登录"
                : $"{prefix} · 5h {p5} / 7d {p7}";
        }

        if (snap.Status == QuotaStateStatus.LoginRequired)
        {
            return $"{prefix} · 需重新登录";
        }

        return snap.Status is QuotaStateStatus.Loading or QuotaStateStatus.Refreshing
            ? $"{prefix} · 正在同步额度..."
            : $"{prefix} · 等待同步";
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 异常终止前先注销托盘图标与系统事件订阅，避免任务栏残留僵尸图标
        CleanupCriticalResources();
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.IsTerminating)
        {
            CleanupCriticalResources();
        }
    }

    private void App_SessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        ExitApplication();
    }

    private void CleanupCriticalResources()
    {
        try
        {
            _localTickTimer?.Stop();
            _localTickTimer = null;
            _firstRunHintTimer?.Stop();
            _firstRunHintTimer = null;
        }
        catch
        {
            // 忽略定时器停止异常
        }

        try
        {
            if (_updateChecker is not null)
            {
                _updateChecker.UpdateAvailable -= OnUpdateAvailable;
                _updateChecker.Dispose();
                _updateChecker = null;
            }
        }
        catch
        {
            // 忽略更新检查器释放异常
        }

        try
        {
            _quotaEngine?.Dispose();
            _quotaEngine = null;
        }
        catch
        {
            // 忽略退出清理异常
        }

        try
        {
            _themeService?.Dispose();
            _themeService = null;
        }
        catch
        {
            // 忽略退出清理异常
        }

        try
        {
            _trayHost?.Dispose();
            _trayHost = null;
        }
        catch
        {
            // 忽略退出清理异常
        }

        ReleaseSingleInstanceMutex();
    }

    private void ExitApplication()
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;

        try
        {
            _activeLoginWindow?.Close();
        }
        catch
        {
            // 忽略关闭异常
        }

        CleanupCriticalResources();

        try
        {
            _overlayWindow?.Close();
            _detailCard?.Close();
        }
        catch
        {
            // 忽略关闭异常
        }

        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= App_DispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException -= TaskScheduler_UnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException -= CurrentDomain_UnhandledException;
        SessionEnding -= App_SessionEnding;

        CleanupCriticalResources();
        base.OnExit(e);
    }

    private void ReleaseSingleInstanceMutex()
    {
        if (_singleInstanceMutex is null)
        {
            return;
        }

        try
        {
            _singleInstanceMutex.ReleaseMutex();
        }
        catch
        {
            // 忽略非持有线程释放异常
        }
        finally
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }
    }
}
