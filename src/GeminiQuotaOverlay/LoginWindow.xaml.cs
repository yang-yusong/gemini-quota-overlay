using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace GeminiQuotaOverlay;

public partial class LoginWindow : Window
{
    private readonly Func<CancellationToken, Task<CoreWebView2Environment>>? _getSharedEnvironmentAsync;
    private readonly Action? _onControllerReady;
    private readonly Action? _onControllerDisposed;
    private readonly Func<CoreWebView2, string?, Task<bool>>? _onSyncHttpSessionAsync;
    private readonly string _initialUsageUrl;

    private bool _checkingUsageReady;
    private bool _isClosed;
    private bool _controllerInitialized;

    public bool LoginSucceeded { get; private set; }

    internal QuotaParser.ExtractedUsagePools? ExtractedPools { get; private set; }

    public string? DetectedUsageUrl { get; private set; }

    public LoginWindow()
        : this(
            getSharedEnvironmentAsync: null,
            onControllerReady: null,
            onControllerDisposed: null,
            onSyncHttpSessionAsync: null,
            initialUsageUrl: null)
    {
    }

    internal LoginWindow(
        Func<CancellationToken, Task<CoreWebView2Environment>>? getSharedEnvironmentAsync,
        Action? onControllerReady,
        Action? onControllerDisposed,
        Func<CoreWebView2, string?, Task<bool>>? onSyncHttpSessionAsync,
        string? initialUsageUrl)
    {
        _getSharedEnvironmentAsync = getSharedEnvironmentAsync;
        _onControllerReady = onControllerReady;
        _onControllerDisposed = onControllerDisposed;
        _onSyncHttpSessionAsync = onSyncHttpSessionAsync;
        _initialUsageUrl = HiddenQuotaEngine.NormalizeUsageUrl(initialUsageUrl);

        InitializeComponent();
        Loaded += LoginWindow_Loaded;
        Closed += LoginWindow_Closed;
    }

    private async void LoginWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(OverlayConfig.WebView2UserDataFolder);

            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (_isClosed)
                {
                    return;
                }

                var environment = _getSharedEnvironmentAsync is not null
                    ? await _getSharedEnvironmentAsync(CancellationToken.None)
                    : await CoreWebView2Environment.CreateAsync(
                        browserExecutableFolder: null,
                        userDataFolder: OverlayConfig.WebView2UserDataFolder);

                if (_isClosed)
                {
                    return;
                }

                try
                {
                    await Browser.EnsureCoreWebView2Async(environment);
                    break;
                }
                catch (COMException) when (attempt == 0 && !_isClosed)
                {
                    await Task.Delay(300);
                }
            }

            if (_isClosed || Browser.CoreWebView2 is null)
            {
                return;
            }

            _controllerInitialized = true;
            _onControllerReady?.Invoke();

            // 严格保留默认原生 User-Agent
            Browser.CoreWebView2.NavigationCompleted += CoreWebView2_NavigationCompleted;
            Browser.CoreWebView2.Navigate(_initialUsageUrl);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                TxtHint.Text = $"登录窗口初始化失败 ({ex.GetType().Name})，请关闭后重试。";
            }
        }
    }

    private async void CoreWebView2_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess || _checkingUsageReady || _isClosed || Browser.CoreWebView2 is null)
        {
            return;
        }

        var source = Browser.CoreWebView2.Source ?? string.Empty;
        if (!HiddenQuotaEngine.IsUsagePagePath(source))
        {
            return;
        }

        _checkingUsageReady = true;
        try
        {
            await Task.Delay(700);
            if (_isClosed || Browser.CoreWebView2 is null)
            {
                return;
            }

            const string script = """
                (() => {
                  const relayNodes = Array.from(document.querySelectorAll('[data-bg3-relay-preload]'));
                  const jsonScripts = Array.from(document.querySelectorAll('script[type="application/json"]'));
                  const relaySet = new Set(relayNodes);
                  return {
                    relayTexts: relayNodes.map(el => el.textContent || ''),
                    otherJsonTexts: jsonScripts.filter(el => !relaySet.has(el)).map(el => el.textContent || '')
                  };
                })();
                """;

            var raw = await Browser.CoreWebView2.ExecuteScriptAsync(script);
            if (_isClosed || string.IsNullOrWhiteSpace(raw) || raw == "null")
            {
                return;
            }

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            var relayTexts = new List<string>();
            if (root.TryGetProperty("relayTexts", out var rArr) && rArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in rArr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                    {
                        relayTexts.Add(s);
                    }
                }
            }

            var otherTexts = new List<string>();
            if (root.TryGetProperty("otherJsonTexts", out var oArr) && oArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in oArr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                    {
                        otherTexts.Add(s);
                    }
                }
            }

            var extracted = QuotaParser.ExtractFromRelayAndScripts(relayTexts, otherTexts);
            relayTexts.Clear();
            otherTexts.Clear();

            if (extracted.HasAny && !_isClosed)
            {
                LoginSucceeded = true;
                ExtractedPools = extracted;
                DetectedUsageUrl = HiddenQuotaEngine.NormalizeUsageUrl(Browser.CoreWebView2?.Source ?? source);

                if (_onSyncHttpSessionAsync is not null && Browser.CoreWebView2 is not null)
                {
                    try
                    {
                        await _onSyncHttpSessionAsync(Browser.CoreWebView2, DetectedUsageUrl);
                    }
                    catch
                    {
                        // 会话同步失败时仍按既有 WebView2 流程继续
                    }
                }

                if (!_isClosed)
                {
                    TxtHint.Text = "已检测到有效用量数据，正在切换回静默模式...";
                    await Task.Delay(350);
                    if (!_isClosed)
                    {
                        Close();
                    }
                }
            }
        }
        catch
        {
            // 忽略单次校验异常，允许用户手动关闭窗口
        }
        finally
        {
            _checkingUsageReady = false;
        }
    }

    private async void BtnDone_Click(object sender, RoutedEventArgs e)
    {
        var currentSource = Browser.CoreWebView2?.Source;
        if (HiddenQuotaEngine.IsUsagePagePath(currentSource))
        {
            DetectedUsageUrl = HiddenQuotaEngine.NormalizeUsageUrl(currentSource);
            if (_onSyncHttpSessionAsync is not null && Browser.CoreWebView2 is not null)
            {
                try
                {
                    await _onSyncHttpSessionAsync(Browser.CoreWebView2, DetectedUsageUrl);
                }
                catch
                {
                    // 忽略关闭前同步异常
                }
            }
        }

        if (!_isClosed)
        {
            Close();
        }
    }

    private void LoginWindow_Closed(object? sender, EventArgs e)
    {
        _isClosed = true;

        try
        {
            if (Browser.CoreWebView2 is not null)
            {
                Browser.CoreWebView2.NavigationCompleted -= CoreWebView2_NavigationCompleted;
            }

            Browser.Dispose();
        }
        catch
        {
            // 忽略释放异常
        }
        finally
        {
            if (_controllerInitialized)
            {
                _controllerInitialized = false;
                _onControllerDisposed?.Invoke();
            }
        }
    }
}
