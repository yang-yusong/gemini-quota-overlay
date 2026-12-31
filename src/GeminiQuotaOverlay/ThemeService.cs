using System.Windows.Media;
using Microsoft.Win32;
using MediaColor = System.Windows.Media.Color;
using MediaBrush = System.Windows.Media.SolidColorBrush;

namespace GeminiQuotaOverlay;

public sealed record ThemePalette(
    bool IsDark,
    MediaBrush PillBackground,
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
    public static readonly ThemePalette Light = new(
        IsDark: false,
        PillBackground: FreezeBrush("#F4F6F9"),
        CardBackground: FreezeBrush("#FAFBFD"),
        OuterBorder: FreezeBrush("#140F172A"),
        TopHighlight: FreezeBrush("#CCFFFFFF"),
        LabelForeground: FreezeBrush("#64748B"),
        ValueForeground: FreezeBrush("#1E293B"),
        MutedForeground: FreezeBrush("#64748B"),
        TrackBackground: FreezeBrush("#E2E8F0"),
        PacingTickBrush: FreezeBrush("#66334155"),
        FillHealthy: FreezeBrush("#2B2F36"),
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

    public static readonly ThemePalette Dark = new(
        IsDark: true,
        PillBackground: FreezeBrush("#1E1F20"),
        CardBackground: FreezeBrush("#1E1F20"),
        OuterBorder: FreezeBrush("#1AFFFFFF"),
        TopHighlight: FreezeBrush("#14FFFFFF"),
        LabelForeground: FreezeBrush("#94A3B8"),
        ValueForeground: FreezeBrush("#E3E6EC"),
        MutedForeground: FreezeBrush("#94A3B8"),
        TrackBackground: FreezeBrush("#33363A"),
        PacingTickBrush: FreezeBrush("#66CBD5E1"),
        FillHealthy: FreezeBrush("#E3E6EC"),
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
    private bool _disposed;

    public event Action<ThemePalette>? PaletteChanged;

    public ThemePalette CurrentPalette { get; private set; }

    public ThemeService(ThemePreference initialPreference)
    {
        _preference = initialPreference;
        CurrentPalette = ResolvePalette(_preference);
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
    }

    public void SetPreference(ThemePreference preference)
    {
        _preference = preference;
        UpdatePaletteIfChanged();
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
        var next = ResolvePalette(_preference);
        if (next.IsDark != CurrentPalette.IsDark)
        {
            CurrentPalette = next;
            PaletteChanged?.Invoke(next);
        }
    }

    private static ThemePalette ResolvePalette(ThemePreference pref) => pref switch
    {
        ThemePreference.Light => ThemePalette.Light,
        ThemePreference.Dark => ThemePalette.Dark,
        _ => IsSystemLightTheme() ? ThemePalette.Light : ThemePalette.Dark
    };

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
