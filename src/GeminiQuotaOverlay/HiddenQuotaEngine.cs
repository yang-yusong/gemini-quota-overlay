using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using Drawing = System.Drawing;

namespace GeminiQuotaOverlay;

internal sealed class HiddenQuotaEngine : IDisposable
{
    private const string DefaultUsageUrl = OverlayConfig.DefaultUsageUrl;
    private const int WS_POPUP = unchecked((int)0x80000000);

    private static readonly Regex UsagePathRegex = new(
        @"^/(?:u/\d+/)?usage(?:/.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex UsageSlotRegex = new(
        @"^/(u/\d+)/usage(?:/.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly TimeSpan GeminiExitGracePeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan GeminiBackgroundIdleReleasePeriod = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ActiveRefreshInterval = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ReturnCatchUpThreshold = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan FailureForegroundRetryThreshold = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PowerResumeProbeDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ManualRefreshCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ResetCatchUpDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BrowserProcessExitWaitTimeout = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan WebViewPostSyncReleaseDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HttpFastPathCooldownDuration = TimeSpan.FromMinutes(30);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions SnapshotExportJsonOptions = new()
    {
        WriteIndented = true
    };
    private static readonly object SnapshotFileWriteLock = new();
    private static long _snapshotWriteSequence;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _schedulerTimer;
    private readonly DispatcherTimer _webViewReleaseTimer;
    private readonly HttpQuotaSession _httpSession = new();

    private string _usageUrl;

    private HwndSource? _hiddenHostSource;
    private CoreWebView2Environment? _environment;
    private Task<CoreWebView2Environment>? _environmentInitTask;
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _webView;

    private TaskCompletionSource<bool>? _browserProcessExitedTcs;
    private bool _hasActiveBrowserProcess;
    private bool _awaitingBrowserProcessExit;
    private bool _hasLoginController;
    private bool _controllerSuspendedForLogin;

    private int _controllerGeneration;
    private int _activeFetchId;
    private int _lastPassiveSuccessFetchId;
    private ulong _blankNavigationId;
    private TaskCompletionSource<(bool IsSuccess, CoreWebView2WebErrorStatus Status)>? _navigationTcs;
    private TaskCompletionSource<bool>? _passiveSuccessTcs;
    private CancellationTokenSource? _fetchCts;
    private CancellationTokenSource? _powerResumeCts;

    private QuotaSnapshot _snapshot = QuotaSnapshot.Initial;
    private bool _isGeminiRunning;
    private bool _isGeminiForeground;
    private DateTimeOffset? _geminiExitedSinceUtc;
    private DateTimeOffset? _geminiBackgroundSinceUtc;
    private bool _isLoginWindowOpen;
    private bool _isFetching;
    private bool _disposed;

    private DateTimeOffset? _lastSuccessUtc;
    private DateTimeOffset? _lastAttemptUtc;
    private DateTimeOffset? _lastManualRefreshUtc;
    private int _consecutiveFailures;
    private bool _pendingResetRefresh;
    private readonly HashSet<DateTimeOffset> _triggeredResetPoints = new();

    private DateTimeOffset? _httpCooldownUntilUtc;
    private long _lastFallbackSessionVersion = -1;
    private int _consecutiveFallbacksOnSameSession;
    private int _consecutivePostSyncFallbacks;
    private bool _awaitingFirstHttpSuccessAfterSync;

    public event Action<QuotaSnapshot>? SnapshotChanged;

    public QuotaSnapshot CurrentSnapshot => _snapshot;

    public bool IsFetching => _isFetching;

    public string LastFetchMode { get; private set; } = "None";

    private bool IsInHttpCooldown =>
        _httpCooldownUntilUtc is DateTimeOffset until && DateTimeOffset.UtcNow < until;

    private bool HasAnyWebViewResource =>
        _controller is not null ||
        _webView is not null ||
        _environment is not null ||
        _environmentInitTask is not null ||
        _hiddenHostSource is not null;

    public int RemainingManualCooldownSeconds
    {
        get
        {
            if (_lastManualRefreshUtc is null)
            {
                return 0;
            }

            var elapsed = DateTimeOffset.UtcNow - _lastManualRefreshUtc.Value;
            if (elapsed >= ManualRefreshCooldown)
            {
                return 0;
            }

            return (int)Math.Ceiling((ManualRefreshCooldown - elapsed).TotalSeconds);
        }
    }

    public HiddenQuotaEngine(Dispatcher dispatcher, string? initialUsageUrl = null)
    {
        _dispatcher = dispatcher;
        _usageUrl = NormalizeUsageUrl(initialUsageUrl);
        _schedulerTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _schedulerTimer.Tick += (_, _) => OnSchedulerTick();
        _schedulerTimer.Start();

        _webViewReleaseTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = WebViewPostSyncReleaseDelay
        };
        _webViewReleaseTimer.Tick += WebViewReleaseTimer_Tick;

        SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
    }

    private void WebViewReleaseTimer_Tick(object? sender, EventArgs e)
    {
        _webViewReleaseTimer.Stop();

        if (_disposed ||
            _isFetching ||
            _isLoginWindowOpen ||
            IsInHttpCooldown ||
            !_httpSession.HasSession ||
            !HasAnyWebViewResource)
        {
            return;
        }

        DestroyHiddenController(keepEnvironment: false);
    }

    private void ScheduleWebViewPostSyncReleaseIfEligible()
    {
        _webViewReleaseTimer.Stop();

        if (_disposed ||
            _isFetching ||
            _isLoginWindowOpen ||
            IsInHttpCooldown ||
            !_httpSession.HasSession ||
            !HasAnyWebViewResource)
        {
            return;
        }

        _webViewReleaseTimer.Start();
    }

    internal async Task<bool> SyncHttpSessionFromWebViewAsync(
        CoreWebView2 webView,
        string? usageUrl,
        CancellationToken ct = default)
    {
        if (_disposed || webView is null)
        {
            return false;
        }

        var synced = await _httpSession.SyncFromWebViewAsync(webView, usageUrl ?? _usageUrl, ct);
        if (synced && !_disposed)
        {
            _awaitingFirstHttpSuccessAfterSync = true;
            _consecutiveFallbacksOnSameSession = 0;
            _lastFallbackSessionVersion = -1;
        }

        return synced;
    }

    private void SystemEvents_PowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume || _disposed)
        {
            return;
        }

        _dispatcher.BeginInvoke(OnSystemResumed);
    }

    private void OnSystemResumed()
    {
        if (_disposed)
        {
            return;
        }

        // 系统休眠唤醒后重置退避计数，等待网络恢复约 4 秒再发起一次探测刷新
        _consecutiveFailures = 0;

        if (!_isGeminiRunning || _isLoginWindowOpen || _snapshot.Status == QuotaStateStatus.LoginRequired)
        {
            return;
        }

        CancelPowerResumeProbe();
        var probeCts = new CancellationTokenSource();
        _powerResumeCts = probeCts;
        _ = TriggerDelayedResumeProbeAsync(probeCts);
    }

    private async Task TriggerDelayedResumeProbeAsync(CancellationTokenSource localCts)
    {
        try
        {
            await Task.Delay(PowerResumeProbeDelay, localCts.Token);
            if (_disposed ||
                localCts.IsCancellationRequested ||
                !_isGeminiRunning ||
                _isLoginWindowOpen ||
                _isFetching ||
                _snapshot.Status == QuotaStateStatus.LoginRequired)
            {
                return;
            }

            await TriggerFetchAsync(isManual: false);
        }
        catch (OperationCanceledException)
        {
            // 已取消唤醒探测，正常忽略
        }
        catch
        {
            // 忽略唤醒探测异常
        }
        finally
        {
            if (ReferenceEquals(_powerResumeCts, localCts))
            {
                _powerResumeCts = null;
            }

            localCts.Dispose();
        }
    }

    private void CancelPowerResumeProbe()
    {
        var cts = _powerResumeCts;
        _powerResumeCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // 忽略已释放异常
            }
        }
    }

    public void SetUsageUrl(string? url)
    {
        _usageUrl = NormalizeUsageUrl(url);
    }

    public async Task<CoreWebView2Environment> GetOrCreateSharedEnvironmentAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_awaitingBrowserProcessExit)
        {
            await WaitForBrowserProcessExitAsync(ct);
        }

        if (_environment is not null)
        {
            return _environment;
        }

        var initTask = _environmentInitTask;
        if (initTask is null || initTask.IsFaulted || initTask.IsCanceled)
        {
            initTask = CreateSharedEnvironmentCoreAsync();
            _environmentInitTask = initTask;
        }

        return await initTask.WaitAsync(ct);
    }

    private async Task<CoreWebView2Environment> CreateSharedEnvironmentCoreAsync()
    {
        Directory.CreateDirectory(OverlayConfig.WebView2UserDataFolder);

        // 严格保持系统 WebView2 默认 User-Agent，不修改浏览器指纹
        var env = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: OverlayConfig.WebView2UserDataFolder);

        if (_disposed)
        {
            return env;
        }

        env.BrowserProcessExited += Environment_BrowserProcessExited;
        _environment = env;
        return env;
    }

    private void Environment_BrowserProcessExited(object? sender, CoreWebView2BrowserProcessExitedEventArgs e)
    {
        if (sender is CoreWebView2Environment env && !ReferenceEquals(env, _environment))
        {
            env.BrowserProcessExited -= Environment_BrowserProcessExited;
        }

        if (_controller is null && !_hasLoginController)
        {
            _hasActiveBrowserProcess = false;
        }

        _awaitingBrowserProcessExit = false;
        _browserProcessExitedTcs?.TrySetResult(true);
    }

    private async Task WaitForBrowserProcessExitAsync(CancellationToken ct)
    {
        if (!_awaitingBrowserProcessExit)
        {
            return;
        }

        var tcs = _browserProcessExitedTcs;
        if (tcs is null || tcs.Task.IsCompleted)
        {
            _awaitingBrowserProcessExit = false;
            return;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(BrowserProcessExitWaitTimeout);
            await tcs.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 达到 800ms 兜底超时后继续尝试新建，避免无限等待
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                _awaitingBrowserProcessExit = false;
            }
        }
    }

    private void ArmBrowserProcessExitWaitIfNoControllersRemain()
    {
        if (!_hasActiveBrowserProcess || _controller is not null || _hasLoginController)
        {
            return;
        }

        _browserProcessExitedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _awaitingBrowserProcessExit = true;
    }

    private void ReleaseEnvironmentReference()
    {
        var oldEnv = _environment;
        _environment = null;
        _environmentInitTask = null;

        if (oldEnv is not null && !_awaitingBrowserProcessExit)
        {
            oldEnv.BrowserProcessExited -= Environment_BrowserProcessExited;
        }
    }

    public void UpdateGeminiState(bool isRunning, bool isForeground)
    {
        if (_disposed)
        {
            return;
        }

        var wasRunning = _isGeminiRunning;
        var wasForeground = _isGeminiForeground;
        _isGeminiRunning = isRunning;
        _isGeminiForeground = isRunning && isForeground;

        if (!isRunning)
        {
            _geminiExitedSinceUtc ??= DateTimeOffset.UtcNow;
            _geminiBackgroundSinceUtc = null;
            return;
        }

        // 宽限期内 Gemini 重现时自动清除退出时间戳，取消待执行的销毁
        _geminiExitedSinceUtc = null;

        if (_isGeminiForeground)
        {
            _geminiBackgroundSinceUtc = null;
        }
        else
        {
            _geminiBackgroundSinceUtc ??= DateTimeOffset.UtcNow;
        }

        if (_isLoginWindowOpen)
        {
            return;
        }

        if (!wasRunning)
        {
            if (_snapshot.Status != QuotaStateStatus.LoginRequired &&
                (_isGeminiForeground || _lastAttemptUtc is null))
            {
                _ = TriggerFetchAsync(isManual: false);
            }
            return;
        }

        if (!wasForeground && _isGeminiForeground && _snapshot.Status != QuotaStateStatus.LoginRequired)
        {
            if (_pendingResetRefresh)
            {
                _pendingResetRefresh = false;
                _ = TriggerFetchAsync(isManual: false);
                return;
            }

            if (_lastAttemptUtc is null)
            {
                _ = TriggerFetchAsync(isManual: false);
                return;
            }

            // 失败退避期间若用户切回 Gemini 前台且距上次尝试满 30s，允许发起一次快速恢复探测
            if (_consecutiveFailures > 0 &&
                DateTimeOffset.UtcNow - _lastAttemptUtc.Value >= FailureForegroundRetryThreshold)
            {
                _ = TriggerFetchAsync(isManual: false);
                return;
            }

            if (_consecutiveFailures == 0 &&
                _lastSuccessUtc is not null &&
                DateTimeOffset.UtcNow - _lastSuccessUtc.Value >= ReturnCatchUpThreshold)
            {
                _ = TriggerFetchAsync(isManual: false);
            }
        }
    }

    public bool RequestManualRefresh(out string? feedbackMessage)
    {
        feedbackMessage = null;

        if (_disposed)
        {
            return false;
        }

        if (_isLoginWindowOpen)
        {
            feedbackMessage = "请先完成登录窗口操作";
            return false;
        }

        if (!_isGeminiRunning)
        {
            feedbackMessage = "等待 Gemini 启动";
            return false;
        }

        if (_isFetching)
        {
            feedbackMessage = "正在刷新中...";
            return false;
        }

        var cooldown = RemainingManualCooldownSeconds;
        if (cooldown > 0)
        {
            feedbackMessage = $"请 {cooldown}s 后重试";
            return false;
        }

        _lastManualRefreshUtc = DateTimeOffset.UtcNow;
        _ = TriggerFetchAsync(isManual: true);
        return true;
    }

    public void PrepareForLoginWindow()
    {
        if (_disposed)
        {
            return;
        }

        _isLoginWindowOpen = true;
        _webViewReleaseTimer.Stop();
        _controllerGeneration++;
        CancelInFlightFetch();

        // 若已有隐藏控制器，先停止导航并解绑事件，保留共享 CoreWebView2Environment 与进程锚点直至登录窗接管，
        // 避免 1->0->1 瞬时关旧拉新触发 UserDataFolder 锁竞态
        if (_webView is not null)
        {
            try
            {
                _webView.Stop();
            }
            catch
            {
                // 忽略已停止异常
            }

            _webView.NavigationStarting -= WebView_NavigationStarting;
            _webView.NavigationCompleted -= WebView_NavigationCompleted;
            _webView.WebResourceResponseReceived -= WebView_WebResourceResponseReceived;
            _controllerSuspendedForLogin = true;
        }
    }

    public void NotifyLoginControllerReady()
    {
        if (_disposed)
        {
            return;
        }

        _hasLoginController = true;
        _hasActiveBrowserProcess = true;
        _awaitingBrowserProcessExit = false;

        // 登录窗控制器已挂接到共享环境（控制器数 2->1），此时再安全关闭隐藏控制器且保留共享环境
        if (_controller is not null || _webView is not null || _hiddenHostSource is not null)
        {
            DestroyHiddenController(keepEnvironment: true);
        }

        _controllerSuspendedForLogin = false;
    }

    public void NotifyLoginControllerDisposed()
    {
        _hasLoginController = false;
        ArmBrowserProcessExitWaitIfNoControllersRemain();
    }

    public void ResumeAfterLoginWindow(
        bool loginSucceeded,
        QuotaParser.ExtractedUsagePools? extractedPools = null,
        string? detectedUsageUrl = null)
    {
        if (_disposed)
        {
            return;
        }

        _isLoginWindowOpen = false;
        _consecutiveFailures = 0;
        _httpCooldownUntilUtc = null;
        _consecutiveFallbacksOnSameSession = 0;
        _consecutivePostSyncFallbacks = 0;
        _lastFallbackSessionVersion = -1;
        _awaitingFirstHttpSuccessAfterSync = _httpSession.HasSession;

        if (!string.IsNullOrWhiteSpace(detectedUsageUrl) && IsUsagePagePath(detectedUsageUrl))
        {
            _usageUrl = NormalizeUsageUrl(detectedUsageUrl);
        }

        // 若登录窗尚未就绪即关闭，释放已解绑事件的旧隐藏控制器
        if (_controllerSuspendedForLogin)
        {
            _controllerSuspendedForLogin = false;
            DestroyHiddenController(keepEnvironment: _isGeminiRunning && !_httpSession.HasSession);
        }

        // 优先直接采纳 LoginWindow 已提取出的首轮有效数据，避免关窗后立刻二次冷启动隐藏 WebView2
        if (extractedPools is { HasAny: true })
        {
            _lastAttemptUtc = DateTimeOffset.UtcNow;
            LastFetchMode = "WebView2";
            ApplyExtractedPools(extractedPools, isFullDomExtraction: true);

            if (!_isGeminiRunning || _httpSession.HasSession)
            {
                DestroyHiddenController(keepEnvironment: false);
            }
            return;
        }

        if (_isGeminiRunning)
        {
            if (loginSucceeded || _snapshot.Status == QuotaStateStatus.LoginRequired)
            {
                PublishSnapshot(_snapshot with
                {
                    Status = _snapshot.HasAnyData ? QuotaStateStatus.Refreshing : QuotaStateStatus.Loading,
                    StatusNote = "正在同步额度..."
                });
            }

            _ = TriggerFetchAsync(isManual: false);
            return;
        }

        // Gemini 未运行时严禁悬停在 Loading/Refreshing，同时彻底释放共享环境保持零子进程待机
        DestroyHiddenController(keepEnvironment: false);

        if (loginSucceeded ||
            _snapshot.Status is QuotaStateStatus.LoginRequired or QuotaStateStatus.Loading or QuotaStateStatus.Refreshing)
        {
            PublishSnapshot(_snapshot with
            {
                Status = _snapshot.HasAnyData ? QuotaStateStatus.Ready : QuotaStateStatus.Idle,
                StatusNote = null
            });
        }
    }

    private void OnSchedulerTick()
    {
        if (_disposed)
        {
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;

        // 1. 轻哨兵释放策略：Gemini 持续退出满 5 秒，彻底销毁所有隐藏 WebView2 资源与宿主 HWND（登录窗打开期间不干扰）
        if (!_isGeminiRunning)
        {
            if (!_isLoginWindowOpen &&
                HasAnyWebViewResource &&
                _geminiExitedSinceUtc is not null &&
                nowUtc - _geminiExitedSinceUtc.Value >= GeminiExitGracePeriod)
            {
                CancelInFlightFetch();
                DestroyHiddenController(keepEnvironment: false);
                _lastAttemptUtc = null;
                _consecutiveFailures = 0;
            }
            return;
        }

        if (_isLoginWindowOpen)
        {
            return;
        }

        // 2. 重置时间点（windowRefreshesAt + 20s）检测
        CheckResetRefreshPoint(_snapshot.FiveHourly);
        CheckResetRefreshPoint(_snapshot.Weekly);

        // 3. 后台静默期：Gemini 最小化/退居后台超过 5 分钟彻底释放隐藏 WebView2 与共享环境，使子进程归零
        if (!_isGeminiForeground)
        {
            if (HasAnyWebViewResource &&
                !_isFetching &&
                _geminiBackgroundSinceUtc is not null &&
                nowUtc - _geminiBackgroundSinceUtc.Value >= GeminiBackgroundIdleReleasePeriod)
            {
                DestroyHiddenController(keepEnvironment: false);
            }
            return;
        }

        if (_isFetching || _snapshot.Status == QuotaStateStatus.LoginRequired)
        {
            return;
        }

        if (_pendingResetRefresh)
        {
            _pendingResetRefresh = false;
            _ = TriggerFetchAsync(isManual: false);
            return;
        }

        if (_lastAttemptUtc is null)
        {
            _ = TriggerFetchAsync(isManual: false);
            return;
        }

        if (nowUtc - _lastAttemptUtc.Value >= GetCurrentBackoffInterval())
        {
            _ = TriggerFetchAsync(isManual: false);
        }
    }

    private void CheckResetRefreshPoint(QuotaPoolSnapshot? pool)
    {
        if (pool?.WindowRefreshesAtLocal is not DateTimeOffset resetAt)
        {
            return;
        }

        if (_triggeredResetPoints.Contains(resetAt))
        {
            return;
        }

        if (DateTimeOffset.Now >= resetAt.Add(ResetCatchUpDelay))
        {
            _triggeredResetPoints.Add(resetAt);
            _pendingResetRefresh = true;
        }
    }

    private TimeSpan GetCurrentBackoffInterval() => _consecutiveFailures switch
    {
        <= 0 => ActiveRefreshInterval,              // 3 分钟
        1 => TimeSpan.FromMinutes(6),               // 6 分钟
        _ => TimeSpan.FromMinutes(12)               // 12 分钟
    };

    private async Task TriggerFetchAsync(bool isManual)
    {
        if (_disposed || _isFetching || _isLoginWindowOpen || !_isGeminiRunning)
        {
            return;
        }

        var fetchId = ++_activeFetchId;
        _isFetching = true;
        _lastAttemptUtc = DateTimeOffset.UtcNow;

        var passiveTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _passiveSuccessTcs = passiveTcs;

        PublishSnapshot(_snapshot with
        {
            Status = _snapshot.HasAnyData ? QuotaStateStatus.Refreshing : QuotaStateStatus.Loading,
            StatusNote = isManual ? "正在手动刷新..." : "正在更新额度..."
        });

        using var localCts = new CancellationTokenSource(FetchTimeout);
        _fetchCts = localCts;
        var ct = localCts.Token;
        var enteredWebViewPath = false;

        try
        {
            // 1. 快通道优先：存在有效加密会话且不在冷却期时，直接走纯 HttpClient（零 WebView2 子进程）
            if (_httpSession.HasSession && !IsInHttpCooldown)
            {
                var attemptedSessionVersion = _httpSession.SessionVersion;
                var httpResult = await _httpSession.TryFetchAsync(_usageUrl, ct);

                if (ct.IsCancellationRequested ||
                    _activeFetchId != fetchId ||
                    _isLoginWindowOpen ||
                    !_isGeminiRunning ||
                    _disposed)
                {
                    return;
                }

                if (httpResult.Kind == HttpQuotaFetchKind.Success &&
                    httpResult.ExtractedPools is { HasAny: true })
                {
                    _consecutiveFallbacksOnSameSession = 0;
                    _consecutivePostSyncFallbacks = 0;
                    _lastFallbackSessionVersion = -1;
                    _awaitingFirstHttpSuccessAfterSync = false;
                    _httpCooldownUntilUtc = null;

                    if (!string.IsNullOrWhiteSpace(httpResult.ResolvedUsageUrl) &&
                        IsUsagePagePath(httpResult.ResolvedUsageUrl))
                    {
                        _usageUrl = NormalizeUsageUrl(httpResult.ResolvedUsageUrl);
                    }

                    LastFetchMode = "HttpClient";
                    ApplyExtractedPools(httpResult.ExtractedPools, isFullDomExtraction: true);
                    return;
                }

                if (httpResult.Kind == HttpQuotaFetchKind.TransientNetworkError)
                {
                    HandleFetchFailure();
                    return;
                }

                // NeedsWebViewFallback：记录连续回落计数并无缝回落至隐藏 WebView2，绝不直接判 LoginRequired
                if (attemptedSessionVersion == _lastFallbackSessionVersion)
                {
                    _consecutiveFallbacksOnSameSession++;
                }
                else
                {
                    _lastFallbackSessionVersion = attemptedSessionVersion;
                    _consecutiveFallbacksOnSameSession = 1;
                }

                if (_awaitingFirstHttpSuccessAfterSync)
                {
                    _consecutivePostSyncFallbacks++;
                }
                else
                {
                    _consecutivePostSyncFallbacks = 0;
                }

                if (_consecutivePostSyncFallbacks >= 2 || _consecutiveFallbacksOnSameSession >= 2)
                {
                    _httpCooldownUntilUtc = DateTimeOffset.UtcNow.Add(HttpFastPathCooldownDuration);
                    _consecutivePostSyncFallbacks = 0;
                    _consecutiveFallbacksOnSameSession = 0;
                    _awaitingFirstHttpSuccessAfterSync = false;
                }
            }

            // 2. 兜底/冷同步通道：使用隐藏 WebView2 完成抓取并同步 Cookie 与 UA
            enteredWebViewPath = true;
            _webViewReleaseTimer.Stop();

            await EnsureHiddenControllerAsync(ct);
            if (_webView is null ||
                ct.IsCancellationRequested ||
                _activeFetchId != fetchId ||
                _isLoginWindowOpen ||
                !_isGeminiRunning ||
                _disposed)
            {
                return;
            }

            var navTcs = new TaskCompletionSource<(bool, CoreWebView2WebErrorStatus)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _navigationTcs = navTcs;

            try
            {
                if (_webView.IsSuspended)
                {
                    _webView.Resume();
                }
            }
            catch
            {
                // 忽略恢复过程中的偶发状态异常，后续 Navigate 会按需唤醒
            }

            _webView.Navigate(_usageUrl);

            using (ct.Register(() => navTcs.TrySetCanceled(ct)))
            {
                var (isSuccess, _) = await navTcs.Task;
                if (!isSuccess)
                {
                    if (_activeFetchId == fetchId && _lastPassiveSuccessFetchId != fetchId)
                    {
                        HandleFetchFailure();
                    }
                    return;
                }
            }

            if (_webView is null || ct.IsCancellationRequested || _activeFetchId != fetchId)
            {
                return;
            }

            var currentSource = _webView.Source ?? string.Empty;
            if (IsGoogleSignInUrl(currentSource))
            {
                HandleLoginRequired();
                return;
            }

            QuotaParser.ExtractedUsagePools extracted = new(null, null);
            var hasRelayPreload = false;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (_lastPassiveSuccessFetchId == fetchId && passiveTcs.Task.IsCompleted)
                {
                    break;
                }

                var delayTask = Task.Delay(attempt == 0 ? 500 : 1200, ct);
                var completed = await Task.WhenAny(delayTask, passiveTcs.Task);
                if (completed == delayTask)
                {
                    await delayTask;
                }

                ct.ThrowIfCancellationRequested();

                if (_webView is null || _activeFetchId != fetchId)
                {
                    return;
                }

                if (_lastPassiveSuccessFetchId == fetchId && passiveTcs.Task.IsCompleted)
                {
                    break;
                }

                currentSource = _webView.Source ?? string.Empty;
                if (IsGoogleSignInUrl(currentSource))
                {
                    HandleLoginRequired();
                    return;
                }

                (extracted, hasRelayPreload) = await ExtractFromDomAsync(_webView, ct);
                if (extracted.HasAny)
                {
                    break;
                }
            }

            if (_activeFetchId != fetchId)
            {
                return;
            }

            if (extracted.HasAny)
            {
                LastFetchMode = "WebView2";
                ApplyExtractedPools(extracted, isFullDomExtraction: true);

                if (_webView is not null)
                {
                    var syncUrl = IsUsagePagePath(currentSource) ? currentSource : _usageUrl;
                    await SyncHttpSessionFromWebViewAsync(_webView, syncUrl, ct);
                }
            }
            else if (_lastPassiveSuccessFetchId == fetchId)
            {
                // 被动 GraphQL 通道已在本轮拉取中成功更新额度，同步会话后正常收尾
                LastFetchMode = "WebView2";
                if (_webView is not null)
                {
                    var syncUrl = IsUsagePagePath(currentSource) ? currentSource : _usageUrl;
                    await SyncHttpSessionFromWebViewAsync(_webView, syncUrl, ct);
                }
            }
            else if (!hasRelayPreload && !IsUsagePagePath(currentSource))
            {
                HandleLoginRequired();
            }
            else
            {
                HandleFetchFailure();
            }
        }
        catch (OperationCanceledException)
        {
            if (_activeFetchId == fetchId &&
                _lastPassiveSuccessFetchId != fetchId &&
                !_isLoginWindowOpen &&
                _isGeminiRunning &&
                !_disposed)
            {
                HandleFetchFailure();
            }
        }
        catch
        {
            if (_activeFetchId == fetchId &&
                _lastPassiveSuccessFetchId != fetchId &&
                !_isLoginWindowOpen &&
                _isGeminiRunning &&
                !_disposed)
            {
                HandleFetchFailure();
            }
        }
        finally
        {
            if (_activeFetchId == fetchId)
            {
                _navigationTcs = null;
                _passiveSuccessTcs = null;
                _isFetching = false;

                // 兜底防滞留：若拉取因提前退出/取消结束，禁止让状态停留在 Loading/Refreshing 导致横幅常驻
                if (!_disposed && _snapshot.Status is QuotaStateStatus.Loading or QuotaStateStatus.Refreshing)
                {
                    PublishSnapshot(_snapshot with
                    {
                        Status = _snapshot.HasAnyData ? QuotaStateStatus.Ready : QuotaStateStatus.Idle,
                        StatusNote = null
                    });
                }

                // 单次 WebView2 拉取结束后释放重型页面并休眠渲染进程，随后按策略安排 10s 自动销毁
                if (enteredWebViewPath && !_disposed && !_isLoginWindowOpen && _webView is not null && _controller is not null)
                {
                    _ = SuspendHiddenWebViewAfterFetchAsync(fetchId, _controllerGeneration);
                }
            }

            if (ReferenceEquals(_fetchCts, localCts))
            {
                _fetchCts = null;
            }
        }
    }

    private async Task EnsureHiddenControllerAsync(CancellationToken ct)
    {
        if (_controller is not null && _webView is not null)
        {
            return;
        }

        var generation = _controllerGeneration;
        Directory.CreateDirectory(OverlayConfig.WebView2UserDataFolder);

        // 使用独立纯 Win32 不可见 HwndSource 作为宿主，销毁时确定性调用 DestroyWindow
        if (_hiddenHostSource is null || _hiddenHostSource.IsDisposed)
        {
            var hostParams = new HwndSourceParameters("GeminiQuotaOverlay_HiddenHost")
            {
                Width = 1,
                Height = 1,
                PositionX = -32000,
                PositionY = -32000,
                WindowStyle = WS_POPUP,
                ExtendedWindowStyle = NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE
            };
            _hiddenHostSource = new HwndSource(hostParams);
        }

        var hostHwnd = _hiddenHostSource.Handle;
        CoreWebView2Controller? createdController = null;

        try
        {
            var sharedEnv = await GetOrCreateSharedEnvironmentAsync(ct);

            if (IsInitInvalidated(generation, ct))
            {
                DestroyHiddenController(keepEnvironment: _isLoginWindowOpen);
                return;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    createdController = await sharedEnv.CreateCoreWebView2ControllerAsync(hostHwnd);
                    break;
                }
                catch (COMException) when (attempt == 0 && !IsInitInvalidated(generation, ct))
                {
                    await Task.Delay(300, ct);
                    if (IsInitInvalidated(generation, ct))
                    {
                        DestroyHiddenController(keepEnvironment: _isLoginWindowOpen);
                        return;
                    }

                    sharedEnv = await GetOrCreateSharedEnvironmentAsync(ct);
                }
            }

            if (createdController is null)
            {
                return;
            }

            // 若异步初始化期间 Gemini 已退出、已销毁或打开了登录窗，立即关闭刚创建的控制器防止残留僵尸子进程
            if (IsInitInvalidated(generation, ct))
            {
                try
                {
                    createdController.Close();
                }
                catch
                {
                    // 忽略关闭异常
                }

                DestroyHiddenController(keepEnvironment: _isLoginWindowOpen);
                return;
            }

            _controller = createdController;
            _hasActiveBrowserProcess = true;
            _awaitingBrowserProcessExit = false;
            _controller.IsVisible = false;
            _controller.Bounds = new Drawing.Rectangle(0, 0, 1280, 900);

            _webView = _controller.CoreWebView2;
            TrySetLowMemoryUsageTargetLevel(_webView);
            _webView.Settings.IsStatusBarEnabled = false;
            _webView.Settings.AreDevToolsEnabled = false;
            _webView.NavigationStarting += WebView_NavigationStarting;
            _webView.NavigationCompleted += WebView_NavigationCompleted;
            _webView.WebResourceResponseReceived += WebView_WebResourceResponseReceived;
        }
        catch
        {
            if (createdController is not null && !ReferenceEquals(createdController, _controller))
            {
                try
                {
                    createdController.Close();
                }
                catch
                {
                    // 忽略清理异常
                }
            }

            DestroyHiddenController(keepEnvironment: _isLoginWindowOpen);
            throw;
        }
    }

    private bool IsInitInvalidated(int expectedGeneration, CancellationToken ct) =>
        _disposed ||
        _isLoginWindowOpen ||
        !_isGeminiRunning ||
        ct.IsCancellationRequested ||
        _controllerGeneration != expectedGeneration ||
        _hiddenHostSource is null ||
        _hiddenHostSource.IsDisposed;

    private void WebView_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (string.Equals(e.Uri, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            _blankNavigationId = e.NavigationId;
        }
    }

    private void WebView_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_blankNavigationId != 0 && e.NavigationId == _blankNavigationId)
        {
            return;
        }

        _navigationTcs?.TrySetResult((e.IsSuccess, e.WebErrorStatus));
    }

    private async Task SuspendHiddenWebViewAfterFetchAsync(int expectedFetchId, int expectedGeneration)
    {
        try
        {
            if (_disposed ||
                _isLoginWindowOpen ||
                _isFetching ||
                _activeFetchId != expectedFetchId ||
                _controllerGeneration != expectedGeneration ||
                _webView is null ||
                _controller is null)
            {
                return;
            }

            try
            {
                _webView.Stop();
                _webView.Navigate("about:blank");
            }
            catch
            {
                // 忽略导航至空白页的偶发异常
            }

            await Task.Delay(250);

            if (_disposed ||
                _isLoginWindowOpen ||
                _isFetching ||
                _activeFetchId != expectedFetchId ||
                _controllerGeneration != expectedGeneration ||
                _webView is null ||
                _controller is null)
            {
                return;
            }

            _controller.IsVisible = false;
            TrySetLowMemoryUsageTargetLevel(_webView);
            await _webView.TrySuspendAsync();
        }
        catch
        {
            // TrySuspendAsync 仅作降耗优化，失败时安全忽略
        }
        finally
        {
            if (!_disposed &&
                !_isLoginWindowOpen &&
                !_isFetching &&
                _activeFetchId == expectedFetchId &&
                _controllerGeneration == expectedGeneration)
            {
                ScheduleWebViewPostSyncReleaseIfEligible();
            }
        }
    }

    private async void WebView_WebResourceResponseReceived(
        object? sender,
        CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        var generation = _controllerGeneration;
        var fetchIdAtEvent = _activeFetchId;
        try
        {
            var uri = e.Request.Uri;
            if (string.IsNullOrEmpty(uri) || e.Response.StatusCode != 200)
            {
                return;
            }

            if (!uri.Contains("GEMINI_WEB_GRAPHQL", StringComparison.OrdinalIgnoreCase) &&
                !uri.Contains("UsagePageQuery", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string? body;
            using (var stream = await e.Response.GetContentAsync())
            {
                if (stream is null)
                {
                    return;
                }

                using var reader = new StreamReader(stream);
                body = await reader.ReadToEndAsync();
            }

            if (_disposed || _controllerGeneration != generation || _isLoginWindowOpen || !_isGeminiRunning)
            {
                return;
            }

            var payload = body;
            // 立即释放局部引用，绝不落盘或打印
            body = null;

            var extracted = await Task.Run(() => QuotaParser.ExtractFromSingleResponse(payload));
            payload = null;

            if (_disposed || _controllerGeneration != generation || _isLoginWindowOpen || !_isGeminiRunning)
            {
                return;
            }

            if (extracted.HasAny)
            {
                ApplyExtractedPools(extracted, isFullDomExtraction: false);

                if (_isFetching && _activeFetchId == fetchIdAtEvent)
                {
                    _lastPassiveSuccessFetchId = fetchIdAtEvent;
                    if (extracted.FiveHourly is not null && extracted.Weekly is not null)
                    {
                        _passiveSuccessTcs?.TrySetResult(true);
                    }
                }
            }
        }
        catch
        {
            // 被动兜底通道忽略单次异常
        }
    }

    private static async Task<(QuotaParser.ExtractedUsagePools Pools, bool HasRelayPreload)> ExtractFromDomAsync(
        CoreWebView2 webView,
        CancellationToken ct)
    {
        const string script = """
            (() => {
              const relayNodes = Array.from(document.querySelectorAll('[data-bg3-relay-preload]'));
              const jsonScripts = Array.from(document.querySelectorAll('script[type="application/json"]'));
              const relaySet = new Set(relayNodes);
              const relayTexts = relayNodes.map(el => el.textContent || '');
              const otherJsonTexts = jsonScripts
                .filter(el => !relaySet.has(el))
                .map(el => el.textContent || '');
              return {
                hasRelayPreload: relayNodes.length > 0,
                relayTexts,
                otherJsonTexts
              };
            })();
            """;

        var rawResult = await webView.ExecuteScriptAsync(script);
        if (string.IsNullOrWhiteSpace(rawResult) || rawResult == "null")
        {
            return (new QuotaParser.ExtractedUsagePools(null, null), false);
        }

        // 将大体积 DOM JSON 解析与分片拼接移至后台线程池，避免阻塞 WPF UI 动画
        return await Task.Run(() => ParseDomExtractionResult(rawResult), ct);
    }

    private static (QuotaParser.ExtractedUsagePools Pools, bool HasRelayPreload) ParseDomExtractionResult(string rawResult)
    {
        using var doc = JsonDocument.Parse(rawResult);
        var root = doc.RootElement;

        var hasRelay = root.TryGetProperty("hasRelayPreload", out var hrEl) && hrEl.ValueKind == JsonValueKind.True;

        var relayTexts = new List<string>();
        if (root.TryGetProperty("relayTexts", out var rArr) && rArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        relayTexts.Add(s);
                    }
                }
            }
        }

        var otherTexts = new List<string>();
        if (root.TryGetProperty("otherJsonTexts", out var oArr) && oArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in oArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        otherTexts.Add(s);
                    }
                }
            }
        }

        var pools = QuotaParser.ExtractFromRelayAndScripts(relayTexts, otherTexts);
        relayTexts.Clear();
        otherTexts.Clear();

        return (pools, hasRelay);
    }

    private void ApplyExtractedPools(QuotaParser.ExtractedUsagePools extracted, bool isFullDomExtraction = false)
    {
        _consecutiveFailures = 0;
        _lastSuccessUtc = DateTimeOffset.UtcNow;

        var nowLocal = DateTimeOffset.Now;

        QuotaPoolSnapshot? ResolvePool(QuotaPoolSnapshot? incoming, QuotaPoolSnapshot? existing)
        {
            if (incoming is not null)
            {
                return incoming;
            }

            // 完整 DOM 提取缺失某池且旧池重置时间已过期时，不再沿用陈旧缓存
            if (isFullDomExtraction &&
                existing?.WindowRefreshesAtLocal is DateTimeOffset oldReset &&
                oldReset < nowLocal)
            {
                return null;
            }

            return existing;
        }

        var nextFiveHourly = ResolvePool(extracted.FiveHourly, _snapshot.FiveHourly);
        var nextWeekly = ResolvePool(extracted.Weekly, _snapshot.Weekly);
        var nextExtraUsageActive = isFullDomExtraction
            ? extracted.HasExtraUsageActive
            : (extracted.HasExtraUsageActive || _snapshot.HasExtraUsageActive);

        var nextSnapshot = new QuotaSnapshot(
            FiveHourly: nextFiveHourly,
            Weekly: nextWeekly,
            LastSuccessLocal: nowLocal,
            Status: QuotaStateStatus.Ready,
            StatusNote: null,
            HasExtraUsageActive: nextExtraUsageActive);

        PublishSnapshot(nextSnapshot);
        QueueExportAnonymizedSnapshot(nextSnapshot);
    }

    private static void TrySetLowMemoryUsageTargetLevel(CoreWebView2? webView)
    {
        if (webView is null)
        {
            return;
        }

        try
        {
            webView.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
        }
        catch
        {
            // 低内存策略仅作降耗优化，失败时安全忽略
        }
    }

    private static void QueueExportAnonymizedSnapshot(QuotaSnapshot snapshot)
    {
        var seq = Interlocked.Increment(ref _snapshotWriteSequence);
        _ = Task.Run(() => WriteAnonymizedSnapshotAtomic(snapshot, seq));
    }

    private static void WriteAnonymizedSnapshotAtomic(QuotaSnapshot snapshot, long seq)
    {
        lock (SnapshotFileWriteLock)
        {
            if (seq < Volatile.Read(ref _snapshotWriteSequence))
            {
                return;
            }

            try
            {
                var targetPath = OverlayConfig.QuotaSnapshotFilePath;
                var dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var payload = new AnonymizedQuotaSnapshotFile(
                    SchemaVersion: 1,
                    UpdatedAt: snapshot.LastSuccessLocal ?? DateTimeOffset.Now,
                    Status: snapshot.Status.ToString(),
                    FiveHour: ToAnonymizedPool(snapshot.FiveHourly),
                    Weekly: ToAnonymizedPool(snapshot.Weekly),
                    HasExtraUsageActive: snapshot.HasExtraUsageActive);

                var json = JsonSerializer.Serialize(payload, SnapshotExportJsonOptions);
                var tmpPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tmpPath, json, Utf8NoBom);
                    File.Move(tmpPath, targetPath, overwrite: true);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tmpPath))
                        {
                            File.Delete(tmpPath);
                        }
                    }
                    catch
                    {
                        // 忽略临时文件清理异常
                    }
                }
            }
            catch
            {
                // 快照落盘失败静默容错，绝不影响主流程
            }
        }
    }

    private static AnonymizedPoolEntry? ToAnonymizedPool(QuotaPoolSnapshot? pool)
    {
        if (pool is null)
        {
            return null;
        }

        var remaining = Math.Round(Math.Clamp(pool.RemainingRatio * 100.0, 0.0, 100.0), 1, MidpointRounding.AwayFromZero);
        var used = Math.Round(Math.Clamp(pool.PercentageUsed * 100.0, 0.0, 100.0), 1, MidpointRounding.AwayFromZero);
        return new AnonymizedPoolEntry(
            RemainingPercent: remaining,
            UsedPercent: used,
            ResetsAt: pool.WindowRefreshesAtLocal);
    }

    private sealed record AnonymizedQuotaSnapshotFile(
        [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
        [property: JsonPropertyName("updatedAt")] DateTimeOffset UpdatedAt,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("fiveHour")] AnonymizedPoolEntry? FiveHour,
        [property: JsonPropertyName("weekly")] AnonymizedPoolEntry? Weekly,
        [property: JsonPropertyName("hasExtraUsageActive")] bool HasExtraUsageActive);

    private sealed record AnonymizedPoolEntry(
        [property: JsonPropertyName("remainingPercent")] double RemainingPercent,
        [property: JsonPropertyName("usedPercent")] double UsedPercent,
        [property: JsonPropertyName("resetsAt")] DateTimeOffset? ResetsAt);

    private void HandleFetchFailure()
    {
        _consecutiveFailures = Math.Min(_consecutiveFailures + 1, 10);

        PublishSnapshot(_snapshot with
        {
            Status = QuotaStateStatus.CachedWithError,
            StatusNote = _snapshot.HasAnyData ? "更新失败/已缓存" : "获取失败，稍后自动重试"
        });
    }

    private void HandleLoginRequired()
    {
        _consecutiveFailures = 0;
        _httpSession.ClearSession();
        _httpCooldownUntilUtc = null;
        _consecutiveFallbacksOnSameSession = 0;
        _consecutivePostSyncFallbacks = 0;
        _awaitingFirstHttpSuccessAfterSync = false;

        PublishSnapshot(_snapshot with
        {
            Status = QuotaStateStatus.LoginRequired,
            StatusNote = "需重新登录 Google"
        });
    }

    private void PublishSnapshot(QuotaSnapshot next)
    {
        _snapshot = next;
        SnapshotChanged?.Invoke(next);
    }

    private static bool IsGoogleSignInUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith(".accounts.google.com", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsUsagePagePath(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               uri.Host.Equals("gemini.google.com", StringComparison.OrdinalIgnoreCase) &&
               UsagePathRegex.IsMatch(uri.AbsolutePath);
    }

    internal static string NormalizeUsageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return DefaultUsageUrl;
        }

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.Host.Equals("gemini.google.com", StringComparison.OrdinalIgnoreCase) ||
            !UsagePathRegex.IsMatch(uri.AbsolutePath))
        {
            return DefaultUsageUrl;
        }

        var slotMatch = UsageSlotRegex.Match(uri.AbsolutePath);
        return slotMatch.Success
            ? $"https://gemini.google.com/{slotMatch.Groups[1].Value.ToLowerInvariant()}/usage"
            : DefaultUsageUrl;
    }

    private void CancelInFlightFetch()
    {
        _activeFetchId++;

        var cts = _fetchCts;
        _fetchCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 局部 using 已释放则忽略
            }
            catch
            {
                // 忽略其他取消异常
            }
        }

        _navigationTcs?.TrySetCanceled();
        _navigationTcs = null;
        _passiveSuccessTcs?.TrySetResult(false);
        _passiveSuccessTcs = null;
        _isFetching = false;

        // 同步兜底回退：_activeFetchId 自增后原 TriggerFetchAsync.finally 会跳过状态重置，
        // 必须在此同步清除 Loading/Refreshing 防止浮卡刷新锁定永久卡死
        if (!_disposed && _snapshot.Status is QuotaStateStatus.Loading or QuotaStateStatus.Refreshing)
        {
            PublishSnapshot(_snapshot with
            {
                Status = _snapshot.HasAnyData ? QuotaStateStatus.Ready : QuotaStateStatus.Idle,
                StatusNote = null
            });
        }
    }

    private void DestroyHiddenController(bool keepEnvironment = false)
    {
        _webViewReleaseTimer.Stop();
        _controllerGeneration++;
        _controllerSuspendedForLogin = false;

        // 1. 停止当前导航并解绑全部事件
        if (_webView is not null)
        {
            try
            {
                _webView.Stop();
            }
            catch
            {
                // 忽略已停止异常
            }

            _webView.NavigationStarting -= WebView_NavigationStarting;
            _webView.NavigationCompleted -= WebView_NavigationCompleted;
            _webView.WebResourceResponseReceived -= WebView_WebResourceResponseReceived;
            _webView = null;
        }

        _blankNavigationId = 0;

        // 2. 关闭并释放 CoreWebView2Controller
        var hadController = _controller is not null;
        if (_controller is not null)
        {
            try
            {
                _controller.Close();
            }
            catch
            {
                // 忽略释放过程中的 COM 异常
            }

            _controller = null;
        }

        if (hadController)
        {
            ArmBrowserProcessExitWaitIfNoControllersRemain();
        }

        // 3. 按需清空共享环境引用，便于底层 COM RCW 回收释放 msedgewebview2.exe 子进程
        if (!keepEnvironment)
        {
            ReleaseEnvironmentReference();
        }

        // 4. 确定性销毁隐藏宿主 Win32 HWND
        if (_hiddenHostSource is not null)
        {
            try
            {
                if (!_hiddenHostSource.IsDisposed)
                {
                    _hiddenHostSource.Dispose();
                }
            }
            catch
            {
                // 忽略已销毁句柄异常
            }

            _hiddenHostSource = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
        CancelPowerResumeProbe();
        _schedulerTimer.Stop();
        _webViewReleaseTimer.Stop();
        CancelInFlightFetch();
        DestroyHiddenController(keepEnvironment: false);
        _httpSession.Dispose();
    }
}
