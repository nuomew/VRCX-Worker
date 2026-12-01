using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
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

    private async void OnCopyTwoFactorSecretClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || string.IsNullOrWhiteSpace(vm.TwoFactorSetupSecret)) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(vm.TwoFactorSetupSecret);
                vm.GlobalStatusMessage = "已复制 2FA 密钥到剪贴板";
            }
        }
        catch (Exception ex)
        {
            vm.CloudSecurityStatusMessage = $"复制 2FA 密钥失败：{ex.Message}";
        }
    }

    private async void OnCopyEmergencyTokensClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || vm.FreshEmergencyBackupTokens.Count == 0) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(string.Join(Environment.NewLine, vm.FreshEmergencyBackupTokens));
                vm.GlobalStatusMessage = $"已复制 {vm.FreshEmergencyBackupTokens.Count} 枚紧急备用令牌到剪贴板";
            }
        }
        catch (Exception ex)
        {
            vm.CloudSecurityStatusMessage = $"复制紧急备用令牌失败：{ex.Message}";
        }
    }

    private bool _syncingNumericTextBox;

    private void OnNumericTextBoxTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is TextBox tb && tb.Tag is string tag)
        {
            MainViewModel.ApplyNumericTextBoxSanitize(tb, tag, ref _syncingNumericTextBox);
        }
    }

    private void OnNumericTextBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is TextBox tb && tb.Tag is string tag)
        {
            MainViewModel.CommitAndSyncNumericTextBox(tb, vm, tag, ref _syncingNumericTextBox);
        }
    }

    private void OnNumericTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm && sender is TextBox tb && tb.Tag is string tag)
        {
            MainViewModel.CommitAndSyncNumericTextBox(tb, vm, tag, ref _syncingNumericTextBox);
            e.Handled = true;
        }
    }
}
