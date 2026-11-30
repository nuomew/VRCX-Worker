using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform;
using Avalonia.VisualTree;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class DialogTitleBar : UserControl
{
    public static readonly StyledProperty<string> TitleTextProperty =
        AvaloniaProperty.Register<DialogTitleBar, string>(nameof(TitleText), string.Empty);

    public static readonly StyledProperty<string> SubtitleTextProperty =
        AvaloniaProperty.Register<DialogTitleBar, string>(nameof(SubtitleText), string.Empty);

    public static readonly StyledProperty<bool> ShowCloseButtonProperty =
        AvaloniaProperty.Register<DialogTitleBar, bool>(nameof(ShowCloseButton), true);

    public static readonly StyledProperty<object?> HeaderRightContentProperty =
        AvaloniaProperty.Register<DialogTitleBar, object?>(nameof(HeaderRightContent));

    public static readonly DirectProperty<DialogTitleBar, bool> HasSubtitleProperty =
        AvaloniaProperty.RegisterDirect<DialogTitleBar, bool>(nameof(HasSubtitle), o => o.HasSubtitle);

    public string TitleText
    {
        get => GetValue(TitleTextProperty);
        set => SetValue(TitleTextProperty, value);
    }

    public string SubtitleText
    {
        get => GetValue(SubtitleTextProperty);
        set => SetValue(SubtitleTextProperty, value);
    }

    public bool ShowCloseButton
    {
        get => GetValue(ShowCloseButtonProperty);
        set => SetValue(ShowCloseButtonProperty, value);
    }

    public object? HeaderRightContent
    {
        get => GetValue(HeaderRightContentProperty);
        set => SetValue(HeaderRightContentProperty, value);
    }

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(SubtitleText);

    public DialogTitleBar()
    {
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SubtitleTextProperty)
        {
            bool has = HasSubtitle;
            RaisePropertyChanged(HasSubtitleProperty, !has, has);
        }
    }

    private void OnBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && this.GetVisualRoot() is Window win)
        {
            win.BeginMoveDrag(e);
        }
    }

    private void OnCloseButtonClick(object? sender, RoutedEventArgs e)
    {
        if (this.GetVisualRoot() is Window win)
        {
            win.Close();
        }
    }
}

public static class DialogWindowHelper
{
    public const string GlobalBrightnessOverlayName = "GlobalThemeDimOverlay";

    public static void ConfigureModalWindow(Window window, MainViewModel? main, bool closeOnEscape = true)
    {
        if (window.SystemDecorations != SystemDecorations.None)
        {
            window.SystemDecorations = SystemDecorations.BorderOnly;
            window.ExtendClientAreaToDecorationsHint = true;
            window.ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
            window.ExtendClientAreaTitleBarHeightHint = -1;
        }

        window.Icon ??= App.LoadTrayWindowIcon();
        AttachGlobalBrightnessOverlay(window);

        WindowsDwmHelper.AttachSquareChrome(window, () =>
            main != null
                ? DesktopThemeManager.ResolvePalette(main.ThemeMode, main.ThemeColor, main.ThemeBrightness).IsDark
                : Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark);

        if (closeOnEscape)
        {
            window.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    window.Close();
                    e.Handled = true;
                }
            };
        }
    }

    /// <summary>
    /// Idempotently wraps any secondary dialog window's root content with a non-interactive top-level
    /// ThemeDimOverlayBrush layer so software brightness dimming applies uniformly across the entire app.
    /// </summary>
    public static void AttachGlobalBrightnessOverlay(Window window)
    {
        if (window == null) return;
        if (window.Content is Grid existingGrid &&
            existingGrid.Children.Count >= 2 &&
            existingGrid.Children[^1] is Border b &&
            string.Equals(b.Name, GlobalBrightnessOverlayName, StringComparison.Ordinal))
        {
            return;
        }

        if (window.Content is Control rootControl)
        {
            window.Content = null;
            var host = new Grid();
            host.Children.Add(rootControl);
            var dimmer = new Border
            {
                Name = GlobalBrightnessOverlayName,
                IsHitTestVisible = false
            };
            dimmer.Bind(Border.BackgroundProperty, new DynamicResourceExtension("ThemeDimOverlayBrush"));
            host.Children.Add(dimmer);
            window.Content = host;
        }
    }
}
