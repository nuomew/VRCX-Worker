using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class InstanceCalendarLinkDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly string _location;
    private readonly string _groupId;
    private readonly string? _currentEventId;
    private readonly Action? _onUpdated;
    private readonly List<GroupCalendarEventEntry> _events = new();
    private readonly CancellationTokenSource _cts = new();

    public InstanceCalendarLinkDialog()
    {
        InitializeComponent();
        _location = string.Empty;
        _groupId = string.Empty;
    }

    public InstanceCalendarLinkDialog(
        MainViewModel? main,
        IDialogNavigationHost? nav,
        string location,
        string groupId,
        string? currentEventId,
        Action? onUpdated = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _location = location;
        _groupId = groupId;
        _currentEventId = currentEventId;
        _onUpdated = onUpdated;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        Opened += OnDialogOpened;
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        if (_main == null || string.IsNullOrWhiteSpace(_groupId))
        {
            EventTitleText.Text = "当前房间未关联群组或暂无日程";
            AssignBtn.IsEnabled = false;
            return;
        }
        try
        {
            var (ok, _, grp) = await _main.Cloud.FetchGroupFullAsync(_main.CurrentConfig, _groupId, _main.CurrentUser?.UserId, _cts.Token);
            if (_cts.IsCancellationRequested || !ok || grp == null) return;
            _events.Clear();
            _events.AddRange(grp.Events);
            EventCombo.Items.Clear();
            int selectedIdx = 0;
            for (int i = 0; i < _events.Count; i++)
            {
                var ev = _events[i];
                string timeLabel = string.IsNullOrWhiteSpace(ev.StartsAtDisplay) ? ev.StartsAt : ev.StartsAtDisplay;
                EventCombo.Items.Add(new ComboBoxItem { Tag = ev.EventId, Content = $"{ev.Title} ({timeLabel})" });
                if (!string.IsNullOrWhiteSpace(_currentEventId) &&
                    string.Equals(ev.EventId, _currentEventId, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIdx = i;
                }
            }
            if (EventCombo.Items.Count > 0) EventCombo.SelectedIndex = selectedIdx;
            else AssignBtn.IsEnabled = false;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnEventSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        int i = EventCombo.SelectedIndex;
        if (i < 0 || i >= _events.Count) return;
        GroupCalendarEventEntry ev = _events[i];
        EventTitleText.Text = ev.Title;
        EventMetaText.Text = $"{ev.InterestedUserCount} 人感兴趣 · 结束后 {ev.CloseInstanceAfterEndMinutes} 分钟关闭 · {ev.CategoryLabel}";
    }

    private async void OnDownloadIcsClick(object? sender, RoutedEventArgs e)
    {
        int i = EventCombo.SelectedIndex;
        if (i < 0 || i >= _events.Count) return;
        try
        {
            var top = GetTopLevel(this);
            if (top?.StorageProvider == null) return;
            string safeEventId = Batch1ImageProcessor.SanitizeFileNameSegment(_events[i].EventId, "event");
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存群组活动日历文件",
                SuggestedFileName = $"vrcxd-event-{safeEventId}.ics",
                DefaultExtension = "ics"
            });
            if (file != null)
            {
                await using Stream s = await file.OpenWriteAsync();
                s.SetLength(0);
                byte[] bytes = Batch1ImageProcessor.ToUtf8WithBomBytes(Batch1ImageProcessor.BuildEventIcsContent(_events[i], _location));
                await s.WriteAsync(bytes, _cts.Token);
                StatusText.Text = "日历文件 (.ics) 已导出";
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnUnlinkClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        try
        {
            var (ok, msg) = await _main.Cloud.UpdateInstanceCalendarLinkAsync(_main.CurrentConfig, _location, null, _cts.Token);
            _nav?.ShowToast(msg, !ok);
            if (ok) { _onUpdated?.Invoke(); Close(); }
            else StatusText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnAssignClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        string? eid = (EventCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(eid)) return;
        try
        {
            var (ok, msg) = await _main.Cloud.UpdateInstanceCalendarLinkAsync(_main.CurrentConfig, _location, eid, _cts.Token);
            _nav?.ShowToast(msg, !ok);
            if (ok) { _onUpdated?.Invoke(); Close(); }
            else StatusText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }
}
