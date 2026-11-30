using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Pages;

public sealed partial class CoreSocialPagesView : UserControl
{
    public CoreSocialPagesView()
    {
        InitializeComponent();
    }

    private void OnLocationSegmentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string seg && DataContext is MainViewModel vm)
        {
            vm.FriendsLocationSegment = seg;
        }
    }

    private void OnFriendItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FriendItem f && DataContext is MainViewModel vm)
        {
            vm.OpenUserDetail(f);
        }
    }

    private void OnSameInstanceWorldClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is WorldLocationGroup grp && DataContext is MainViewModel vm && !string.IsNullOrWhiteSpace(grp.WorldId))
        {
            vm.OpenWorldDetail(grp.WorldId, grp.WorldName, grp.Location);
        }
    }

    private void OnFriendGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (FriendsDataGrid.SelectedItem is FriendItem f && DataContext is MainViewModel vm)
        {
            vm.OpenUserDetail(f);
        }
    }

    private void OnFeedExpandRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FeedEntryItem entry && DataContext is MainViewModel vm)
        {
            vm.SelectedFeedDetail = ReferenceEquals(vm.SelectedFeedDetail, entry) ? null : entry;
        }
    }

    private void OnFeedGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (FeedDataGrid.SelectedItem is FeedEntryItem entry && DataContext is MainViewModel vm)
        {
            FriendItem? match = vm.AllFriends.FirstOrDefault(f => string.Equals(f.UserId, entry.UserId, StringComparison.OrdinalIgnoreCase));
            vm.OpenUserDetail(match ?? new FriendItem { UserId = entry.UserId, DisplayName = entry.DisplayName, WorldName = entry.WorldName, Location = entry.Location });
        }
    }

    private void OnPlayerGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (PlayerListGrid.SelectedItem is InstancePlayerItem p && DataContext is MainViewModel vm)
        {
            FriendItem? match = vm.AllFriends.FirstOrDefault(f => string.Equals(f.UserId, p.UserId, StringComparison.OrdinalIgnoreCase));
            vm.OpenUserDetail(match ?? new FriendItem { UserId = p.UserId, DisplayName = p.DisplayName, TrustRank = p.TrustRank, TrustColorHex = p.TrustColorHex, Memo = p.Memo });
        }
    }

    private void OnToggleFeedVipClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.FeedVipOnly = !vm.FeedVipOnly;
    }

    private void OnGameLogViewModeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string mode && DataContext is MainViewModel vm)
        {
            vm.GameLogViewMode = mode;
        }
    }

    private void OnToggleGameLogVipClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.GameLogVipOnly = !vm.GameLogVipOnly;
    }

    private void OnToggleFriendListVipClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.FriendListVipOnly = !vm.FriendListVipOnly;
    }
}
