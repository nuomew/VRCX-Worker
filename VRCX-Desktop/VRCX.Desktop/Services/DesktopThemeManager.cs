using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

namespace VRCX.Desktop.Services;

public sealed record DesktopThemePalette(
    string Mode,
    bool IsDark,
    string AppBg,
    string TitleBarBg,
    string SidebarBg,
    string SurfaceBg,
    string CardBg,
    string ControlBg,
    string ControlHover,
    string Border,
    string Accent,
    string AccentFg,
    string SecondaryBg,
    string SecondaryFg,
    string TextPrimary,
    string TextMuted,
    string TableHeadBg,
    string TableRowHover,
    string StatusBarBg,
    string GoldAccent,
    string Danger,
    string SwitchTrackOff,
    string SwitchTrackOn,
    string SwitchThumb);

/// <summary>
/// Pixel-accurate 1:1 native Avalonia reproduction of all 5 VRCX-Worker Web themes
/// (Dark, Light, Midnight, Lookbook Editorial, Azure Archive) + 8 color palettes + 50-100% brightness.
/// Uses refined shadcn/Radix primary contrast (never garish neon-blue with black text).
/// </summary>
public static class DesktopThemeManager
{
    public static readonly string[] ThemeModes = { "system", "light", "dark", "midnight", "lookbook", "archive" };
    public static readonly string[] ThemeColors = { "default", "blue", "green", "orange", "red", "rose", "violet", "yellow" };

    public static event Action? ThemeApplied;

    private static readonly Dictionary<string, (string Accent, string Fg)> StandardAccentMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["blue"] = ("#3B82F6", "#FFFFFF"),
        ["green"] = ("#16A34A", "#FFFFFF"),
        ["orange"] = ("#EA580C", "#FFFFFF"),
        ["red"] = ("#DC2626", "#FFFFFF"),
        ["rose"] = ("#E11D48", "#FFFFFF"),
        ["violet"] = ("#7C3AED", "#FFFFFF"),
        ["yellow"] = ("#EAB308", "#18181B")
    };

    public static string ResolveEffectiveMode(string? mode)
    {
        string m = (mode ?? "dark").Trim().ToLowerInvariant();
        if (m == "system")
        {
            var sysTheme = Application.Current?.PlatformSettings?.GetColorValues()?.ThemeVariant;
            return sysTheme == PlatformThemeVariant.Light ? "light" : "dark";
        }
        return m;
    }

    public static DesktopThemePalette ResolvePalette(string? mode, string? color = "default", int brightness = 100)
    {
        string effectiveMode = ResolveEffectiveMode(mode);
        DesktopThemePalette raw = ResolveBasePalette(effectiveMode, color);
        // 1:1 Web useThemeBrightness.js: software brightness adjustment only applies to editorial themes (Lookbook & Archive);
        // switching back to System / Light / Dark / Midnight restores crisp 100% baseline palette immediately.
        bool supportsBrightness = effectiveMode == "lookbook" || effectiveMode == "archive";
        int clamped = supportsBrightness ? Math.Clamp(brightness <= 0 ? 100 : brightness, 50, 100) : 100;
        if (clamped >= 100)
        {
            return raw;
        }
        return ApplyBrightnessToPalette(raw, clamped);
    }

    private static DesktopThemePalette ResolveBasePalette(string? mode, string? color = "default")
    {
        string m = (mode ?? "dark").Trim().ToLowerInvariant();
        string c = (color ?? "default").Trim().ToLowerInvariant();

        if (m == "lookbook")
        {
            return c switch
            {
                "blue" => new("lookbook", false, "#C8E5FF", "#D5EBFF", "#E2F2FF", "#ECF7FF", "#F5FAFF", "#E6F4FF", "#D0E9FF", "#89BDE8", "#1D6CA6", "#FFFFFF", "#D7ECFE", "#143F61", "#1B2838", "#4B637A", "#D2EAFF", "#DFEEFF", "#D4ECFF", "#9A7434", "#BD2D4B", "#B3D4F0", "#1D6CA6", "#FFFFFF"),
                "green" => new("lookbook", false, "#C7EFD9", "#D4F4E3", "#E2F8EC", "#ECFAF2", "#F4FDF8", "#E5F9EE", "#CCEEDB", "#7EC9A2", "#19734C", "#FFFFFF", "#D5F3E2", "#11472F", "#1B2F25", "#436352", "#CEEEDC", "#DCF5E7", "#D4F4E3", "#9A7434", "#BD2D4B", "#A9DBBF", "#19734C", "#FFFFFF"),
                "orange" => new("lookbook", false, "#FDE2CC", "#FDE9D8", "#FEF2E8", "#FFF7F0", "#FFFAF5", "#FFF0E4", "#FAD9BE", "#DDA47A", "#B84B1C", "#FFFFFF", "#FDE6D4", "#6B2A0E", "#33221A", "#684B3D", "#FADCC4", "#FCE8D7", "#FDE9D8", "#A37B3D", "#BD2D4B", "#E8C3A7", "#B84B1C", "#FFFFFF"),
                "violet" => new("lookbook", false, "#E5DBFA", "#ECE4FC", "#F3EEFD", "#F8F5FE", "#FCFAFF", "#F1EBFE", "#DFD2F8", "#B39EDB", "#6D3FB8", "#FFFFFF", "#EBE2FC", "#3D1F6E", "#282038", "#5A4B70", "#E3D7FA", "#ECE3FC", "#ECE4FC", "#9A7434", "#BD2D4B", "#CBBCE8", "#6D3FB8", "#FFFFFF"),
                "rose" => new("lookbook", false, "#FADBE6", "#FCE4ED", "#FDF0F5", "#FFF6F9", "#FFFBFD", "#FFEBF2", "#F7CFE0", "#D992AD", "#AD325C", "#FFFFFF", "#FBE4EC", "#6B1B36", "#301E25", "#664754", "#F7D3E1", "#FCE5EE", "#FCE4ED", "#A37B3D", "#BD2D4B", "#E6B5C8", "#AD325C", "#FFFFFF"),
                "yellow" => new("lookbook", false, "#FAF0C8", "#FBF4D5", "#FDF9E6", "#FFFCEF", "#FFFEF7", "#FFF8DF", "#F5E7B2", "#D1BA70", "#9A6B10", "#FFFFFF", "#FAF0CC", "#5C3F07", "#302A18", "#665A38", "#F5E8B8", "#FAF2D2", "#FBF4D5", "#9A6B10", "#BD2D4B", "#E2D296", "#9A6B10", "#FFFFFF"),
                "red" => new("lookbook", false, "#FADAD8", "#FCE3E1", "#FDF0EF", "#FFF6F6", "#FFFAFA", "#FFEBE9", "#F6CBC8", "#D9928E", "#B83232", "#FFFFFF", "#FCE2E0", "#6B1A1A", "#331F1F", "#6B4A4A", "#F7D0CE", "#FCE3E1", "#FCE3E1", "#A37B3D", "#BD2D4B", "#E5B4B1", "#B83232", "#FFFFFF"),
                _ => new("lookbook", false, "#FBF7F2", "#F8F2EA", "#FFFDF9", "#FFFDF9", "#FFFFFF", "#FAF4EE", "#F3E6D8", "#DFC8A4", "#AD4468", "#FFFFFF", "#FAEBF0", "#6E223D", "#2D2228", "#6C5561", "#F7EEE7", "#F8E7EE", "#F6EDE5", "#C4A066", "#BD2D4B", "#E4D3BE", "#AD4468", "#FFFFFF")
            };
        }

        if (m == "archive")
        {
            return c switch
            {
                "blue" => new("archive", false, "#C5E4FF", "#D8EDFF", "#E4F3FF", "#EDF7FF", "#F4FAFF", "#DCEFFF", "#C7E5FF", "#96CCF8", "#006FB3", "#FFFFFF", "#D4ECFF", "#0B3C5D", "#142238", "#3C5470", "#CBE6FF", "#D8EEFF", "#D8EDFF", "#FFC42E", "#C42B45", "#A5D2F5", "#006FB3", "#FFFFFF"),
                "green" => new("archive", false, "#C6EFD9", "#D7F5E5", "#E4F9EE", "#EDFBF3", "#F4FDF8", "#DAF5E6", "#C3EBD6", "#96D6B6", "#167A50", "#FFFFFF", "#D5F4E4", "#0F452E", "#142820", "#3B5E4E", "#C9EEDB", "#D6F3E3", "#D7F5E5", "#FFC42E", "#C42B45", "#A6DBC0", "#167A50", "#FFFFFF"),
                "orange" => new("archive", false, "#FDD8BC", "#FEE5D2", "#FEF0E4", "#FFF6EE", "#FFFAF5", "#FCE4D1", "#F8D1B4", "#E6B08A", "#B84B1C", "#FFFFFF", "#FDE5D2", "#69280C", "#2E1E14", "#6B4D3A", "#FAD8BE", "#FCE5D2", "#FEE5D2", "#FFC42E", "#C42B45", "#E8C0A2", "#B84B1C", "#FFFFFF"),
                "violet" => new("archive", false, "#DFD6FA", "#EAE3FC", "#F2EEFD", "#F7F4FE", "#FCFAFF", "#E8E0FC", "#D8CCFA", "#B6A4E6", "#6438B8", "#FFFFFF", "#EAE3FC", "#371D6B", "#1E1933", "#4F466E", "#E0D6FA", "#EAE3FC", "#EAE3FC", "#FFC42E", "#C42B45", "#C7B9EC", "#6438B8", "#FFFFFF"),
                "rose" => new("archive", false, "#FBCCE4", "#FDE0EF", "#FEF0F7", "#FFF6FA", "#FFFFFF", "#FDE3F1", "#F8C2DD", "#E295BA", "#B83364", "#FFFFFF", "#FCE2EE", "#5E1833", "#2D1824", "#6B4558", "#F9CEE3", "#FDE7F2", "#FDE0EF", "#FFC42E", "#C42B45", "#E8B0CB", "#B83364", "#FFFFFF"),
                "yellow" => new("archive", false, "#FAF0C5", "#FCF5D6", "#FDF9E4", "#FFFCEF", "#FFFEF7", "#FAF0C8", "#F4E4A8", "#DBC676", "#96650A", "#FFFFFF", "#FAF0C8", "#573A05", "#292312", "#615432", "#F5E7B2", "#FAF1CE", "#FCF5D6", "#FFC42E", "#C42B45", "#E4D498", "#96650A", "#FFFFFF"),
                "red" => new("archive", false, "#FAD6D6", "#FCE3E3", "#FDF0F0", "#FFF6F6", "#FFFAFA", "#FCE2E2", "#F7C8C8", "#E3A0A0", "#B82B2B", "#FFFFFF", "#FCE2E2", "#661515", "#2E1818", "#694242", "#F8CECE", "#FCE3E3", "#FCE3E3", "#FFC42E", "#C42B45", "#E6B0B0", "#B82B2B", "#FFFFFF"),
                _ => new("archive", false, "#EEF7FD", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#F4FAFF", "#E1F4FF", "#C6E3F8", "#0077B6", "#FFFFFF", "#E1F4FF", "#0C4A6E", "#142238", "#3C5470", "#E3F4FF", "#F0F9FF", "#FFFFFF", "#FFC42E", "#C42B45", "#BFE0F7", "#0088CC", "#FFFFFF")
            };
        }

        bool hasCustom = StandardAccentMap.TryGetValue(c, out var customAcc);

        if (m == "light")
        {
            string pri = hasCustom ? customAcc.Accent : "#18181B";
            string priFg = hasCustom ? customAcc.Fg : "#FAFAFA";
            return new("light", false, "#FFFFFF", "#F8FAFC", "#FAFAFA", "#FFFFFF", "#FFFFFF", "#F4F4F5", "#E4E4E7", "#E4E4E7", pri, priFg, "#F4F4F5", "#18181B", "#09090B", "#71717A", "#F4F4F5", "#F8FAFC", "#FAFAFA", "#D97706", "#DC2626", "#D4D4D8", pri, "#FFFFFF");
        }

        if (m == "midnight")
        {
            string pri = hasCustom ? customAcc.Accent : "#FAFAFA";
            string priFg = hasCustom ? customAcc.Fg : "#09090B";
            return new("midnight", true, "#09090B", "#09090B", "#0B0C10", "#0E1015", "#12141B", "#181B24", "#222633", "#232734", pri, priFg, "#1A1E29", "#FAFAFA", "#FAFAFA", "#A1A1AA", "#12151E", "#1A1E2A", "#09090B", "#F59E0B", "#EF4444", "#27272A", pri, priFg);
        }

        // Default Dark: 1:1 shadcn/ui VRCX Web `.dark` (unified crisp #FAFAFA primary across buttons/switches/sliders/radios)
        string darkPri = hasCustom ? customAcc.Accent : "#FAFAFA";
        string darkPriFg = hasCustom ? customAcc.Fg : "#18181B";
        return new("dark", true, "#141416", "#141416", "#17171A", "#1B1B1F", "#202025", "#27272D", "#32323A", "#2E2E36", darkPri, darkPriFg, "#27272D", "#FAFAFA", "#FAFAFA", "#A1A1AA", "#1E1E23", "#27272E", "#141416", "#F59E0B", "#EF4444", "#3F3F46", darkPri, darkPriFg);
    }

    public static DesktopThemePalette ApplyToApplication(Application? app, string? mode, string? color = "default", int brightness = 100)
    {
        DesktopThemePalette p = ResolvePalette(mode, color, brightness);
        if (app == null) return p;

        // Avoid redundant ThemeVariant reassignment (which forces FluentTheme to re-evaluate the entire tree and flicker).
        ThemeVariant targetVariant = p.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        if (app.RequestedThemeVariant != targetVariant)
        {
            app.RequestedThemeVariant = targetVariant;
        }

        var res = app.Resources;
        SetOrUpdateBrush(res, "AppBgBrush", p.AppBg);
        SetOrUpdateBrush(res, "TitleBarBgBrush", p.TitleBarBg);
        SetOrUpdateBrush(res, "SidebarBgBrush", p.SidebarBg);
        SetOrUpdateBrush(res, "SurfaceBgBrush", p.SurfaceBg);
        SetOrUpdateBrush(res, "CardBgBrush", p.CardBg);
        SetOrUpdateBrush(res, "ControlBgBrush", p.ControlBg);
        SetOrUpdateBrush(res, "ControlHoverBrush", p.ControlHover);
        SetOrUpdateBrush(res, "AppBorderBrush", p.Border);
        SetOrUpdateBrush(res, "AccentBrush", p.Accent);
        SetOrUpdateBrush(res, "AccentFgBrush", p.AccentFg);
        SetOrUpdateBrush(res, "SecondaryBgBrush", p.SecondaryBg);
        SetOrUpdateBrush(res, "SecondaryFgBrush", p.SecondaryFg);
        SetOrUpdateBrush(res, "TextPrimaryBrush", p.TextPrimary);
        SetOrUpdateBrush(res, "TextMutedBrush", p.TextMuted);
        SetOrUpdateBrush(res, "TableHeadBgBrush", p.TableHeadBg);
        SetOrUpdateBrush(res, "TableRowHoverBrush", p.TableRowHover);
        SetOrUpdateBrush(res, "StatusBarBgBrush", p.StatusBarBg);
        SetOrUpdateBrush(res, "GoldAccentBrush", p.GoldAccent);
        SetOrUpdateBrush(res, "DangerBrush", p.Danger);
        SetOrUpdateBrush(res, "SwitchTrackOffBrush", p.SwitchTrackOff);
        SetOrUpdateBrush(res, "SwitchTrackOnBrush", p.SwitchTrackOn);
        SetOrUpdateBrush(res, "SwitchThumbBrush", p.SwitchThumb);

        // Adaptive WCAG AA Danger Banner & Badge tokens (never wash out on light/lookbook/archive cards)
        SetOrUpdateBrush(res, "DangerBannerBgBrush", p.IsDark ? "#2CEF4444" : "#18DC2626");
        SetOrUpdateBrush(res, "DangerBannerBorderBrush", p.Danger);
        SetOrUpdateBrush(res, "DangerBannerFgBrush", p.IsDark ? "#FCA5A5" : "#991B1B");
        SetOrUpdateBrush(res, "BadgeSuccessBrush", p.IsDark ? "#4ADE80" : "#15803D");
        SetOrUpdateBrush(res, "BadgeDiscordBrush", p.IsDark ? "#93C5FD" : "#4338CA");
        SetOrUpdateBrush(res, "BadgeVrcPlusBrush", p.IsDark ? "#FBBF24" : "#B45309");
        SetOrUpdateBrush(res, "BadgePlatformPcBrush", p.IsDark ? "#38BDF8" : "#0369A1");
        SetOrUpdateBrush(res, "BadgePlatformAndroidBrush", p.IsDark ? "#4ADE80" : "#15803D");
        SetOrUpdateBrush(res, "BadgePlatformIosBrush", p.IsDark ? "#F472B6" : "#BE185D");
        SetOrUpdateBrush(res, "BadgePlatformWebBrush", p.IsDark ? "#C084FC" : "#7E22CE");

        // Adaptive world-thumbnail scrim for FriendsLocationsCard (keeps text >= 4.5:1 across dark AND light/lookbook/archive)
        string scrimTopHex = p.IsDark ? "#38000000" : "#74FFFFFF";
        string scrimBotHex = p.IsDark ? "#68000000" : "#C4FFFFFF";
        SetOrUpdateBrush(res, "FriendCardBgScrimTopBrush", scrimTopHex);
        SetOrUpdateBrush(res, "FriendCardBgScrimBottomBrush", scrimBotHex);
        res["FriendCardBgScrimBrush"] = new LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
            EndPoint = new Avalonia.RelativePoint(0, 1, Avalonia.RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.Parse(scrimTopHex), 0),
                new GradientStop(Color.Parse(scrimBotHex), 1)
            }
        };

        // Align Fluent CheckBox / RadioButton / Slider / FlyoutPresenter resources across all 6 themes & brightness levels
        SetOrUpdateBrush(res, "FlyoutPresenterBackground", p.CardBg);
        SetOrUpdateBrush(res, "FlyoutBorderThemeBrush", p.Border);
        SetOrUpdateBrush(res, "CheckBoxCheckBackgroundFillChecked", p.Accent);
        SetOrUpdateBrush(res, "CheckBoxCheckBackgroundFillCheckedPointerOver", p.Accent);
        SetOrUpdateBrush(res, "CheckBoxCheckBackgroundFillCheckedPressed", p.Accent);
        SetOrUpdateBrush(res, "CheckBoxCheckBackgroundStrokeChecked", p.Accent);
        SetOrUpdateBrush(res, "CheckBoxCheckBackgroundStrokeCheckedPointerOver", p.Accent);
        SetOrUpdateBrush(res, "CheckBoxCheckBackgroundStrokeCheckedPressed", p.Accent);
        SetOrUpdateBrush(res, "CheckBoxCheckGlyphForegroundChecked", p.AccentFg);
        SetOrUpdateBrush(res, "CheckBoxCheckGlyphForegroundCheckedPointerOver", p.AccentFg);
        SetOrUpdateBrush(res, "CheckBoxCheckGlyphForegroundCheckedPressed", p.AccentFg);
        SetOrUpdateBrush(res, "CheckBoxCheckBackgroundFillIndeterminate", p.Accent);
        SetOrUpdateBrush(res, "CheckBoxCheckBackgroundStrokeIndeterminate", p.Accent);
        SetOrUpdateBrush(res, "CheckBoxCheckGlyphForegroundIndeterminate", p.AccentFg);
        SetOrUpdateBrush(res, "CheckBoxCheckBackgroundStrokeUnchecked", p.Border);
        SetOrUpdateBrush(res, "CheckBoxCheckBackgroundStrokeUncheckedPointerOver", p.Accent);

        SetOrUpdateBrush(res, "SliderTrackValueFill", p.Accent);
        SetOrUpdateBrush(res, "SliderTrackValueFillPointerOver", p.Accent);
        SetOrUpdateBrush(res, "SliderTrackValueFillPressed", p.Accent);
        SetOrUpdateBrush(res, "SliderThumbBackground", p.Accent);
        SetOrUpdateBrush(res, "SliderThumbBackgroundPointerOver", p.Accent);
        SetOrUpdateBrush(res, "SliderThumbBackgroundPressed", p.Accent);
        SetOrUpdateBrush(res, "RadioButtonOuterEllipseCheckedFill", p.Accent);
        SetOrUpdateBrush(res, "RadioButtonOuterEllipseCheckedStroke", p.Accent);
        SetOrUpdateBrush(res, "RadioButtonOuterEllipseCheckedFillPointerOver", p.Accent);
        SetOrUpdateBrush(res, "RadioButtonOuterEllipseCheckedStrokePointerOver", p.Accent);
        SetOrUpdateBrush(res, "RadioButtonCheckGlyphFill", p.AccentFg);
        SetOrUpdateBrush(res, "RadioButtonCheckGlyphFillPointerOver", p.AccentFg);
        ThemeApplied?.Invoke();
        return p;
    }

    private static void SetOrUpdateBrush(Avalonia.Controls.IResourceDictionary res, string key, string hex)
    {
        Color color = Color.Parse(hex);
        if (res.TryGetValue(key, out object? existing) && existing is SolidColorBrush brush)
        {
            if (brush.Color != color)
            {
                brush.Color = color;
            }
            return;
        }
        res[key] = new SolidColorBrush(color);
    }

    private static DesktopThemePalette ApplyBrightnessToPalette(DesktopThemePalette p, int brightness)
    {
        // Software-level global brightness scaling across every surface, dialog, and flyout (zero flickering black overlay).
        double surfaceFactor = Math.Clamp(brightness / 100.0, 0.50, 1.0);
        // Slightly gentler dimming on foreground text/accents so readability stays crisp even at 50%.
        double textFactor = Math.Clamp(0.65 + (brightness - 50) * 0.007, 0.65, 1.0);
        return new DesktopThemePalette(
            p.Mode,
            p.IsDark,
            ScaleHex(p.AppBg, surfaceFactor),
            ScaleHex(p.TitleBarBg, surfaceFactor),
            ScaleHex(p.SidebarBg, surfaceFactor),
            ScaleHex(p.SurfaceBg, surfaceFactor),
            ScaleHex(p.CardBg, surfaceFactor),
            ScaleHex(p.ControlBg, surfaceFactor),
            ScaleHex(p.ControlHover, surfaceFactor),
            ScaleHex(p.Border, surfaceFactor),
            ScaleHex(p.Accent, textFactor),
            ScaleHex(p.AccentFg, textFactor),
            ScaleHex(p.SecondaryBg, surfaceFactor),
            ScaleHex(p.SecondaryFg, textFactor),
            ScaleHex(p.TextPrimary, textFactor),
            ScaleHex(p.TextMuted, textFactor),
            ScaleHex(p.TableHeadBg, surfaceFactor),
            ScaleHex(p.TableRowHover, surfaceFactor),
            ScaleHex(p.StatusBarBg, surfaceFactor),
            ScaleHex(p.GoldAccent, textFactor),
            ScaleHex(p.Danger, textFactor),
            ScaleHex(p.SwitchTrackOff, surfaceFactor),
            ScaleHex(p.SwitchTrackOn, textFactor),
            ScaleHex(p.SwitchThumb, textFactor));
    }

    public static string ScaleHex(string hex, double factor)
    {
        Color c = Color.Parse(hex);
        byte r = (byte)Math.Clamp((int)Math.Round(c.R * factor), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(c.G * factor), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round(c.B * factor), 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    public static SolidColorBrush SolidBrush(string hex) => new(Color.Parse(hex));

    public static void ApplyTableDensity(Application? app, string? density)
    {
        if (app == null) return;
        string d = (density ?? "comfortable").Trim().ToLowerInvariant();
        double rowHeight = d switch
        {
            "standard" => 44.0, // Web 'standard' (舒适)
            "compact" => 28.0,  // Web 'compact' (紧凑)
            _ => 36.0           // Web 'comfortable' (标准)
        };
        double headerHeight = d switch
        {
            "standard" => 38.0,
            "compact" => 30.0,
            _ => 34.0
        };
        app.Resources["DataGridRowHeight"] = rowHeight;
        app.Resources["DataGridHeaderHeight"] = headerHeight;
    }
}
