using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace GeminiQuotaOverlay;

internal static class QuotaParser
{
    private const int MaxNestedStringDepth = 2;
    private const int MaxSubObjectSearchDepth = 2;
    private const int MaxConcatenatedSegments = 200;
    private const int MaxFailedSegmentAttempts = 64;

    public const string PoolTypeFiveHourly = "GXU_FIVE_HOURLY";
    public const string PoolTypeWeekly = "GXU_WEEKLY";

    private sealed record RawPoolCandidate(
        string JsonPath,
        string PoolType,
        double PercentageUsed,
        DateTimeOffset? WindowRefreshesAtLocal);

    private sealed class ParseContext
    {
        public List<RawPoolCandidate> Candidates { get; } = new();
        public bool HasExtraUsageActive { get; set; }
    }

    public sealed record ExtractedUsagePools(
        QuotaPoolSnapshot? FiveHourly,
        QuotaPoolSnapshot? Weekly,
        bool HasExtraUsageActive = false)
    {
        public bool HasAny => FiveHourly is not null || Weekly is not null;
    }

    public static ExtractedUsagePools ExtractFromRelayAndScripts(
        IReadOnlyList<string> relayPreloadTextsInDomOrder,
        IReadOnlyList<string> standaloneJsonTexts)
    {
        var context = new ParseContext();

        // 1. 严格按 DOM 顺序拼接 data-bg3-relay-preload 分片流
        if (relayPreloadTextsInDomOrder.Count > 0)
        {
            ParseRelayPreloadStreams(relayPreloadTextsInDomOrder, context);
        }

        // 2. 常规单节点 JSON 兜底
        for (var i = 0; i < standaloneJsonTexts.Count; i++)
        {
            var text = standaloneJsonTexts[i];
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            AnalyzePayload(text, $"script[{i}]", context, allowConcatenatedSegments: false);
        }

        return SelectOfficialPools(context);
    }

    public static ExtractedUsagePools ExtractFromSingleResponse(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new ExtractedUsagePools(null, null);
        }

        var context = new ParseContext();
        AnalyzePayload(rawText, "response", context, allowConcatenatedSegments: true);
        return SelectOfficialPools(context);
    }

    private static ExtractedUsagePools SelectOfficialPools(ParseContext context)
    {
        var candidates = context.Candidates;
        if (candidates.Count == 0)
        {
            return new ExtractedUsagePools(null, null, context.HasExtraUsageActive);
        }

        var hasExtraUsageActive = context.HasExtraUsageActive;
        foreach (var c in candidates)
        {
            if (c.JsonPath.Contains("if_extra_usage_enabled", StringComparison.OrdinalIgnoreCase) &&
                !double.IsNaN(c.PercentageUsed) &&
                !double.IsInfinity(c.PercentageUsed))
            {
                var extraUsedRatio = c.PercentageUsed > 2.0 && c.PercentageUsed <= 100.0
                    ? c.PercentageUsed / 100.0
                    : c.PercentageUsed;
                if (extraUsedRatio < 1.0)
                {
                    hasExtraUsageActive = true;
                    break;
                }
            }
        }

        QuotaPoolSnapshot? PickBest(string targetPoolType)
        {
            RawPoolCandidate? best = null;
            var bestScore = int.MinValue;

            foreach (var c in candidates)
            {
                if (!c.PoolType.Equals(targetPoolType, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (double.IsNaN(c.PercentageUsed) || double.IsInfinity(c.PercentageUsed))
                {
                    continue;
                }

                var score = ScoreCandidate(c);
                if (best is null || score > bestScore)
                {
                    best = c;
                    bestScore = score;
                }
            }

            if (best is null)
            {
                return null;
            }

            // Google getUsageInfo 返回 0..1 比例口径：超额耗尽（如 1.01 ~ 2.0）直接钳制为 0% 剩余；
            // 仅当数值显著高于单次算力溢出范围（> 2.0 且 <= 100.0）时才按百分制兜底折算
            var usedRatio = best.PercentageUsed > 2.0 && best.PercentageUsed <= 100.0
                ? best.PercentageUsed / 100.0
                : best.PercentageUsed;
            var remainingRatio = Math.Clamp(1.0 - usedRatio, 0.0, 1.0);

            return new QuotaPoolSnapshot(
                PoolType: targetPoolType,
                PercentageUsed: usedRatio,
                RemainingRatio: remainingRatio,
                WindowRefreshesAtLocal: best.WindowRefreshesAtLocal);
        }

        return new ExtractedUsagePools(
            FiveHourly: PickBest(PoolTypeFiveHourly),
            Weekly: PickBest(PoolTypeWeekly),
            HasExtraUsageActive: hasExtraUsageActive);
    }

    private static int ScoreCandidate(RawPoolCandidate c)
    {
        var path = c.JsonPath;
        var hasExtraUsage = path.Contains("if_extra_usage_enabled", StringComparison.OrdinalIgnoreCase);
        var hasPrimaryUsagePath = path.Contains("if_can_see_usage_limits.rpcs.getUsageInfo.pools", StringComparison.OrdinalIgnoreCase);
        var hasGetUsageInfo = path.Contains("getUsageInfo", StringComparison.OrdinalIgnoreCase);

        var score = 0;
        if (hasPrimaryUsagePath && !hasExtraUsage)
        {
            score += 100;
        }
        else if (hasGetUsageInfo && !hasExtraUsage)
        {
            score += 60;
        }
        else if (!hasExtraUsage)
        {
            score += 30;
        }
        else
        {
            score += 5;
        }

        if (c.WindowRefreshesAtLocal.HasValue)
        {
            score += 10;
        }

        return score;
    }

    private static void ParseRelayPreloadStreams(
        IReadOnlyList<string> relayPreloadTexts,
        ParseContext context)
    {
        var streamOrder = new List<StringBuilder>();
        var streamMap = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        var streamNames = new List<string>();
        var nextOrdinal = 1;

        foreach (var rawScript in relayPreloadTexts)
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
                        buffer = new StringBuilder();
                        streamMap[rawId] = buffer;
                        streamOrder.Add(buffer);
                        streamNames.Add($"relay[{nextOrdinal++}]");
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
                        buffer.Append(piece);
                    }
                }
            }
            catch
            {
                // 跳过格式异常的单段节点
            }
        }

        for (var i = 0; i < streamOrder.Count; i++)
        {
            var assembled = streamOrder[i].ToString();
            streamOrder[i].Clear();

            if (string.IsNullOrWhiteSpace(assembled))
            {
                continue;
            }

            AnalyzePayload(assembled, streamNames[i], context, allowConcatenatedSegments: true);
        }
    }

    private static void AnalyzePayload(
        string rawText,
        string rootPrefix,
        ParseContext context,
        bool allowConcatenatedSegments)
    {
        var cleaned = StripXssiPrefix(rawText);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return;
        }

        // 1. 单文档完整 JSON
        if (TryParseAndWalk(cleaned, rootPrefix, nestedStringDepth: 0, context))
        {
            return;
        }

        // 2. 按行 NDJSON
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

                if (TryParseAndWalk(trimmed, $"{rootPrefix}.line[{lineIndex}]", nestedStringDepth: 0, context))
                {
                    anyLineParsed = true;
                }

                lineIndex++;
            }
        }

        if (anyLineParsed || !allowConcatenatedSegments)
        {
            return;
        }

        // 3. 无换行连续多段 JSON（使用 Utf8JsonReader 安全跳过边界，限制失败尝试上限防止截断载荷退化为 O(N^2)）
        TryParseConcatenatedSegments(cleaned, rootPrefix, context);
    }

    private static void TryParseConcatenatedSegments(
        string text,
        string rootPrefix,
        ParseContext context)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        var offset = 0;
        var segIndex = 0;
        var failedAttempts = 0;

        var readerOptions = new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 128
        };

        while (offset < utf8.Length &&
               segIndex < MaxConcatenatedSegments &&
               failedAttempts < MaxFailedSegmentAttempts)
        {
            var nextStart = FindNextContainerStart(utf8, offset);
            if (nextStart < 0)
            {
                break;
            }

            offset = nextStart;
            var consumed = 0;
            var foundComplete = false;

            try
            {
                var reader = new Utf8JsonReader(utf8.AsSpan(offset), readerOptions);
                if (reader.Read() &&
                    reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray &&
                    reader.TrySkip())
                {
                    consumed = (int)reader.BytesConsumed;
                    foundComplete = consumed > 0;
                }
            }
            catch
            {
                foundComplete = false;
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

                    WalkElement(doc.RootElement, $"{rootPrefix}.seg[{segIndex}]", nestedStringDepth: 0, context);
                    segIndex++;
                }
                catch
                {
                    failedAttempts++;
                }

                offset += consumed;
            }
            else
            {
                failedAttempts++;
                offset++;
            }
        }
    }

    private static int FindNextContainerStart(byte[] utf8, int startIndex)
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

    private static bool TryParseAndWalk(
        string json,
        string rootPrefix,
        int nestedStringDepth,
        ParseContext context)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 128
            });
            WalkElement(doc.RootElement, rootPrefix, nestedStringDepth, context);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WalkElement(
        JsonElement element,
        string currentPath,
        int nestedStringDepth,
        ParseContext context)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                if (TryExtractOfficialCandidate(element, currentPath, out var candidate))
                {
                    context.Candidates.Add(candidate);
                }

                foreach (var prop in element.EnumerateObject())
                {
                    if (!context.HasExtraUsageActive &&
                        prop.Name.Equals("if_extra_usage_enabled", StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == JsonValueKind.Object &&
                        HasActiveExtraUsageContent(prop.Value, depth: 0))
                    {
                        context.HasExtraUsageActive = true;
                    }

                    var childPath = string.IsNullOrEmpty(currentPath)
                        ? prop.Name
                        : $"{currentPath}.{prop.Name}";
                    WalkElement(prop.Value, childPath, nestedStringDepth, context);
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
                    WalkElement(item, childPath, nestedStringDepth, context);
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
                if (trimmed.Length < 2 ||
                    (trimmed[0] != '{' && trimmed[0] != '[' && !trimmed.StartsWith(")]}'", StringComparison.Ordinal)))
                {
                    break;
                }

                var cleanedNested = StripXssiPrefix(raw);
                if (cleanedNested.Length >= 2 && (cleanedNested[0] == '{' || cleanedNested[0] == '['))
                {
                    TryParseAndWalk(cleanedNested, $"{currentPath}.<json>", nestedStringDepth + 1, context);
                }
                break;
            }
        }
    }

    private static bool HasActiveExtraUsageContent(JsonElement el, int depth)
    {
        if (depth > 4)
        {
            return false;
        }

        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in el.EnumerateObject())
                {
                    if ((prop.Name.Equals("percentageUsed", StringComparison.OrdinalIgnoreCase) ||
                         prop.Name.Equals("percentage_used", StringComparison.OrdinalIgnoreCase)) &&
                        TryReadDouble(prop.Value, out var usedVal) &&
                        !double.IsNaN(usedVal) && !double.IsInfinity(usedVal))
                    {
                        var ratio = usedVal > 2.0 && usedVal <= 100.0 ? usedVal / 100.0 : usedVal;
                        if (ratio < 1.0)
                        {
                            return true;
                        }
                    }

                    if ((prop.Name.Equals("isEnabled", StringComparison.OrdinalIgnoreCase) ||
                         prop.Name.Equals("extraUsageEnabled", StringComparison.OrdinalIgnoreCase) ||
                         prop.Name.Equals("isExtraUsageEnabled", StringComparison.OrdinalIgnoreCase) ||
                         prop.Name.Equals("enabled", StringComparison.OrdinalIgnoreCase)) &&
                        prop.Value.ValueKind == JsonValueKind.True)
                    {
                        return true;
                    }

                    if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array &&
                        HasActiveExtraUsageContent(prop.Value, depth + 1))
                    {
                        return true;
                    }
                }
                return false;

            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray())
                {
                    if (HasActiveExtraUsageContent(item, depth + 1))
                    {
                        return true;
                    }
                }
                return false;

            default:
                return false;
        }
    }

    private sealed class PoolFieldAccumulator
    {
        public string? PoolType;
        public double? PercentageUsed;
        public DateTimeOffset? WindowRefreshesAtLocal;
        public bool HasGxuClue;
    }

    private static bool TryExtractOfficialCandidate(
        JsonElement obj,
        string currentPath,
        out RawPoolCandidate candidate)
    {
        candidate = default!;

        var acc = new PoolFieldAccumulator();
        ScanObjectProperties(obj, acc, currentDepth: 0, maxDepth: 0);

        var hasDirectClue =
            !string.IsNullOrWhiteSpace(acc.PoolType) ||
            acc.PercentageUsed.HasValue ||
            acc.WindowRefreshesAtLocal.HasValue ||
            acc.HasGxuClue;

        if (!hasDirectClue)
        {
            return false;
        }

        // 若命中线索但部分字段在 1–2 层直接子对象内（如 gxu.windowRefreshesAt），继续向子对象补齐
        if (string.IsNullOrWhiteSpace(acc.PoolType) ||
            !acc.PercentageUsed.HasValue ||
            !acc.WindowRefreshesAtLocal.HasValue)
        {
            ScanChildObjects(obj, acc, currentDepth: 1, maxDepth: MaxSubObjectSearchDepth);
        }

        // 正式版精准过滤：仅接受 GXU_FIVE_HOURLY / GXU_WEEKLY 且必须具备有效 percentageUsed 数值
        if (string.IsNullOrWhiteSpace(acc.PoolType) || !acc.PercentageUsed.HasValue)
        {
            return false;
        }

        var isAllowedType =
            acc.PoolType.Equals(PoolTypeFiveHourly, StringComparison.OrdinalIgnoreCase) ||
            acc.PoolType.Equals(PoolTypeWeekly, StringComparison.OrdinalIgnoreCase);

        if (!isAllowedType)
        {
            return false;
        }

        candidate = new RawPoolCandidate(
            JsonPath: currentPath,
            PoolType: acc.PoolType.ToUpperInvariant(),
            PercentageUsed: acc.PercentageUsed.Value,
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
            else if (!acc.PercentageUsed.HasValue &&
                     (prop.Name.Equals("percentageUsed", StringComparison.OrdinalIgnoreCase) ||
                      prop.Name.Equals("percentage_used", StringComparison.OrdinalIgnoreCase)))
            {
                if (TryReadDouble(prop.Value, out var val))
                {
                    acc.PercentageUsed = val;
                }
            }
            else if (!acc.WindowRefreshesAtLocal.HasValue &&
                     (prop.Name.Equals("windowRefreshesAt", StringComparison.OrdinalIgnoreCase) ||
                      prop.Name.Equals("window_refreshes_at", StringComparison.OrdinalIgnoreCase)))
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var raw = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(raw) &&
                        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                    {
                        acc.WindowRefreshesAtLocal = dto.ToLocalTime();
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out var ts))
                {
                    try
                    {
                        var dto = ts > 9_999_999_999L
                            ? DateTimeOffset.FromUnixTimeMilliseconds(ts)
                            : DateTimeOffset.FromUnixTimeSeconds(ts);
                        acc.WindowRefreshesAtLocal = dto.ToLocalTime();
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        // 忽略超出范围的数值时间戳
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

            // 防子对象 poolType 串味：若子对象自身声明了与当前 acc.PoolType 冲突的 poolType，立即跳过该子对象
            if (!string.IsNullOrWhiteSpace(acc.PoolType) &&
                TryPeekDirectPoolType(prop.Value, out var childPoolType) &&
                !string.IsNullOrWhiteSpace(childPoolType) &&
                !childPoolType.Equals(acc.PoolType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ScanObjectProperties(prop.Value, acc, currentDepth, maxDepth);

            if (!string.IsNullOrWhiteSpace(acc.PoolType) &&
                acc.PercentageUsed.HasValue &&
                acc.WindowRefreshesAtLocal.HasValue)
            {
                return;
            }
        }
    }

    private static bool TryPeekDirectPoolType(JsonElement obj, out string? poolType)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if ((prop.Name.Equals("poolType", StringComparison.OrdinalIgnoreCase) ||
                 prop.Name.Equals("pool_type", StringComparison.OrdinalIgnoreCase)) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                poolType = prop.Value.GetString();
                return true;
            }
        }

        poolType = null;
        return false;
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

    private static string StripXssiPrefix(string input)
    {
        var trimmed = input.TrimStart();
        if (trimmed.StartsWith(")]}'", StringComparison.Ordinal))
        {
            var newlineIdx = trimmed.IndexOf('\n');
            return newlineIdx >= 0
                ? trimmed[(newlineIdx + 1)..].TrimStart()
                : trimmed[4..].TrimStart();
        }

        return trimmed;
    }
}
