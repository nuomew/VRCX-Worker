using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using VRCX.Desktop.Models;
using VRCX.Desktop.Shared;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Pages;

public sealed partial class CoreSocialPagesView : UserControl
{
    private MainViewModel? _subscribedVm;
    private FriendItem? _contextFriend;
    private InstancePlayerItem? _pressedPlayerRow;

    public CoreSocialPagesView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => SubscribePaginationScrollHandlers();
        AttachedToVisualTree += (_, _) => SubscribePaginationScrollHandlers();
        DetachedFromVisualTree += (_, _) => UnsubscribePaginationScrollHandlers();
    }

    private void SubscribePaginationScrollHandlers()
    {
        UnsubscribePaginationScrollHandlers();
        if (DataContext is MainViewModel vm)
        {
            _subscribedVm = vm;
            if (vm.FeedPagination != null) vm.FeedPagination.RequestScrollTableToTop += OnFeedScrollToTop;
            if (vm.GameLogPagination != null) vm.GameLogPagination.RequestScrollTableToTop += OnGameLogScrollToTop;
        }
    }

    private void UnsubscribePaginationScrollHandlers()
    {
        if (_subscribedVm != null)
        {
            if (_subscribedVm.FeedPagination != null) _subscribedVm.FeedPagination.RequestScrollTableToTop -= OnFeedScrollToTop;
            if (_subscribedVm.GameLogPagination != null) _subscribedVm.GameLogPagination.RequestScrollTableToTop -= OnGameLogScrollToTop;
            _subscribedVm = null;
        }
    }

    private void OnFeedScrollToTop() => FeedTableScrollViewer?.ScrollToHome();
    private void OnGameLogScrollToTop() => GameLogTableScrollViewer?.ScrollToHome();

    // ── Friends Locations Handlers ──

    private void OnFriendCardContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is ContextMenu cm && cm.PlacementTarget is Control target && target.Tag is FriendItem friend)
        {
            _contextFriend = friend;
            foreach (MenuItem mi in cm.Items.OfType<MenuItem>())
            {
                if (string.Equals(mi.Tag as string, "toggle_fav", StringComparison.Ordinal))
                {
                    mi.Header = friend.IsFavorite ? "取消收藏" : "收藏好友";
                }
            }
        }
    }

    private async void OnFriendCardCtxActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || DataContext is not MainViewModel vm) return;
        FriendItem? friend = _contextFriend ?? (mi.DataContext as FriendItem);
        if (friend == null) return;
        try
        {
            switch (mi.Tag as string ?? string.Empty)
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
                    await CopyTextToClipboardAsync(friend.DisplayName, vm, $"已复制昵称：{friend.DisplayName}");
                    break;
                case "copy_id":
                    await CopyTextToClipboardAsync(friend.UserId, vm, $"已复制玩家编号：{friend.UserId}");
                    break;
            }
        }
        catch (Exception ex)
        {
            vm.HandleCloudOrGeneralError(ex);
        }
    }

    private async Task CopyTextToClipboardAsync(string text, MainViewModel vm, string toast)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
        {
            await clipboard.SetTextAsync(text);
            vm.GlobalStatusMessage = toast;
        }
    }

    private void OnFriendsLocationViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm && e.NewSize.Width > 0)
        {
            vm.UpdateFriendsLocationViewportWidth(e.NewSize.Width);
        }
    }

    private void OnLocationSegmentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string seg && DataContext is MainViewModel vm)
        {
            vm.FriendsLocationSegment = seg;
        }
    }

    private void OnFriendCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // Do not swallow clicks on nested interactive buttons (such as the world location link)
        if (e.Source is Avalonia.Visual v && v.FindAncestorOfType<Button>(includeSelf: true) != null) return;
        if (sender is Border border && border.Tag is FriendItem f && DataContext is MainViewModel vm)
        {
            vm.OpenUserDetail(f);
        }
    }

    private void OnFriendCardLocationClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is FriendItem f && DataContext is MainViewModel vm)
        {
            ParsedLocationInfo parsed = f.ParsedLocation;
            if (!string.IsNullOrWhiteSpace(parsed.WorldId))
            {
                vm.OpenWorldDetail(parsed.WorldId, f.WorldName, f.Location);
            }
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

    private void OnFavoriteLocationGroupHeaderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FriendsLocationFavoriteGroup grp && DataContext is MainViewModel vm)
        {
            vm.ToggleFavoriteLocationGroupCollapse(grp);
        }
    }

    // ── Feed Handlers ──

    private void OnFeedTableContainerSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm && e.NewSize.Height > 0)
        {
            vm.UpdateFeedTableViewportHeight(e.NewSize.Height);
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
            OpenUserFromIdOrName(vm, entry.UserId, entry.DisplayName, entry.WorldName, entry.Location);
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

    private void OnToggleFeedVipClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.FeedVipOnly = !vm.FeedVipOnly;
    }

    // ── GameLog Handlers (Sessions + Table) ──

    private void OnGameLogTableContainerSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm && e.NewSize.Height > 0)
        {
            vm.UpdateGameLogTableViewportHeight(e.NewSize.Height);
        }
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

    private void OnClearGameLogDateFilterClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.ClearGameLogDateFilter();
        }
        GameLogDateFilterBtn?.Flyout?.Hide();
    }

    private void OnApplyGameLogDateFilterClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.TryApplyGameLogDateFilter())
        {
            GameLogDateFilterBtn?.Flyout?.Hide();
        }
    }

    private async void OnGameLogQuickAnchorClick(object? sender, RoutedEventArgs e)
    {
        GameLogDateFilterBtn?.Flyout?.Hide();
        if (sender is Button btn && btn.Tag is string hoursText && DataContext is MainViewModel vm)
        {
            try { await vm.JumpGameLogSessionsAnchorAsync(hoursText); }
            catch (Exception ex) { vm.HandleCloudOrGeneralError(ex); }
        }
    }

    private void OnGameLogSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            e.Handled = true;
            vm.TriggerImmediateGameLogSearch();
        }
    }

    private void OnGameLogSessionHeaderToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GameLogSessionGroup grp && grp.HasEvents)
        {
            grp.IsCollapsed = !grp.IsCollapsed;
        }
    }

    private void OnGameLogSessionLocationClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is GameLogSessionGroup grp && DataContext is MainViewModel vm)
        {
            ParsedLocationInfo parsed = VrchatLocationParser.ParseLocation(grp.Location);
            string wid = !string.IsNullOrWhiteSpace(parsed.WorldId) ? parsed.WorldId : grp.WorldId;
            if (!string.IsNullOrWhiteSpace(wid))
            {
                vm.OpenWorldDetail(wid, grp.WorldName, grp.Location);
            }
        }
    }

    private void OnGameLogSessionGroupToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GameLogSessionEventItem ev)
        {
            ev.IsExpanded = !ev.IsExpanded;
        }
    }

    private void OnGameLogSessionMemberClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GameLogSessionMemberItem member && DataContext is MainViewModel vm)
        {
            OpenUserFromIdOrName(vm, member.UserId, member.DisplayName, string.Empty, string.Empty);
        }
    }

    private void OnGameLogSessionEventUserClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GameLogSessionEventItem ev && DataContext is MainViewModel vm)
        {
            OpenUserFromIdOrName(vm, ev.UserId, ev.DisplayName, string.Empty, ev.Location);
        }
    }

    private async void OnGameLogSessionVideoLinkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GameLogSessionEventItem ev &&
            !string.IsNullOrWhiteSpace(ev.VideoUrl) &&
            DataContext is MainViewModel vm && vm.DialogHost != null)
        {
            try { await vm.DialogHost.OpenExternalLinkAsync(ev.VideoUrl); }
            catch { /* ignore */ }
        }
    }

    private void OnGameLogTableUserClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GameLogRowItem row && DataContext is MainViewModel vm)
        {
            OpenUserFromIdOrName(vm, row.UserId, row.DisplayName, row.WorldName, row.Location);
        }
    }

    private void OnGameLogTableLocationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GameLogRowItem row && DataContext is MainViewModel vm)
        {
            ParsedLocationInfo parsed = VrchatLocationParser.ParseLocation(row.Location);
            string wid = !string.IsNullOrWhiteSpace(parsed.WorldId) ? parsed.WorldId : row.WorldId;
            if (!string.IsNullOrWhiteSpace(wid))
            {
                vm.OpenWorldDetail(wid, row.WorldName, row.Location);
            }
        }
    }

    private async void OnGameLogTableExternalUrlClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url && !string.IsNullOrWhiteSpace(url) &&
            DataContext is MainViewModel vm && vm.DialogHost != null)
        {
            try { await vm.DialogHost.OpenExternalLinkAsync(url); }
            catch { /* ignore */ }
        }
    }

    // ── PlayerList & FriendList Handlers ──

    private void OnFriendGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (FriendsDataGrid.SelectedItem is FriendItem f && DataContext is MainViewModel vm)
        {
            vm.OpenUserDetail(f);
        }
    }

    private void OnPlayerRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressedPlayerRow = null;
        if (e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // Let nested bio-link buttons handle their own click without triggering user profile dialog
        if (e.Source is Avalonia.Visual v && v.FindAncestorOfType<Button>(includeSelf: true) != null) return;
        if (sender is Border border && border.Tag is InstancePlayerItem player)
        {
            _pressedPlayerRow = player;
        }
    }

    private void OnPlayerRowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        InstancePlayerItem? pressed = _pressedPlayerRow;
        _pressedPlayerRow = null;
        if (e.Handled || pressed == null || e.InitialPressMouseButton != MouseButton.Left) return;
        if (e.Source is Avalonia.Visual v && v.FindAncestorOfType<Button>(includeSelf: true) != null) return;
        if (sender is Border border && ReferenceEquals(border.Tag, pressed) && DataContext is MainViewModel vm)
        {
            Avalonia.Point pt = e.GetPosition(border);
            if (pt.X >= 0 && pt.Y >= 0 && pt.X <= border.Bounds.Width && pt.Y <= border.Bounds.Height)
            {
                e.Handled = true;
                vm.OpenInstancePlayerProfile(pressed);
            }
        }
    }

    private void OnPlayerListSortClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string col && DataContext is MainViewModel vm)
        {
            vm.TogglePlayerListSort(col);
        }
    }

    private async void OnPlayerListWorldThumbClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            try { await vm.OpenCurrentInstanceWorldImagePreviewAsync(); }
            catch { /* ignore */ }
        }
    }

    private async void OnPlayerBioLinkClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is string url && !string.IsNullOrWhiteSpace(url) &&
            DataContext is MainViewModel vm && vm.DialogHost != null)
        {
            try { await vm.DialogHost.OpenExternalLinkAsync(url); }
            catch { /* ignore */ }
        }
    }

    private void OnToggleFriendListVipClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.FriendListVipOnly = !vm.FriendListVipOnly;
    }

    private static void OpenUserFromIdOrName(MainViewModel vm, string? userId, string? displayName, string? worldName, string? location)
    {
        if (string.IsNullOrWhiteSpace(userId) && string.IsNullOrWhiteSpace(displayName)) return;
        FriendItem? match = !string.IsNullOrWhiteSpace(userId)
            ? vm.AllFriends.FirstOrDefault(f => string.Equals(f.UserId, userId, StringComparison.OrdinalIgnoreCase))
            : vm.AllFriends.FirstOrDefault(f => string.Equals(f.DisplayName, displayName, StringComparison.OrdinalIgnoreCase));
        if (match != null)
        {
            vm.OpenUserDetail(match);
            return;
        }
        if (!string.IsNullOrWhiteSpace(userId))
        {
            vm.OpenUserDetail(new FriendItem
            {
                UserId = userId,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? userId : displayName,
                WorldName = worldName ?? string.Empty,
                Location = location ?? string.Empty
            });
        }
    }
}
