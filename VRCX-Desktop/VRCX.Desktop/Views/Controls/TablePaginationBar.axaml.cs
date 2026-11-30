using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class TablePaginationBar : UserControl
{
    private HistoryTablePaginationController? _subscribed;

    public TablePaginationBar()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => SubscribeCurrentDataContext();
        // Re-subscribe when the shared workspace host migrates across Classic / Lookbook / Archive shells.
        AttachedToVisualTree += (_, _) => SubscribeCurrentDataContext();
        DetachedFromVisualTree += (_, _) => Unsubscribe();
    }

    private void SubscribeCurrentDataContext()
    {
        Unsubscribe();
        if (DataContext is HistoryTablePaginationController ctrl)
        {
            _subscribed = ctrl;
            _subscribed.RequestCloseDatePopover += OnRequestCloseDatePopover;
        }
    }

    private void Unsubscribe()
    {
        if (_subscribed != null)
        {
            _subscribed.RequestCloseDatePopover -= OnRequestCloseDatePopover;
            _subscribed = null;
        }
    }

    private void OnRequestCloseDatePopover()
    {
        DateNavTriggerBtn?.Flyout?.Hide();
    }

    private void OnDateNavFlyoutOpening(object? sender, EventArgs e)
    {
        if (DataContext is HistoryTablePaginationController ctrl)
        {
            _ = HydrateDatePopoverSafeAsync(ctrl);
        }
    }

    private static async System.Threading.Tasks.Task HydrateDatePopoverSafeAsync(HistoryTablePaginationController ctrl)
    {
        try { await ctrl.OnDatePopoverOpenedAsync(); }
        catch { /* ignore */ }
    }

    private async void OnPageNumberClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int page && DataContext is HistoryTablePaginationController ctrl)
        {
            try { await ctrl.GoToPageAsync(page); }
            catch { /* ignore */ }
        }
    }

    private async void OnCalendarDayClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string dateKey && DataContext is HistoryTablePaginationController ctrl)
        {
            try { await ctrl.SelectCalendarDayAsync(dateKey); }
            catch { /* ignore */ }
        }
    }

    private async void OnCalendarMonthClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string monthKey && DataContext is HistoryTablePaginationController ctrl)
        {
            try { await ctrl.SelectCalendarMonthAsync(monthKey); }
            catch { /* ignore */ }
        }
    }
}
