using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Shared;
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
            vm.ToggleFeedRowExpand(entry);
        }
    }

    private void OnFeedUserClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FeedEntryItem entry && DataContext is MainViewModel vm)
        {
            if (string.IsNullOrWhiteSpace(entry.UserId)) return;
            FriendItem? match = vm.AllFriends.FirstOrDefault(f => string.Equals(f.UserId, entry.UserId, StringComparison.OrdinalIgnoreCase));
            vm.OpenUserDetail(match ?? new FriendItem { UserId = entry.UserId, DisplayName = entry.DisplayName, WorldName = entry.WorldName, Location = entry.Location });
        }
    }

    private void OnClearFeedDateFilterClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.ClearFeedDateFilter();
        }
        FeedDateFilterBtn?.Flyout?.Hide();
    }

    private void OnApplyFeedDateFilterClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.TryApplyFeedDateFilter())
        {
            FeedDateFilterBtn?.Flyout?.Hide();
        }
    }

    private async void OnFeedPreviousAvatarImageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FeedEntryItem entry && DataContext is MainViewModel vm && vm.DialogHost != null)
        {
            string url = !string.IsNullOrWhiteSpace(entry.PreviousCurrentAvatarImageUrl)
                ? entry.PreviousCurrentAvatarImageUrl
                : entry.PreviousCurrentAvatarThumbnailImageUrl;
            if (entry.PreviousAvatarBitmap == null && string.IsNullOrWhiteSpace(url)) return;
            try { await vm.DialogHost.OpenFullscreenPreviewAsync(entry.PreviousAvatarBitmap, url); }
            catch { /* ignore */ }
        }
    }

    private async void OnFeedCurrentAvatarImageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FeedEntryItem entry && DataContext is MainViewModel vm && vm.DialogHost != null)
        {
            string url = !string.IsNullOrWhiteSpace(entry.CurrentAvatarImageUrl)
                ? entry.CurrentAvatarImageUrl
                : entry.CurrentAvatarThumbnailImageUrl;
            if (entry.CurrentAvatarBitmap == null && string.IsNullOrWhiteSpace(url)) return;
            try { await vm.DialogHost.OpenFullscreenPreviewAsync(entry.CurrentAvatarBitmap, url); }
            catch { /* ignore */ }
        }
    }

    private async void OnFeedBioLinkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url && !string.IsNullOrWhiteSpace(url) &&
            DataContext is MainViewModel vm && vm.DialogHost != null)
        {
            try { await vm.DialogHost.OpenExternalLinkAsync(url); }
            catch { /* ignore */ }
        }
    }

    private void OnFeedLocationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FeedEntryItem entry && DataContext is MainViewModel vm)
        {
            var parsed = VrchatLocationParser.ParseLocation(entry.Location);
            if (!string.IsNullOrWhiteSpace(parsed.WorldId))
            {
                vm.OpenWorldDetail(parsed.WorldId, entry.WorldName, entry.Location);
            }
        }
    }

    private void OnFeedPreviousLocationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FeedEntryItem entry && DataContext is MainViewModel vm)
        {
            var parsed = VrchatLocationParser.ParseLocation(entry.PreviousLocation);
            if (!string.IsNullOrWhiteSpace(parsed.WorldId))
            {
                vm.OpenWorldDetail(parsed.WorldId, entry.PreviousWorldName, entry.PreviousLocation);
            }
        }
    }

    private void OnFeedSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            e.Handled = true;
            vm.TriggerImmediateFeedSearch();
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
