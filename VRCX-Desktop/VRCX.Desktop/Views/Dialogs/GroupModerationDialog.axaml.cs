using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class GroupModerationDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly GroupDetailPayload? _group;
    private readonly ObservableCollection<GroupMemberEntry> _rows = new();
    private readonly CancellationTokenSource _windowCts = new();
    private CancellationTokenSource _loadCts = new();
    private CancellationTokenSource _searchDebounceCts = new();
    private bool _isClosed;
    private string _activeTab = "members";

    private bool _canManageMembers;
    private bool _canManageBans;
    private bool _canManageInvites;
    private bool _canManageRoles;
    private bool _canViewLogs;

    public GroupModerationDialog() => InitializeComponent();

    public GroupModerationDialog(MainViewModel? main, IDialogNavigationHost? nav, GroupDetailPayload group, int initialTab = 0)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _group = group;
        TitleBar.SubtitleText = group.Name;
        RowsGrid.ItemsSource = _rows;
        foreach (GroupRoleEntry r in group.Roles)
        {
            RoleCombo.Items.Add(new ComboBoxItem { Tag = r.RoleId, Content = r.Name });
        }
        if (RoleCombo.Items.Count > 0) RoleCombo.SelectedIndex = 0;

        bool owner = group.IsOwner(main?.CurrentUser?.UserId);
        _canManageMembers = owner || group.HasAnyPermission("group-members-manage", "group-members-remove");
        _canManageBans = owner || group.HasAnyPermission("group-bans-manage");
        _canManageInvites = owner || group.HasAnyPermission("group-invites-manage");
        _canManageRoles = owner || group.HasAnyPermission("group-roles-assign", "group-roles-manage");
        _canViewLogs = owner || group.HasAnyPermission("group-audit-view");

        ApplyPermissionsToUi();

        string requestedTab = initialTab switch { 1 => "bans", 2 => "invites", 3 => "logs", 4 => "requests", _ => "members" };
        _activeTab = IsTabAccessible(requestedTab) ? requestedTab : ResolveFirstAccessibleTab();
        SyncTabSelectionVisuals();

        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) =>
        {
            _isClosed = true;
            try { _windowCts.Cancel(); _windowCts.Dispose(); } catch { /* ignore */ }
            try { _loadCts.Cancel(); _loadCts.Dispose(); } catch { /* ignore */ }
            try { _searchDebounceCts.Cancel(); _searchDebounceCts.Dispose(); } catch { /* ignore */ }
            DetachRowHandlers();
        };
        Opened += async (_, _) => await LoadRowsAsync();
    }

    private void ApplyPermissionsToUi()
    {
        TabBansBtn.IsVisible = _canManageBans;
        TabInvitesBtn.IsVisible = _canManageInvites;
        TabRequestsBtn.IsVisible = _canManageInvites || _canManageMembers;
        TabLogsBtn.IsVisible = _canViewLogs;

        ExportLogsBtn.IsVisible = _canViewLogs;
        ExportBansBtn.IsVisible = _canManageBans;
        ImportBansBtn.IsVisible = _canManageBans;

        RoleCombo.IsEnabled = _canManageRoles;
        AddRoleBtn.IsEnabled = _canManageRoles;
        RemoveRoleBtn.IsEnabled = _canManageRoles;
        NoteBox.IsEnabled = _canManageMembers;
        SaveNoteBtn.IsEnabled = _canManageMembers;
        KickBtn.IsEnabled = _canManageMembers;
        BanBtn.IsEnabled = _canManageBans;
        UnbanBtn.IsEnabled = _canManageBans;
    }

    private bool IsTabAccessible(string tab) => tab switch
    {
        "bans" => _canManageBans,
        "invites" => _canManageInvites,
        "requests" => _canManageInvites || _canManageMembers,
        "logs" => _canViewLogs,
        _ => true
    };

    private string ResolveFirstAccessibleTab()
    {
        foreach (string t in new[] { "members", "bans", "invites", "requests", "logs" })
        {
            if (IsTabAccessible(t)) return t;
        }
        return "members";
    }

    private void SyncTabSelectionVisuals()
    {
        foreach (Control c in TabsRow.Children)
        {
            if (c is Button b) b.Classes.Set("active", string.Equals(b.Tag?.ToString(), _activeTab, StringComparison.OrdinalIgnoreCase));
        }
        RequestsActionsGrid.IsVisible = _activeTab == "requests" && (_canManageInvites || _canManageMembers);
        CancelInviteBtn.IsVisible = _activeTab == "invites" && _canManageInvites;
    }

    private void DetachRowHandlers()
    {
        foreach (var r in _rows) r.PropertyChanged -= OnRowPropertyChanged;
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GroupMemberEntry.IsSelected))
        {
            UpdateSelectedSummary();
        }
    }

    private CancellationToken ResetLoadCts()
    {
        var next = new CancellationTokenSource();
        var old = Interlocked.Exchange(ref _loadCts, next);
        try { old.Cancel(); old.Dispose(); } catch { /* ignore */ }
        return next.Token;
    }

    private async Task LoadRowsAsync()
    {
        if (_isClosed || _main == null || _group == null) return;
        CancellationToken ct = ResetLoadCts();
        LoadBar.IsVisible = true;
        try
        {
            var fetched = await _main.Cloud.FetchGroupModerationListAsync(_main.CurrentConfig, _group.GroupId, _activeTab, SearchBox.Text, ct);
            if (ct.IsCancellationRequested || _isClosed) return;
            DetachRowHandlers();
            _rows.Clear();
            foreach (var r in fetched)
            {
                if (_activeTab == "logs") r.JoinedAt = $"{r.CreatedAt} ({r.ActionType})";
                else if (_activeTab == "bans" && string.IsNullOrEmpty(r.JoinedAt)) r.JoinedAt = r.BannedAt;
                r.PropertyChanged += OnRowPropertyChanged;
                _rows.Add(r);
            }
            UpdateSelectedSummary();
            StatusText.Text = string.Empty;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { if (!_isClosed) StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { if (!_isClosed) LoadBar.IsVisible = false; }
    }

    private void UpdateSelectedSummary() => SelectedSummaryText.Text = $"已选择：{_rows.Count(r => r.IsSelected)} 名成员";

    private async void OnTabClick(object? sender, RoutedEventArgs e)
    {
        if (_isClosed || sender is not Button clicked || clicked.Tag is not string tab || !IsTabAccessible(tab)) return;
        _activeTab = tab;
        SyncTabSelectionVisuals();
        await LoadRowsAsync();
    }

    private async void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_isClosed) return;
        var next = new CancellationTokenSource();
        CancellationToken token = next.Token;
        var old = Interlocked.Exchange(ref _searchDebounceCts, next);
        try { old.Cancel(); old.Dispose(); } catch { /* ignore */ }
        try
        {
            await Task.Delay(280, token);
            if (!token.IsCancellationRequested && !_isClosed) await LoadRowsAsync();
        }
        catch (OperationCanceledException) { /* debounced */ }
        catch (ObjectDisposedException) { /* window closing */ }
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e) => await LoadRowsAsync();

    private void OnSelectAllClick(object? sender, RoutedEventArgs e)
    {
        bool next = _rows.Any(r => !r.IsSelected);
        foreach (var r in _rows) r.IsSelected = next;
        UpdateSelectedSummary();
    }

    private List<GroupMemberEntry> GetTargets() => _rows.Where(r => r.IsSelected && !string.IsNullOrWhiteSpace(r.UserId)).ToList();

    private async void OnOpenSelectedUserClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var first = GetTargets().FirstOrDefault() ?? _rows.FirstOrDefault();
            if (first != null && _nav != null && !string.IsNullOrWhiteSpace(first.UserId))
            {
                await _nav.OpenUserByIdAsync(first.UserId, first.DisplayName);
            }
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnAddRoleClick(object? sender, RoutedEventArgs e)
    {
        try { await ToggleBulkRoleAsync(true); }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnRemoveRoleClick(object? sender, RoutedEventArgs e)
    {
        try { await ToggleBulkRoleAsync(false); }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async Task ToggleBulkRoleAsync(bool assign)
    {
        if (_isClosed || !_canManageRoles || _main == null || _group == null) return;
        string? rid = (RoleCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var targets = GetTargets();
        if (string.IsNullOrEmpty(rid) || targets.Count == 0) { StatusText.Text = "请选择成员及目标身份组"; return; }
        int done = 0;
        CancellationToken ct = _windowCts.Token;
        foreach (var t in targets)
        {
            if (ct.IsCancellationRequested || _isClosed) break;
            var (ok, _) = await _main.Cloud.ToggleSelfGroupRoleAsync(_main.CurrentConfig, _group.GroupId, t.UserId, rid, assign, ct);
            if (ok) done++;
        }
        if (_isClosed) return;
        StatusText.Text = $"已处理 {done}/{targets.Count} 名成员身份组";
        await LoadRowsAsync();
    }

    private async void OnSaveNoteClick(object? sender, RoutedEventArgs e)
    {
        if (!_canManageMembers) return;
        try { await RunBulkActionAsync("saveNote", NoteBox.Text ?? string.Empty); }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnAcceptRequestsClick(object? sender, RoutedEventArgs e)
    {
        if (!_canManageInvites && !_canManageMembers) return;
        try { await RunBulkActionAsync("acceptRequest"); }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnRejectRequestsClick(object? sender, RoutedEventArgs e)
    {
        if (!_canManageInvites && !_canManageMembers) return;
        try { await RunBulkActionAsync("rejectRequest"); }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnCancelInvitesClick(object? sender, RoutedEventArgs e)
    {
        if (!_canManageInvites) return;
        try { await RunBulkActionAsync("cancelInvite"); }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnKickClick(object? sender, RoutedEventArgs e)
    {
        if (!_canManageMembers || _nav == null) return;
        try
        {
            var targets = GetTargets();
            if (targets.Count == 0) { StatusText.Text = "请先勾选目标成员"; return; }
            var res = await _nav.ShowAlertAsync("批量踢出确认", $"确定将选中的 {targets.Count} 名成员踢出群组？", "确认踢出", true);
            if (res.Confirmed) await RunBulkActionAsync("kick");
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnBanClick(object? sender, RoutedEventArgs e)
    {
        if (!_canManageBans || _nav == null) return;
        try
        {
            var targets = GetTargets();
            if (targets.Count == 0) { StatusText.Text = "请先勾选目标成员"; return; }
            var res = await _nav.ShowAlertAsync("批量封禁确认", $"确定将选中的 {targets.Count} 名玩家列入群组封禁列表？", "确认封禁", true);
            if (res.Confirmed) await RunBulkActionAsync("ban");
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnUnbanClick(object? sender, RoutedEventArgs e)
    {
        if (!_canManageBans) return;
        try { await RunBulkActionAsync("unban"); }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async Task RunBulkActionAsync(string action, string? note = null)
    {
        if (_isClosed || _main == null || _group == null) return;
        var targets = GetTargets();
        if (targets.Count == 0) { StatusText.Text = "请先勾选左侧列表中的目标成员"; return; }
        int done = 0;
        CancellationToken ct = _windowCts.Token;
        foreach (var t in targets)
        {
            if (ct.IsCancellationRequested || _isClosed) break;
            var (ok, _) = await _main.Cloud.GroupModerationActionAsync(_main.CurrentConfig, _group.GroupId, action, t.UserId, note, ct);
            if (ok) done++;
        }
        if (_isClosed) return;
        StatusText.Text = $"已完成 {done}/{targets.Count} 项操作";
        await LoadRowsAsync();
    }

    private async void OnExportLogsClick(object? sender, RoutedEventArgs e)
    {
        if (_isClosed || !_canViewLogs || _main == null || _nav == null || _group == null) return;
        LoadBar.IsVisible = true;
        try
        {
            var logs = await _main.Cloud.FetchGroupModerationListAsync(_main.CurrentConfig, _group.GroupId, "logs", SearchBox.Text, _windowCts.Token);
            if (!_isClosed) await _nav.OpenGroupModerationExportAsync(_group.GroupId, _group.Name, isBansMode: false, logs);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { if (!_isClosed) StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { if (!_isClosed) LoadBar.IsVisible = false; }
    }

    private async void OnExportBansClick(object? sender, RoutedEventArgs e)
    {
        if (_isClosed || !_canManageBans || _main == null || _nav == null || _group == null) return;
        LoadBar.IsVisible = true;
        try
        {
            var bans = await _main.Cloud.FetchGroupModerationListAsync(_main.CurrentConfig, _group.GroupId, "bans", SearchBox.Text, _windowCts.Token);
            if (!_isClosed) await _nav.OpenGroupModerationExportAsync(_group.GroupId, _group.Name, isBansMode: true, bans);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { if (!_isClosed) StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { if (!_isClosed) LoadBar.IsVisible = false; }
    }

    private async void OnImportBansClick(object? sender, RoutedEventArgs e)
    {
        if (_isClosed || !_canManageBans || _nav == null || _group == null) return;
        try { await _nav.OpenGroupModerationImportBansAsync(_group.GroupId, () => _ = LoadRowsAsync()); }
        catch (Exception ex) { if (!_isClosed) StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }
}
