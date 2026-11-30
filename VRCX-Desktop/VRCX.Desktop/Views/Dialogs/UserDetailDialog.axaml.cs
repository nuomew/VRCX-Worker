using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class UserDetailDialog : Window
{
    private readonly MainViewModel? _mainVm;
    private readonly UserDetailViewModel? _detailVm;

    // Parameterless constructor for Avalonia XAML loader / headless rendering
    public UserDetailDialog()
    {
        InitializeComponent();
    }

    public UserDetailDialog(MainViewModel vm, FriendItem friend)
    {
        InitializeComponent();
        _mainVm = vm;
        _detailVm = new UserDetailViewModel(vm, friend);
        DataContext = _detailVm;

        Opened += OnDialogOpened;
        KeyDown += OnDialogKeyDown;
        Closed += (_, _) =>
        {
            WindowsDwmHelper.ReleaseWindowState(this);
            _detailVm.Dispose();
        };
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (_detailVm != null && _detailVm.IsLightboxOpen)
        {
            _detailVm.CloseLightbox();
            e.Handled = true;
            return;
        }
        Close();
        e.Handled = true;
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        try
        {
            if (_mainVm != null)
            {
                var palette = DesktopThemeManager.ResolvePalette(_mainVm.ThemeMode, _mainVm.ThemeColor, _mainVm.ThemeBrightness);
                WindowsDwmHelper.ApplyModernChrome(this, palette.IsDark);
            }
            if (_detailVm != null)
            {
                await _detailVm.InitializeAndLoadAsync();
            }
        }
        catch { /* handled cleanly inside VM or DWM guard */ }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnLightboxOverlayPressed(object? sender, PointerPressedEventArgs e) => _detailVm?.CloseLightbox();
}
