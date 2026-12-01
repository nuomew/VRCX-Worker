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

    // Cache keys prevent recreating unchanged gradient brushes on every 1% brightness slider drag
    private static bool? _lastScrimIsDark;
    private static string? _lastLookbookGradientColor;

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
        // 1:1 Web useThemeBrightness.js: keep base theme colors 100% vivid across all brightness levels;
        // editorial dimming is rendered via top-level `ThemeDimOverlayBrush` (`#161014` Lookbook / `#0E1826` Archive)
        // so pastel pink/cream/sky surfaces never turn muddy grey.
        return ResolveBasePalette(effectiveMode, color);
    }

    /// <summary>
    /// 1:1 Web `src/views/Layout/composables/useThemeBrightness.js` top-level soft dimmer calculation:
    /// only active on Lookbook (`#161014`) and Archive (`#0E1826`) when brightness is in [50, 99].
    /// </summary>
    public static (bool Active, string HexColor, double Opacity) ComputeThemeDimOverlay(string? mode, int brightness)
    {
        string effectiveMode = ResolveEffectiveMode(mode);
        bool supportsBrightness = effectiveMode == "lookbook" || effectiveMode == "archive";
        if (!supportsBrightness)
        {
            return (false, "#000000", 0.0);
        }
        int clamped = Math.Clamp(brightness <= 0 ? 100 : brightness, 50, 100);
        string tintHex = effectiveMode == "lookbook" ? "#161014" : "#0E1826";
        if (clamped >= 100)
        {
            return (false, tintHex, 0.0);
        }
        double opacity = Math.Round((100 - clamped) / 100.0 * 0.85, 4);
        return (true, tintHex, opacity);
    }

    /// <summary>
    /// 1:1 Web `src/styles/themes/lookbook.css` 135-degree cover-art gradient stops for all 8 accent palettes.
    /// </summary>
    public static (string Stop0, string Stop52, string Stop100) ResolveLookbookCoverStops(string? color)
    {
        string c = (color ?? "default").Trim().ToLowerInvariant();
        return c switch
        {
            "blue" => ("#C2E2FF", "#DFEFFE", "#D2E4FF"),
            "green" => ("#C0ECD4", "#DEF7E9", "#CEF1E5"),
            "orange" => ("#FCCFAE", "#FEEAD8", "#FBD9CC"),
            "red" => ("#FABEC9", "#FEE5EA", "#F9CEDC"),
            "rose" => ("#F9BEDD", "#FEE4F2", "#F2CEF9"),
            "violet" => ("#D3C4FA", "#EEE7FE", "#E2D4FB"),
            "yellow" => ("#F9DF92", "#FEF4D2", "#F9E8B8"),
            _ => ("#FCE4EC", "#F7EAE0", "#E8EEF9")
        };
    }

    /// <summary>
    /// 1:1 Web `src/styles/themes/lookbook.css` 3-point radial stage glow colors for all 8 accent palettes.
    /// </summary>
    public static (string Glow1, string Glow2, string Glow3) ResolveLookbookGlowColors(string? color)
    {
        string c = (color ?? "default").Trim().ToLowerInvariant();
        return c switch
        {
            "blue" => ("#7A5CAEF8", "#7092CCFF", "#61AEC0FA"),
            "green" => ("#7562CA98", "#709CE2BC", "#61B0E2D6"),
            "orange" => ("#75F89E62", "#70FEC48E", "#61F6B4A6"),
            "red" => ("#75F47E92", "#6BFAACB6", "#61F2A2C0"),
            "rose" => ("#7AF284BA", "#70F8AED2", "#61E4ACF0"),
            "violet" => ("#759C7EF4", "#70BCA8FA", "#61D4ACF6"),
            "yellow" => ("#75F4C64E", "#70FADC7C", "#61F6CC92"),
            _ => ("#6BF4C6D6", "#66EBD3A8", "#52E2D2F2")
        };
    }

    private static DesktopThemePalette ResolveBasePalette(string? mode, string? color = "default")
    {
        string m = (mode ?? "dark").Trim().ToLowerInvariant();
        string c = (color ?? "default").Trim().ToLowerInvariant();

        if (m == "lookbook")
        {
            // Exact 1:1 surface/card/control values from `src/styles/themes/lookbook.css` (zero washed-out near-white bleaching under 70% dim overlay)
            return c switch
            {
                "blue" => new("lookbook", false, "#C8E5FF", "#CEE8FF", "#CEE8FF", "#DEF0FF", "#EBF6FF", "#ECF7FF", "#CDE7FF", "#89BDE8", "#1D6CA6", "#FFFFFF", "#D7ECFE", "#143F61", "#1B2838", "#4B637A", "#CDE6FF", "#C6E4FF", "#CEE8FF", "#9A7434", "#BD2D4B", "#B3D4F0", "#1D6CA6", "#FFFFFF"),
                "green" => new("lookbook", false, "#C7EFD9", "#CCF0DC", "#CCF0DC", "#DCF6E8", "#EAFBF1", "#EBFBF2", "#CAEEDB", "#7EC9A2", "#19734C", "#FFFFFF", "#D5F3E2", "#11472F", "#1B2F25", "#436352", "#CBEED9", "#C4EED6", "#CCF0DC", "#9A7434", "#BD2D4B", "#A9DBBF", "#19734C", "#FFFFFF"),
                "orange" => new("lookbook", false, "#FDD8BC", "#FDDDCA", "#FDDDCA", "#FEE8D6", "#FFF2E6", "#FFF3E8", "#FCDBC0", "#DDA47A", "#B0461A", "#FFFFFF", "#FCE2CE", "#66260D", "#33221A", "#684B3D", "#FCDBC2", "#FCD8BC", "#FDDDCA", "#A37B3D", "#BD2D4B", "#E8C3A7", "#B0461A", "#FFFFFF"),
                "violet" => new("lookbook", false, "#DCD0FB", "#DED3FB", "#DED3FB", "#E9E1FD", "#F3EEFF", "#F4EFFF", "#DED3FC", "#B39EDB", "#5F40B0", "#FFFFFF", "#E6DDFC", "#36206B", "#282038", "#5A4B70", "#DFD5FC", "#D8CCFA", "#DED3FB", "#9A7434", "#BD2D4B", "#CBBCE8", "#5F40B0", "#FFFFFF"),
                "rose" => new("lookbook", false, "#FBCCE4", "#FBD2E8", "#FBD2E8", "#FDDFEF", "#FFEDF7", "#FFEEF7", "#FACFE6", "#D992AD", "#A83562", "#FFFFFF", "#FAD8EA", "#631B38", "#2D2228", "#5B4651", "#FAD0E6", "#FACCE5", "#FBD2E8", "#C4A066", "#BD2D4B", "#E6B5C8", "#A83562", "#FFFFFF"),
                "yellow" => new("lookbook", false, "#FAE7AE", "#FAEAB6", "#FAEAB6", "#FDF2CC", "#FFF9E0", "#FFF9E2", "#FAE8B2", "#D1BA70", "#855605", "#FFFFFF", "#FAEAC0", "#4F3303", "#302A18", "#665A38", "#F9E8B4", "#F8E4A6", "#FAEAB6", "#9A6B10", "#BD2D4B", "#E2D296", "#855605", "#FFFFFF"),
                "red" => new("lookbook", false, "#FCCDD6", "#FCD2DA", "#FCD2DA", "#FDE0E6", "#FFEDF1", "#FFEEF2", "#FBD0D9", "#D9928E", "#B82944", "#FFFFFF", "#FBD9E0", "#681626", "#331F1F", "#6B4A4A", "#FBD0D9", "#FACDD7", "#FCD2DA", "#A37B3D", "#BD2D4B", "#E5B4B1", "#B82944", "#FFFFFF"),
                _ => new("lookbook", false, "#FBF7F2", "#F8F2EA", "#FBF7F2", "#FFFDF9", "#FFFDF9", "#FAF4EE", "#FAF0E4", "#DFC8A4", "#AD4468", "#FFFFFF", "#FAEBF0", "#6E223D", "#2D2228", "#5B4651", "#F8EFE8", "#FAE8EF", "#F6EDE5", "#C4A066", "#BD2D4B", "#E4D3BE", "#AD4468", "#FFFFFF")
            };
        }

        if (m == "archive")
        {
            // Exact 1:1 surface/card/control values from `src/styles/themes/archive.css`
            return c switch
            {
                "blue" => new("archive", false, "#C5E4FF", "#CEE8FF", "#E6F3FF", "#DAEEFF", "#E6F3FF", "#D8EDFF", "#C5E3FF", "#96CCF8", "#006FB3", "#FFFFFF", "#D4ECFF", "#0B3C5D", "#142238", "#3C5470", "#CBE6FF", "#D4EBFF", "#CEE8FF", "#FFC42E", "#C42B45", "#A5D2F5", "#006FB3", "#FFFFFF"),
                "green" => new("archive", false, "#C6EFD9", "#CCF0DC", "#E5F8EE", "#DAF5E6", "#E5F8EE", "#D6F2E3", "#C3EBD6", "#96D6B6", "#167A50", "#FFFFFF", "#D5F4E4", "#0F452E", "#142820", "#3B5E4E", "#C9EEDB", "#D1F1E0", "#CCF0DC", "#FFC42E", "#C42B45", "#A6DBC0", "#167A50", "#FFFFFF"),
                "orange" => new("archive", false, "#FDD8BC", "#FDDDCA", "#FEF0E4", "#FEE7D4", "#FEF0E4", "#FCE4D0", "#FBD5B6", "#EFB68D", "#B84B1C", "#FFFFFF", "#FCE2CF", "#66260D", "#2E1E14", "#6B4D3A", "#FCD9BC", "#FCE0C8", "#FDDDCA", "#FFC42E", "#C42B45", "#E8C0A2", "#B84B1C", "#FFFFFF"),
                "violet" => new("archive", false, "#DCD0FB", "#DED3FB", "#F0EBFE", "#E8E0FD", "#F0EBFE", "#E4DCFA", "#D5C8F8", "#BAA9F2", "#5B43BF", "#FFFFFF", "#E5DDFC", "#32216E", "#1E1933", "#4F466E", "#DDD3FC", "#E1D7FB", "#DED3FB", "#FFC42E", "#C42B45", "#C7B9EC", "#5B43BF", "#FFFFFF"),
                "rose" => new("archive", false, "#FBCCE4", "#FBD2E8", "#FEEAF4", "#FDDEEE", "#FEEAF4", "#FCDCEB", "#FAC9E2", "#EBA6CB", "#B62E66", "#FFFFFF", "#FAD8EA", "#661838", "#2D1824", "#6B4558", "#FAD0E6", "#FCD6EA", "#FBD2E8", "#FFC42E", "#C42B45", "#E8B0CB", "#B62E66", "#FFFFFF"),
                "yellow" => new("archive", false, "#FAE7AE", "#FAEAB6", "#FEF6DA", "#FDF1C8", "#FEF6DA", "#FBEDC0", "#F8E29E", "#E4C36D", "#8C5E05", "#FFFFFF", "#FAEAC0", "#4F3403", "#292312", "#615432", "#F9E7B0", "#FAEAB6", "#FAEAB6", "#FFC42E", "#C42B45", "#E4D498", "#8C5E05", "#FFFFFF"),
                "red" => new("archive", false, "#FCCDD6", "#FCD2DA", "#FEEBEF", "#FDDFE5", "#FEEBEF", "#FCDCE2", "#FACAD3", "#EEA7B5", "#C22B45", "#FFFFFF", "#FBD9E0", "#6B1526", "#2E1818", "#694242", "#FBD0D9", "#FCD7DF", "#FCD2DA", "#FFC42E", "#C42B45", "#E6B0B0", "#C22B45", "#FFFFFF"),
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
        // 1:1 Web `--profile-card` soft borderless card surface inside UserDialog / WorldDialog / GroupDialog
        string profileCardHex = p.Mode switch
        {
            "dark" => "#1D1D22",
            "midnight" => "#13161F",
            "light" => "#F4F4F5",
            "lookbook" => p.SurfaceBg,
            "archive" => p.ControlBg,
            _ => p.SurfaceBg
        };
        SetOrUpdateBrush(res, "ProfileCardBgBrush", profileCardHex);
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

        // Adaptive world-thumbnail scrim for FriendsLocationsCard (cached by IsDark so brightness drag triggers zero brush realloc)
        string scrimTopHex = p.IsDark ? "#38000000" : "#74FFFFFF";
        string scrimBotHex = p.IsDark ? "#68000000" : "#C4FFFFFF";
        SetOrUpdateBrush(res, "FriendCardBgScrimTopBrush", scrimTopHex);
        SetOrUpdateBrush(res, "FriendCardBgScrimBottomBrush", scrimBotHex);
        if (_lastScrimIsDark != p.IsDark || !res.ContainsKey("FriendCardBgScrimBrush"))
        {
            _lastScrimIsDark = p.IsDark;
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
        }

        // 1:1 Web Lookbook editorial cover gradient, double-frame white inset, gold ink & 3-point radial pastel glows
        // Cached by normalized accent color so dragging brightness slider updates ONLY ThemeDimOverlayBrush in-place.
        SetOrUpdateBrush(res, "LookbookGoldInkBrush", "#82622B");
        SetOrUpdateBrush(res, "LookbookGoldHairlineBrush", "#70C4A066");
        SetOrUpdateBrush(res, "LookbookGoldInnerHairlineBrush", "#45C4A066");
        SetOrUpdateBrush(res, "LookbookInnerFrameWhiteBrush", "#E0FFFFFF");
        string normColor = (color ?? "default").Trim().ToLowerInvariant();
        if (!string.Equals(_lastLookbookGradientColor, normColor, StringComparison.Ordinal) ||
            !res.ContainsKey("LookbookCoverBgBrush"))
        {
            _lastLookbookGradientColor = normColor;
            var (stop0, stop52, stop100) = ResolveLookbookCoverStops(normColor);
            res["LookbookCoverBgBrush"] = new LinearGradientBrush
            {
                StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
                EndPoint = new Avalonia.RelativePoint(1, 1, Avalonia.RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.Parse(stop0), 0.0),
                    new GradientStop(Color.Parse(stop52), 0.52),
                    new GradientStop(Color.Parse(stop100), 1.0)
                }
            };
            var (glow1, glow2, glow3) = ResolveLookbookGlowColors(normColor);
            res["LookbookGlow1Brush"] = BuildRadialGlowBrush(glow1);
            res["LookbookGlow2Brush"] = BuildRadialGlowBrush(glow2);
            res["LookbookGlow3Brush"] = BuildRadialGlowBrush(glow3);
        }

        // 1:1 Web useThemeBrightness.js top-level soft dimmer brush (transparent at 100% or Classic themes)
        var (dimActive, dimHex, dimOpacity) = ComputeThemeDimOverlay(mode, brightness);
        Color dimBase = Color.Parse(dimHex);
        byte dimAlpha = dimActive ? (byte)Math.Clamp((int)Math.Round(dimOpacity * 255.0), 0, 230) : (byte)0;
        Color dimFinal = Color.FromArgb(dimAlpha, dimBase.R, dimBase.G, dimBase.B);
        if (res.TryGetValue("ThemeDimOverlayBrush", out object? existingDim) && existingDim is SolidColorBrush dimBrush)
        {
            if (dimBrush.Color != dimFinal) dimBrush.Color = dimFinal;
        }
        else
        {
            res["ThemeDimOverlayBrush"] = new SolidColorBrush(dimFinal);
        }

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

    private static RadialGradientBrush BuildRadialGlowBrush(string hexWithAlpha)
    {
        Color c = Color.Parse(hexWithAlpha);
        Color edge = Color.FromArgb(0, c.R, c.G, c.B);
        return new RadialGradientBrush
        {
            Center = new Avalonia.RelativePoint(0.5, 0.5, Avalonia.RelativeUnit.Relative),
            GradientOrigin = new Avalonia.RelativePoint(0.5, 0.5, Avalonia.RelativeUnit.Relative),
            RadiusX = new Avalonia.RelativeScalar(0.5, Avalonia.RelativeUnit.Relative),
            RadiusY = new Avalonia.RelativeScalar(0.5, Avalonia.RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(c, 0.0),
                new GradientStop(edge, 1.0)
            }
        };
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
