using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class FriendsSidebarPanel : UserControl
{
    private FriendItem? _contextFriend;
    private ContextMenu? _sharedFriendContextMenu;
    private MenuItem? _ctxJoinItem;
    private MenuItem? _ctxSelfInviteItem;
    private MenuItem? _ctxRequestInviteItem;
    private MenuItem? _ctxToggleFavItem;

    public FriendsSidebarPanel()
    {
        InitializeComponent();
        DetachedFromVisualTree += OnPanelDetachedFromVisualTree;
    }

    private void OnPanelDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_sharedFriendContextMenu is { IsOpen: true })
        {
            _sharedFriendContextMenu.Close();
        }
        _contextFriend = null;
    }

    private void OnFriendRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FriendItem friend && DataContext is MainViewModel vm)
        {
            vm.OpenUserDetail(friend);
        }
    }

    private void OnGroupRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string location && DataContext is MainViewModel vm)
        {
            var parsed = VRCX.Desktop.Shared.VrchatLocationParser.ParseLocation(location);
            ActiveGroupInstanceItem? item = btn.DataContext as ActiveGroupInstanceItem;
            if (!string.IsNullOrWhiteSpace(parsed.WorldId))
            {
                vm.OpenWorldDetail(parsed.WorldId, item?.WorldName, location);
            }
            else if (item != null && !string.IsNullOrWhiteSpace(item.GroupId))
            {
                vm.OpenGroupDetail(item.GroupId, item.GroupName);
            }
            else
            {
                vm.LaunchWorldLocation(location);
            }
        }
    }

    private void OnClearFilterClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.FriendFilterText = string.Empty;
        }
    }

    private void OnFriendRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control target || target.Tag is not FriendItem friend) return;
        _contextFriend = friend;
        ContextMenu menu = EnsureSharedFriendContextMenu();
        // Avalonia ContextMenu.Open() short-circuits when IsOpen is already true; close first so A -> B switching always retargets.
        if (menu.IsOpen)
        {
            menu.Close();
        }
        if (_ctxJoinItem != null) _ctxJoinItem.IsVisible = friend.IsRealWorldLocation;
        if (_ctxSelfInviteItem != null) _ctxSelfInviteItem.IsVisible = friend.CanInviteSelfToInstance;
        if (_ctxRequestInviteItem != null) _ctxRequestInviteItem.IsVisible = friend.IsOnline;
        if (_ctxToggleFavItem != null) _ctxToggleFavItem.Header = friend.IsFavorite ? "取消收藏" : "收藏好友";
        bool isPointer = e.TryGetPosition(null, out _);
        menu.Placement = isPointer ? PlacementMode.Pointer : PlacementMode.Bottom;
        menu.Open(target);
        e.Handled = true;
    }

    private ContextMenu EnsureSharedFriendContextMenu()
    {
        if (_sharedFriendContextMenu != null) return _sharedFriendContextMenu;

        MenuItem MakeItem(string header, string tag)
        {
            var mi = new MenuItem { Header = header, Tag = tag };
            mi.Click += OnFriendCtxActionClick;
            return mi;
        }

        _ctxJoinItem = MakeItem("在 VRChat 中加入房间", "join");
        _ctxSelfInviteItem = MakeItem("邀请自己前往该房间", "self_invite");
        _ctxRequestInviteItem = MakeItem("发送加入申请", "request_invite");
        _ctxToggleFavItem = MakeItem("收藏好友", "toggle_fav");

        var menu = new ContextMenu();
        menu.Items.Add(MakeItem("查看用户资料", "profile"));
        menu.Items.Add(new Separator());
        menu.Items.Add(_ctxJoinItem);
        menu.Items.Add(_ctxSelfInviteItem);
        menu.Items.Add(_ctxRequestInviteItem);
        menu.Items.Add(MakeItem("发送邀请到当前房间", "invite"));
        menu.Items.Add(MakeItem("发送戳一戳", "boop"));
        menu.Items.Add(new Separator());
        menu.Items.Add(_ctxToggleFavItem);
        menu.Items.Add(MakeItem("复制昵称", "copy_name"));
        menu.Items.Add(MakeItem("复制玩家编号", "copy_id"));
        _sharedFriendContextMenu = menu;
        return menu;
    }

    private async void OnFriendCtxActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || DataContext is not MainViewModel vm) return;
        FriendItem? friend = _contextFriend;
        if (friend == null && mi.DataContext is FriendItem df) friend = df;
        if (friend == null) return;

        try
        {
            string action = mi.Tag as string ?? string.Empty;
            switch (action)
            {
                case "profile":
                    vm.OpenUserDetail(friend);
                    break;
                case "join":
                    vm.JoinFriendInstance(friend);
                    break;
                case "self_invite":
                    await vm.SelfInviteToLocationAsync(friend.Location);
                    break;
                case "request_invite":
                    await vm.RequestInviteFriendAsync(friend);
                    break;
                case "invite":
                    await vm.InviteFriendToCurrentAsync(friend);
                    break;
                case "boop":
                    await vm.SendBoopFriendAsync(friend);
                    break;
                case "toggle_fav":
                    await vm.ToggleFavoriteFriendAsync(friend);
                    break;
                case "copy_name":
                    await CopyTextAsync(friend.DisplayName, vm, $"已复制昵称：{friend.DisplayName}");
                    break;
                case "copy_id":
                    await CopyTextAsync(friend.UserId, vm, $"已复制玩家编号：{friend.UserId}");
                    break;
            }
        }
        catch (System.Exception ex)
        {
            vm.HandleCloudOrGeneralError(ex);
        }
    }

    private void OnWorldCtxInspectClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string location && DataContext is MainViewModel vm)
        {
            var parsed = VRCX.Desktop.Shared.VrchatLocationParser.ParseLocation(location);
            if (!string.IsNullOrWhiteSpace(parsed.WorldId))
            {
                string? worldName = (mi.DataContext as WorldLocationGroup)?.WorldName
                                    ?? (mi.DataContext as ActiveGroupInstanceItem)?.WorldName;
                vm.OpenWorldDetail(parsed.WorldId, worldName, location);
            }
        }
    }

    private void OnGroupCtxInspectClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && DataContext is MainViewModel vm)
        {
            if (mi.Tag is ActiveGroupInstanceItem item && !string.IsNullOrWhiteSpace(item.GroupId))
            {
                vm.OpenGroupDetail(item.GroupId, item.GroupName);
            }
            else if (mi.Tag is string gid && !string.IsNullOrWhiteSpace(gid))
            {
                vm.OpenGroupDetail(gid);
            }
        }
    }

    private void OnWorldCtxJoinClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string location && DataContext is MainViewModel vm)
        {
            vm.LaunchWorldLocation(location);
        }
    }

    private async void OnWorldCtxSelfInviteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string location && DataContext is MainViewModel vm)
        {
            try { await vm.SelfInviteToLocationAsync(location); }
            catch (System.Exception ex) { vm.HandleCloudOrGeneralError(ex); }
        }
    }

    private async void OnWorldCtxCopyClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string location && DataContext is MainViewModel vm)
        {
            try { await CopyTextAsync(location, vm, "已复制房间位置字符串"); }
            catch (System.Exception ex) { vm.HandleCloudOrGeneralError(ex); }
        }
    }

    private async System.Threading.Tasks.Task CopyTextAsync(string? text, MainViewModel vm, string notice)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
        {
            await clipboard.SetTextAsync(text);
            vm.GlobalStatusMessage = notice;
        }
    }
}
