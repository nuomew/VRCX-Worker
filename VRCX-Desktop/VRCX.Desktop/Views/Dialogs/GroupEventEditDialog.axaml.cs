using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class GroupEventEditDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly string _groupId = string.Empty;
    private readonly GroupCalendarEventEntry? _existing;
    private readonly Action? _onSaved;
    private readonly CancellationTokenSource _cts = new();
    private string? _imageId;
    private bool _imageChanged;

    public GroupEventEditDialog() => InitializeComponent();

    public GroupEventEditDialog(MainViewModel? main, IDialogNavigationHost? nav, string groupId, GroupCalendarEventEntry? existing, Action? onSaved = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _groupId = groupId;
        _existing = existing;
        _onSaved = onSaved;
        TitleBar.TitleText = existing == null ? "创建群组活动" : $"编辑群组活动 — {existing.Title}";
        DeleteBtn.IsVisible = existing != null;

        DateTimeOffset now = DateTimeOffset.Now;
        StartsAtBox.Text = existing?.StartsAt ?? now.AddHours(1).ToString("O");
        EndsAtBox.Text = existing?.EndsAt ?? now.AddHours(3).ToString("O");
        if (existing != null)
        {
            TitleBox.Text = existing.Title;
            DescBox.Text = existing.Description;
            GuestEarlyBox.Text = existing.GuestEarlyJoinMinutes.ToString();
            HostEarlyBox.Text = existing.HostEarlyJoinMinutes.ToString();
            CloseAfterBox.Text = existing.CloseInstanceAfterEndMinutes.ToString();
            _imageId = existing.ImageId;
            if (!string.IsNullOrWhiteSpace(_imageId))
            {
                ImageStatusText.Text = $"当前封面：{_imageId}";
            }
            SelectComboByTag(CategoryCombo, existing.Category);
            SelectComboByTag(AccessTypeCombo, existing.AccessType);
        }
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
    }

    private static void SelectComboByTag(ComboBox combo, string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag?.ToString(), tag.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private async void OnPickImageClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            var (ok, fid, _) = await _nav.OpenGallerySelectAsync(_groupId);
            if (ok)
            {
                _imageId = fid;
                _imageChanged = true;
                ImageStatusText.Text = string.IsNullOrWhiteSpace(fid) ? "已清除封面" : $"已选封面：{fid}";
            }
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _nav == null || _existing == null) return;
        try
        {
            var res = await _nav.ShowAlertAsync("删除活动确认", $"确定删除活动「{_existing.Title}」？", "确认删除", true);
            if (!res.Confirmed) return;
            var (ok, msg) = await _main.Cloud.DeleteGroupEventAsync(_main.CurrentConfig, _groupId, _existing.EventId, _cts.Token);
            _nav.ShowToast(msg, !ok);
            if (ok) { _onSaved?.Invoke(); Close(); }
            else StatusText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        string title = (TitleBox.Text ?? string.Empty).Trim();
        string desc = (DescBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(desc))
        {
            StatusText.Text = "活动标题和简介均不能为空";
            return;
        }
        if (!DateTimeOffset.TryParse(StartsAtBox.Text, out var st) || !DateTimeOffset.TryParse(EndsAtBox.Text, out var en) || en <= st)
        {
            StatusText.Text = "起止时间格式无效或结束时间早于开始时间";
            return;
        }
        int guestEarly = 5, hostEarly = 15, closeAfter = 15;
        if ((!string.IsNullOrWhiteSpace(GuestEarlyBox.Text) && (!int.TryParse(GuestEarlyBox.Text.Trim(), out guestEarly) || guestEarly < 0)) ||
            (!string.IsNullOrWhiteSpace(HostEarlyBox.Text) && (!int.TryParse(HostEarlyBox.Text.Trim(), out hostEarly) || hostEarly < 0)) ||
            (!string.IsNullOrWhiteSpace(CloseAfterBox.Text) && (!int.TryParse(CloseAfterBox.Text.Trim(), out closeAfter) || closeAfter < 0)))
        {
            StatusText.Text = "提前入场与结束后关闭分钟数须为非负整数";
            return;
        }
        SaveBtn.IsEnabled = false;
        try
        {
            var body = BuildEventSaveBody(
                title,
                desc,
                (CategoryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "hangout",
                (AccessTypeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "group",
                SendNotifyBox.IsChecked == true,
                st,
                en,
                guestEarly,
                hostEarly,
                closeAfter,
                _existing == null,
                (RepeatCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty,
                _imageId,
                _imageChanged);
            var (ok, msg) = await _main.Cloud.SaveGroupEventAsync(_main.CurrentConfig, _groupId, _existing?.EventId, body, _cts.Token);
            if (ok) { _nav?.ShowToast(msg); _onSaved?.Invoke(); Close(); }
            else StatusText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SaveBtn.IsEnabled = true; }
    }

    public static Dictionary<string, object?> BuildEventSaveBody(
        string title,
        string description,
        string category,
        string accessType,
        bool sendCreationNotification,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        int guestEarlyJoinMinutes,
        int hostEarlyJoinMinutes,
        int closeAfterEndMinutes,
        bool isCreate,
        string repeatTag,
        string? imageId,
        bool imageChanged) =>
        Batch1ImageProcessor.BuildEventSaveBody(
            title, description, category, accessType, sendCreationNotification,
            startsAt, endsAt, guestEarlyJoinMinutes, hostEarlyJoinMinutes, closeAfterEndMinutes,
            isCreate, repeatTag, imageId, imageChanged);
}
