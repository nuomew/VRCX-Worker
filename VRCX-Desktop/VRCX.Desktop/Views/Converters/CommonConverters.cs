using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;

namespace VRCX.Desktop.Views.Converters;

public sealed class HexToBrushConverter : IValueConverter
{
    public static readonly HexToBrushConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            try { return new SolidColorBrush(Color.Parse(hex)); } catch { /* ignore */ }
        }
        return Brushes.Gray;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Preserves native VRChat colors on Dark/Midnight canvases while automatically darkening
/// bright neon trust/accent hues when Light/Lookbook/Archive ThemeVariant is active so
/// foreground text maintains WCAG AA (>= 4.5:1) contrast on pale surfaces.
/// </summary>
public sealed class AdaptiveHexToBrushConverter : IValueConverter
{
    public static readonly AdaptiveHexToBrushConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                Color c = Color.Parse(hex);
                bool isLightTheme = Application.Current?.ActualThemeVariant == ThemeVariant.Light;
                if (isLightTheme)
                {
                    c = EnsureContrastOnLight(c);
                }
                return new SolidColorBrush(c);
            }
            catch { /* ignore */ }
        }
        return Brushes.Gray;
    }

    public static Color EnsureContrastOnLight(Color c)
    {
        const double lightBgLuminance = 0.92;
        byte r = c.R, g = c.G, b = c.B;
        for (int i = 0; i < 16; i++)
        {
            double lum = ComputeRelativeLuminance(r, g, b);
            double contrast = (lightBgLuminance + 0.05) / (lum + 0.05);
            if (contrast >= 4.6)
            {
                return Color.FromArgb(c.A, r, g, b);
            }
            r = (byte)(r * 0.85);
            g = (byte)(g * 0.85);
            b = (byte)(b * 0.85);
        }
        return Color.FromArgb(c.A, r, g, b);
    }

    private static double ComputeRelativeLuminance(byte r8, byte g8, byte b8)
    {
        static double Linearize(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linearize(r8) + 0.7152 * Linearize(g8) + 0.0722 * Linearize(b8);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StringEqualsConverter : IValueConverter
{
    public static readonly StringEqualsConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StringNotEqualsConverter : IValueConverter
{
    public static readonly StringNotEqualsConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        !string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class IntGreaterThanZeroConverter : IValueConverter
{
    public static readonly IntGreaterThanZeroConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int i && i > 0;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToStatusBrushConverter : IValueConverter
{
    public static readonly BoolToStatusBrushConverter Instance = new();
    private static readonly SolidColorBrush OnlineBrush = new(Color.Parse("#2ED319"));
    private static readonly SolidColorBrush OfflineBrush = new(Color.Parse("#737F8D"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? OnlineBrush : OfflineBrush;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class NotEmptyStringToBoolConverter : IValueConverter
{
    public static readonly NotEmptyStringToBoolConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        !string.IsNullOrWhiteSpace(value as string);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToAllowTextConverter : IValueConverter
{
    public static readonly BoolToAllowTextConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "允许" : "不允许";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToAccentBrushConverter : IValueConverter
{
    public static readonly BoolToAccentBrushConverter Instance = new();
    private static readonly SolidColorBrush ActiveGoldBrush = new(Color.Parse("#F59E0B"));
    private static readonly SolidColorBrush MutedBrush = new(Color.Parse("#94A3B8"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? ActiveGoldBrush : MutedBrush;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToHandCursorConverter : IValueConverter
{
    public static readonly BoolToHandCursorConverter Instance = new();
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? HandCursor : Cursor.Default;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
