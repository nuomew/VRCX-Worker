using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class ModerateGroupDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly CancellationTokenSource _cts = new();

    public ModerateGroupDialog() => InitializeComponent();

    public ModerateGroupDialog(MainViewModel? main, IDialogNavigationHost? nav, string userId, string displayName)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        TargetUserText.Text = string.IsNullOrWhiteSpace(displayName) ? userId : displayName;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        PopulateActiveGroupsFallback();
        Opened += OnDialogOpened;
    }

    private void PopulateActiveGroupsFallback()
    {
        GroupCombo.Items.Clear();
        if (_main != null)
        {
            foreach (ActiveGroupInstanceItem gi in _main.ActiveGroupInstances.GroupBy(x => x.GroupId).Select(g => g.First()))
            {
                GroupCombo.Items.Add(new ComboBoxItem { Tag = gi.GroupId, Content = gi.GroupName });
            }
        }
        if (GroupCombo.Items.Count > 0)
        {
            GroupCombo.SelectedIndex = 0;
            OpenBtn.IsEnabled = true;
        }
        else
        {
            OpenBtn.IsEnabled = false;
        }
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        if (_main?.CurrentUser == null || string.IsNullOrWhiteSpace(_main.CurrentUser.UserId)) return;
        try
        {
            var joined = await _main.Cloud.FetchUserGroupsAsync(_main.CurrentConfig, _main.CurrentUser.UserId, _cts.Token);
            if (_cts.IsCancellationRequested) return;
            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (ActiveGroupInstanceItem gi in _main.ActiveGroupInstances)
            {
                if (!string.IsNullOrWhiteSpace(gi.GroupId)) merged.TryAdd(gi.GroupId, gi.GroupName);
            }
            foreach (UserGroupCardItem g in joined)
            {
                if (!string.IsNullOrWhiteSpace(g.GroupId)) merged.TryAdd(g.GroupId, g.Name);
            }

            GroupCombo.Items.Clear();
            foreach (var kv in merged.OrderBy(x => x.Value, StringComparer.OrdinalIgnoreCase))
            {
                GroupCombo.Items.Add(new ComboBoxItem { Tag = kv.Key, Content = kv.Value });
            }
            if (GroupCombo.Items.Count == 0)
            {
                GroupCombo.Items.Add(new ComboBoxItem { Tag = string.Empty, Content = "当前账号暂未加入任何群组" });
                OpenBtn.IsEnabled = false;
            }
            else
            {
                OpenBtn.IsEnabled = true;
            }
            GroupCombo.SelectedIndex = 0;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch { /* retain fallback active groups list */ }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnOpenToolsClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _nav == null) { Close(); return; }
        if (GroupCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string gid || string.IsNullOrWhiteSpace(gid)) return;
        OpenBtn.IsEnabled = false;
        try
        {
            var (ok, msg, grp) = await _main.Cloud.FetchGroupFullAsync(_main.CurrentConfig, gid, _main.CurrentUser?.UserId, _cts.Token);
            if (_cts.IsCancellationRequested) return;
            if (!ok || grp == null)
            {
                _nav.ShowToast(string.IsNullOrWhiteSpace(msg) ? "加载群组管理权限失败" : msg, true);
                return;
            }
            bool hasModAccess = grp.IsOwner(_main.CurrentUser?.UserId) ||
                                grp.HasAnyPermission("group-members-manage", "group-bans-manage", "group-invites-manage", "group-audit-view");
            if (!hasModAccess)
            {
                _nav.ShowToast("当前账号在该群组缺少成员管理台访问权限", true);
                return;
            }
            await _nav.OpenGroupModerationAsync(grp, 0);
            Close();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { _nav.ShowToast(MainViewModel.FormatFriendlyError(ex), true); }
        finally { OpenBtn.IsEnabled = true; }
    }
}
