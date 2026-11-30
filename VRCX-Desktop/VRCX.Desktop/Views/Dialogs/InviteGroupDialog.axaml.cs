using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class InviteGroupDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly List<(string UserId, CheckBox Box)> _friendBoxes = new();

    public InviteGroupDialog() => InitializeComponent();

    public InviteGroupDialog(MainViewModel? main, IDialogNavigationHost? nav, string? presetGroupId, string? presetUserId, string? presetUserName)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Populate(presetGroupId, presetUserId, presetUserName);
    }

    private void Populate(string? presetGroupId, string? presetUserId, string? presetUserName)
    {
        GroupCombo.Items.Clear();
        if (!string.IsNullOrWhiteSpace(presetGroupId))
        {
            GroupCombo.Items.Add(new ComboBoxItem { Tag = presetGroupId, Content = presetGroupId });
        }
        if (_main != null)
        {
            foreach (ActiveGroupInstanceItem gi in _main.ActiveGroupInstances.GroupBy(x => x.GroupId).Select(g => g.First()))
            {
                if (!string.Equals(gi.GroupId, presetGroupId, StringComparison.OrdinalIgnoreCase))
                {
                    GroupCombo.Items.Add(new ComboBoxItem { Tag = gi.GroupId, Content = gi.GroupName });
                }
            }
        }
        if (GroupCombo.Items.Count == 0) GroupCombo.Items.Add(new ComboBoxItem { Tag = string.Empty, Content = "暂无可用群组" });
        GroupCombo.SelectedIndex = 0;

        FriendChecksPanel.Children.Clear();
        _friendBoxes.Clear();
        if (!string.IsNullOrWhiteSpace(presetUserId))
        {
            var cb = new CheckBox { Content = string.IsNullOrWhiteSpace(presetUserName) ? presetUserId : presetUserName, IsChecked = true };
            _friendBoxes.Add((presetUserId, cb));
            FriendChecksPanel.Children.Add(cb);
        }
        if (_main != null)
        {
            foreach (FriendItem f in _main.AllFriends.Take(40))
            {
                if (string.Equals(f.UserId, presetUserId, StringComparison.OrdinalIgnoreCase)) continue;
                var cb = new CheckBox { Content = f.DisplayName, IsChecked = false };
                _friendBoxes.Add((f.UserId, cb));
                FriendChecksPanel.Children.Add(cb);
            }
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnInviteClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        string gid = (GroupCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
        var selected = _friendBoxes.Where(x => x.Box.IsChecked == true).Select(x => x.UserId).ToList();
        if (string.IsNullOrWhiteSpace(gid) || selected.Count == 0)
        {
            StatusText.Text = "请选择群组并至少勾选一位好友";
            return;
        }
        SendBtn.IsEnabled = false;
        try
        {
            int sent = 0;
            foreach (string uid in selected)
            {
                var (ok, _) = await _main.Cloud.GroupModerationActionAsync(_main.CurrentConfig, gid, "invite", uid);
                if (ok) sent++;
            }
            _nav?.ShowToast($"已发送 {sent}/{selected.Count} 份群组邀请");
            Close();
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SendBtn.IsEnabled = true; }
    }
}
