using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class UserDetailPanel : UserControl
{
    public UserDetailPanel() => InitializeComponent();

    private UserDetailViewModel? Vm => DataContext as UserDetailViewModel;

    private async System.Threading.Tasks.Task CopyAndToastAsync(string? text, string toast)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard != null)
            {
                await top.Clipboard.SetTextAsync(text);
                Vm?.ShowPanelToast(toast);
            }
        }
        catch { /* ignore */ }
    }

    private void OnClearFeedbackClick(object? sender, RoutedEventArgs e) => Vm?.ClearFeedbackBanner();

    private async void OnBannerClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null) await Vm.OpenFullscreenLightboxWithUrlAsync(Vm.BannerBitmap, Vm.FullBannerUrl); }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnAvatarClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null) await Vm.OpenFullscreenLightboxWithUrlAsync(Vm.AvatarBitmap, Vm.FullAvatarUrl); }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnWorldThumbClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null) await Vm.OpenFullscreenLightboxWithUrlAsync(Vm.InstanceWorldThumbBitmap, Vm.FullInstanceWorldThumbUrl); }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnCurrentAvatarThumbClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null) await Vm.OpenFullscreenLightboxWithUrlAsync(Vm.CurrentAvatarThumbBitmap, Vm.FullCurrentAvatarThumbUrl); }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnRepresentedGroupIconClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null) await Vm.OpenFullscreenLightboxWithUrlAsync(Vm.RepresentedGroupIconBitmap, Vm.FullRepresentedGroupIconUrl); }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnRepresentedGroupBannerClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null) await Vm.OpenFullscreenLightboxWithUrlAsync(Vm.RepresentedGroupBannerBitmap, Vm.FullRepresentedGroupBannerUrl); }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnBadgeItemClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm != null && sender is Button btn && btn.Tag is UserBadgeItem badge)
            {
                await Vm.OpenFullscreenLightboxWithUrlAsync(badge.BadgeBitmap, badge.BadgeImageUrl);
            }
        }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnPlayerCardClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm != null && sender is Button btn && btn.Tag is string uid && !string.IsNullOrWhiteSpace(uid))
            {
                await Vm.NavigateToUserAsync(uid);
            }
        }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnGroupCardClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm != null && sender is Button btn && btn.Tag is UserGroupCardItem grp)
            {
                await Vm.OpenGroupDetailFromCardAsync(grp);
            }
        }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnAvatarCardClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm != null && sender is Button btn && btn.Tag is UserAvatarCardItem av)
            {
                await Vm.OpenAvatarDetailFromCardAsync(av);
            }
        }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnBioLinkClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm != null && sender is Button btn && btn.Tag is string url)
            {
                await Vm.OpenExternalUrlConfirmedAsync(url);
            }
        }
        catch { /* handled cleanly inside VM */ }
    }

    private async void OnLaunchWorldCardClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm != null && sender is Button btn && btn.Tag is string wid)
            {
                await Vm.OpenWorldDetailFromCardAsync(wid);
            }
        }
        catch { /* handled cleanly inside VM */ }
    }

    private void OnSelectFavWorldGroupClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is Button btn && btn.Tag is string grp)
        {
            Vm.SelectFavWorldGroup(grp);
        }
    }

    private void OnRequestUnfriendClick(object? sender, RoutedEventArgs e) => Vm?.RequestUnfriendConfirm();
    private async void OnCopyDisplayNameClick(object? sender, RoutedEventArgs e) => await CopyAndToastAsync(Vm?.DisplayName, "已复制玩家昵称");
    private async void OnCopyUsernameClick(object? sender, RoutedEventArgs e) => await CopyAndToastAsync(Vm?.Username, "已复制用户名");
    private async void OnCopyUserIdClick(object? sender, RoutedEventArgs e) => await CopyAndToastAsync(Vm?.UserId, "已复制玩家 ID");
    private async void OnCopyDiscordClick(object? sender, RoutedEventArgs e) => await CopyAndToastAsync(Vm?.DiscordHandle, "已复制 Discord 账号");
    private async void OnCopyProfileUrlClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null && !string.IsNullOrWhiteSpace(Vm.UserId))
        {
            await CopyAndToastAsync($"https://vrchat.com/home/user/{Uri.EscapeDataString(Vm.UserId)}", "已复制个人主页链接");
        }
    }

    private async void OnCopyRawJsonClick(object? sender, RoutedEventArgs e) => await CopyAndToastAsync(Vm?.RawJsonText, "已复制原始 JSON 数据");
}
