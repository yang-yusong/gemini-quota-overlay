using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace QuotaProbe;

public partial class MainWindow : Window
{
    private const string UsageUrl = "https://gemini.google.com/usage";
    private static readonly string IsolatedUserDataFolder = Path.Combine(AppContext.BaseDirectory, "data", "webview2");
    private const int MaxAggregatedKeywordPaths = 25;
    private const int MaxAggregatedPreviews = 8;
    private const int MaxAggregatedPreviewChars = 2500;

    private string _webView2Version = "(初始化中)";
    private string _currentHostAndPath = "(未加载)";
    private string? _lastManualExtractHostAndPath;
    private string _lastPageTitle = "(未获取)";
    private int _lastJsonScriptCount;
    private bool _lastHasBg3RelayPreload;
    private int _graphQlResponseCount;
    private readonly Dictionary<int, int> _graphQlStatusCodes = new();
    private readonly Dictionary<(string HostAndPath, int StatusCode), int> _underscoreEndpoints = new();

    private ChannelSnapshot _channel1 = new(false, null, Array.Empty<QuotaPoolInfo>());
    private ChannelSnapshot _channel2 = new(false, null, Array.Empty<QuotaPoolInfo>());
    private List<CandidateNodeDiagnostic> _candidateNodes = new();
    private List<RelayStreamDiagnostic> _relayStreams = new();
    private List<string> _channel1KeywordPaths = new();
    private List<KeywordHitPreview> _channel1KeywordPreviews = new();
    private List<string> _channel2KeywordPaths = new();
    private List<KeywordHitPreview> _channel2KeywordPreviews = new();
    private string? _lastNotice = "正在初始化独立 WebView2 会话...";

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        RenderReport();
        await InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            Directory.CreateDirectory(IsolatedUserDataFolder);

            var environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: IsolatedUserDataFolder);

            await Browser.EnsureCoreWebView2Async(environment);

            _webView2Version = environment.BrowserVersionString;
            // 保持默认原生浏览器指纹，不修改 User-Agent
            Browser.CoreWebView2.WebResourceResponseReceived += CoreWebView2_WebResourceResponseReceived;
            Browser.CoreWebView2.SourceChanged += (_, _) =>
            {
                _currentHostAndPath = QuotaParser.SanitizeHostAndPath(Browser.CoreWebView2.Source);
                RenderReport();
            };
            Browser.CoreWebView2.NavigationCompleted += (_, args) =>
            {
                var newHostAndPath = QuotaParser.SanitizeHostAndPath(Browser.CoreWebView2.Source);
                _currentHostAndPath = newHostAndPath;

                var docTitle = Browser.CoreWebView2.DocumentTitle;
                if (!string.IsNullOrWhiteSpace(docTitle))
                {
                    _lastPageTitle = docTitle;
                }

                // 若当前页面 Host+Path 未变化且已执行过手动提取，不覆盖手动提取提示
                var samePageAfterManualExtract =
                    _channel2.CapturedAtLocal is not null &&
                    !string.IsNullOrEmpty(_lastManualExtractHostAndPath) &&
                    string.Equals(_lastManualExtractHostAndPath, newHostAndPath, StringComparison.OrdinalIgnoreCase);

                if (!samePageAfterManualExtract)
                {
                    _lastNotice = args.IsSuccess
                        ? "页面加载完成。若已登录，请点击「提取额度」查看脱敏结果。"
                        : $"导航未成功完成 (WebErrorStatus: {args.WebErrorStatus})。";
                }

                RenderReport();
            };

            _lastNotice = "WebView2 初始化完成，正在打开 Gemini 用量页...";
            RenderReport();
            Browser.CoreWebView2.Navigate(UsageUrl);
        }
        catch (Exception ex)
        {
            _lastNotice = $"WebView2 初始化失败: {ex.GetType().Name} - {QuotaParser.SanitizeInlineValue(ex.Message)}";
            RenderReport();
        }
    }

    private async void CoreWebView2_WebResourceResponseReceived(
        object? sender,
        CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            var uri = e.Request.Uri;
            if (string.IsNullOrEmpty(uri))
            {
                return;
            }

            var statusCode = e.Response.StatusCode;
            var recordedUnderscore = false;

            // 只读统计 gemini.google.com/_/ 后台接口路径与状态码（严禁包含 QueryString）
            if (Uri.TryCreate(uri, UriKind.Absolute, out var parsedUri) &&
                parsedUri.Host.Equals("gemini.google.com", StringComparison.OrdinalIgnoreCase) &&
                parsedUri.AbsolutePath.StartsWith("/_/", StringComparison.Ordinal))
            {
                var safeHostAndPath = QuotaParser.SanitizeInlineValue($"{parsedUri.Host}{parsedUri.AbsolutePath}");
                var epKey = (safeHostAndPath, statusCode);
                _underscoreEndpoints[epKey] = _underscoreEndpoints.TryGetValue(epKey, out var epCount)
                    ? epCount + 1
                    : 1;
                recordedUnderscore = true;
            }

            var isTargetGraphQl =
                uri.Contains("GEMINI_WEB_GRAPHQL", StringComparison.OrdinalIgnoreCase) ||
                uri.Contains("UsagePageQuery", StringComparison.OrdinalIgnoreCase);

            if (!isTargetGraphQl)
            {
                if (recordedUnderscore)
                {
                    RenderReport();
                }
                return;
            }

            _graphQlResponseCount++;
            _graphQlStatusCodes[statusCode] = _graphQlStatusCodes.TryGetValue(statusCode, out var count)
                ? count + 1
                : 1;

            if (statusCode != 200)
            {
                RenderReport();
                return;
            }

            string? body = null;
            try
            {
                using var stream = await e.Response.GetContentAsync();
                if (stream is not null)
                {
                    using var reader = new StreamReader(stream);
                    body = await reader.ReadToEndAsync();
                }
            }
            catch
            {
                // 部分响应体可能为空或已被浏览器释放，忽略并保持诊断计数
                RenderReport();
                return;
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                RenderReport();
                return;
            }

            var analysis = QuotaParser.AnalyzeJsonText(body, "channel1");
            // 立即丢弃原始响应体，仅保留脱敏后的配额池与结构骨架
            body = null;

            if (analysis.KeywordPaths.Count > 0 || analysis.KeywordPreviews.Count > 0)
            {
                MergeKeywordDiagnostics(
                    _channel1KeywordPaths,
                    _channel1KeywordPreviews,
                    analysis.KeywordPaths,
                    analysis.KeywordPreviews);
            }

            if (analysis.Pools.Count > 0)
            {
                _channel1 = new ChannelSnapshot(
                    HasHit: true,
                    CapturedAtLocal: DateTimeOffset.Now,
                    Pools: analysis.Pools);
                _lastNotice = $"通道 1 已被动捕获 {analysis.Pools.Count} 个配额池节点。";
            }

            RenderReport();
        }
        catch
        {
            // 忽略单次响应解析异常，避免影响正常浏览
        }
    }

    private void BtnGoUsage_Click(object sender, RoutedEventArgs e)
    {
        if (Browser.CoreWebView2 is null)
        {
            _lastNotice = "WebView2 尚未初始化完成，请稍后再试。";
            RenderReport();
            return;
        }

        _lastNotice = "正在导航至 Gemini 用量页...";
        RenderReport();
        Browser.CoreWebView2.Navigate(UsageUrl);
    }

    private async void BtnExtractQuota_Click(object sender, RoutedEventArgs e)
    {
        if (Browser.CoreWebView2 is null)
        {
            _lastNotice = "WebView2 尚未初始化完成，无法提取。";
            RenderReport();
            return;
        }

        BtnExtractQuota.IsEnabled = false;
        try
        {
            _currentHostAndPath = QuotaParser.SanitizeHostAndPath(Browser.CoreWebView2.Source);
            _lastManualExtractHostAndPath = _currentHostAndPath;

            // 严格保持 data-bg3-relay-preload 节点原始 DOM 文档顺序，再追加去重后的其他 application/json 脚本
            const string script = """
                (() => {
                  const relayNodes = Array.from(document.querySelectorAll('[data-bg3-relay-preload]'));
                  const jsonScripts = Array.from(document.querySelectorAll('script[type="application/json"]'));
                  const ordered = Array.from(new Set([...relayNodes, ...jsonScripts]));
                  const candidates = ordered.map((el, idx) => {
                    const text = el.textContent || '';
                    return {
                      idx,
                      tagName: (el.tagName || '').toLowerCase(),
                      type: el.getAttribute('type') || '',
                      isRelayPreload: el.hasAttribute('data-bg3-relay-preload'),
                      attrNames: Array.from(el.attributes || []).map(a => a.name),
                      textLength: text.length,
                      text
                    };
                  });
                  return {
                    title: document.title || '',
                    jsonScriptCount: jsonScripts.length,
                    hasBg3RelayPreload: relayNodes.length > 0,
                    candidates
                  };
                })();
                """;

            var rawResult = await Browser.CoreWebView2.ExecuteScriptAsync(script);
            if (string.IsNullOrWhiteSpace(rawResult) || rawResult == "null")
            {
                _lastNotice = "页面脚本未返回数据。";
                RenderReport();
                return;
            }

            using var doc = JsonDocument.Parse(rawResult);
            var root = doc.RootElement;

            var extractedTitle = root.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                ? titleEl.GetString() ?? string.Empty
                : string.Empty;
            if (!string.IsNullOrWhiteSpace(extractedTitle))
            {
                _lastPageTitle = extractedTitle;
            }

            _lastJsonScriptCount = root.TryGetProperty("jsonScriptCount", out var cntEl) && cntEl.TryGetInt32(out var cnt)
                ? cnt
                : 0;

            _lastHasBg3RelayPreload = root.TryGetProperty("hasBg3RelayPreload", out var preEl) &&
                                      preEl.ValueKind == JsonValueKind.True;

            var collectedPools = new List<QuotaPoolInfo>();
            var nodeSummaries = new List<CandidateNodeDiagnostic>();
            var ch2KeywordPaths = new List<string>();
            var ch2KeywordPreviews = new List<KeywordHitPreview>();
            var relayPreloadTextsInDomOrder = new List<string>();

            if (root.TryGetProperty("candidates", out var candidatesEl) && candidatesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in candidatesEl.EnumerateArray())
                {
                    var idx = item.TryGetProperty("idx", out var idxEl) && idxEl.TryGetInt32(out var iVal)
                        ? iVal
                        : nodeSummaries.Count;

                    var tagName = item.TryGetProperty("tagName", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                        ? tagEl.GetString() ?? "unknown"
                        : "unknown";

                    var typeAttr = item.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                        ? typeEl.GetString() ?? string.Empty
                        : string.Empty;

                    var isPreload = item.TryGetProperty("isRelayPreload", out var isPreEl) &&
                                    isPreEl.ValueKind == JsonValueKind.True;

                    var attrNames = new List<string>();
                    if (item.TryGetProperty("attrNames", out var attrsEl) && attrsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in attrsEl.EnumerateArray())
                        {
                            if (a.ValueKind == JsonValueKind.String)
                            {
                                var aName = a.GetString();
                                if (!string.IsNullOrWhiteSpace(aName))
                                {
                                    attrNames.Add(aName);
                                }
                            }
                        }
                    }

                    var textLength = item.TryGetProperty("textLength", out var lenEl) && lenEl.TryGetInt32(out var lVal)
                        ? lVal
                        : 0;

                    var candidateText = item.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String
                        ? textEl.GetString()
                        : null;

                    if (isPreload && !string.IsNullOrWhiteSpace(candidateText))
                    {
                        relayPreloadTextsInDomOrder.Add(candidateText);
                    }

                    var prefix = isPreload
                        ? $"{tagName}[data-bg3-relay-preload#{idx}]"
                        : $"{tagName}[type=application/json#{idx}]";

                    var analysis = QuotaParser.AnalyzeJsonText(candidateText, prefix);
                    // 立即释放单节点文本引用
                    candidateText = null;

                    nodeSummaries.Add(new CandidateNodeDiagnostic(
                        Index: idx,
                        TagName: tagName,
                        TypeAttr: typeAttr,
                        IsRelayPreload: isPreload,
                        AttrNames: attrNames,
                        TextLength: textLength,
                        JsonParseOk: analysis.JsonParseOk,
                        ParseErrorType: analysis.ParseErrorType));

                    if (analysis.Pools.Count > 0)
                    {
                        collectedPools.AddRange(analysis.Pools);
                    }

                    if (analysis.KeywordPaths.Count > 0 || analysis.KeywordPreviews.Count > 0)
                    {
                        MergeKeywordDiagnostics(
                            ch2KeywordPaths,
                            ch2KeywordPreviews,
                            analysis.KeywordPaths,
                            analysis.KeywordPreviews);
                    }
                }
            }

            // 对全部 data-bg3-relay-preload 节点按严格 DOM 顺序执行 Relay 分片拼接解析
            var relayResult = QuotaParser.ParseRelayPreloadStreams(relayPreloadTextsInDomOrder);
            relayPreloadTextsInDomOrder.Clear();

            if (relayResult.Pools.Count > 0)
            {
                collectedPools.AddRange(relayResult.Pools);
            }

            if (relayResult.KeywordPaths.Count > 0 || relayResult.KeywordPreviews.Count > 0)
            {
                MergeKeywordDiagnostics(
                    ch2KeywordPaths,
                    ch2KeywordPreviews,
                    relayResult.KeywordPaths,
                    relayResult.KeywordPreviews);
            }

            var finalCh2Pools = QuotaParser.DeduplicatePools(collectedPools);

            _candidateNodes = nodeSummaries;
            _relayStreams = relayResult.Streams.ToList();
            _channel2KeywordPaths = ch2KeywordPaths;
            _channel2KeywordPreviews = ch2KeywordPreviews;

            _channel2 = new ChannelSnapshot(
                HasHit: finalCh2Pools.Count > 0,
                CapturedAtLocal: DateTimeOffset.Now,
                Pools: finalCh2Pools);

            _lastNotice = finalCh2Pools.Count > 0
                ? $"手动提取完成：通道 2 命中 {finalCh2Pools.Count} 个配额池节点。"
                : (_channel1.HasHit
                    ? "手动提取完成：通道 2 未命中，当前展示通道 1 已捕获结果。"
                    : "手动提取完成：两通道均未命中配额池，已输出脱敏 Relay 分片与结构诊断。");
        }
        catch (Exception ex)
        {
            _lastNotice = $"提取过程发生异常: {ex.GetType().Name} - {QuotaParser.SanitizeInlineValue(ex.Message)}";
        }
        finally
        {
            BtnExtractQuota.IsEnabled = true;
            RenderReport();
        }
    }

    private static void MergeKeywordDiagnostics(
        List<string> targetPaths,
        List<KeywordHitPreview> targetPreviews,
        IReadOnlyList<string> newPaths,
        IReadOnlyList<KeywordHitPreview> newPreviews)
    {
        var seenPaths = new HashSet<string>(targetPaths, StringComparer.Ordinal);
        foreach (var p in newPaths)
        {
            if (targetPaths.Count >= MaxAggregatedKeywordPaths)
            {
                break;
            }

            if (seenPaths.Add(p))
            {
                targetPaths.Add(p);
            }
        }

        var seenPreviewPaths = new HashSet<string>(targetPreviews.Select(x => x.JsonPath), StringComparer.Ordinal);
        var currentChars = targetPreviews.Sum(x => x.SanitizedPreview.Length);
        foreach (var prev in newPreviews)
        {
            if (targetPreviews.Count >= MaxAggregatedPreviews || currentChars >= MaxAggregatedPreviewChars)
            {
                break;
            }

            if (!seenPreviewPaths.Add(prev.JsonPath))
            {
                continue;
            }

            var remaining = MaxAggregatedPreviewChars - currentChars;
            if (remaining <= 32)
            {
                break;
            }

            var text = prev.SanitizedPreview.Length > remaining
                ? prev.SanitizedPreview[..Math.Max(0, remaining - 15)] + "...(truncated)"
                : prev.SanitizedPreview;

            targetPreviews.Add(new KeywordHitPreview(prev.JsonPath, text));
            currentChars += text.Length;
        }
    }

    private void BtnCopyReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(TxtReport.Text ?? string.Empty);
            _lastNotice = "脱敏报告已复制到剪贴板。";
            RenderReport();
        }
        catch (Exception ex)
        {
            _lastNotice = $"复制剪贴板失败: {ex.GetType().Name}";
            RenderReport();
        }
    }

    private void RenderReport()
    {
        var mergedPaths = new List<string>();
        var mergedPreviews = new List<KeywordHitPreview>();
        MergeKeywordDiagnostics(mergedPaths, mergedPreviews, _channel2KeywordPaths, _channel2KeywordPreviews);
        MergeKeywordDiagnostics(mergedPaths, mergedPreviews, _channel1KeywordPaths, _channel1KeywordPreviews);

        var sortedEndpoints = _underscoreEndpoints
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key.HostAndPath, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key.StatusCode)
            .Select(kv => new EndpointStat(kv.Key.HostAndPath, kv.Key.StatusCode, kv.Value))
            .ToList();

        var snapshot = new DiagnosticSnapshot(
            WebView2Version: _webView2Version,
            CurrentHostAndPath: _currentHostAndPath,
            PageTitle: _lastPageTitle,
            JsonScriptCount: _lastJsonScriptCount,
            HasBg3RelayPreload: _lastHasBg3RelayPreload,
            GraphQlResponseCount: _graphQlResponseCount,
            GraphQlStatusCodes: new Dictionary<int, int>(_graphQlStatusCodes),
            Channel1: _channel1,
            Channel2: _channel2,
            CandidateNodes: _candidateNodes,
            RelayStreams: _relayStreams,
            KeywordPaths: mergedPaths,
            KeywordPreviews: mergedPreviews,
            UnderscoreEndpoints: sortedEndpoints,
            LastNotice: _lastNotice);

        TxtReport.Text = QuotaParser.BuildSanitizedReport(snapshot);
    }
}
