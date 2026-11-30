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

public sealed partial class GroupRolesDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly GroupDetailPayload? _group;
    private readonly Action? _onUpdated;
    private readonly List<GroupRoleEntry> _roles = new();
    private readonly List<(string PermKey, CheckBox Box)> _permChecks = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly bool _canManageRoles;
    private GroupRoleEntry? _selectedRole;
    private bool _suppressDirty;
    private bool _isDirty;

    private static readonly (string Key, string Label)[] StandardPermissions =
    {
        ("group-data-manage", "编辑群组基本资料"),
        ("group-members-manage", "管理成员与备注/踢出"),
        ("group-bans-manage", "封禁与解封权限"),
        ("group-invites-manage", "发送与撤回群组邀请"),
        ("group-roles-manage", "创建与分配身份组"),
        ("group-announcement-manage", "发布公告与管理帖子"),
        ("group-calendar-manage", "管理群组日程活动"),
        ("group-galleries-manage", "管理群组相册图片"),
        ("group-instance-open-create", "开启群组公开房间"),
        ("group-instance-plus-create", "开启群组+房间"),
        ("group-instance-moderate", "房间踢人/关闭房间管理"),
        ("group-audit-view", "查阅群组审核日志")
    };

    public GroupRolesDialog() => InitializeComponent();

    public GroupRolesDialog(MainViewModel? main, IDialogNavigationHost? nav, GroupDetailPayload group, Action? onUpdated = null, int initialRoleIndex = 0)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _group = group;
        _onUpdated = onUpdated;
        _canManageRoles = group.IsOwner(main?.CurrentUser?.UserId) || group.HasAnyPermission("group-roles-manage");

        TitleBar.SubtitleText = group.Name;
        _roles.AddRange(group.Roles.OrderBy(r => r.Order));
        BuildPermissionMatrix();
        ApplyPermissionLocks();
        RenderRolesRail();
        if (_roles.Count > 0)
        {
            int safeIdx = Math.Clamp(initialRoleIndex, 0, _roles.Count - 1);
            SelectRoleInternal(_roles[safeIdx]);
        }
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
    }

    private void ApplyPermissionLocks()
    {
        NewRoleBtn.IsEnabled = _canManageRoles;
        SaveBtn.IsEnabled = _canManageRoles;
        MoveUpBtn.IsEnabled = _canManageRoles;
        MoveDownBtn.IsEnabled = _canManageRoles;
        RoleNameBox.IsReadOnly = !_canManageRoles;
        RoleDescBox.IsReadOnly = !_canManageRoles;
        SelfAssignBox.IsEnabled = _canManageRoles;
        Require2FaBox.IsEnabled = _canManageRoles;
        foreach (var (_, box) in _permChecks) box.IsEnabled = _canManageRoles;
        if (!_canManageRoles)
        {
            StatusText.Text = "只读浏览模式（具备群组身份组管理权限方可创建、修改或调序）";
        }
    }

    private void BuildPermissionMatrix()
    {
        PermissionsPanel.Children.Clear();
        _permChecks.Clear();
        foreach (var (k, label) in StandardPermissions)
        {
            var cb = new CheckBox
            {
                Content = label,
                Width = 240,
                Margin = new Avalonia.Thickness(0, 0, 12, 8)
            };
            cb.Click += OnRoleCheckChanged;
            _permChecks.Add((k, cb));
            PermissionsPanel.Children.Add(cb);
        }
    }

    private void OnRoleTextChanged(object? sender, TextChangedEventArgs e) => MarkRoleDirty();

    private void OnRoleCheckChanged(object? sender, RoutedEventArgs e) => MarkRoleDirty();

    private void MarkRoleDirty()
    {
        if (!_suppressDirty && _canManageRoles)
        {
            _isDirty = true;
        }
    }

    private void RenderRolesRail()
    {
        RolesListPanel.Children.Clear();
        foreach (GroupRoleEntry r in _roles)
        {
            bool active = ReferenceEquals(r, _selectedRole);
            var btn = new Button
            {
                Classes = { active ? "primary-btn" : "pill-btn" },
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Content = r.Name + (r.IsDefaultRole ? " [默认]" : r.HasRole ? " ✓" : string.Empty),
                Tag = r
            };
            btn.Click += async (_, _) =>
            {
                try { await TrySwitchRoleAsync(r); }
                catch (OperationCanceledException) { /* ignore */ }
                catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
            };
            RolesListPanel.Children.Add(btn);
        }
    }

    private async System.Threading.Tasks.Task TrySwitchRoleAsync(GroupRoleEntry target)
    {
        if (ReferenceEquals(target, _selectedRole)) return;
        if (_isDirty && _nav != null)
        {
            var res = await _nav.ShowAlertAsync("放弃未保存更改", "当前身份组存在尚未保存的修改，确定放弃修改并切换？", "放弃更改", true);
            if (!res.Confirmed) return;
            if (_selectedRole != null && string.IsNullOrEmpty(_selectedRole.RoleId))
            {
                _roles.Remove(_selectedRole);
            }
        }
        SelectRoleInternal(target);
    }

    private void SelectRoleInternal(GroupRoleEntry r)
    {
        _suppressDirty = true;
        try
        {
            _selectedRole = r;
            RoleNameBox.Text = r.Name;
            RoleDescBox.Text = r.Description;
            SelfAssignBox.IsChecked = r.IsSelfAssignable;
            Require2FaBox.IsChecked = r.RequiresTwoFactor;
            ManagementBox.IsChecked = r.IsManagementRole;
            RoleNameBox.IsReadOnly = !_canManageRoles || r.IsDefaultRole;
            SelfAssignBox.IsEnabled = _canManageRoles && !r.IsDefaultRole;
            SelfToggleBtn.IsEnabled = r.IsSelfAssignable && !r.IsDefaultRole && !string.IsNullOrEmpty(r.RoleId);
            SelfToggleBtn.Content = r.HasRole ? "移除自己该身份组" : "自助领取该身份组";
            MoveUpBtn.IsEnabled = _canManageRoles && !r.IsDefaultRole && _roles.IndexOf(r) > 0;
            MoveDownBtn.IsEnabled = _canManageRoles && !r.IsDefaultRole && _roles.IndexOf(r) >= 0 && _roles.IndexOf(r) < _roles.Count - 1;
            foreach (var (k, cb) in _permChecks)
            {
                cb.IsChecked = r.Permissions.Contains(k, StringComparer.OrdinalIgnoreCase) || r.Permissions.Contains("*");
            }
            _isDirty = false;
            RenderRolesRail();
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    private async void OnNewRoleClick(object? sender, RoutedEventArgs e)
    {
        if (!_canManageRoles) return;
        try
        {
            if (_isDirty && _nav != null)
            {
                var res = await _nav.ShowAlertAsync("放弃未保存更改", "当前身份组存在尚未保存的修改，确定放弃并新建身份组？", "放弃并新建", true);
                if (!res.Confirmed) return;
            }
            var r = new GroupRoleEntry { Name = "新建身份组", GroupId = _group?.GroupId ?? string.Empty, Order = _roles.Count };
            _roles.Add(r);
            SelectRoleInternal(r);
            _isDirty = true;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnMoveUpClick(object? sender, RoutedEventArgs e) => await MoveSelectedAsync(-1);
    private async void OnMoveDownClick(object? sender, RoutedEventArgs e) => await MoveSelectedAsync(+1);

    private async System.Threading.Tasks.Task MoveSelectedAsync(int delta)
    {
        if (!_canManageRoles || _main == null || _group == null || _selectedRole == null || _selectedRole.IsDefaultRole) return;
        int cur = _roles.IndexOf(_selectedRole);
        int next = cur + delta;
        if (cur < 0 || next < 0 || next >= _roles.Count || _roles[next].IsDefaultRole) return;

        var first = _roles[cur];
        var second = _roles[next];
        (_roles[cur], _roles[next]) = (_roles[next], _roles[cur]);
        (first.Order, second.Order) = (second.Order, first.Order);
        RenderRolesRail();

        if (!string.IsNullOrEmpty(first.RoleId) && !string.IsNullOrEmpty(second.RoleId))
        {
            MoveUpBtn.IsEnabled = false;
            MoveDownBtn.IsEnabled = false;
            try
            {
                var (ok1, msg1) = await _main.Cloud.SaveGroupRoleAsync(_main.CurrentConfig, _group.GroupId, first.RoleId, new { order = first.Order }, _cts.Token);
                var (ok2, msg2) = await _main.Cloud.SaveGroupRoleAsync(_main.CurrentConfig, _group.GroupId, second.RoleId, new { order = second.Order }, _cts.Token);
                if (ok1 && ok2)
                {
                    StatusText.Text = "已更新身份组优先级排序";
                    _onUpdated?.Invoke();
                }
                else
                {
                    if (ok1 && !ok2)
                    {
                        try { await _main.Cloud.SaveGroupRoleAsync(_main.CurrentConfig, _group.GroupId, first.RoleId, new { order = second.Order }, _cts.Token); }
                        catch { /* best-effort rollback */ }
                    }
                    // Rollback optimistic swap when remote persistence fails
                    (_roles[cur], _roles[next]) = (_roles[next], _roles[cur]);
                    (first.Order, second.Order) = (second.Order, first.Order);
                    RenderRolesRail();
                    StatusText.Text = string.IsNullOrWhiteSpace(msg1) ? msg2 : msg1;
                }
            }
            catch (OperationCanceledException) { /* ignore */ }
            catch (Exception ex)
            {
                (_roles[cur], _roles[next]) = (_roles[next], _roles[cur]);
                (first.Order, second.Order) = (second.Order, first.Order);
                RenderRolesRail();
                StatusText.Text = MainViewModel.FormatFriendlyError(ex);
            }
            finally
            {
                int idx = _roles.IndexOf(_selectedRole);
                MoveUpBtn.IsEnabled = _canManageRoles && !_selectedRole.IsDefaultRole && idx > 0;
                MoveDownBtn.IsEnabled = _canManageRoles && !_selectedRole.IsDefaultRole && idx >= 0 && idx < _roles.Count - 1;
            }
        }
    }

    private async void OnSelfToggleRoleClick(object? sender, RoutedEventArgs e)
    {
        if (_main?.CurrentUser == null || _group == null || _selectedRole == null || string.IsNullOrEmpty(_selectedRole.RoleId)) return;
        try
        {
            bool nextAssign = !_selectedRole.HasRole;
            var (ok, msg) = await _main.Cloud.ToggleSelfGroupRoleAsync(_main.CurrentConfig, _group.GroupId, _main.CurrentUser.UserId, _selectedRole.RoleId, nextAssign, _cts.Token);
            if (ok) { _selectedRole.HasRole = nextAssign; SelectRoleInternal(_selectedRole); _onUpdated?.Invoke(); }
            StatusText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (!_canManageRoles || _main == null || _group == null || _selectedRole == null) { Close(); return; }
        string roleName = (RoleNameBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(roleName))
        {
            StatusText.Text = "身份组名称不能为空";
            return;
        }
        SaveBtn.IsEnabled = false;
        try
        {
            var perms = _permChecks.Where(x => x.Box.IsChecked == true).Select(x => x.PermKey).ToList();
            var body = new
            {
                name = roleName,
                description = (RoleDescBox.Text ?? string.Empty).Trim(),
                isSelfAssignable = SelfAssignBox.IsChecked == true,
                requiresTwoFactor = Require2FaBox.IsChecked == true,
                order = _selectedRole.Order,
                permissions = perms
            };
            var (ok, msg) = await _main.Cloud.SaveGroupRoleAsync(
                _main.CurrentConfig,
                _group.GroupId,
                string.IsNullOrEmpty(_selectedRole.RoleId) ? null : _selectedRole.RoleId,
                body,
                _cts.Token);
            if (ok)
            {
                _isDirty = false;
                _nav?.ShowToast(msg);
                _onUpdated?.Invoke();
                Close();
            }
            else StatusText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SaveBtn.IsEnabled = _canManageRoles; }
    }
}
