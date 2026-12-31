using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;

namespace GeminiQuotaOverlay;

internal enum HttpQuotaFetchKind
{
    Success,
    NeedsWebViewFallback,
    TransientNetworkError
}

internal enum HttpFallbackReason
{
    None,
    NoSession,
    InvalidUrl,
    RedirectToSignIn,
    RedirectToExternalHost,
    TooManyRedirects,
    AuthStatus,
    UnexpectedStatus,
    NoQuotaInHtml,
    ParseTimeout,
    UnexpectedError
}

internal enum HttpNetworkErrorReason
{
    None,
    Timeout,
    NetworkFailure,
    ServerOrRateLimit
}

internal sealed record HttpQuotaFetchResult(
    HttpQuotaFetchKind Kind,
    QuotaParser.ExtractedUsagePools? ExtractedPools,
    string? ResolvedUsageUrl,
    int StatusCode,
    long ElapsedMs,
    HttpFallbackReason FallbackReason = HttpFallbackReason.None,
    HttpNetworkErrorReason NetworkErrorReason = HttpNetworkErrorReason.None)
{
    public static HttpQuotaFetchResult Succeeded(
        QuotaParser.ExtractedUsagePools pools,
        string? resolvedUsageUrl,
        int statusCode,
        long elapsedMs) =>
        new(HttpQuotaFetchKind.Success, pools, resolvedUsageUrl, statusCode, elapsedMs);

    public static HttpQuotaFetchResult Fallback(
        HttpFallbackReason reason,
        int statusCode,
        long elapsedMs) =>
        new(HttpQuotaFetchKind.NeedsWebViewFallback, null, null, statusCode, elapsedMs, FallbackReason: reason);

    public static HttpQuotaFetchResult TransientError(
        HttpNetworkErrorReason reason,
        int statusCode,
        long elapsedMs) =>
        new(HttpQuotaFetchKind.TransientNetworkError, null, null, statusCode, elapsedMs, NetworkErrorReason: reason);
}

internal sealed class HttpQuotaSession : IDisposable
{
    private const int CurrentSchemaVersion = 1;
    private const int MaxRedirects = 3;
    private const string GeminiHost = "gemini.google.com";
    private const string DefaultAcceptHeader = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

    private static readonly byte[] DpapiEntropy =
        Encoding.UTF8.GetBytes("GeminiQuotaOverlay.HttpQuotaSession.DPAPI.v1");

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);

    private static readonly Regex ScriptBlockRegex = new(
        @"<script\b(?<attrs>[^>]*)>(?<content>[\s\S]*?)</script\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex RelayPreloadAttrRegex = new(
        @"\bdata-bg3-relay-preload\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex JsonScriptTypeAttrRegex = new(
        @"\btype\s*=\s*(?:""application/json""|'application/json'|application/json(?=\s|$))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly string AcceptLanguageHeader = BuildAcceptLanguageHeader();
    private static readonly object SessionFileWriteLock = new();

    private readonly object _stateLock = new();
    private readonly HttpClient _httpClient;

    private List<StoredCookie> _cookies = new();
    private string _userAgent = string.Empty;
    private DateTimeOffset? _syncedAtUtc;
    private long _sessionVersion;
    private bool _disposed;

    public bool HasSession
    {
        get
        {
            lock (_stateLock)
            {
                return _cookies.Count > 0 && !string.IsNullOrWhiteSpace(_userAgent);
            }
        }
    }

    public long SessionVersion
    {
        get
        {
            lock (_stateLock)
            {
                return _sessionVersion;
            }
        }
    }

    public HttpQuotaSession()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        };

        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = RequestTimeout
        };

        LoadFromDiskSilently();
    }

    public async Task<bool> SyncFromWebViewAsync(
        CoreWebView2 webView,
        string? usageUrl,
        CancellationToken ct = default)
    {
        if (_disposed || webView is null)
        {
            return false;
        }

        try
        {
            var normalizedUrl = HiddenQuotaEngine.NormalizeUsageUrl(usageUrl);
            var wvCookies = await webView.CookieManager.GetCookiesAsync(normalizedUrl);
            if (ct.IsCancellationRequested || _disposed || wvCookies is null || wvCookies.Count == 0)
            {
                return false;
            }

            string? extractedUa = null;
            try
            {
                var rawUa = await webView.ExecuteScriptAsync("navigator.userAgent");
                if (!string.IsNullOrWhiteSpace(rawUa) && rawUa != "null")
                {
                    extractedUa = JsonSerializer.Deserialize<string>(rawUa);
                }
            }
            catch
            {
                // 忽略单次 UA 读取失败，回退已有 UA
            }

            var nowUtc = DateTimeOffset.UtcNow;
            var imported = new List<StoredCookie>(wvCookies.Count);

            foreach (var c in wvCookies)
            {
                if (string.IsNullOrWhiteSpace(c.Name))
                {
                    continue;
                }

                var domain = NormalizeDomain(c.Domain, GeminiHost);
                if (!IsAllowedGoogleCookieDomain(domain))
                {
                    continue;
                }

                DateTimeOffset? expiresUtc = null;
                if (!c.IsSession && c.Expires != DateTime.MinValue)
                {
                    var dt = c.Expires;
                    expiresUtc = dt.Kind == DateTimeKind.Utc
                        ? new DateTimeOffset(dt, TimeSpan.Zero)
                        : new DateTimeOffset(dt).ToUniversalTime();

                    if (expiresUtc.Value <= nowUtc)
                    {
                        continue;
                    }
                }

                var path = string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path;
                imported.Add(new StoredCookie(
                    Name: c.Name,
                    Value: c.Value ?? string.Empty,
                    Domain: domain,
                    Path: path,
                    IsSecure: c.IsSecure,
                    IsHttpOnly: c.IsHttpOnly,
                    ExpiresUtc: expiresUtc));
            }

            if (imported.Count == 0)
            {
                return false;
            }

            StoredSessionPayload? toPersist = null;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return false;
                }

                var effectiveUa = !string.IsNullOrWhiteSpace(extractedUa)
                    ? extractedUa.Trim()
                    : _userAgent;

                if (string.IsNullOrWhiteSpace(effectiveUa))
                {
                    return false;
                }

                _cookies = DeduplicateCookies(imported);
                _userAgent = effectiveUa;
                _syncedAtUtc = nowUtc;
                _sessionVersion++;

                toPersist = new StoredSessionPayload(
                    SchemaVersion: CurrentSchemaVersion,
                    UserAgent: _userAgent,
                    SyncedAtUtc: nowUtc,
                    Cookies: new List<StoredCookie>(_cookies));
            }

            if (toPersist is not null)
            {
                SaveToDiskAtomic(toPersist);
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public void ClearSession()
    {
        lock (_stateLock)
        {
            _cookies.Clear();
            _userAgent = string.Empty;
            _syncedAtUtc = null;
            _sessionVersion++;
        }

        DeleteSessionFileSilently();
    }

    public async Task<HttpQuotaFetchResult> TryFetchAsync(string usageUrl, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (_disposed)
        {
            return HttpQuotaFetchResult.Fallback(HttpFallbackReason.NoSession, 0, sw.ElapsedMilliseconds);
        }

        var normalizedUrl = HiddenQuotaEngine.NormalizeUsageUrl(usageUrl);
        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var currentUri) ||
            !currentUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !currentUri.Host.Equals(GeminiHost, StringComparison.OrdinalIgnoreCase))
        {
            return HttpQuotaFetchResult.Fallback(HttpFallbackReason.InvalidUrl, 0, sw.ElapsedMilliseconds);
        }

        string userAgent;
        lock (_stateLock)
        {
            if (_cookies.Count == 0 || string.IsNullOrWhiteSpace(_userAgent))
            {
                return HttpQuotaFetchResult.Fallback(HttpFallbackReason.NoSession, 0, sw.ElapsedMilliseconds);
            }

            userAgent = _userAgent;
        }

        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                ct.ThrowIfCancellationRequested();

                var cookieHeader = BuildCookieHeaderForUri(currentUri);
                if (string.IsNullOrEmpty(cookieHeader))
                {
                    return HttpQuotaFetchResult.Fallback(HttpFallbackReason.NoSession, 0, sw.ElapsedMilliseconds);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                request.Version = HttpVersion.Version20;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                request.Headers.TryAddWithoutValidation("Accept", DefaultAcceptHeader);
                request.Headers.TryAddWithoutValidation("Accept-Language", AcceptLanguageHeader);
                request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
                request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
                request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "none");
                request.Headers.TryAddWithoutValidation("Sec-Fetch-User", "?1");
                request.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
                request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    ct);

                var statusCode = (int)response.StatusCode;

                // 合并 Set-Cookie（仅接受 gemini.google.com / .google.com 域内更新，有变化时原子刷新 DPAPI 缓存）
                if (response.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders))
                {
                    MergeSetCookies(currentUri, setCookieHeaders);
                }

                if (IsRedirectStatus(response.StatusCode))
                {
                    if (hop >= MaxRedirects)
                    {
                        return HttpQuotaFetchResult.Fallback(HttpFallbackReason.TooManyRedirects, statusCode, sw.ElapsedMilliseconds);
                    }

                    var location = response.Headers.Location;
                    if (location is null)
                    {
                        return HttpQuotaFetchResult.Fallback(HttpFallbackReason.UnexpectedStatus, statusCode, sw.ElapsedMilliseconds);
                    }

                    var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    if (!nextUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    {
                        return HttpQuotaFetchResult.Fallback(HttpFallbackReason.RedirectToExternalHost, statusCode, sw.ElapsedMilliseconds);
                    }

                    if (IsSignInHost(nextUri.Host))
                    {
                        return HttpQuotaFetchResult.Fallback(HttpFallbackReason.RedirectToSignIn, statusCode, sw.ElapsedMilliseconds);
                    }

                    if (!nextUri.Host.Equals(GeminiHost, StringComparison.OrdinalIgnoreCase))
                    {
                        return HttpQuotaFetchResult.Fallback(HttpFallbackReason.RedirectToExternalHost, statusCode, sw.ElapsedMilliseconds);
                    }

                    currentUri = nextUri;
                    continue;
                }

                if (statusCode is 401 or 403)
                {
                    return HttpQuotaFetchResult.Fallback(HttpFallbackReason.AuthStatus, statusCode, sw.ElapsedMilliseconds);
                }

                if (statusCode == 429 || statusCode >= 500)
                {
                    return HttpQuotaFetchResult.TransientError(
                        HttpNetworkErrorReason.ServerOrRateLimit,
                        statusCode,
                        sw.ElapsedMilliseconds);
                }

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    return HttpQuotaFetchResult.Fallback(HttpFallbackReason.UnexpectedStatus, statusCode, sw.ElapsedMilliseconds);
                }

                var html = await response.Content.ReadAsStringAsync(ct);
                if (string.IsNullOrWhiteSpace(html))
                {
                    return HttpQuotaFetchResult.Fallback(HttpFallbackReason.NoQuotaInHtml, statusCode, sw.ElapsedMilliseconds);
                }

                var extracted = await Task.Run(() => ExtractPoolsFromHtml(html), ct);
                html = null;

                if (extracted.HasAny)
                {
                    var resolvedUrl = HiddenQuotaEngine.IsUsagePagePath(currentUri.AbsoluteUri)
                        ? HiddenQuotaEngine.NormalizeUsageUrl(currentUri.AbsoluteUri)
                        : null;
                    return HttpQuotaFetchResult.Succeeded(extracted, resolvedUrl, statusCode, sw.ElapsedMilliseconds);
                }

                return HttpQuotaFetchResult.Fallback(HttpFallbackReason.NoQuotaInHtml, statusCode, sw.ElapsedMilliseconds);
            }

            return HttpQuotaFetchResult.Fallback(HttpFallbackReason.TooManyRedirects, 0, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return HttpQuotaFetchResult.TransientError(HttpNetworkErrorReason.Timeout, 0, sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException)
        {
            return HttpQuotaFetchResult.TransientError(HttpNetworkErrorReason.NetworkFailure, 0, sw.ElapsedMilliseconds);
        }
        catch (RegexMatchTimeoutException)
        {
            return HttpQuotaFetchResult.Fallback(HttpFallbackReason.ParseTimeout, 200, sw.ElapsedMilliseconds);
        }
        catch
        {
            return HttpQuotaFetchResult.Fallback(HttpFallbackReason.UnexpectedError, 0, sw.ElapsedMilliseconds);
        }
    }

    private static QuotaParser.ExtractedUsagePools ExtractPoolsFromHtml(string html)
    {
        var relayTexts = new List<string>();
        var otherJsonTexts = new List<string>();

        foreach (Match match in ScriptBlockRegex.Matches(html))
        {
            var attrs = match.Groups["attrs"].Value;
            var content = match.Groups["content"].Value;
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            if (RelayPreloadAttrRegex.IsMatch(attrs))
            {
                relayTexts.Add(content);
            }
            else if (JsonScriptTypeAttrRegex.IsMatch(attrs))
            {
                otherJsonTexts.Add(content);
            }
        }

        if (relayTexts.Count == 0 && otherJsonTexts.Count == 0)
        {
            return new QuotaParser.ExtractedUsagePools(null, null);
        }

        var pools = QuotaParser.ExtractFromRelayAndScripts(relayTexts, otherJsonTexts);
        relayTexts.Clear();
        otherJsonTexts.Clear();
        return pools;
    }

    private string BuildCookieHeaderForUri(Uri uri)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var host = uri.Host;
        var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        var isHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

        List<StoredCookie> matched;
        lock (_stateLock)
        {
            matched = new List<StoredCookie>(_cookies.Count);
            foreach (var c in _cookies)
            {
                if (c.ExpiresUtc is DateTimeOffset exp && exp <= nowUtc)
                {
                    continue;
                }

                if (c.IsSecure && !isHttps)
                {
                    continue;
                }

                if (!CookieDomainMatchesHost(c.Domain, host))
                {
                    continue;
                }

                if (!CookiePathMatches(c.Path, path))
                {
                    continue;
                }

                matched.Add(c);
            }
        }

        if (matched.Count == 0)
        {
            return string.Empty;
        }

        matched.Sort((a, b) => b.Path.Length.CompareTo(a.Path.Length));

        var sb = new StringBuilder(matched.Count * 48);
        for (var i = 0; i < matched.Count; i++)
        {
            if (i > 0)
            {
                sb.Append("; ");
            }

            sb.Append(matched[i].Name);
            sb.Append('=');
            sb.Append(matched[i].Value);
        }

        return sb.ToString();
    }

    private void MergeSetCookies(Uri requestUri, IEnumerable<string> setCookieHeaders)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var parsedUpdates = new List<(StoredCookie Cookie, bool Remove)>();

        foreach (var rawHeader in setCookieHeaders)
        {
            if (TryParseSetCookie(rawHeader, requestUri, nowUtc, out var cookie, out var shouldRemove))
            {
                parsedUpdates.Add((cookie, shouldRemove));
            }
        }

        if (parsedUpdates.Count == 0)
        {
            return;
        }

        StoredSessionPayload? toPersist = null;
        lock (_stateLock)
        {
            if (_disposed || string.IsNullOrWhiteSpace(_userAgent))
            {
                return;
            }

            var changed = false;
            foreach (var (cookie, shouldRemove) in parsedUpdates)
            {
                var idx = _cookies.FindIndex(c =>
                    string.Equals(c.Name, cookie.Name, StringComparison.Ordinal) &&
                    string.Equals(c.Domain, cookie.Domain, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(c.Path, cookie.Path, StringComparison.Ordinal));

                if (shouldRemove)
                {
                    if (idx >= 0)
                    {
                        _cookies.RemoveAt(idx);
                        changed = true;
                    }
                    continue;
                }

                if (idx >= 0)
                {
                    var existing = _cookies[idx];
                    if (existing != cookie)
                    {
                        _cookies[idx] = cookie;
                        changed = true;
                    }
                }
                else
                {
                    _cookies.Add(cookie);
                    changed = true;
                }
            }

            if (changed)
            {
                _syncedAtUtc = nowUtc;
                toPersist = new StoredSessionPayload(
                    SchemaVersion: CurrentSchemaVersion,
                    UserAgent: _userAgent,
                    SyncedAtUtc: nowUtc,
                    Cookies: new List<StoredCookie>(_cookies));
            }
        }

        if (toPersist is not null)
        {
            SaveToDiskAtomic(toPersist);
        }
    }

    private static bool TryParseSetCookie(
        string rawHeader,
        Uri requestUri,
        DateTimeOffset nowUtc,
        out StoredCookie cookie,
        out bool shouldRemove)
    {
        cookie = default!;
        shouldRemove = false;

        if (string.IsNullOrWhiteSpace(rawHeader))
        {
            return false;
        }

        var parts = rawHeader.Split(';');
        if (parts.Length == 0)
        {
            return false;
        }

        var nameValue = parts[0].Trim();
        var eqIdx = nameValue.IndexOf('=');
        if (eqIdx <= 0)
        {
            return false;
        }

        var name = nameValue[..eqIdx].Trim();
        var value = nameValue[(eqIdx + 1)..].Trim();
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var domain = NormalizeDomain(requestUri.Host, GeminiHost);
        var path = "/";
        var isSecure = false;
        var isHttpOnly = false;
        DateTimeOffset? expiresUtc = null;
        var hasMaxAge = false;

        for (var i = 1; i < parts.Length; i++)
        {
            var attr = parts[i].Trim();
            if (string.IsNullOrEmpty(attr))
            {
                continue;
            }

            var attrEq = attr.IndexOf('=');
            if (attrEq < 0)
            {
                if (attr.Equals("Secure", StringComparison.OrdinalIgnoreCase))
                {
                    isSecure = true;
                }
                else if (attr.Equals("HttpOnly", StringComparison.OrdinalIgnoreCase))
                {
                    isHttpOnly = true;
                }
                continue;
            }

            var attrName = attr[..attrEq].Trim();
            var attrVal = attr[(attrEq + 1)..].Trim();

            if (attrName.Equals("Domain", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(attrVal))
            {
                domain = NormalizeDomain(attrVal, requestUri.Host);
            }
            else if (attrName.Equals("Path", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(attrVal))
            {
                path = attrVal.StartsWith('/') ? attrVal : "/";
            }
            else if (attrName.Equals("Max-Age", StringComparison.OrdinalIgnoreCase) &&
                     long.TryParse(attrVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxAgeSec))
            {
                hasMaxAge = true;
                if (maxAgeSec <= 0)
                {
                    shouldRemove = true;
                    expiresUtc = nowUtc.AddSeconds(-1);
                }
                else
                {
                    expiresUtc = nowUtc.AddSeconds(maxAgeSec);
                }
            }
            else if (!hasMaxAge &&
                     attrName.Equals("Expires", StringComparison.OrdinalIgnoreCase) &&
                     DateTimeOffset.TryParse(
                         attrVal,
                         CultureInfo.InvariantCulture,
                         DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                         out var parsedExpires))
            {
                expiresUtc = parsedExpires;
                if (parsedExpires <= nowUtc)
                {
                    shouldRemove = true;
                }
            }
        }

        if (!IsAllowedGoogleCookieDomain(domain))
        {
            return false;
        }

        cookie = new StoredCookie(name, value, domain, path, isSecure, isHttpOnly, expiresUtc);
        return true;
    }

    private void LoadFromDiskSilently()
    {
        var path = OverlayConfig.HttpSessionFilePath;
        if (!File.Exists(path))
        {
            return;
        }

        byte[]? plainBytes = null;
        try
        {
            var protectedBytes = File.ReadAllBytes(path);
            if (protectedBytes.Length == 0)
            {
                DeleteSessionFileSilently();
                return;
            }

            plainBytes = NativeMethods.UnprotectCurrentUserBytes(protectedBytes, DpapiEntropy);
            if (plainBytes is null || plainBytes.Length == 0)
            {
                DeleteSessionFileSilently();
                return;
            }

            var payload = JsonSerializer.Deserialize<StoredSessionPayload>(plainBytes);
            if (payload is null ||
                payload.SchemaVersion != CurrentSchemaVersion ||
                string.IsNullOrWhiteSpace(payload.UserAgent) ||
                payload.Cookies is null ||
                payload.Cookies.Count == 0)
            {
                DeleteSessionFileSilently();
                return;
            }

            var nowUtc = DateTimeOffset.UtcNow;
            var validCookies = new List<StoredCookie>(payload.Cookies.Count);
            foreach (var c in payload.Cookies)
            {
                if (string.IsNullOrWhiteSpace(c.Name) || !IsAllowedGoogleCookieDomain(c.Domain))
                {
                    continue;
                }

                if (c.ExpiresUtc is DateTimeOffset exp && exp <= nowUtc)
                {
                    continue;
                }

                validCookies.Add(c);
            }

            if (validCookies.Count == 0)
            {
                DeleteSessionFileSilently();
                return;
            }

            lock (_stateLock)
            {
                _cookies = DeduplicateCookies(validCookies);
                _userAgent = payload.UserAgent.Trim();
                _syncedAtUtc = payload.SyncedAtUtc;
                _sessionVersion = 1;
            }
        }
        catch
        {
            DeleteSessionFileSilently();
        }
        finally
        {
            if (plainBytes is not null)
            {
                Array.Clear(plainBytes, 0, plainBytes.Length);
            }
        }
    }

    private static void SaveToDiskAtomic(StoredSessionPayload payload)
    {
        lock (SessionFileWriteLock)
        {
            byte[]? plainBytes = null;
            try
            {
                plainBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
                var protectedBytes = NativeMethods.ProtectCurrentUserBytes(plainBytes, DpapiEntropy);
                if (protectedBytes is null || protectedBytes.Length == 0)
                {
                    return;
                }

                var targetPath = OverlayConfig.HttpSessionFilePath;
                var dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var tmpPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllBytes(tmpPath, protectedBytes);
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
                // 落盘失败静默忽略，保留内存态继续工作
            }
            finally
            {
                if (plainBytes is not null)
                {
                    Array.Clear(plainBytes, 0, plainBytes.Length);
                }
            }
        }
    }

    private static void DeleteSessionFileSilently()
    {
        try
        {
            var path = OverlayConfig.HttpSessionFilePath;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 忽略删除异常
        }
    }

    private static List<StoredCookie> DeduplicateCookies(List<StoredCookie> source)
    {
        var result = new List<StoredCookie>(source.Count);
        foreach (var item in source)
        {
            var idx = result.FindIndex(c =>
                string.Equals(c.Name, item.Name, StringComparison.Ordinal) &&
                string.Equals(c.Domain, item.Domain, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Path, item.Path, StringComparison.Ordinal));
            if (idx >= 0)
            {
                result[idx] = item;
            }
            else
            {
                result.Add(item);
            }
        }

        return result;
    }

    private static string NormalizeDomain(string? rawDomain, string fallbackHost)
    {
        var d = string.IsNullOrWhiteSpace(rawDomain) ? fallbackHost : rawDomain.Trim().ToLowerInvariant();
        return d;
    }

    private static bool IsAllowedGoogleCookieDomain(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
        {
            return false;
        }

        var bare = domain.TrimStart('.').ToLowerInvariant();
        return bare.Equals("google.com", StringComparison.Ordinal) ||
               bare.Equals(GeminiHost, StringComparison.Ordinal);
    }

    private static bool CookieDomainMatchesHost(string cookieDomain, string requestHost)
    {
        var host = requestHost.ToLowerInvariant();
        var dom = cookieDomain.ToLowerInvariant();

        if (dom.StartsWith('.'))
        {
            var bare = dom[1..];
            return host.Equals(bare, StringComparison.Ordinal) ||
                   host.EndsWith("." + bare, StringComparison.Ordinal);
        }

        return host.Equals(dom, StringComparison.Ordinal) ||
               host.EndsWith("." + dom, StringComparison.Ordinal);
    }

    private static bool CookiePathMatches(string cookiePath, string requestPath)
    {
        if (string.IsNullOrEmpty(cookiePath) || cookiePath == "/")
        {
            return true;
        }

        if (requestPath.Equals(cookiePath, StringComparison.Ordinal))
        {
            return true;
        }

        if (cookiePath.EndsWith('/'))
        {
            return requestPath.StartsWith(cookiePath, StringComparison.Ordinal);
        }

        return requestPath.StartsWith(cookiePath, StringComparison.Ordinal) &&
               requestPath.Length > cookiePath.Length &&
               requestPath[cookiePath.Length] == '/';
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsSignInHost(string host) =>
        host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".accounts.google.com", StringComparison.OrdinalIgnoreCase);

    private static string BuildAcceptLanguageHeader()
    {
        var uiName = CultureInfo.CurrentUICulture.Name;
        if (string.IsNullOrWhiteSpace(uiName) ||
            uiName.Equals("zh-CN", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-CN,zh;q=0.9,en-US;q=0.8,en;q=0.7";
        }

        if (uiName.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return $"{uiName},en;q=0.9";
        }

        return $"{uiName},en-US;q=0.8,en;q=0.7";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();

        lock (_stateLock)
        {
            _cookies.Clear();
            _userAgent = string.Empty;
        }
    }

    private sealed record StoredCookie(
        string Name,
        string Value,
        string Domain,
        string Path,
        bool IsSecure,
        bool IsHttpOnly,
        DateTimeOffset? ExpiresUtc);

    private sealed record StoredSessionPayload(
        int SchemaVersion,
        string UserAgent,
        DateTimeOffset SyncedAtUtc,
        List<StoredCookie> Cookies);
}
