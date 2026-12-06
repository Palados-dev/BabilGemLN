namespace BabilDoc.App.Themes;

using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

public sealed record StudioThemePreset(
    string Key,
    string DisplayName,
    string BgCanvas,
    string BgSidebar,
    string BgCard,
    string BgElevated,
    string BgInput,
    string BorderSubtle,
    string BorderGlow,
    string TextPrimary,
    string TextSecondary,
    string TextMuted,
    string AccentPrimary,
    string AccentSecondary,
    string AccentHover,
    string DeskBackdrop,
    string BgFloatingDock,
    string BorderFloatingDock);

/// <summary>
/// Dynamic live theme engine supporting instant palette switching across all studio surfaces without restart.
/// </summary>
public static class BabilThemeManager
{
    public static readonly IReadOnlyList<StudioThemePreset> Presets =
    [
        new("babil_aurora", "Aurora Obsidian (Modern)",
            "#0B0E15", "#07090F", "#121722", "#1A2130", "#0D111A",
            "#1E2738", "#3B4A68", "#F1F5F9", "#94A3B8", "#64748B",
            "#6366F1", "#38BDF8", "#818CF8", "#080A10",
            "#F0121722", "#3B4A68"),

        new("midnight_oled", "Midnight OLED",
            "#030406", "#000000", "#0D1016", "#161B24", "#080A0E",
            "#1D222D", "#303B4E", "#F8FAFC", "#94A3B8", "#5A6577",
            "#38BDF8", "#818CF8", "#7DD3FC", "#020203",
            "#F20A0D14", "#303B4E"),

        new("emerald_slate", "Emerald Studio",
            "#08100E", "#050A09", "#0E1A17", "#152622", "#091311",
            "#1B312B", "#2E544A", "#ECFDF5", "#86B8A8", "#568074",
            "#10B981", "#2DD4BF", "#34D399", "#050A08",
            "#F00E1A17", "#2E544A"),

        new("nordic_light", "Nordic Studio (Light)",
            "#F3F5FA", "#E8ECF5", "#FFFFFF", "#EEF2FA", "#F8FAFD",
            "#D8E0EE", "#94A3B8", "#0F172A", "#475569", "#64748B",
            "#4F46E5", "#0284C7", "#6366F1", "#E2E8F0",
            "#F5FFFFFF", "#CBD5E1")
    ];

    public static string CurrentPresetKey { get; private set; } = "babil_aurora";

    public static void ApplyPreset(string? key)
    {
        var preset = Presets[0];
        foreach (var p in Presets)
        {
            if (string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                preset = p;
                break;
            }
        }

        CurrentPresetKey = preset.Key;
        var res = Application.Current?.Resources;
        if (res == null) return;

        SetBrush(res, "BgPrimary", preset.BgCanvas);
        SetBrush(res, "BgSidebar", preset.BgSidebar);
        SetBrush(res, "BgCard", preset.BgCard);
        SetBrush(res, "BgElevated", preset.BgElevated);
        SetBrush(res, "BgInput", preset.BgInput);
        SetBrush(res, "BorderSubtle", preset.BorderSubtle);
        SetBrush(res, "BorderGlow", preset.BorderGlow);
        SetBrush(res, "TextPrimary", preset.TextPrimary);
        SetBrush(res, "TextSecondary", preset.TextSecondary);
        SetBrush(res, "TextMuted", preset.TextMuted);
        SetBrush(res, "AccentPrimary", preset.AccentPrimary);
        SetBrush(res, "AccentSecondary", preset.AccentSecondary);
        SetBrush(res, "AccentHover", preset.AccentHover);
        SetBrush(res, "DeskBackdrop", preset.DeskBackdrop);
        SetBrush(res, "BgFloatingDock", preset.BgFloatingDock);
        SetBrush(res, "BorderFloatingDock", preset.BorderFloatingDock);

        var grad = new LinearGradientBrush(
            (Color)ColorConverter.ConvertFromString(preset.AccentPrimary),
            (Color)ColorConverter.ConvertFromString(preset.AccentSecondary),
            new Point(0, 0),
            new Point(1, 0));
        grad.Freeze();
        res["AccentGradient"] = grad;
    }

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        res[key] = brush;
    }
}
