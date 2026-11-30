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
    private readonly UserDetailViewModel? _detailVm;

    // Parameterless constructor for Avalonia XAML loader / headless rendering
    public UserDetailDialog()
    {
        InitializeComponent();
    }

    public UserDetailDialog(MainViewModel vm, FriendItem friend)
    {
        InitializeComponent();
        _detailVm = new UserDetailViewModel(vm, friend);
        DataContext = _detailVm;
        Icon = App.LoadTrayWindowIcon();
        Views.Controls.DialogWindowHelper.AttachGlobalBrightnessOverlay(this);

        WindowsDwmHelper.AttachSquareChrome(
            this,
            () => DesktopThemeManager.ResolvePalette(vm.ThemeMode, vm.ThemeColor, vm.ThemeBrightness).IsDark);
        Opened += OnDialogOpened;
        KeyDown += OnDialogKeyDown;
        Closed += (_, _) => _detailVm.Dispose();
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
            if (_detailVm != null)
            {
                await _detailVm.InitializeAndLoadAsync();
            }
        }
        catch { /* handled cleanly inside VM */ }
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
