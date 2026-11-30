using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class MainDialogWindow : Window
{
    private readonly MainDialogViewModel? _vm;

    public MainDialogWindow() => InitializeComponent();

    public MainDialogWindow(MainViewModel main, MainDialogViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        DialogWindowHelper.ConfigureModalWindow(this, main);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnBreadcrumbClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            OverflowBreadcrumbsBtn?.Flyout?.Hide();
            if (_vm == null || sender is not Button b || b.Tag is not BreadcrumbChipItem chip) return;
            await _vm.JumpToBreadcrumbAsync(chip.StackIndex);
        }
        catch { /* handled cleanly */ }
    }
}
