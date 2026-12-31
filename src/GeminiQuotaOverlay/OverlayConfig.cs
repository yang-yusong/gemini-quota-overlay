using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GeminiQuotaOverlay;

public enum ThemePreference
{
    System,
    Light,
    Dark
}

public sealed class OverlayConfig
{
    public const string AnchorBottomLeft = "BottomLeft";
    public const string AnchorTopLeft = "TopLeft";
    public const string AnchorTopRight = "TopRight";

    public const string AccentBlue = "blue";
    public const string AccentSlate = "slate";
    public const string AccentMint = "mint";
    public const string AccentClassic = "classic";

    public const double DefaultOffsetXFromLeftDip = 96.0;
    public const double DefaultOffsetYFromBottomDip = 12.0;
    public const double DefaultTopLeftOffsetXDip = 92.0;
    public const double DefaultTopLeftOffsetYDip = 10.0;
    public const double DefaultTopRightOffsetXDip = 152.0;
    public const double DefaultTopRightOffsetYDip = 8.0;
    public const string DefaultUsageUrl = "https://gemini.google.com/usage";

    public static string SharedDataRoot { get; } = ResolveSharedDataRoot();
    public static string WebView2UserDataFolder { get; } = Path.Combine(SharedDataRoot, "webview2");
    public static string ConfigFilePath { get; } = Path.Combine(SharedDataRoot, "overlay-config.json");
    public static string QuotaSnapshotFilePath { get; } = Path.Combine(SharedDataRoot, "quota-snapshot.json");
    public static string HttpSessionFilePath { get; } = Path.Combine(SharedDataRoot, "http-session.bin");

    private static string ResolveSharedDataRoot()
    {
        var baseDir = AppContext.BaseDirectory;
        var localDataDir = Path.GetFullPath(Path.Combine(baseDir, "data"));

        // 1. 若程序同级 data 目录已存在且可写，优先使用
        if (Directory.Exists(localDataDir) && IsDirectoryWritable(localDataDir))
        {
            return localDataDir;
        }

        // 2. 若上级 ..\data 目录已存在且可写（对应 release\GeminiQuotaOverlay.exe -> ..\data 结构），无缝继承现有会话与配置
        var parentDataDir = Path.GetFullPath(Path.Combine(baseDir, "..", "data"));
        if (!string.Equals(parentDataDir, localDataDir, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(parentDataDir) &&
            IsDirectoryWritable(parentDataDir))
        {
            return parentDataDir;
        }

        // 3. 否则若程序所在目录可写，则在同级创建 data 目录
        if (IsDirectoryWritable(baseDir))
        {
            try
            {
                Directory.CreateDirectory(localDataDir);
                return localDataDir;
            }
            catch
            {
                // 创建失败则回退到 LocalAppData
            }
        }

        // 4. 最终回退到 %LOCALAPPDATA%\GeminiQuotaOverlay\data
        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GeminiQuotaOverlay",
            "data");
        try
        {
            Directory.CreateDirectory(fallback);
        }
        catch
        {
            // 忽略回退目录创建异常
        }

        return fallback;
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
            {
                return false;
            }

            var probeFile = Path.Combine(dir, $".write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");
            using (File.Create(probeFile, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    [JsonPropertyName("offsetXFromLeftDip")]
    public double OffsetXFromLeftDip { get; set; } = DefaultOffsetXFromLeftDip;

    [JsonPropertyName("offsetYFromBottomDip")]
    public double OffsetYFromBottomDip { get; set; } = DefaultOffsetYFromBottomDip;

    [JsonPropertyName("theme")]
    public string Theme { get; set; } = "system";

    [JsonPropertyName("usageUrl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UsageUrl { get; set; }

    [JsonPropertyName("showPacingTick")]
    public bool ShowPacingTick { get; set; } = false;

    [JsonPropertyName("anchorPreset")]
    public string AnchorPreset { get; set; } = AnchorBottomLeft;

    [JsonPropertyName("notifyOnQuotaReset")]
    public bool NotifyOnQuotaReset { get; set; } = false;

    [JsonPropertyName("accentPreset")]
    public string AccentPreset { get; set; } = AccentBlue;

    [JsonIgnore]
    public string EffectiveUsageUrl => HiddenQuotaEngine.NormalizeUsageUrl(UsageUrl);

    [JsonIgnore]
    public string NormalizedAnchorPreset => NormalizeAnchorPreset(AnchorPreset);

    [JsonIgnore]
    public string NormalizedAccentPreset => NormalizeAccentPreset(AccentPreset);

    [JsonIgnore]
    public ThemePreference ThemePreference
    {
        get => Theme?.ToLowerInvariant() switch
        {
            "light" => ThemePreference.Light,
            "dark" => ThemePreference.Dark,
            _ => ThemePreference.System
        };
        set => Theme = value switch
        {
            ThemePreference.Light => "light",
            ThemePreference.Dark => "dark",
            _ => "system"
        };
    }

    public static OverlayConfig CreateDefault() => new()
    {
        OffsetXFromLeftDip = DefaultOffsetXFromLeftDip,
        OffsetYFromBottomDip = DefaultOffsetYFromBottomDip,
        Theme = "system",
        ShowPacingTick = false,
        AnchorPreset = AnchorBottomLeft,
        NotifyOnQuotaReset = false,
        AccentPreset = AccentBlue
    };

    public static string NormalizeAccentPreset(string? preset)
    {
        if (string.Equals(preset, AccentSlate, StringComparison.OrdinalIgnoreCase))
        {
            return AccentSlate;
        }

        if (string.Equals(preset, AccentMint, StringComparison.OrdinalIgnoreCase))
        {
            return AccentMint;
        }

        if (string.Equals(preset, AccentClassic, StringComparison.OrdinalIgnoreCase))
        {
            return AccentClassic;
        }

        return AccentBlue;
    }

    public static string NormalizeAnchorPreset(string? preset)
    {
        if (string.Equals(preset, AnchorTopLeft, StringComparison.OrdinalIgnoreCase))
        {
            return AnchorTopLeft;
        }

        if (string.Equals(preset, AnchorTopRight, StringComparison.OrdinalIgnoreCase))
        {
            return AnchorTopRight;
        }

        return AnchorBottomLeft;
    }

    public static (double DefaultX, double DefaultY) GetDefaultOffsetsForPreset(string? preset) =>
        NormalizeAnchorPreset(preset) switch
        {
            AnchorTopLeft => (DefaultTopLeftOffsetXDip, DefaultTopLeftOffsetYDip),
            AnchorTopRight => (DefaultTopRightOffsetXDip, DefaultTopRightOffsetYDip),
            _ => (DefaultOffsetXFromLeftDip, DefaultOffsetYFromBottomDip)
        };

    public static OverlayConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigFilePath))
            {
                return CreateDefault();
            }

            var json = File.ReadAllText(ConfigFilePath);
            var cfg = JsonSerializer.Deserialize<OverlayConfig>(json, JsonOptions);
            if (cfg is null)
            {
                return CreateDefault();
            }

            cfg.AnchorPreset = NormalizeAnchorPreset(cfg.AnchorPreset);
            cfg.AccentPreset = NormalizeAccentPreset(cfg.AccentPreset);
            var (defaultX, defaultY) = GetDefaultOffsetsForPreset(cfg.AnchorPreset);

            if (double.IsNaN(cfg.OffsetXFromLeftDip) || double.IsInfinity(cfg.OffsetXFromLeftDip) ||
                cfg.OffsetXFromLeftDip < 0)
            {
                cfg.OffsetXFromLeftDip = defaultX;
            }

            if (double.IsNaN(cfg.OffsetYFromBottomDip) || double.IsInfinity(cfg.OffsetYFromBottomDip) ||
                cfg.OffsetYFromBottomDip < 0)
            {
                cfg.OffsetYFromBottomDip = defaultY;
            }

            // 规范化主题值，向下兼容旧版 overlay-config.json（缺省新字段自动保持默认值）
            cfg.ThemePreference = cfg.ThemePreference;
            cfg.UsageUrl = HiddenQuotaEngine.IsUsagePagePath(cfg.UsageUrl)
                ? HiddenQuotaEngine.NormalizeUsageUrl(cfg.UsageUrl)
                : null;
            return cfg;
        }
        catch
        {
            return CreateDefault();
        }
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(ConfigFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var normalizedUsageUrl = HiddenQuotaEngine.IsUsagePagePath(UsageUrl)
                ? HiddenQuotaEngine.NormalizeUsageUrl(UsageUrl)
                : null;

            var payload = new OverlayConfig
            {
                OffsetXFromLeftDip = Math.Round(OffsetXFromLeftDip, 1),
                OffsetYFromBottomDip = Math.Round(OffsetYFromBottomDip, 1),
                Theme = Theme,
                UsageUrl = string.Equals(normalizedUsageUrl, DefaultUsageUrl, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : normalizedUsageUrl,
                ShowPacingTick = ShowPacingTick,
                AnchorPreset = NormalizeAnchorPreset(AnchorPreset),
                NotifyOnQuotaReset = NotifyOnQuotaReset,
                AccentPreset = NormalizeAccentPreset(AccentPreset)
            };

            var json = JsonSerializer.Serialize(payload, JsonOptions);
            var tmpPath = $"{ConfigFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, ConfigFilePath, overwrite: true);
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
            // 忽略单次写盘失败，避免影响主流程
        }
    }

    public void ApplyAnchorPreset(string preset)
    {
        var normalized = NormalizeAnchorPreset(preset);
        var (defaultX, defaultY) = GetDefaultOffsetsForPreset(normalized);
        AnchorPreset = normalized;
        OffsetXFromLeftDip = defaultX;
        OffsetYFromBottomDip = defaultY;
    }

    public void ResetPositionToDefault()
    {
        AnchorPreset = AnchorBottomLeft;
        OffsetXFromLeftDip = DefaultOffsetXFromLeftDip;
        OffsetYFromBottomDip = DefaultOffsetYFromBottomDip;
    }
}
