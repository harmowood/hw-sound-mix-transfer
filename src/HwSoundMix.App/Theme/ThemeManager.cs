using System.Windows;
using System.Windows.Media;
using HwSoundMix.App.Core;
using Microsoft.Win32;

namespace HwSoundMix.App.Theme;

public enum AppThemeMode
{
    System,
    Light,
    Dark,
    HighContrast
}

internal interface ISystemThemeReader
{
    bool IsHighContrast { get; }
    bool IsAppsUseDarkTheme { get; }
    double TextScaleFactor { get; }
}

internal sealed class WindowsSystemThemeReader : ISystemThemeReader
{
    public static WindowsSystemThemeReader Instance { get; } = new();

    private WindowsSystemThemeReader() { }

    public bool IsHighContrast => SystemParameters.HighContrast;
    public bool IsAppsUseDarkTheme => ThemeManager.ReadSystemAppsUseDarkTheme();
    public double TextScaleFactor => ThemeManager.ReadSystemTextScaleFactor();
}

internal static class ThemeManager
{
    public static AppThemeMode ToAppThemeMode(ThemePreference preference) => preference switch
    {
        ThemePreference.Light => AppThemeMode.Light,
        ThemePreference.Dark => AppThemeMode.Dark,
        _ => AppThemeMode.System
    };

    public static AppThemeMode ResolveEffectiveTheme(
        AppThemeMode requested,
        bool isSystemHighContrast,
        bool isSystemDark)
    {
        // Windows High Contrast always takes priority over System, Light, and Dark.
        if (isSystemHighContrast)
            return AppThemeMode.HighContrast;

        return requested switch
        {
            AppThemeMode.Light => AppThemeMode.Light,
            AppThemeMode.Dark => AppThemeMode.Dark,
            AppThemeMode.HighContrast => AppThemeMode.HighContrast,
            _ => isSystemDark ? AppThemeMode.Dark : AppThemeMode.Light
        };
    }

    public static AppThemeMode ResolveEffectiveTheme(
        ThemePreference preference,
        ISystemThemeReader? systemReader = null)
    {
        ISystemThemeReader reader = systemReader ?? WindowsSystemThemeReader.Instance;
        return ResolveEffectiveTheme(ToAppThemeMode(preference), reader.IsHighContrast, reader.IsAppsUseDarkTheme);
    }

    public static AppThemeMode ResolveEffectiveTheme(AppThemeMode requested) =>
        ResolveEffectiveTheme(requested, SystemParameters.HighContrast, ReadSystemAppsUseDarkTheme());

    public static bool ReadSystemAppsUseDarkTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value && value == 0)
                return true;
        }
        catch
        {
            // Default to Light if registry cannot be read.
        }

        return false;
    }

    public static double ReadSystemTextScaleFactor()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Accessibility");
            if (key?.GetValue("TextScaleFactor") is int pct && pct >= 100)
                return Math.Clamp(pct / 100.0, 1.0, 2.0);
        }
        catch
        {
            // Default to 100%.
        }

        return 1.0;
    }

    public static AppThemeMode Apply(
        ResourceDictionary resources,
        ThemePreference preference,
        ISystemThemeReader? systemReader = null,
        double? textScaleOverride = null)
    {
        ISystemThemeReader reader = systemReader ?? WindowsSystemThemeReader.Instance;
        AppThemeMode effective = ResolveEffectiveTheme(preference, reader);
        double scale = textScaleOverride ?? reader.TextScaleFactor;
        ApplyEffective(resources, effective, scale, useOsHighContrastBrushes: reader.IsHighContrast && SystemParameters.HighContrast);
        return effective;
    }

    public static void Apply(ResourceDictionary resources, AppThemeMode mode, double textScaleFactor = 1.0)
    {
        AppThemeMode effective = ResolveEffectiveTheme(mode);
        ApplyEffective(resources, effective, textScaleFactor, useOsHighContrastBrushes: SystemParameters.HighContrast);
    }

    private static void ApplyEffective(
        ResourceDictionary resources,
        AppThemeMode effective,
        double textScaleFactor,
        bool useOsHighContrastBrushes)
    {
        double scale = Math.Clamp(textScaleFactor, 1.0, 2.0);

        if (effective == AppThemeMode.HighContrast)
            ApplyHighContrastColors(resources, useOsHighContrastBrushes);
        else if (effective == AppThemeMode.Dark)
            ApplyDarkColors(resources);
        else
            ApplyLightColors(resources);

        if (effective == AppThemeMode.HighContrast)
        {
            resources["MonitorHeadBrush"] = resources["HeadBrush"];
            resources["MonitorCellBrush"] = resources["PaperBrush"];
            resources["MonitorOffBrush"] = resources["OffBrush"];
            resources["MonitorEdgeBrush"] = resources["EdgeBrush"];
        }

        resources["IsHighContrast"] = effective == AppThemeMode.HighContrast;
        resources["FocusBorderThickness"] = effective == AppThemeMode.HighContrast
            ? new Thickness(3)
            : new Thickness(2);
        resources["CellBorderThickness"] = effective == AppThemeMode.HighContrast
            ? new Thickness(1.5)
            : new Thickness(1);

        ApplyTextScale(resources, scale);
    }

    private static void ApplyTextScale(ResourceDictionary r, double s)
    {
        r["TextScaleFactor"] = s;
        r["FontBody"] = Math.Round(14.0 * s, 1);
        r["FontHeading"] = Math.Round(16.0 * s, 1);
        r["FontStatus"] = Math.Round(18.0 * s, 1);
        r["FontButton"] = Math.Round(13.0 * s, 1);
        r["FontHeaderBtn"] = Math.Round(14.0 * s, 1);
        r["FontSmall"] = Math.Round(12.0 * s, 1);
        r["FontValue"] = Math.Round(15.0 * s, 1);
        r["FontDb"] = Math.Round(13.0 * s, 1);

        r["ButtonMinHeight"] = Math.Round(29.0 * (1.0 + (s - 1.0) * 0.72));
        r["HeaderButtonHeight"] = Math.Round(36.0 * (1.0 + (s - 1.0) * 0.72));
        r["IconSizeChevron"] = Math.Round(13.0 * (1.0 + (s - 1.0) * 0.70));
        r["IconSizeSmall"] = Math.Round(16.0 * (1.0 + (s - 1.0) * 0.70));
        r["IconSizeMedium"] = Math.Round(18.0 * (1.0 + (s - 1.0) * 0.70));
        r["IconSizeStatus"] = Math.Round(23.0 * (1.0 + (s - 1.0) * 0.70));

        r["SourceHeaderWidth"] = Math.Round(236.0 * (1.0 + (s - 1.0) * 0.68));
        r["DestColumnWidth"] = Math.Round(244.0 * (1.0 + (s - 1.0) * 0.68));
        r["DestHeaderMinHeight"] = Math.Round(102.0 * (1.0 + (s - 1.0) * 0.72));
        r["RowMinHeight"] = Math.Round(94.0 * (1.0 + (s - 1.0) * 0.72));
    }

    private static void ApplyLightColors(ResourceDictionary r)
    {
        SetBrush(r, "BgBrush", "#EEF2F6");
        SetBrush(r, "PaperBrush", "#FFFFFF");
        SetBrush(r, "HeadBrush", "#F4F7FA");
        SetBrush(r, "MonitorHeadBrush", "#E3EEFA");
        SetBrush(r, "MonitorCellBrush", "#F3F8FE");
        SetBrush(r, "MonitorOffBrush", "#EEF4FB");
        SetBrush(r, "MonitorEdgeBrush", "#1557A0");
        SetBrush(r, "InkBrush", "#16293C");
        SetBrush(r, "SubBrush", "#506173");
        SetBrush(r, "EdgeBrush", "#C6D0DC");
        SetBrush(r, "RailBrush", "#D9E1E9");
        SetBrush(r, "OnBrush", "#08786F");
        SetBrush(r, "LevelBrush", "#109B70");
        SetBrush(r, "QuietBrush", "#788694");
        SetBrush(r, "MuteBrush", "#B62D42");
        SetBrush(r, "PinkBrush", "#FFEDF0");
        SetBrush(r, "EarBrush", "#5044CD");
        SetBrush(r, "PreviewBrush", "#1557A0");
        SetBrush(r, "LavBrush", "#EFEFFF");
        SetBrush(r, "ListenFocusInnerBrush", "#08786F");
        SetBrush(r, "ListenActiveBgBrush", "#5144C6");
        SetBrush(r, "ListenActiveFgBrush", "#FFFFFF");
        SetBrush(r, "WarnBrush", "#925100");
        SetBrush(r, "GoldBrush", "#FFF1D5");
        SetBrush(r, "OffBrush", "#F6F7F9");
        SetBrush(r, "StopBgBrush", "#BE2A41");
        SetBrush(r, "StopBorderBrush", "#BE2A41");
        SetBrush(r, "StopFgBrush", "#FFFFFF");
        SetBrush(r, "PrimaryBgBrush", "#08786F");
        SetBrush(r, "PrimaryFgBrush", "#FFFFFF");
        SetBrush(r, "VeilBrush", "#A60B1420");
        SetBrush(r, "BannerBgBrush", "#E6F2F1");
        SetBrush(r, "BannerFgBrush", "#0D4E48");
        SetBrush(r, "BannerEdgeBrush", "#9BC8C3");
        SetBrush(r, "MenuHighlightBgBrush", "#E6F2F1");
        SetBrush(r, "MenuHighlightFgBrush", "#0D4E48");
        SetBrush(r, "MenuHighlightBorderBrush", "#08786F");
    }

    private static void ApplyDarkColors(ResourceDictionary r)
    {
        SetBrush(r, "BgBrush", "#10151D");
        SetBrush(r, "PaperBrush", "#1B2430");
        SetBrush(r, "HeadBrush", "#222E3C");
        SetBrush(r, "MonitorHeadBrush", "#1D3B5A");
        SetBrush(r, "MonitorCellBrush", "#1A2C40");
        SetBrush(r, "MonitorOffBrush", "#182636");
        SetBrush(r, "MonitorEdgeBrush", "#76B8FF");
        SetBrush(r, "InkBrush", "#F2F6FC");
        SetBrush(r, "SubBrush", "#C1CFDF");
        SetBrush(r, "EdgeBrush", "#415064");
        SetBrush(r, "RailBrush", "#445367");
        SetBrush(r, "OnBrush", "#59D7C6");
        SetBrush(r, "LevelBrush", "#5BDCA1");
        SetBrush(r, "QuietBrush", "#A0ADBF");
        SetBrush(r, "MuteBrush", "#FF95A1");
        SetBrush(r, "PinkBrush", "#472735");
        SetBrush(r, "EarBrush", "#B4ADFF");
        SetBrush(r, "PreviewBrush", "#76B8FF");
        SetBrush(r, "LavBrush", "#302F52");
        SetBrush(r, "ListenFocusInnerBrush", "#59D7C6");
        SetBrush(r, "ListenActiveBgBrush", "#5144C6");
        SetBrush(r, "ListenActiveFgBrush", "#FFFFFF");
        SetBrush(r, "WarnBrush", "#FFCF79");
        SetBrush(r, "GoldBrush", "#443524");
        SetBrush(r, "OffBrush", "#1A212B");
        SetBrush(r, "StopBgBrush", "#AF233A");
        SetBrush(r, "StopBorderBrush", "#FF8794");
        SetBrush(r, "StopFgBrush", "#FFFFFF");
        SetBrush(r, "PrimaryBgBrush", "#59D7C6");
        SetBrush(r, "PrimaryFgBrush", "#10151D");
        SetBrush(r, "VeilBrush", "#B8060A10");
        SetBrush(r, "BannerBgBrush", "#1B3338");
        SetBrush(r, "BannerFgBrush", "#A9ECE3");
        SetBrush(r, "BannerEdgeBrush", "#3A6E72");
        SetBrush(r, "MenuHighlightBgBrush", "#2B3B4E");
        SetBrush(r, "MenuHighlightFgBrush", "#F2F6FC");
        SetBrush(r, "MenuHighlightBorderBrush", "#59D7C6");
    }

    private static void ApplyHighContrastColors(ResourceDictionary r, bool useOsHighContrastBrushes)
    {
        // When OS high contrast is active, respect system colors; otherwise use a deterministic WCAG AAA high-contrast theme.
        if (useOsHighContrastBrushes)
        {
            r["BgBrush"] = SystemColors.WindowBrush;
            r["PaperBrush"] = SystemColors.WindowBrush;
            r["HeadBrush"] = SystemColors.ControlBrush;
            r["InkBrush"] = SystemColors.WindowTextBrush;
            r["SubBrush"] = SystemColors.WindowTextBrush;
            r["EdgeBrush"] = SystemColors.WindowTextBrush;
            r["RailBrush"] = SystemColors.ControlDarkBrush;
            r["OnBrush"] = SystemColors.HighlightBrush;
            r["LevelBrush"] = SystemColors.HighlightBrush;
            r["QuietBrush"] = SystemColors.GrayTextBrush;
            r["MuteBrush"] = SystemColors.WindowTextBrush;
            r["PinkBrush"] = SystemColors.WindowBrush;
            r["EarBrush"] = SystemColors.HighlightBrush;
            r["PreviewBrush"] = SystemColors.WindowTextBrush;
            r["LavBrush"] = SystemColors.WindowBrush;
            r["ListenFocusInnerBrush"] = SystemColors.WindowTextBrush;
            r["ListenActiveBgBrush"] = SystemColors.HighlightBrush;
            r["ListenActiveFgBrush"] = SystemColors.HighlightTextBrush;
            r["WarnBrush"] = SystemColors.WindowTextBrush;
            r["GoldBrush"] = SystemColors.ControlBrush;
            r["OffBrush"] = SystemColors.WindowBrush;
            r["StopBgBrush"] = SystemColors.HighlightBrush;
            r["StopBorderBrush"] = SystemColors.WindowTextBrush;
            r["StopFgBrush"] = SystemColors.HighlightTextBrush;
            r["PrimaryBgBrush"] = SystemColors.HighlightBrush;
            r["PrimaryFgBrush"] = SystemColors.HighlightTextBrush;
            SetBrush(r, "VeilBrush", "#CC000000");
            r["BannerBgBrush"] = SystemColors.ControlBrush;
            r["BannerFgBrush"] = SystemColors.WindowTextBrush;
            r["BannerEdgeBrush"] = SystemColors.WindowTextBrush;
            r["MenuHighlightBgBrush"] = SystemColors.HighlightBrush;
            r["MenuHighlightFgBrush"] = SystemColors.HighlightTextBrush;
            r["MenuHighlightBorderBrush"] = SystemColors.WindowTextBrush;
            return;
        }

        SetBrush(r, "BgBrush", "#000000");
        SetBrush(r, "PaperBrush", "#000000");
        SetBrush(r, "HeadBrush", "#000000");
        SetBrush(r, "InkBrush", "#FFFFFF");
        SetBrush(r, "SubBrush", "#FFFFFF");
        SetBrush(r, "EdgeBrush", "#FFFFFF");
        SetBrush(r, "RailBrush", "#808080");
        SetBrush(r, "OnBrush", "#1AEBFF");
        SetBrush(r, "LevelBrush", "#3FF23F");
        SetBrush(r, "QuietBrush", "#B8B8B8");
        SetBrush(r, "MuteBrush", "#FFFF00");
        SetBrush(r, "PinkBrush", "#000000");
        SetBrush(r, "EarBrush", "#1AEBFF");
        SetBrush(r, "PreviewBrush", "#FFFFFF");
        SetBrush(r, "LavBrush", "#001C33");
        SetBrush(r, "ListenFocusInnerBrush", "#FFFFFF");
        SetBrush(r, "ListenActiveBgBrush", "#1AEBFF");
        SetBrush(r, "ListenActiveFgBrush", "#000000");
        SetBrush(r, "WarnBrush", "#FFFF00");
        SetBrush(r, "GoldBrush", "#1F1A00");
        SetBrush(r, "OffBrush", "#000000");
        SetBrush(r, "StopBgBrush", "#FFFF00");
        SetBrush(r, "StopBorderBrush", "#FFFFFF");
        SetBrush(r, "StopFgBrush", "#000000");
        SetBrush(r, "PrimaryBgBrush", "#1AEBFF");
        SetBrush(r, "PrimaryFgBrush", "#000000");
        SetBrush(r, "VeilBrush", "#D8000000");
        SetBrush(r, "BannerBgBrush", "#000000");
        SetBrush(r, "BannerFgBrush", "#FFFF00");
        SetBrush(r, "BannerEdgeBrush", "#FFFF00");
        SetBrush(r, "MenuHighlightBgBrush", "#1AEBFF");
        SetBrush(r, "MenuHighlightFgBrush", "#000000");
        SetBrush(r, "MenuHighlightBorderBrush", "#FFFFFF");
    }

    private static void SetBrush(ResourceDictionary r, string key, string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        r[key] = brush;
    }
}
