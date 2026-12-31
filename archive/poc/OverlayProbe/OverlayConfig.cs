using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OverlayProbe;

public sealed class OverlayConfig
{
    public const double DefaultOffsetXFromLeftDip = 96.0;
    public const double DefaultOffsetYFromBottomDip = 12.0;

    public static readonly string ConfigFilePath = Path.Combine(AppContext.BaseDirectory, "data", "overlay-config.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    [JsonPropertyName("offsetXFromLeftDip")]
    public double OffsetXFromLeftDip { get; set; } = DefaultOffsetXFromLeftDip;

    [JsonPropertyName("offsetYFromBottomDip")]
    public double OffsetYFromBottomDip { get; set; } = DefaultOffsetYFromBottomDip;

    public static OverlayConfig CreateDefault() => new()
    {
        OffsetXFromLeftDip = DefaultOffsetXFromLeftDip,
        OffsetYFromBottomDip = DefaultOffsetYFromBottomDip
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
            if (cfg is null ||
                double.IsNaN(cfg.OffsetXFromLeftDip) || double.IsInfinity(cfg.OffsetXFromLeftDip) ||
                double.IsNaN(cfg.OffsetYFromBottomDip) || double.IsInfinity(cfg.OffsetYFromBottomDip) ||
                cfg.OffsetXFromLeftDip < 0 || cfg.OffsetYFromBottomDip < 0)
            {
                return CreateDefault();
            }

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

            var payload = new OverlayConfig
            {
                OffsetXFromLeftDip = Math.Round(OffsetXFromLeftDip, 1),
                OffsetYFromBottomDip = Math.Round(OffsetYFromBottomDip, 1)
            };

            var json = JsonSerializer.Serialize(payload, JsonOptions);
            File.WriteAllText(ConfigFilePath, json);
        }
        catch
        {
            // 忽略单次写盘失败，避免影响悬浮窗交互
        }
    }

    public void ResetToDefault()
    {
        OffsetXFromLeftDip = DefaultOffsetXFromLeftDip;
        OffsetYFromBottomDip = DefaultOffsetYFromBottomDip;
    }
}
