using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.ViewModels;

public sealed partial class UserDetailViewModel
{
    private IDialogNavigationHost? _navHost;

    public string FullBannerUrl { get; private set; } = string.Empty;
    public string FullAvatarUrl { get; private set; } = string.Empty;
    public string FullInstanceWorldThumbUrl { get; private set; } = string.Empty;
    public string FullCurrentAvatarThumbUrl { get; private set; } = string.Empty;
    public string FullRepresentedGroupIconUrl { get; private set; } = string.Empty;
    public string FullRepresentedGroupBannerUrl { get; private set; } = string.Empty;

    public void AttachNavigationHost(IDialogNavigationHost? host)
    {
        _navHost = host;
        OnPropertyChanged(nameof(ShowInlineFeedback));
    }

    private void ResetFullMediaUrls()
    {
        FullBannerUrl = string.Empty;
        FullAvatarUrl = string.Empty;
        FullInstanceWorldThumbUrl = string.Empty;
        FullCurrentAvatarThumbUrl = string.Empty;
        FullRepresentedGroupIconUrl = string.Empty;
        FullRepresentedGroupBannerUrl = string.Empty;
    }
    public void ShowPanelToast(string message, bool isError = false) => SetFeedback(message, isError);
    public void ClearFeedbackBanner() => FeedbackMessage = string.Empty;

    public Task SwitchTargetAsync(FriendItem next) => SwitchTargetFriendAsync(next);

    [RelayCommand]
    public Task OpenEditProfileAsync()
    {
        if (_navHost == null) return Task.CompletedTask;
        return _navHost.OpenEditProfileAsync(() => _ = RefreshActiveProfileAsync());
    }

    [RelayCommand]
    public Task OpenEditNoteAndMemoAsync()
    {
        if (_navHost == null) return Task.CompletedTask;
        return _navHost.OpenEditNoteAndMemoAsync(
            "user",
            UserId,
            DisplayName,
            NoteText,
            MemoText,
            (newNote, newMemo) =>
            {
                NoteText = newNote;
                MemoText = newMemo;
            });
    }

    [RelayCommand]
    public Task OpenChooseFavoriteGroupAsync()
    {
        if (_navHost == null) return ToggleFavoriteAsync();
        return _navHost.OpenChooseFavoriteGroupAsync("friend", UserId, DisplayName, fav => IsFavorite = fav);
    }

    [RelayCommand]
    public Task OpenSendBoopDialogAsync()
    {
        if (_navHost == null) return SendBoopAsync();
        return _navHost.OpenSendBoopAsync(UserId, DisplayName);
    }

    [RelayCommand]
    public Task OpenModerationReportAsync()
    {
        if (_navHost == null) return Task.CompletedTask;
        return _navHost.OpenModerationReportAsync("user", UserId, DisplayName);
    }

    [RelayCommand]
    public Task OpenModerateGroupPickerAsync()
    {
        if (_navHost == null) return Task.CompletedTask;
        return _navHost.OpenModerateGroupPickerAsync(UserId, DisplayName);
    }

    [RelayCommand]
    public Task OpenInviteGroupDialogAsync()
    {
        if (_navHost == null) return Task.CompletedTask;
        return _navHost.OpenInviteGroupAsync(null, UserId, DisplayName);
    }

    [RelayCommand]
    public Task OpenSendInviteDialogAsync()
    {
        if (_navHost == null) return InviteToMyRoomAsync();
        string loc = string.IsNullOrWhiteSpace(_main.CurrentInstanceLocation) ? Location : _main.CurrentInstanceLocation;
        string wn = string.IsNullOrWhiteSpace(_main.CurrentInstanceWorldName) ? InstanceWorldName : _main.CurrentInstanceWorldName;
        return _navHost.OpenSendInviteMessageDialogAsync(UserId, DisplayName, loc, wn, isRequestInvite: false);
    }

    [RelayCommand]
    public Task OpenSendInviteRequestDialogAsync()
    {
        if (_navHost == null) return RequestInviteAsync();
        return _navHost.OpenSendInviteMessageDialogAsync(UserId, DisplayName, Location, InstanceWorldName, isRequestInvite: true);
    }

    [RelayCommand]
    public Task OpenPreviousInstancesAsync()
    {
        if (_navHost == null) return Task.CompletedTask;
        return _navHost.OpenPreviousInstancesListAsync(PreviousInstancesMode.User, UserId, DisplayName, DisplayName);
    }

    [RelayCommand]
    public Task OpenInstanceWorldDetailAsync()
    {
        ParsedLocationInfo parsed = VrchatLocationParser.ParseLocation(Location);
        if (_navHost == null || string.IsNullOrWhiteSpace(parsed.WorldId)) return Task.CompletedTask;
        return _navHost.OpenWorldAsync(parsed.WorldId, InstanceWorldName, Location);
    }

    [RelayCommand]
    public Task OpenInstanceGroupDetailAsync()
    {
        if (_navHost == null || string.IsNullOrWhiteSpace(InstanceGroupId)) return Task.CompletedTask;
        return _navHost.OpenGroupAsync(InstanceGroupId);
    }

    [RelayCommand]
    public Task OpenInstanceAnnouncementAsync()
    {
        if (_navHost == null || !IsRealWorldInstance) return Task.CompletedTask;
        return _navHost.OpenInstanceAnnouncementAsync(Location);
    }

    [RelayCommand]
    public Task OpenInstanceCalendarLinkAsync()
    {
        if (_navHost == null || !IsRealWorldInstance) return Task.CompletedTask;
        return _navHost.OpenInstanceCalendarLinkAsync(Location, InstanceGroupId, null, () => _ = RefreshInstanceAsync());
    }

    [RelayCommand]
    public async Task RenameFriendInstanceAsync()
    {
        if (_navHost == null || !IsRealWorldInstance) return;
        PromptDialogResult res = await _navHost.ShowPromptAsync(
            "重命名房间",
            $"请输入「{InstanceWorldName}」的新房间名称（1~128 字）：",
            InstanceWorldName,
            "自定义房间名称",
            @"^.{1,128}$",
            "房间名称不能为空且不超过 128 字");
        if (!res.Confirmed) return;
        var (ok, msg) = await _cloud.RenameInstanceDisplayNameAsync(_config, Location, res.Value, GetTokenSafe());
        SetFeedback(msg, !ok);
        if (ok) await RefreshInstanceAsync();
    }

    [RelayCommand]
    public async Task CloseFriendInstanceAsync()
    {
        if (_navHost == null || !IsRealWorldInstance) return;
        AlertDialogResult res = await _navHost.ShowAlertAsync("关闭房间确认", $"确定关闭房间「{InstanceWorldName}」吗？所有成员将被移出该实例。", "确认关闭", true);
        if (!res.Confirmed) return;
        var (ok, msg) = await _cloud.CloseInstanceAsync(_config, Location, GetTokenSafe());
        SetFeedback(msg, !ok);
        if (ok) await RefreshInstanceAsync();
    }

    [RelayCommand]
    public Task OpenCurrentAvatarDetailAsync()
    {
        if (_navHost == null || string.IsNullOrWhiteSpace(CurrentAvatarId)) return Task.CompletedTask;
        return _navHost.OpenAvatarAsync(CurrentAvatarId, CurrentAvatarTitle);
    }

    [RelayCommand]
    public Task OpenRepresentedGroupDetailAsync()
    {
        if (_navHost == null || string.IsNullOrWhiteSpace(RepresentedGroupId)) return Task.CompletedTask;
        return _navHost.OpenGroupAsync(RepresentedGroupId, RepresentedGroupName);
    }

    [RelayCommand]
    public Task OpenHomeWorldDetailAsync()
    {
        if (_navHost == null || string.IsNullOrWhiteSpace(HomeWorldId)) return Task.CompletedTask;
        return _navHost.OpenWorldAsync(HomeWorldId, HomeWorldName);
    }

    [RelayCommand]
    public async Task ResetHomeWorldAsync()
    {
        if (_navHost == null || !IsSelf) return;
        AlertDialogResult res = await _navHost.ShowAlertAsync("重置出生点", "确定将默认出生点（主世界）重置为 VRChat 系统默认大厅？", "确认重置", true);
        if (!res.Confirmed) return;
        var (ok, msg) = await _cloud.UpdateCurrentUserAsync(_config, UserId, new { homeLocation = string.Empty }, GetTokenSafe());
        if (ok) HomeWorldName = string.Empty;
        SetFeedback(ok ? "出生点已恢复系统默认" : msg, !ok);
    }

    public Task OpenWorldDetailFromCardAsync(string? worldId)
    {
        if (_navHost == null || string.IsNullOrWhiteSpace(worldId))
        {
            LaunchWorldById(worldId);
            return Task.CompletedTask;
        }
        return _navHost.OpenWorldAsync(worldId);
    }

    public Task OpenGroupDetailFromCardAsync(UserGroupCardItem? grp)
    {
        if (_navHost == null || grp == null || string.IsNullOrWhiteSpace(grp.GroupId)) return Task.CompletedTask;
        return _navHost.OpenGroupAsync(grp.GroupId, grp.Name);
    }

    public Task OpenAvatarDetailFromCardAsync(UserAvatarCardItem? av)
    {
        if (_navHost == null || av == null || string.IsNullOrWhiteSpace(av.AvatarId)) return Task.CompletedTask;
        return _navHost.OpenAvatarAsync(av.AvatarId, av.Name);
    }

    public Task OpenExternalUrlConfirmedAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return Task.CompletedTask;
        if (_navHost == null) { OpenExternalUrl(url); return Task.CompletedTask; }
        return _navHost.OpenExternalLinkAsync(url);
    }

    public Task OpenFullscreenLightboxWithUrlAsync(Avalonia.Media.Imaging.Bitmap? bmp, string? url = null)
    {
        if (_navHost == null) { OpenLightbox(bmp); return Task.CompletedTask; }
        return _navHost.OpenFullscreenPreviewAsync(bmp, url);
    }
}
