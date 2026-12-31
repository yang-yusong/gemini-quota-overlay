using System.Net.Http;
using System.Text.Json;

namespace GeminiQuotaOverlay;

public sealed record AvailableUpdateInfo(
    string DisplayVersionTag,
    Version Version,
    string ReleaseUrl);

internal sealed class UpdateChecker : IDisposable
{
    private const string LatestReleaseApiUrl =
        "https://api.github.com/repos/yang-yusong/gemini-quota-overlay/releases/latest";

    private const string FallbackReleasePageUrl =
        "https://github.com/yang-yusong/gemini-quota-overlay/releases/latest";

    private static readonly TimeSpan InitialCheckDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    private readonly Version _currentVersion;
    private readonly string _userAgent;
    private readonly HttpClient _httpClient;
    private readonly CancellationTokenSource _cts = new();
    private bool _started;
    private bool _disposed;

    public event Action<AvailableUpdateInfo>? UpdateAvailable;

    public AvailableUpdateInfo? LatestUpdate { get; private set; }

    public UpdateChecker()
    {
        var rawVersion = typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(1, 1, 0);
        _currentVersion = NormalizeVersion(rawVersion);
        var verText = $"{_currentVersion.Major}.{_currentVersion.Minor}.{_currentVersion.Build}";
        _userAgent = $"GeminiQuotaOverlay/{verText}";

        _httpClient = new HttpClient
        {
            Timeout = RequestTimeout
        };
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", _userAgent);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
    }

    public void Start()
    {
        if (_disposed || _started)
        {
            return;
        }

        _started = true;
        _ = RunCheckLoopAsync(_cts.Token);
    }

    private async Task RunCheckLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(InitialCheckDelay, ct);

            while (!ct.IsCancellationRequested)
            {
                await CheckOnceSilentlyAsync(ct);
                await Task.Delay(CheckInterval, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 退出取消，正常忽略
        }
        catch
        {
            // 任何异常静默忽略，绝不影响主流程
        }
    }

    private async Task CheckOnceSilentlyAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _httpClient.GetAsync(LatestReleaseApiUrl, ct);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            if (root.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True)
            {
                return;
            }

            if (root.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True)
            {
                return;
            }

            if (!root.TryGetProperty("tag_name", out var tagEl) || tagEl.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var rawTag = tagEl.GetString()?.Trim();
            if (!TryParseStableTagVersion(rawTag, out var remoteVersion, out var displayTag))
            {
                return;
            }

            if (remoteVersion <= _currentVersion)
            {
                return;
            }

            var releaseUrl = FallbackReleasePageUrl;
            if (root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
            {
                var candidate = urlEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(candidate) &&
                    Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                    uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                {
                    releaseUrl = candidate;
                }
            }

            var info = new AvailableUpdateInfo(displayTag, remoteVersion, releaseUrl);
            var prev = LatestUpdate;
            LatestUpdate = info;

            if (prev is null || prev.Version != info.Version || !string.Equals(prev.ReleaseUrl, info.ReleaseUrl, StringComparison.Ordinal))
            {
                UpdateAvailable?.Invoke(info);
            }
        }
        catch
        {
            // 网络异常、超时或限流一律静默忽略
        }
    }

    private static bool TryParseStableTagVersion(string? rawTag, out Version normalizedVersion, out string displayTag)
    {
        normalizedVersion = new Version(0, 0, 0, 0);
        displayTag = string.Empty;

        if (string.IsNullOrWhiteSpace(rawTag))
        {
            return false;
        }

        var trimmed = rawTag.Trim();
        var withoutPrefix = trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase)
            ? trimmed[1..]
            : trimmed;

        // 跳过预发布标签（如 1.2.0-beta.1）
        if (withoutPrefix.Contains('-', StringComparison.Ordinal))
        {
            return false;
        }

        var plusIdx = withoutPrefix.IndexOf('+');
        if (plusIdx >= 0)
        {
            withoutPrefix = withoutPrefix[..plusIdx];
        }

        if (!Version.TryParse(withoutPrefix, out var parsed))
        {
            return false;
        }

        normalizedVersion = NormalizeVersion(parsed);
        displayTag = trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase)
            ? $"v{withoutPrefix}"
            : $"v{withoutPrefix}";
        return true;
    }

    private static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // 忽略取消异常
        }

        _cts.Dispose();
        _httpClient.Dispose();
    }
}
