using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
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
        MainActivityTimelineChart.YAxisWorldClicked += OnMainActivityYAxisWorldClicked;
    }

    private void OnMainActivityYAxisWorldClicked(ActivitySliceItem slice)
    {
        if (DataContext is not MainViewModel vm) return;
        // 1:1 Web InstanceActivity.vue handleYAxisLabelClick: scroll smoothly to the matching room detail chart when visible
        if (vm.ShowInstanceActivityDetails && !string.IsNullOrWhiteSpace(slice.SessionKey))
        {
            Control? target = InstanceActivityDetailsList
                .GetVisualDescendants()
                .OfType<StackPanel>()
                .FirstOrDefault(sp => string.Equals(sp.Tag as string, slice.SessionKey, StringComparison.Ordinal));
            if (target != null)
            {
                target.BringIntoView();
                return;
            }
        }
        if (!string.IsNullOrWhiteSpace(slice.WorldId))
        {
            vm.OpenWorldDetail(slice.WorldId, slice.WorldName, slice.Location);
        }
    }

    private void OnActivityDatePickerOpenClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.SyncActivityCalendarToSelectedDate();
        }
    }

    private async void OnActivityCalendarDayClick(object? sender, RoutedEventArgs e)
    {
        ActivityDatePickerBtn?.Flyout?.Hide();
        if (sender is Button btn && btn.Tag is string dateKey && DataContext is MainViewModel vm)
        {
            try
            {
                await vm.SelectActivityCalendarDayAsync(dateKey);
            }
            catch (Exception ex)
            {
                vm.HandleCloudOrGeneralError(ex);
            }
        }
    }

    private async void OnActivityDetailLocationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is InstanceActivityDetailGroup grp && DataContext is MainViewModel vm)
        {
            try
            {
                await vm.OpenInstanceActivityDetailHistoryAsync(grp);
            }
            catch (Exception ex)
            {
                vm.HandleCloudOrGeneralError(ex);
            }
        }
    }

    private void OnActivityDetailPlayerClicked(InstanceActivityPlayerRow row)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.OpenActivityPlayerProfile(row);
        }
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
