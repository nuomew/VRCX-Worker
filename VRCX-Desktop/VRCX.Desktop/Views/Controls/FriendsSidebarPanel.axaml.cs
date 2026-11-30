using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class FriendsSidebarPanel : UserControl
{
    private FriendItem? _contextFriend;

    public FriendsSidebarPanel()
    {
        InitializeComponent();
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

    private void OnFriendContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is ContextMenu cm && cm.PlacementTarget is Control target && target.Tag is FriendItem friend)
        {
            _contextFriend = friend;
            foreach (MenuItem mi in cm.Items.OfType<MenuItem>())
            {
                if (string.Equals(mi.Tag as string, "toggle_fav", System.StringComparison.Ordinal))
                {
                    mi.Header = friend.IsFavorite ? "取消收藏" : "收藏好友";
                }
            }
        }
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
