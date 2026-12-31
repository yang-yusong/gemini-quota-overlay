using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuotaProbe;

public sealed record QuotaPoolInfo(
    string JsonPath,
    string PoolType,
    double? PercentageUsed,
    string? WindowRefreshesAtRaw,
    DateTimeOffset? WindowRefreshesAtLocal);

public sealed record ChannelSnapshot(
    bool HasHit,
    DateTimeOffset? CapturedAtLocal,
    IReadOnlyList<QuotaPoolInfo> Pools,
    string? SourceNote = null);

public sealed record CandidateNodeDiagnostic(
    int Index,
    string TagName,
    string TypeAttr,
    bool IsRelayPreload,
    IReadOnlyList<string> AttrNames,
    int TextLength,
    bool JsonParseOk,
    string? ParseErrorType);

public sealed record RelayStreamDiagnostic(
    string DisplayId,
    int ChunkCount,
    IReadOnlyList<string> Kinds,
    int TotalLength,
    bool JsonParseOk,
    string? ParseErrorType);

public sealed record RelayStreamsAnalysisResult(
    IReadOnlyList<QuotaPoolInfo> Pools,
    IReadOnlyList<RelayStreamDiagnostic> Streams,
    IReadOnlyList<string> KeywordPaths,
    IReadOnlyList<KeywordHitPreview> KeywordPreviews);

public sealed record KeywordHitPreview(
    string JsonPath,
    string SanitizedPreview);

public sealed record EndpointStat(
    string HostAndPath,
    int StatusCode,
    int Count);

public sealed record JsonAnalysisResult(
    bool JsonParseOk,
    string? ParseErrorType,
    IReadOnlyList<QuotaPoolInfo> Pools,
    IReadOnlyList<string> KeywordPaths,
    IReadOnlyList<KeywordHitPreview> KeywordPreviews);

public sealed record DiagnosticSnapshot(
    string WebView2Version,
    string CurrentHostAndPath,
    string PageTitle,
    int JsonScriptCount,
    bool HasBg3RelayPreload,
    int GraphQlResponseCount,
    IReadOnlyDictionary<int, int> GraphQlStatusCodes,
    ChannelSnapshot Channel1,
    ChannelSnapshot Channel2,
    IReadOnlyList<CandidateNodeDiagnostic> CandidateNodes,
    IReadOnlyList<RelayStreamDiagnostic> RelayStreams,
    IReadOnlyList<string> KeywordPaths,
    IReadOnlyList<KeywordHitPreview> KeywordPreviews,
    IReadOnlyList<EndpointStat> UnderscoreEndpoints,
    string? LastNotice = null);

public static partial class QuotaParser
{
    private const int MaxNestedStringDepth = 2;
    private const int MaxSubObjectSearchDepth = 2;
    private const int MaxKeywordPaths = 25;
    private const int MaxPreviewSnippets = 8;
    private const int MaxPreviewDepth = 3;
    private const int MaxPreviewTotalChars = 2500;
    private const int MaxPreviewObjectProps = 20;
    private const int MaxPreviewArrayItems = 6;
    private const int MaxUnderscoreEndpoints = 15;
    private const int MaxConcatenatedSegments = 200;

    private static readonly string[] KnownPoolTypes =
    [
        "GXU_FIVE_HOURLY",
        "GXU_WEEKLY"
    ];

    private static readonly string[] DiagnosticKeywords =
    [
        "usage",
        "quota",
        "pool",
        "percent",
        "refresh",
        "reset",
        "limit",
        "gxu",
        "hourly",
        "weekly"
    ];

    public static IReadOnlyList<QuotaPoolInfo> ParseJsonText(string? rawText, string rootPrefix = "")
    {
        return AnalyzeJsonText(rawText, rootPrefix).Pools;
    }

    public static JsonAnalysisResult AnalyzeJsonText(string? rawText, string rootPrefix = "")
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new JsonAnalysisResult(
                JsonParseOk: false,
                ParseErrorType: "EmptyText",
                Pools: Array.Empty<QuotaPoolInfo>(),
                KeywordPaths: Array.Empty<string>(),
                KeywordPreviews: Array.Empty<KeywordHitPreview>());
        }

        var ctx = new AnalysisContext();
        var (ok, err) = AnalyzePayloadIntoContext(rawText, rootPrefix, ctx, allowConcatenatedSegments: false);
        return ctx.ToResult(ok, err);
    }

    public static RelayStreamsAnalysisResult ParseRelayPreloadStreams(IReadOnlyList<string> relayPreloadJsonTexts)
    {
        if (relayPreloadJsonTexts.Count == 0)
        {
            return new RelayStreamsAnalysisResult(
                Pools: Array.Empty<QuotaPoolInfo>(),
                Streams: Array.Empty<RelayStreamDiagnostic>(),
                KeywordPaths: Array.Empty<string>(),
                KeywordPreviews: Array.Empty<KeywordHitPreview>());
        }

        var streamOrder = new List<RelayStreamBuffer>();
        var streamMap = new Dictionary<string, RelayStreamBuffer>(StringComparer.Ordinal);
        var nextOrdinal = 1;

        foreach (var rawScript in relayPreloadJsonTexts)
        {
            if (string.IsNullOrWhiteSpace(rawScript))
            {
                continue;
            }

            var cleaned = StripXssiPrefix(rawScript);
            try
            {
                using var doc = JsonDocument.Parse(cleaned, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                    MaxDepth = 128
                });

                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!TryGetPropertyIgnoreCase(doc.RootElement, "events", out var eventsEl) ||
                    eventsEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var ev in eventsEl.EnumerateArray())
                {
                    if (ev.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var rawId = ReadEventId(ev);
                    if (!streamMap.TryGetValue(rawId, out var buffer))
                    {
                        var displayId = SanitizeRelayStreamId(rawId, nextOrdinal++);
                        buffer = new RelayStreamBuffer(displayId);
                        streamMap[rawId] = buffer;
                        streamOrder.Add(buffer);
                    }

                    if (TryGetPropertyIgnoreCase(ev, "kind", out var kindEl) &&
                        kindEl.ValueKind == JsonValueKind.String)
                    {
                        var safeKind = SanitizeRelayKind(kindEl.GetString());
                        if (!string.IsNullOrEmpty(safeKind) && !buffer.Kinds.Contains(safeKind, StringComparer.Ordinal))
                        {
                            buffer.Kinds.Add(safeKind);
                        }
                    }

                    string? piece = null;
                    if (TryGetPropertyIgnoreCase(ev, "chunk", out var chunkEl) &&
                        chunkEl.ValueKind == JsonValueKind.String)
                    {
                        piece = chunkEl.GetString();
                    }
                    else if (TryGetPropertyIgnoreCase(ev, "data", out var dataEl) &&
                             dataEl.ValueKind == JsonValueKind.String)
                    {
                        piece = dataEl.GetString();
                    }

                    if (piece is not null)
                    {
                        buffer.Buffer.Append(piece);
                        buffer.ChunkCount++;
                    }
                }
            }
            catch (JsonException)
            {
                // 单节点 JSON 解析失败已在候选节点摘要中记录，此处跳过
            }
            catch (Exception)
            {
                // 忽略异常节点，继续处理后续 DOM 顺序分片
            }
        }

        var ctx = new AnalysisContext();
        var streamDiagnostics = new List<RelayStreamDiagnostic>(streamOrder.Count);

        foreach (var stream in streamOrder)
        {
            var assembled = stream.Buffer.ToString();
            var totalLength = assembled.Length;
            var rootPrefix = $"relay[id={stream.DisplayId}]";

            bool ok;
            string? err;
            if (string.IsNullOrWhiteSpace(assembled))
            {
                ok = false;
                err = "EmptyStream";
            }
            else
            {
                (ok, err) = AnalyzePayloadIntoContext(assembled, rootPrefix, ctx, allowConcatenatedSegments: true);
            }

            // 立即释放流缓冲文本
            stream.Buffer.Clear();
            assembled = string.Empty;

            streamDiagnostics.Add(new RelayStreamDiagnostic(
                DisplayId: stream.DisplayId,
                ChunkCount: stream.ChunkCount,
                Kinds: stream.Kinds,
                TotalLength: totalLength,
                JsonParseOk: ok,
                ParseErrorType: ok ? null : err));
        }

        return new RelayStreamsAnalysisResult(
            Pools: DeduplicatePools(ctx.Pools),
            Streams: streamDiagnostics,
            KeywordPaths: ctx.KeywordPaths,
            KeywordPreviews: ctx.Previews);
    }

    private sealed class RelayStreamBuffer(string displayId)
    {
        public string DisplayId { get; } = displayId;
        public StringBuilder Buffer { get; } = new();
        public int ChunkCount { get; set; }
        public List<string> Kinds { get; } = new();
    }

    private static string ReadEventId(JsonElement ev)
    {
        if (TryGetPropertyIgnoreCase(ev, "id", out var idEl))
        {
            if (idEl.ValueKind == JsonValueKind.String)
            {
                var s = idEl.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    return s;
                }
            }
            else if (idEl.ValueKind == JsonValueKind.Number)
            {
                return idEl.GetRawText();
            }
        }

        return "default";
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string SanitizeRelayStreamId(string rawId, int ordinal)
    {
        if (string.IsNullOrWhiteSpace(rawId) || rawId.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            return "default";
        }

        // 短纯数字索引（如 0、1、2）或短语义标识允许保留，长随机/不透明 ID 或含敏感模式统一打码
        if (ShortNumericIdRegex().IsMatch(rawId))
        {
            return rawId;
        }

        if (rawId.Length <= 24 &&
            SafeShortIdentifierRegex().IsMatch(rawId) &&
            !EmailRegex().IsMatch(rawId) &&
            !LongDigitIdRegex().IsMatch(rawId))
        {
            return rawId;
        }

        return $"stream#{ordinal}(len={rawId.Length})";
    }

    private static string SanitizeRelayKind(string? rawKind)
    {
        if (string.IsNullOrWhiteSpace(rawKind))
        {
            return string.Empty;
        }

        if (rawKind.Length <= 32 && SafeKindRegex().IsMatch(rawKind))
        {
            return rawKind;
        }

        return $"<str:{rawKind.Length}>";
    }

    private static (bool JsonParseOk, string? ParseErrorType) AnalyzePayloadIntoContext(
        string rawText,
        string rootPrefix,
        AnalysisContext ctx,
        bool allowConcatenatedSegments)
    {
        var cleaned = StripXssiPrefix(rawText);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return (false, "EmptyText");
        }

        // 1. 尝试完整单 JSON 解析
        if (TryParseAndCollect(cleaned, rootPrefix, nestedStringDepth: 0, ctx, out var primaryError))
        {
            return (true, null);
        }

        // 2. 尝试按行 NDJSON 解析
        var anyLineParsed = false;
        using (var reader = new StringReader(cleaned))
        {
            string? line;
            var lineIndex = 0;
            while ((line = reader.ReadLine()) is not null)
            {
                var trimmed = StripXssiPrefix(line).Trim();
                if (trimmed.Length < 2 || (trimmed[0] != '{' && trimmed[0] != '['))
                {
                    continue;
                }

                var prefix = string.IsNullOrEmpty(rootPrefix)
                    ? $"line[{lineIndex}]"
                    : $"{rootPrefix}.line[{lineIndex}]";
                if (TryParseAndCollect(trimmed, prefix, nestedStringDepth: 0, ctx, out _))
                {
                    anyLineParsed = true;
                }

                lineIndex++;
            }
        }

        if (anyLineParsed)
        {
            return (true, null);
        }

        // 3. 兼容无换行连续拼接的多段 JSON 对象/数组（基于 Utf8JsonReader 安全边界分段）
        if (allowConcatenatedSegments)
        {
            if (TryParseConcatenatedJsonSegments(cleaned, rootPrefix, ctx, out var segError))
            {
                return (true, null);
            }

            if (!string.IsNullOrEmpty(segError))
            {
                primaryError = segError;
            }
        }

        return (false, primaryError ?? nameof(JsonException));
    }

    private static bool TryParseConcatenatedJsonSegments(
        string text,
        string rootPrefix,
        AnalysisContext ctx,
        out string? lastErrorType)
    {
        lastErrorType = null;
        var utf8 = Encoding.UTF8.GetBytes(text);
        var offset = 0;
        var segIndex = 0;
        var parsedCount = 0;

        var readerOptions = new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 128
        };

        while (offset < utf8.Length && segIndex < MaxConcatenatedSegments)
        {
            // 定位下一个 JSON 对象或数组起始字节 '{' (0x7B) 或 '[' (0x5B)
            var nextStart = FindNextJsonContainerStart(utf8, offset);
            if (nextStart < 0)
            {
                break;
            }

            offset = nextStart;
            var slice = utf8.AsSpan(offset);
            var consumed = 0;
            var foundComplete = false;

            try
            {
                var reader = new Utf8JsonReader(slice, readerOptions);
                if (reader.Read() &&
                    reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray &&
                    reader.TrySkip())
                {
                    consumed = (int)reader.BytesConsumed;
                    foundComplete = consumed > 0;
                }
            }
            catch (JsonException ex)
            {
                lastErrorType = ex.GetType().Name;
            }
            catch (Exception ex)
            {
                lastErrorType = ex.GetType().Name;
            }

            if (foundComplete)
            {
                try
                {
                    using var doc = JsonDocument.Parse(utf8.AsMemory(offset, consumed), new JsonDocumentOptions
                    {
                        AllowTrailingCommas = true,
                        CommentHandling = JsonCommentHandling.Skip,
                        MaxDepth = 128
                    });

                    var prefix = string.IsNullOrEmpty(rootPrefix)
                        ? $"seg[{segIndex}]"
                        : $"{rootPrefix}.seg[{segIndex}]";
                    WalkElement(doc.RootElement, prefix, nestedStringDepth: 0, ctx);
                    parsedCount++;
                    segIndex++;
                }
                catch (JsonException ex)
                {
                    lastErrorType = ex.GetType().Name;
                }
                catch (Exception ex)
                {
                    lastErrorType = ex.GetType().Name;
                }

                offset += consumed;
            }
            else
            {
                // 当前起点不是完整容器，向前移动 1 字节继续寻找下一段
                offset++;
            }
        }

        return parsedCount > 0;
    }

    private static int FindNextJsonContainerStart(byte[] utf8, int startIndex)
    {
        for (var i = startIndex; i < utf8.Length; i++)
        {
            var b = utf8[i];
            if (b == (byte)'{' || b == (byte)'[')
            {
                return i;
            }
        }

        return -1;
    }

    private sealed class AnalysisContext
    {
        public List<QuotaPoolInfo> Pools { get; } = new();
        public List<string> KeywordPaths { get; } = new();
        public HashSet<string> SeenKeywordPaths { get; } = new(StringComparer.Ordinal);
        public List<KeywordHitPreview> Previews { get; } = new();
        public HashSet<string> SeenPreviewPaths { get; } = new(StringComparer.Ordinal);
        public int TotalPreviewChars { get; set; }

        public JsonAnalysisResult ToResult(bool jsonParseOk, string? parseErrorType)
        {
            return new JsonAnalysisResult(
                JsonParseOk: jsonParseOk,
                ParseErrorType: parseErrorType,
                Pools: DeduplicatePools(Pools),
                KeywordPaths: KeywordPaths,
                KeywordPreviews: Previews);
        }
    }

    private static string StripXssiPrefix(string input)
    {
        var trimmed = input.TrimStart();
        if (trimmed.StartsWith(")]}'", StringComparison.Ordinal))
        {
            var newlineIdx = trimmed.IndexOf('\n');
            if (newlineIdx >= 0)
            {
                return trimmed[(newlineIdx + 1)..].TrimStart();
            }

            return trimmed[4..].TrimStart();
        }

        return trimmed;
    }

    private static bool TryParseAndCollect(
        string json,
        string rootPrefix,
        int nestedStringDepth,
        AnalysisContext ctx,
        out string? errorType)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 128
            });
            WalkElement(doc.RootElement, rootPrefix, nestedStringDepth, ctx);
            errorType = null;
            return true;
        }
        catch (JsonException ex)
        {
            errorType = ex.GetType().Name;
            return false;
        }
        catch (Exception ex)
        {
            errorType = ex.GetType().Name;
            return false;
        }
    }

    private static void WalkElement(
        JsonElement element,
        string currentPath,
        int nestedStringDepth,
        AnalysisContext ctx)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                if (TryExtractQuotaPool(element, currentPath, out var pool))
                {
                    ctx.Pools.Add(pool);
                }

                foreach (var prop in element.EnumerateObject())
                {
                    var safeName = SanitizeKeySegment(prop.Name);
                    var childPath = string.IsNullOrEmpty(currentPath)
                        ? safeName
                        : $"{currentPath}.{safeName}";

                    if (ContainsDiagnosticKeyword(prop.Name))
                    {
                        RecordKeywordHit(ctx, childPath, prop.Value, currentPath, element);
                    }

                    WalkElement(prop.Value, childPath, nestedStringDepth, ctx);
                }
                break;
            }
            case JsonValueKind.Array:
            {
                var idx = 0;
                foreach (var item in element.EnumerateArray())
                {
                    var childPath = string.IsNullOrEmpty(currentPath)
                        ? $"[{idx}]"
                        : $"{currentPath}[{idx}]";
                    WalkElement(item, childPath, nestedStringDepth, ctx);
                    idx++;
                }
                break;
            }
            case JsonValueKind.String:
            {
                if (nestedStringDepth >= MaxNestedStringDepth)
                {
                    break;
                }

                var raw = element.GetString();
                if (string.IsNullOrWhiteSpace(raw) || raw.Length < 2)
                {
                    break;
                }

                var trimmed = raw.AsSpan().TrimStart();
                var looksLikeJson = trimmed.Length >= 2 &&
                                    (trimmed[0] == '{' ||
                                     trimmed[0] == '[' ||
                                     trimmed.StartsWith(")]}'", StringComparison.Ordinal));
                if (!looksLikeJson)
                {
                    break;
                }

                var cleanedNested = StripXssiPrefix(raw);
                if (cleanedNested.Length >= 2 && (cleanedNested[0] == '{' || cleanedNested[0] == '['))
                {
                    var nestedPath = string.IsNullOrEmpty(currentPath)
                        ? "<json>"
                        : $"{currentPath}.<json>";
                    TryParseAndCollect(cleanedNested, nestedPath, nestedStringDepth + 1, ctx, out _);
                }
                break;
            }
        }
    }

    private static bool ContainsDiagnosticKeyword(string keyName)
    {
        foreach (var kw in DiagnosticKeywords)
        {
            if (keyName.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void RecordKeywordHit(
        AnalysisContext ctx,
        string hitPath,
        JsonElement hitValue,
        string parentPath,
        JsonElement parentObject)
    {
        if (ctx.KeywordPaths.Count < MaxKeywordPaths && ctx.SeenKeywordPaths.Add(hitPath))
        {
            ctx.KeywordPaths.Add(hitPath);
        }

        if (ctx.Previews.Count >= MaxPreviewSnippets || ctx.TotalPreviewChars >= MaxPreviewTotalChars)
        {
            return;
        }

        // 命中对象/数组时预览该节点；命中基础标量时预览其直接父对象（按路径去重）
        var previewTarget = hitValue.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? hitValue
            : parentObject;
        var previewPath = hitValue.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? hitPath
            : (string.IsNullOrEmpty(parentPath) ? "$" : parentPath);

        if (!ctx.SeenPreviewPaths.Add(previewPath))
        {
            return;
        }

        var remainingBudget = MaxPreviewTotalChars - ctx.TotalPreviewChars;
        if (remainingBudget <= 32)
        {
            return;
        }

        var rendered = RenderSanitizedPreview(previewTarget, depth: 0, MaxPreviewDepth);
        if (rendered.Length > remainingBudget)
        {
            rendered = rendered[..Math.Max(0, remainingBudget - 15)] + "...(truncated)";
        }

        ctx.Previews.Add(new KeywordHitPreview(previewPath, rendered));
        ctx.TotalPreviewChars += rendered.Length;
    }

    private static string RenderSanitizedPreview(JsonElement el, int depth, int maxDepth)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
            {
                if (depth >= maxDepth)
                {
                    return "{...}";
                }

                var sb = new StringBuilder();
                sb.Append('{');
                var count = 0;
                var total = 0;
                foreach (var prop in el.EnumerateObject())
                {
                    total++;
                    if (count >= MaxPreviewObjectProps)
                    {
                        continue;
                    }

                    if (count > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append('"').Append(SanitizeKeySegment(prop.Name)).Append("\": ");
                    sb.Append(RenderSanitizedPreview(prop.Value, depth + 1, maxDepth));
                    count++;
                }

                if (total > MaxPreviewObjectProps)
                {
                    sb.Append(", \"...\": \"(+").Append(total - MaxPreviewObjectProps).Append(" keys)\"");
                }

                sb.Append('}');
                return sb.ToString();
            }
            case JsonValueKind.Array:
            {
                if (depth >= maxDepth)
                {
                    return "[...]";
                }

                var sb = new StringBuilder();
                sb.Append('[');
                var count = 0;
                var total = 0;
                foreach (var item in el.EnumerateArray())
                {
                    total++;
                    if (count >= MaxPreviewArrayItems)
                    {
                        continue;
                    }

                    if (count > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append(RenderSanitizedPreview(item, depth + 1, maxDepth));
                    count++;
                }

                if (total > MaxPreviewArrayItems)
                {
                    sb.Append(", \"(+").Append(total - MaxPreviewArrayItems).Append(" items)\"");
                }

                sb.Append(']');
                return sb.ToString();
            }
            case JsonValueKind.String:
            {
                var s = el.GetString() ?? string.Empty;
                if (UppercaseEnumRegex().IsMatch(s) || Iso8601Regex().IsMatch(s))
                {
                    return $"\"{s}\"";
                }

                return $"\"<str:{s.Length}>\"";
            }
            case JsonValueKind.Number:
            {
                var raw = el.GetRawText();
                if (raw.Length >= 15 && AllDigitsRegex().IsMatch(raw))
                {
                    return "\"<redacted-id>\"";
                }

                return raw;
            }
            case JsonValueKind.True:
                return "true";
            case JsonValueKind.False:
                return "false";
            case JsonValueKind.Null:
            default:
                return "null";
        }
    }

    private sealed class PoolFieldAccumulator
    {
        public string? PoolType;
        public double? PercentageUsed;
        public bool HasPercentageUsed;
        public string? WindowRefreshesAtRaw;
        public DateTimeOffset? WindowRefreshesAtLocal;
        public bool HasWindowRefreshesAt;
        public bool HasGxuClue;
    }

    private static bool TryExtractQuotaPool(JsonElement obj, string currentPath, out QuotaPoolInfo pool)
    {
        pool = default!;

        var acc = new PoolFieldAccumulator();
        ScanObjectProperties(obj, acc, currentDepth: 0, maxDepth: 0);

        var hasDirectClue =
            !string.IsNullOrWhiteSpace(acc.PoolType) ||
            acc.HasPercentageUsed ||
            acc.HasWindowRefreshesAt ||
            acc.HasGxuClue;

        if (!hasDirectClue)
        {
            return false;
        }

        // 若已命中线索但部分字段缺失，允许向 1–2 层直接子对象继续查找
        if (string.IsNullOrWhiteSpace(acc.PoolType) || !acc.HasPercentageUsed || !acc.HasWindowRefreshesAt)
        {
            ScanChildObjects(obj, acc, currentDepth: 1, maxDepth: MaxSubObjectSearchDepth);
        }

        var isKnownPoolType = !string.IsNullOrWhiteSpace(acc.PoolType) &&
                              (KnownPoolTypes.Contains(acc.PoolType, StringComparer.OrdinalIgnoreCase) ||
                               acc.PoolType.StartsWith("GXU_", StringComparison.OrdinalIgnoreCase));

        var hasCoreUsagePair = acc.HasPercentageUsed && acc.HasWindowRefreshesAt;
        var hasPoolTypeWithMetric = !string.IsNullOrWhiteSpace(acc.PoolType) &&
                                    (acc.HasPercentageUsed || acc.HasWindowRefreshesAt);

        if (!isKnownPoolType && !hasCoreUsagePair && !hasPoolTypeWithMetric)
        {
            return false;
        }

        pool = new QuotaPoolInfo(
            JsonPath: string.IsNullOrEmpty(currentPath) ? "$" : currentPath,
            PoolType: string.IsNullOrWhiteSpace(acc.PoolType) ? "(未提供)" : SanitizeInlineValue(acc.PoolType),
            PercentageUsed: acc.PercentageUsed,
            WindowRefreshesAtRaw: acc.WindowRefreshesAtRaw is null ? null : SanitizeInlineValue(acc.WindowRefreshesAtRaw),
            WindowRefreshesAtLocal: acc.WindowRefreshesAtLocal);

        return true;
    }

    private static void ScanObjectProperties(JsonElement obj, PoolFieldAccumulator acc, int currentDepth, int maxDepth)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (currentDepth == 0 && prop.Name.Contains("gxu", StringComparison.OrdinalIgnoreCase))
            {
                acc.HasGxuClue = true;
            }

            if (string.IsNullOrWhiteSpace(acc.PoolType) &&
                (prop.Name.Equals("poolType", StringComparison.OrdinalIgnoreCase) ||
                 prop.Name.Equals("pool_type", StringComparison.OrdinalIgnoreCase)))
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    acc.PoolType = prop.Value.GetString();
                }
            }
            else if (!acc.HasPercentageUsed &&
                     (prop.Name.Equals("percentageUsed", StringComparison.OrdinalIgnoreCase) ||
                      prop.Name.Equals("percentage_used", StringComparison.OrdinalIgnoreCase)))
            {
                if (TryReadDouble(prop.Value, out var val))
                {
                    acc.PercentageUsed = val;
                    acc.HasPercentageUsed = true;
                }
            }
            else if (!acc.HasWindowRefreshesAt &&
                     (prop.Name.Equals("windowRefreshesAt", StringComparison.OrdinalIgnoreCase) ||
                      prop.Name.Equals("window_refreshes_at", StringComparison.OrdinalIgnoreCase)))
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var raw = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        acc.HasWindowRefreshesAt = true;
                        acc.WindowRefreshesAtRaw = raw;
                        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                        {
                            acc.WindowRefreshesAtLocal = dto.ToLocalTime();
                        }
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out var ts))
                {
                    acc.HasWindowRefreshesAt = true;
                    acc.WindowRefreshesAtRaw = ts.ToString(CultureInfo.InvariantCulture);
                    try
                    {
                        var dto = ts > 9_999_999_999L
                            ? DateTimeOffset.FromUnixTimeMilliseconds(ts)
                            : DateTimeOffset.FromUnixTimeSeconds(ts);
                        acc.WindowRefreshesAtLocal = dto.ToLocalTime();
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        // Leave local time null if numeric timestamp is out of valid range
                    }
                }
            }
        }

        if (currentDepth < maxDepth)
        {
            ScanChildObjects(obj, acc, currentDepth + 1, maxDepth);
        }
    }

    private static void ScanChildObjects(JsonElement obj, PoolFieldAccumulator acc, int currentDepth, int maxDepth)
    {
        if (currentDepth > maxDepth)
        {
            return;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            ScanObjectProperties(prop.Value, acc, currentDepth, maxDepth);

            if (!string.IsNullOrWhiteSpace(acc.PoolType) && acc.HasPercentageUsed && acc.HasWindowRefreshesAt)
            {
                return;
            }
        }
    }

    private static bool TryReadDouble(JsonElement el, out double value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value))
        {
            return true;
        }

        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    public static IReadOnlyList<QuotaPoolInfo> DeduplicatePools(IEnumerable<QuotaPoolInfo> items)
    {
        var list = items as IList<QuotaPoolInfo> ?? items.ToList();
        if (list.Count <= 1)
        {
            return list.ToList();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<QuotaPoolInfo>(list.Count);
        foreach (var item in list)
        {
            var key = $"{item.JsonPath}|{item.PoolType}|{item.PercentageUsed}|{item.WindowRefreshesAtRaw}";
            if (seen.Add(key))
            {
                unique.Add(item);
            }
        }

        return unique;
    }

    public static string SanitizeHostAndPath(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return "(无)";
        }

        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            var host = uri.Host;
            var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
            return SanitizeInlineValue($"{host}{path}");
        }

        return "(无效URL)";
    }

    public static string SanitizeInlineValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "(空)";
        }

        var cleaned = EmailRegex().Replace(value, "<redacted-email>");
        cleaned = LongDigitIdRegex().Replace(cleaned, "<redacted-id>");
        return cleaned;
    }

    private static string SanitizeKeySegment(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return key;
        }

        if (key.Length > 64 || EmailRegex().IsMatch(key) || LongDigitIdRegex().IsMatch(key))
        {
            return "<redacted-key>";
        }

        return key;
    }

    public static string BuildSanitizedReport(DiagnosticSnapshot snap)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== QuotaProbe 脱敏核查报告 ===");
        sb.AppendLine($"生成时间 (本地): {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"WebView2 内核版本: {snap.WebView2Version}");
        sb.AppendLine($"当前页面 (Host+Path): {snap.CurrentHostAndPath}");

        if (!string.IsNullOrWhiteSpace(snap.LastNotice))
        {
            sb.AppendLine($"状态提示: {snap.LastNotice}");
        }

        sb.AppendLine();
        sb.AppendLine("[通道命中状态]");
        sb.AppendLine($"- 通道 1 (被动监听 GEMINI_WEB_GRAPHQL / UsagePageQuery): {(snap.Channel1.HasHit ? $"已命中 ({snap.Channel1.Pools.Count} 个配额池)" : "未命中")}" +
                      (snap.Channel1.CapturedAtLocal is not null ? $" | 最近命中时间: {snap.Channel1.CapturedAtLocal:HH:mm:ss}" : string.Empty));
        sb.AppendLine($"- 通道 2 (页面预载 JSON / Relay 分片拼接): {(snap.Channel2.HasHit ? $"已命中 ({snap.Channel2.Pools.Count} 个配额池)" : "未命中")}" +
                      (snap.Channel2.CapturedAtLocal is not null ? $" | 最近提取时间: {snap.Channel2.CapturedAtLocal:HH:mm:ss}" : string.Empty));

        var anyHit = snap.Channel1.HasHit || snap.Channel2.HasHit;

        if (snap.Channel1.HasHit)
        {
            AppendPoolsSection(sb, "通道 1 提取结果", snap.Channel1.Pools);
        }

        if (snap.Channel2.HasHit)
        {
            AppendPoolsSection(sb, "通道 2 提取结果", snap.Channel2.Pools);
        }

        if (!anyHit)
        {
            sb.AppendLine();
            sb.AppendLine("[未命中基础诊断 (严格脱敏，不含任何正文或账号数据)]");
            sb.AppendLine($"- 当前 URL (Host+Path): {snap.CurrentHostAndPath}");
            sb.AppendLine($"- 页面标题: {SanitizeInlineValue(snap.PageTitle)}");
            sb.AppendLine($"- <script type=\"application/json\"> 总数: {snap.JsonScriptCount}");
            sb.AppendLine($"- 是否存在 data-bg3-relay-preload 属性: {(snap.HasBg3RelayPreload ? "是" : "否")}");
            sb.AppendLine($"- 已监听到 GEMINI_WEB_GRAPHQL / UsagePageQuery 响应次数: {snap.GraphQlResponseCount}");
            if (snap.GraphQlStatusCodes.Count > 0)
            {
                var statusSummary = string.Join(", ",
                    snap.GraphQlStatusCodes.OrderBy(kv => kv.Key).Select(kv => $"HTTP {kv.Key} × {kv.Value}"));
                sb.AppendLine($"- 上述响应 HTTP 状态码统计: {statusSummary}");
            }
            else
            {
                sb.AppendLine("- 上述响应 HTTP 状态码统计: (尚未捕获到相关响应)");
            }
        }

        AppendStructureDiagnostics(sb, snap, anyHit);
        AppendUnderscoreEndpoints(sb, snap.UnderscoreEndpoints);

        return sb.ToString().TrimEnd();
    }

    private static void AppendStructureDiagnostics(StringBuilder sb, DiagnosticSnapshot snap, bool anyHit)
    {
        if (snap.CandidateNodes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"[候选 DOM 节点解析摘要 ({snap.CandidateNodes.Count} 个)]");
            foreach (var n in snap.CandidateNodes)
            {
                var typeDisplay = string.IsNullOrEmpty(n.TypeAttr) ? "(无)" : n.TypeAttr;
                var attrsDisplay = n.AttrNames.Count > 0 ? string.Join(",", n.AttrNames) : "(无)";
                var errSuffix = !n.JsonParseOk && !string.IsNullOrEmpty(n.ParseErrorType)
                    ? $" ({n.ParseErrorType})"
                    : string.Empty;
                sb.AppendLine(
                    $"- #{n.Index} | <{n.TagName}> | type={typeDisplay} | hasRelayPreload={n.IsRelayPreload.ToString().ToLowerInvariant()} | attrs=[{attrsDisplay}] | len={n.TextLength} | jsonParseOk={n.JsonParseOk.ToString().ToLowerInvariant()}{errSuffix}");
            }
        }

        if (!anyHit && snap.RelayStreams.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"[Relay 分片拼接诊断 ({snap.RelayStreams.Count} 个流)]");
            foreach (var st in snap.RelayStreams)
            {
                var kindsDisplay = st.Kinds.Count > 0 ? string.Join(",", st.Kinds) : "(无)";
                var errSuffix = !st.JsonParseOk && !string.IsNullOrEmpty(st.ParseErrorType)
                    ? $" ({st.ParseErrorType})"
                    : string.Empty;
                sb.AppendLine(
                    $"- id={st.DisplayId} | chunkCount={st.ChunkCount} | kinds=[{kindsDisplay}] | totalLength={st.TotalLength} | jsonParseOk={st.JsonParseOk.ToString().ToLowerInvariant()}{errSuffix}");
            }
        }

        if (snap.KeywordPaths.Count > 0 || snap.KeywordPreviews.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"[关键词命中路径 (最多前 {MaxKeywordPaths} 条，已脱敏)]");
            if (snap.KeywordPaths.Count == 0)
            {
                sb.AppendLine("- (无命中)");
            }
            else
            {
                var idx = 1;
                foreach (var path in snap.KeywordPaths.Take(MaxKeywordPaths))
                {
                    sb.AppendLine($"- {idx}. {path}");
                    idx++;
                }
            }

            sb.AppendLine();
            sb.AppendLine($"[脱敏结构局部预览 (最多 {MaxPreviewSnippets} 段 / 深度<={MaxPreviewDepth} / 总长<={MaxPreviewTotalChars}，普通字符串已替换为 <str:长度>)]");
            if (snap.KeywordPreviews.Count == 0)
            {
                sb.AppendLine("- (无局部预览)");
            }
            else
            {
                var idx = 1;
                foreach (var preview in snap.KeywordPreviews.Take(MaxPreviewSnippets))
                {
                    sb.AppendLine($"- [{idx}] {preview.JsonPath}");
                    sb.AppendLine($"  {preview.SanitizedPreview}");
                    idx++;
                }
            }
        }
        else if (!anyHit && (snap.CandidateNodes.Count > 0 || snap.RelayStreams.Count > 0))
        {
            sb.AppendLine();
            sb.AppendLine("[关键词命中路径与结构预览]");
            sb.AppendLine("- (已解析的 JSON 中未命中 usage/quota/pool/percent/refresh/reset/limit/gxu/hourly/weekly 相关键名)");
        }
    }

    private static void AppendUnderscoreEndpoints(StringBuilder sb, IReadOnlyList<EndpointStat> endpoints)
    {
        sb.AppendLine();
        sb.AppendLine($"[gemini.google.com/_/ 后台接口路径统计 (前 {MaxUnderscoreEndpoints} 条，不含 QueryString)]");
        if (endpoints.Count == 0)
        {
            sb.AppendLine("- (尚未捕获到 gemini.google.com/_/ 响应)");
            return;
        }

        foreach (var ep in endpoints.Take(MaxUnderscoreEndpoints))
        {
            sb.AppendLine($"- {ep.HostAndPath} | HTTP {ep.StatusCode} × {ep.Count}");
        }
    }

    private static void AppendPoolsSection(StringBuilder sb, string title, IReadOnlyList<QuotaPoolInfo> pools)
    {
        sb.AppendLine();
        sb.AppendLine($"[{title}]");
        for (var i = 0; i < pools.Count; i++)
        {
            var p = pools[i];
            sb.AppendLine($"  #{i + 1}");
            sb.AppendLine($"    JSON 键路径: {p.JsonPath}");
            sb.AppendLine($"    poolType: {p.PoolType}");

            if (p.PercentageUsed is double used)
            {
                if (used >= 0.0 && used <= 1.0)
                {
                    var remaining = Math.Clamp(1.0 - used, 0.0, 1.0);
                    sb.AppendLine($"    已用百分比: {used * 100.0:0.##}% (raw: {used.ToString("0.####", CultureInfo.InvariantCulture)})");
                    sb.AppendLine($"    剩余百分比: {remaining * 100.0:0.##}% (1 - percentageUsed = {remaining.ToString("0.####", CultureInfo.InvariantCulture)})");
                }
                else
                {
                    var remainingPct = Math.Clamp(100.0 - used, 0.0, 100.0);
                    sb.AppendLine($"    已用百分比: {used:0.##}% (raw: {used.ToString("0.####", CultureInfo.InvariantCulture)})");
                    sb.AppendLine($"    剩余百分比: {remainingPct:0.##}%");
                }
            }
            else
            {
                sb.AppendLine("    已用百分比: (未提供)");
                sb.AppendLine("    剩余百分比: (未提供)");
            }

            if (!string.IsNullOrWhiteSpace(p.WindowRefreshesAtRaw))
            {
                var localText = p.WindowRefreshesAtLocal is not null
                    ? p.WindowRefreshesAtLocal.Value.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)
                    : "(无法解析为本地时间)";
                sb.AppendLine($"    windowRefreshesAt (原始): {p.WindowRefreshesAtRaw}");
                sb.AppendLine($"    windowRefreshesAt (本机本地时间): {localText}");
            }
            else
            {
                sb.AppendLine("    windowRefreshesAt: (未提供)");
            }
        }
    }

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b\d{15,}\b", RegexOptions.Compiled)]
    private static partial Regex LongDigitIdRegex();

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]{2,40}$", RegexOptions.Compiled)]
    private static partial Regex UppercaseEnumRegex();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T[0-9:.+\-Z]+$", RegexOptions.Compiled)]
    private static partial Regex Iso8601Regex();

    [GeneratedRegex(@"^\d+$", RegexOptions.Compiled)]
    private static partial Regex AllDigitsRegex();

    [GeneratedRegex(@"^\d{1,6}$", RegexOptions.Compiled)]
    private static partial Regex ShortNumericIdRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_\-]{0,23}$", RegexOptions.Compiled)]
    private static partial Regex SafeShortIdentifierRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_\-]{0,31}$", RegexOptions.Compiled)]
    private static partial Regex SafeKindRegex();
}
