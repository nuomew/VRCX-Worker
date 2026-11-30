using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    public static void ConfigureModalWindow(Window window, MainViewModel? main, bool closeOnEscape = true)
    {
        bool isClosed = false;
        void ApplyChrome()
        {
            if (isClosed) return;
            bool isDark = main != null
                ? DesktopThemeManager.ResolvePalette(main.ThemeMode, main.ThemeColor, main.ThemeBrightness).IsDark
                : Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
            WindowsDwmHelper.ApplyModernChrome(window, isDark);
        }

        window.Opened += (_, _) => ApplyChrome();
        Action themeHandler = () => Avalonia.Threading.Dispatcher.UIThread.Post(ApplyChrome);
        DesktopThemeManager.ThemeApplied += themeHandler;
        window.Closed += (_, _) =>
        {
            isClosed = true;
            DesktopThemeManager.ThemeApplied -= themeHandler;
            WindowsDwmHelper.ReleaseWindowState(window);
        };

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
}
