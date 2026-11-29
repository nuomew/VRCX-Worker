using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Shared;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Pages;

public sealed partial class AnalyticsToolsSettingsView : UserControl
{
    public AnalyticsToolsSettingsView()
    {
        InitializeComponent();
        string uniqueGroup = $"SettingsSyncMode_{Guid.NewGuid():N}";
        ModeOnOpenRadio.GroupName = uniqueGroup;
        ModeBackgroundRadio.GroupName = uniqueGroup;
    }

    private void OnSetModeOpenClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.SetSyncMode(DesktopSyncModes.OnOpen);
        }
    }

    private void OnSetModeBgClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.SetSyncMode(DesktopSyncModes.BackgroundAutoStart);
        }
    }

    private async void OnHotWorldsDaysClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string raw && int.TryParse(raw, out int days) && DataContext is MainViewModel vm)
        {
            try
            {
                vm.HotWorldsDays = days;
                await vm.LoadChartsAsync();
            }
            catch (Exception ex)
            {
                vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex);
            }
        }
    }

    private async void OnHotWorldItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is HotWorldStatItem world && DataContext is MainViewModel vm)
        {
            try
            {
                await vm.SelectHotWorldAsync(world);
            }
            catch (Exception ex)
            {
                vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex);
            }
        }
    }

    private void OnSettingsTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tab && DataContext is MainViewModel vm)
        {
            vm.ActiveSettingsTab = tab;
        }
    }
}
