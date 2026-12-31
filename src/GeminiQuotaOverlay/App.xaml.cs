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
    private DetailCardWindow? _detailCard;
    private OverlayWindow? _overlayWindow;
    private TrayHost? _trayHost;
    private LoginWindow? _activeLoginWindow;

    private bool _isGeminiRunning;
    private bool _isHiddenByUser;
    private bool _isStartupEnabled;
    private bool _isExiting;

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
        _themeService = new ThemeService(_config.ThemePreference);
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
            onOpenLogin: OnOpenLoginWindow,
            onToggleStartup: OnToggleStartup,
            onExitRequested: ExitApplication);

        _trayHost = new TrayHost(
            onMenuOpening: () => Dispatcher.Invoke(RefreshStartupStateAndSyncMenus),
            onDoubleClick: () => Dispatcher.Invoke(OnTrayDoubleClick),
            onManualRefresh: () => Dispatcher.Invoke(OnMenuManualRefresh),
            onTogglePillVisibility: () => Dispatcher.Invoke(OnTogglePillVisibility),
            onSelectTheme: pref => Dispatcher.Invoke(() => OnSelectTheme(pref)),
            onOpenLogin: () => Dispatcher.Invoke(OnOpenLoginWindow),
            onResetPosition: () => Dispatcher.Invoke(() => _overlayWindow?.ResetToDefaultPosition()),
            onToggleStartup: enable => Dispatcher.Invoke(() => OnToggleStartup(enable)),
            onExit: () => Dispatcher.Invoke(ExitApplication));

        ApplyPaletteToAll(_themeService.CurrentPalette);
        SyncMenus();

        // 仅用于建立隐藏 HWND 与初始化事件钩子；窗口 Loaded 后立即保持隐藏直到 Gemini 前台可见
        MainWindow = _overlayWindow;
        _detailCard.Show();
        _overlayWindow.Show();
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
            _overlayWindow?.UpdateSnapshot(snapshot);
            _detailCard?.UpdateSnapshot(snapshot);
            SyncMenus();
        });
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
            isStartupEnabled: _isStartupEnabled);

        _trayHost?.UpdateMenuState(
            statusSummary: summary,
            isHiddenByUser: _isHiddenByUser,
            themePreference: _config.ThemePreference,
            isStartupEnabled: _isStartupEnabled);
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
