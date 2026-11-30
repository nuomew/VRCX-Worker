using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Pages;

public sealed partial class ExploreManagePagesView : UserControl
{
    public ExploreManagePagesView()
    {
        InitializeComponent();
    }

    private void OnSearchTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string kind && DataContext is MainViewModel vm)
        {
            vm.SearchKind = kind;
        }
    }

    private async void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            e.Handled = true;
            try { await vm.ExecuteSearchAsync(); }
            catch (Exception ex) { vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
        }
    }

    private void OnSearchResultClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is SearchResultCard card && DataContext is MainViewModel vm)
        {
            if (card.IsUser)
            {
                FriendItem? match = vm.AllFriends.FirstOrDefault(f => string.Equals(f.UserId, card.Id, StringComparison.OrdinalIgnoreCase));
                vm.OpenUserDetail(match ?? new FriendItem
                {
                    UserId = card.Id,
                    DisplayName = card.Name,
                    TrustRank = card.Subtitle,
                    TrustColorHex = card.TrustColorHex,
                    Bio = card.Extra,
                    AvatarThumbnailUrl = card.ThumbnailUrl,
                    AvatarBitmap = card.ThumbnailBitmap
                });
            }
            else if (card.IsWorld && card.Id.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
            {
                vm.OpenWorldDetail(card.Id, card.Name);
            }
            else if (card.IsAvatar && card.Id.StartsWith("avtr_", StringComparison.OrdinalIgnoreCase))
            {
                vm.OpenAvatarDetail(card.Id, card.Name);
            }
            else if (card.IsGroup || card.Id.StartsWith("grp_", StringComparison.OrdinalIgnoreCase))
            {
                vm.OpenGroupDetail(card.Id, card.Name);
            }
            else if (card.IsListing)
            {
                vm.OpenListingDetail(card);
            }
            else
            {
                vm.GlobalStatusMessage = $"已选中：{card.Name}（{card.Id}）";
            }
        }
    }

    private void OnSelectFavoriteGroupClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FavoriteGroupSummary grp && DataContext is MainViewModel vm)
        {
            vm.SelectedFavoriteGroupKey = grp.Key;
        }
    }

    private void OnFavoriteCardActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is FavoriteCardItem item && DataContext is MainViewModel vm)
        {
            if (item.IsWorld && item.TargetId.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
            {
                vm.OpenWorldDetail(item.TargetId, item.Name);
            }
            else if (item.IsAvatar && item.TargetId.StartsWith("avtr_", StringComparison.OrdinalIgnoreCase))
            {
                vm.OpenAvatarDetail(item.TargetId, item.Name);
            }
            else if (item.IsFriend)
            {
                FriendItem? match = vm.AllFriends.FirstOrDefault(f => string.Equals(f.UserId, item.TargetId, StringComparison.OrdinalIgnoreCase));
                vm.OpenUserDetail(match ?? new FriendItem { UserId = item.TargetId, DisplayName = item.Name });
            }
            else if (item.TargetId.StartsWith("grp_", StringComparison.OrdinalIgnoreCase))
            {
                vm.OpenGroupDetail(item.TargetId, item.Name);
            }
        }
    }

    private void OnAvatarViewModeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string mode && DataContext is MainViewModel vm)
        {
            vm.MyAvatarsViewMode = mode;
        }
    }

    private void OnAvatarVisibilityClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string vis && DataContext is MainViewModel vm)
        {
            vm.AvatarVisibilityFilter = vis;
        }
    }

    private void OnAvatarPlatformClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string plat && DataContext is MainViewModel vm)
        {
            vm.AvatarPlatformFilter = plat;
        }
    }

    private void OnInspectAvatarClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is AvatarCardItem avMenu && DataContext is MainViewModel vmMenu)
        {
            vmMenu.OpenAvatarDetail(avMenu.Id, avMenu.Name);
            return;
        }
        if (sender is Button btn && btn.Tag is AvatarCardItem av && DataContext is MainViewModel vm)
        {
            vm.OpenAvatarDetail(av.Id, av.Name);
        }
    }

    private void OnSelectAvatarClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is AvatarCardItem avMenu && DataContext is MainViewModel vmMenu)
        {
            vmMenu.RequestSelectAvatarWithConfirm(avMenu);
            return;
        }
        if (sender is Button btn && btn.Tag is AvatarCardItem av && DataContext is MainViewModel vm)
        {
            e.Handled = true;
            vm.RequestSelectAvatarWithConfirm(av);
        }
    }

    private async void OnCopyUserIdClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string userId && !string.IsNullOrWhiteSpace(userId))
        {
            try
            {
                var top = TopLevel.GetTopLevel(this);
                if (top?.Clipboard != null)
                {
                    await top.Clipboard.SetTextAsync(userId);
                    if (DataContext is MainViewModel vm) vm.GlobalStatusMessage = $"已复制玩家编号：{userId}";
                }
            }
            catch (Exception ex)
            {
                if (DataContext is MainViewModel vm) vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex);
            }
        }
    }
}
