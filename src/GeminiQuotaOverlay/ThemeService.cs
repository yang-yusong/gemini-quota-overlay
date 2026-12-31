using System.Windows.Media;
using Microsoft.Win32;
using MediaColor = System.Windows.Media.Color;
using MediaBrush = System.Windows.Media.SolidColorBrush;

namespace GeminiQuotaOverlay;

public sealed record ThemePalette(
    bool IsDark,
    string AccentPreset,
    MediaBrush PillBackground,
    MediaBrush PillBorder,
    MediaBrush PillHoverBackground,
    MediaBrush PillHoverBorder,
    MediaBrush CardBackground,
    MediaBrush OuterBorder,
    MediaBrush TopHighlight,
    MediaBrush LabelForeground,
    MediaBrush ValueForeground,
    MediaBrush MutedForeground,
    MediaBrush TrackBackground,
    MediaBrush PacingTickBrush,
    MediaBrush FillHealthy,
    MediaBrush FillLow,
    MediaBrush FillCritical,
    MediaBrush DividerBrush,
    MediaBrush BannerBackground,
    MediaBrush BannerForeground,
    MediaBrush RefreshBannerBackground,
    MediaBrush RefreshBannerForeground,
    MediaBrush RefreshButtonIdleBackground,
    MediaBrush MenuItemHoverBackground,
    MediaColor ShadowColor)
{
    private static readonly ThemePalette LightBlue = CreateLight(OverlayConfig.AccentBlue, "#5A8DEE", "#E8F0FE");
    private static readonly ThemePalette LightSlate = CreateLight(OverlayConfig.AccentSlate, "#7C8594", "#EBEEF2");
    private static readonly ThemePalette LightMint = CreateLight(OverlayConfig.AccentMint, "#3B9385", "#E6F2F0");
    private static readonly ThemePalette LightClassic = CreateLight(OverlayConfig.AccentClassic, "#1F1F1F", "#E3E6EB");

    private static readonly ThemePalette DarkBlue = CreateDark(OverlayConfig.AccentBlue, "#8AB4F8", "#293242");
    private static readonly ThemePalette DarkSlate = CreateDark(OverlayConfig.AccentSlate, "#9AA0A6", "#2D2F31");
    private static readonly ThemePalette DarkMint = CreateDark(OverlayConfig.AccentMint, "#6AC7B9", "#213230");
    private static readonly ThemePalette DarkClassic = CreateDark(OverlayConfig.AccentClassic, "#EAECEF", "#2E333B");

    public static readonly ThemePalette Light = LightBlue;
    public static readonly ThemePalette Dark = DarkBlue;

    public static ThemePalette For(bool isDark, string? accentPreset)
    {
        var normalized = OverlayConfig.NormalizeAccentPreset(accentPreset);
        if (isDark)
        {
            return normalized switch
            {
                OverlayConfig.AccentSlate => DarkSlate,
                OverlayConfig.AccentMint => DarkMint,
                OverlayConfig.AccentClassic => DarkClassic,
                _ => DarkBlue
            };
        }

        return normalized switch
        {
            OverlayConfig.AccentSlate => LightSlate,
            OverlayConfig.AccentMint => LightMint,
            OverlayConfig.AccentClassic => LightClassic,
            _ => LightBlue
        };
    }

    public MediaBrush GetFillBrush(double remainingRatio)
    {
        if (remainingRatio < 0.15)
        {
            return FillCritical;
        }

        if (remainingRatio <= 0.35)
        {
            return FillLow;
        }

        return FillHealthy;
    }

    private static ThemePalette CreateLight(string accentPreset, string healthyFillHex, string trackHex) => new(
        IsDark: false,
        AccentPreset: accentPreset,
        PillBackground: FreezeBrush("#FAFFFFFF"),
        PillBorder: FreezeBrush("#12000000"),
        PillHoverBackground: FreezeBrush("#F0F4F9"),
        PillHoverBorder: FreezeBrush("#DCE3EC"),
        CardBackground: FreezeBrush("#FAFBFD"),
        OuterBorder: FreezeBrush("#140F172A"),
        TopHighlight: FreezeBrush("#CCFFFFFF"),
        LabelForeground: FreezeBrush("#5F6368"),
        ValueForeground: FreezeBrush("#3C4043"),
        MutedForeground: FreezeBrush("#5F6368"),
        TrackBackground: FreezeBrush(trackHex),
        PacingTickBrush: FreezeBrush("#66334155"),
        FillHealthy: FreezeBrush(healthyFillHex),
        FillLow: FreezeBrush("#D97706"),
        FillCritical: FreezeBrush("#DC2626"),
        DividerBrush: FreezeBrush("#140F172A"),
        BannerBackground: FreezeBrush("#14D97706"),
        BannerForeground: FreezeBrush("#B45309"),
        RefreshBannerBackground: FreezeBrush("#E9F5F3"),
        RefreshBannerForeground: FreezeBrush("#236B61"),
        RefreshButtonIdleBackground: FreezeBrush("#0A0F172A"),
        MenuItemHoverBackground: FreezeBrush("#0E0F172A"),
        ShadowColor: ParseColor("#260F172A"));

    private static ThemePalette CreateDark(string accentPreset, string healthyFillHex, string trackHex) => new(
        IsDark: true,
        AccentPreset: accentPreset,
        PillBackground: FreezeBrush("#F21E1F20"),
        PillBorder: FreezeBrush("#14FFFFFF"),
        PillHoverBackground: FreezeBrush("#282A2C"),
        PillHoverBorder: FreezeBrush("#3C4043"),
        CardBackground: FreezeBrush("#1E1F20"),
        OuterBorder: FreezeBrush("#1AFFFFFF"),
        TopHighlight: FreezeBrush("#14FFFFFF"),
        LabelForeground: FreezeBrush("#9AA0A6"),
        ValueForeground: FreezeBrush("#E3E3E3"),
        MutedForeground: FreezeBrush("#9AA0A6"),
        TrackBackground: FreezeBrush(trackHex),
        PacingTickBrush: FreezeBrush("#66CBD5E1"),
        FillHealthy: FreezeBrush(healthyFillHex),
        FillLow: FreezeBrush("#F59E0B"),
        FillCritical: FreezeBrush("#EF4444"),
        DividerBrush: FreezeBrush("#1AFFFFFF"),
        BannerBackground: FreezeBrush("#22F59E0B"),
        BannerForeground: FreezeBrush("#FBBF24"),
        RefreshBannerBackground: FreezeBrush("#1A2D2B"),
        RefreshBannerForeground: FreezeBrush("#6AC7B9"),
        RefreshButtonIdleBackground: FreezeBrush("#12FFFFFF"),
        MenuItemHoverBackground: FreezeBrush("#14FFFFFF"),
        ShadowColor: ParseColor("#66000000"));

    private static MediaBrush FreezeBrush(string hex)
    {
        var brush = new MediaBrush(ParseColor(hex));
        brush.Freeze();
        return brush;
    }

    private static MediaColor ParseColor(string hex) =>
        (MediaColor)System.Windows.Media.ColorConverter.ConvertFromString(hex);
}

internal sealed class ThemeService : IDisposable
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private ThemePreference _preference;
    private string _accentPreset;
    private bool _disposed;

    public event Action<ThemePalette>? PaletteChanged;

    public ThemePalette CurrentPalette { get; private set; }

    public ThemeService(ThemePreference initialPreference, string? initialAccentPreset = null)
    {
        _preference = initialPreference;
        _accentPreset = OverlayConfig.NormalizeAccentPreset(initialAccentPreset);
        CurrentPalette = GetPalette(_preference, _accentPreset);
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
    }

    public void SetPreference(ThemePreference preference)
    {
        _preference = preference;
        UpdatePaletteIfChanged();
    }

    public void SetAccentPreset(string? accentPreset)
    {
        _accentPreset = OverlayConfig.NormalizeAccentPreset(accentPreset);
        UpdatePaletteIfChanged();
    }

    public static ThemePalette GetPalette(ThemePreference preference, string? accentPreset)
    {
        var isDark = preference switch
        {
            ThemePreference.Light => false,
            ThemePreference.Dark => true,
            _ => !IsSystemLightTheme()
        };

        return ThemePalette.For(isDark, accentPreset);
    }

    private void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_preference == ThemePreference.System)
        {
            UpdatePaletteIfChanged();
        }
    }

    private void UpdatePaletteIfChanged()
    {
        var next = GetPalette(_preference, _accentPreset);
        if (!ReferenceEquals(next, CurrentPalette))
        {
            CurrentPalette = next;
            PaletteChanged?.Invoke(next);
        }
    }

    private static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath, writable: false);
            var raw = key?.GetValue("AppsUseLightTheme");
            if (raw is int i)
            {
                return i != 0;
            }
        }
        catch
        {
            // 读取失败默认浅色
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
    }
}
