using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Dialogs;

namespace VRCX.Desktop.Services;

/// <summary>
/// Central Avalonia coordinator implementing <see cref="IDialogNavigationHost"/> for Batch 1:
/// - Owns the single shared multi-type <see cref="MainDialogWindow"/> + <see cref="MainDialogViewModel"/>
/// - Tracks active modal Window ownership for multi-level nested dialogs (Level 2 & Level 3)
/// - Synchronizes cascade-closing groups and routes toasts to whichever surface is foregrounded
/// </summary>
public sealed class DialogCoordinator : IDialogNavigationHost
{
    private readonly Window _mainWindow;
    private readonly MainViewModel _mainVm;
    private readonly List<Window> _modalOwners = new();
    private readonly DialogNavigationStack _fallbackCascadeStack = new();

    private MainDialogWindow? _mainDialogWindow;
    private MainDialogViewModel? _mainDialogVm;

    public DialogCoordinator(Window mainWindow, MainViewModel mainVm)
    {
        _mainWindow = mainWindow ?? throw new ArgumentNullException(nameof(mainWindow));
        _mainVm = mainVm ?? throw new ArgumentNullException(nameof(mainVm));
    }

    public DialogNavigationStack? ActiveStack => _mainDialogVm?.Stack;
    public DialogNavigationStack ActiveCascadeStack => _mainDialogVm?.Stack ?? _fallbackCascadeStack;

    public void ShowToast(string message, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_mainDialogVm != null && _mainDialogWindow != null && _mainDialogWindow.IsVisible)
            {
                _mainDialogVm.ShowToast(message, isError);
            }
            _mainVm.ShowWorkspaceToast(message, isError);
            if (!isError) _mainVm.GlobalStatusMessage = message;
        });
    }

    public Task OpenUserAsync(FriendItem friend, bool resetStack = false)
    {
        if (friend == null || string.IsNullOrWhiteSpace(friend.UserId)) return Task.CompletedTask;
        return OpenStackEntryAsync(new DialogNavEntry(
            DialogNavKind.User,
            friend.UserId,
            string.IsNullOrWhiteSpace(friend.DisplayName) ? friend.UserId : friend.DisplayName,
            Payload: friend), resetStack);
    }

    public Task OpenUserByIdAsync(string userId, string? displayName = null, bool resetStack = false)
    {
        if (string.IsNullOrWhiteSpace(userId)) return Task.CompletedTask;
        string cleanId = userId.Trim();
        return OpenStackEntryAsync(new DialogNavEntry(
            DialogNavKind.User,
            cleanId,
            string.IsNullOrWhiteSpace(displayName) ? cleanId : displayName.Trim()), resetStack);
    }

    public Task OpenWorldAsync(string worldId, string? worldName = null, string? priorityLocation = null, bool resetStack = false)
    {
        if (string.IsNullOrWhiteSpace(worldId)) return Task.CompletedTask;
        string cleanId = worldId.Trim();
        return OpenStackEntryAsync(new DialogNavEntry(
            DialogNavKind.World,
            cleanId,
            string.IsNullOrWhiteSpace(worldName) ? cleanId : worldName.Trim(),
            Payload: priorityLocation), resetStack);
    }

    public Task OpenAvatarAsync(string avatarId, string? avatarName = null, bool resetStack = false)
    {
        if (string.IsNullOrWhiteSpace(avatarId)) return Task.CompletedTask;
        string cleanId = avatarId.Trim();
        return OpenStackEntryAsync(new DialogNavEntry(
            DialogNavKind.Avatar,
            cleanId,
            string.IsNullOrWhiteSpace(avatarName) ? cleanId : avatarName.Trim()), resetStack);
    }

    public Task OpenGroupAsync(string groupId, string? groupName = null, bool resetStack = false)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return Task.CompletedTask;
        string cleanId = groupId.Trim();
        return OpenStackEntryAsync(new DialogNavEntry(
            DialogNavKind.Group,
            cleanId,
            string.IsNullOrWhiteSpace(groupName) ? cleanId : groupName.Trim()), resetStack);
    }

    public Task OpenPreviousInstancesListAsync(PreviousInstancesMode mode, string targetId, string title, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return Task.CompletedTask;
        string label = string.IsNullOrWhiteSpace(title) ? targetId.Trim() : $"{title.Trim()} · 曾加入";
        return OpenStackEntryAsync(new DialogNavEntry(
            DialogNavKind.PreviousInstancesList,
            targetId.Trim(),
            label,
            HistoryMode: mode,
            Payload: displayName), resetStack: false);
    }

    public Task OpenPreviousInstanceInfoAsync(string location, string worldTitle)
    {
        if (string.IsNullOrWhiteSpace(location)) return Task.CompletedTask;
        string label = string.IsNullOrWhiteSpace(worldTitle) ? "房间访客时间线" : worldTitle.Trim();
        return OpenStackEntryAsync(new DialogNavEntry(
            DialogNavKind.PreviousInstancesInfo,
            location.Trim(),
            label), resetStack: false);
    }

    private async Task OpenStackEntryAsync(DialogNavEntry entry, bool resetStack)
    {
        if (Application.Current?.ApplicationLifetime == null) return;
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            EnsureMainDialogCreated();
            if (_mainDialogWindow == null || _mainDialogVm == null) return;

            bool needsShow = !_mainDialogWindow.IsVisible;
            if (needsShow)
            {
                _mainDialogVm.Stack.Clear();
            }

            if (!_mainDialogWindow.IsVisible)
            {
                _mainDialogWindow.Show(_mainWindow);
            }
            else
            {
                _mainDialogWindow.Activate();
            }

            await _mainDialogVm.NavigateToEntryAsync(entry, resetStack || needsShow);
        });
    }

    private void EnsureMainDialogCreated()
    {
        if (_mainDialogWindow != null && _mainDialogVm != null) return;

        var vm = new MainDialogViewModel(_mainVm, this);
        var win = new MainDialogWindow(_mainVm, vm);
        win.Closed += (_, _) =>
        {
            _modalOwners.Remove(win);
            if (ReferenceEquals(_mainDialogWindow, win))
            {
                _mainDialogWindow = null;
                _mainDialogVm = null;
            }
            vm.Dispose();
        };

        _mainDialogVm = vm;
        _mainDialogWindow = win;
    }

    public Task OpenGroupRolesAsync(GroupDetailPayload group, Action? onUpdated = null) =>
        ShowModalWindowAsync(() => new GroupRolesDialog(_mainVm, this, group, onUpdated));

    public Task OpenGroupModerationAsync(GroupDetailPayload group, int initialTab = 0) =>
        ShowModalWindowAsync(() => new GroupModerationDialog(_mainVm, this, group, initialTab));

    public Task OpenEditProfileAsync(Action? onUpdated = null) =>
        ShowModalWindowAsync(() => new EditProfileDialog(_mainVm, this, onUpdated));

    public Task OpenEditNoteAndMemoAsync(string entityKind, string targetId, string displayName, string currentNote, string currentMemo, Action<string, string>? onSaved = null) =>
        ShowModalWindowAsync(() => new EditNoteAndMemoDialog(_mainVm, entityKind, targetId, displayName, currentNote, currentMemo, onSaved));

    public Task OpenChooseFavoriteGroupAsync(string kind, string targetId, string displayName, Action<bool>? onUpdated = null) =>
        ShowModalWindowAsync(() => new ChooseFavoriteGroupDialog(_mainVm, kind, targetId, displayName, onUpdated));

    public Task OpenSendBoopAsync(string userId, string displayName) =>
        ShowModalWindowAsync(() => new SendBoopDialog(_mainVm, this, userId, displayName));

    public Task OpenModerationReportAsync(string contentType, string contentId, string displayName) =>
        ShowModalWindowAsync(() => new ModerationReportDialog(_mainVm, this, contentType, contentId, displayName));

    public Task OpenModerateGroupPickerAsync(string userId, string displayName) =>
        ShowModalWindowAsync(() => new ModerateGroupDialog(_mainVm, this, userId, displayName));

    public Task OpenInviteGroupAsync(string? presetGroupId, string? presetUserId, string? presetUserName) =>
        ShowModalWindowAsync(() => new InviteGroupDialog(_mainVm, this, presetGroupId, presetUserId, presetUserName));

    public Task OpenNewInstanceAsync(string worldId, string worldName, Action? onCreated = null) =>
        ShowModalWindowAsync(() => new NewInstanceDialog(_mainVm, this, worldId, worldName, onCreated));

    public Task OpenLaunchAsync(string location, string worldName) =>
        ShowModalWindowAsync(() => new LaunchDialog(_mainVm, this, location, worldName));

    public Task OpenSetWorldTagsAsync(WorldDetailPayload world, Action? onSaved = null) =>
        ShowModalWindowAsync(() => new SetWorldTagsDialog(_mainVm, this, world, onSaved));

    public Task OpenWorldAllowedDomainsAsync(WorldDetailPayload world, Action? onSaved = null) =>
        ShowModalWindowAsync(() => new WorldAllowedDomainsDialog(_mainVm, this, world, onSaved));

    public Task OpenInstanceAnnouncementAsync(string location, Action? onSent = null) =>
        ShowModalWindowAsync(() => new InstanceAnnouncementDialog(_mainVm, this, location, onSent));

    public Task OpenInstanceCalendarLinkAsync(string location, string groupId, string? currentEventId, Action? onUpdated = null) =>
        ShowModalWindowAsync(() => new InstanceCalendarLinkDialog(_mainVm, this, location, groupId, currentEventId, onUpdated));

    public Task OpenInviteDialogAsync(string worldLocation, string worldName, IReadOnlyList<(string UserId, string DisplayName)>? presetUsers = null) =>
        ShowModalWindowAsync(() => new InviteDialog(_mainVm, this, ActiveCascadeStack, worldLocation, worldName, presetUsers));

    public Task OpenSendInviteMessageDialogAsync(
        string targetUserId,
        string targetDisplayName,
        string worldLocation,
        string worldName,
        bool isRequestInvite,
        IReadOnlyList<(string UserId, string DisplayName)>? batchUsers = null) =>
        ShowModalWindowAsync(() => new SendInviteMessageDialog(_mainVm, this, ActiveCascadeStack, targetUserId, targetDisplayName, worldLocation, worldName, isRequestInvite, batchUsers));

    public Task OpenEditAndSendInviteAsync(
        string msgType,
        InviteMessageSlotItem slot,
        string worldLocation,
        string worldName,
        IReadOnlyList<(string UserId, string DisplayName)> recipients,
        string? photoDataUrl) =>
        ShowModalWindowAsync(() => new EditAndSendInviteDialog(_mainVm, this, ActiveCascadeStack, msgType, slot, worldLocation, worldName, recipients, photoDataUrl));

    public Task OpenSendInviteConfirmAsync(
        bool isRequestInvite,
        InviteMessageSlotItem slot,
        string worldLocation,
        string worldName,
        IReadOnlyList<(string UserId, string DisplayName)> recipients,
        string? photoDataUrl) =>
        ShowModalWindowAsync(() => new SendInviteConfirmDialog(_mainVm, this, ActiveCascadeStack, isRequestInvite, slot.Slot, slot.Message, worldLocation, worldName, recipients, photoDataUrl));

    public Task OpenSetAvatarStylesAsync(AvatarDetailPayload avatar, Action? onSaved = null) =>
        ShowModalWindowAsync(() => new SetAvatarStylesDialog(_mainVm, this, avatar, onSaved));

    public Task OpenSetAvatarTagsAsync(IReadOnlyList<BatchAvatarTagItem> avatars, Action? onSaved = null) =>
        ShowModalWindowAsync(() => new SetAvatarTagsDialog(_mainVm, this, avatars, onSaved));

    public Task OpenGroupEditAsync(GroupDetailPayload? existing, Action? onSaved = null) =>
        ShowModalWindowAsync(() => new GroupEditDialog(_mainVm, this, existing, onSaved));

    public Task OpenGroupEventEditAsync(string groupId, GroupCalendarEventEntry? existing, Action? onSaved = null) =>
        ShowModalWindowAsync(() => new GroupEventEditDialog(_mainVm, this, groupId, existing, onSaved));

    public Task OpenGroupPostEditAsync(string groupId, IReadOnlyList<GroupRoleEntry> roles, GroupPostEntry? existing, Action? onSaved = null) =>
        ShowModalWindowAsync(() => new GroupPostEditDialog(_mainVm, this, groupId, roles, existing, onSaved));

    public Task OpenGroupTransferAsync(GroupDetailPayload group, Action? onTransferred = null) =>
        ShowModalWindowAsync(() => new GroupTransferDialog(_mainVm, this, group, onTransferred));

    public Task<(bool Confirmed, string FileId, string ImageUrl)> OpenGallerySelectAsync(string? groupId = null) =>
        ShowModalResultAsync(
            () => new GallerySelectDialog(_mainVm, this, groupId),
            dlg => dlg.Selection,
            (false, string.Empty, string.Empty));

    public Task OpenGroupModerationExportAsync(string groupId, string groupName, bool isBansMode, IReadOnlyList<GroupMemberEntry> rows) =>
        ShowModalWindowAsync(() => new GroupModerationExportDialog(_mainVm, groupName, isBansMode, rows));

    public Task OpenGroupModerationImportBansAsync(string groupId, Action? onCompleted = null) =>
        ShowModalWindowAsync(() => new GroupModerationImportBansDialog(_mainVm, this, groupId, onCompleted));

    public Task OpenFullscreenPreviewAsync(Bitmap? bitmap, string? imageUrl = null) =>
        ShowModalWindowAsync(() => new FullscreenImagePreviewDialog(_mainVm, bitmap, imageUrl));

    public Task<ImageCropResult> OpenImageCropAsync(Bitmap? initialBitmap = null, string title = "裁剪并上传图片 (4:3)") =>
        ShowModalResultAsync(
            () => new ImageCropDialog(_mainVm, initialBitmap, title),
            dlg => dlg.BuildResult(),
            new ImageCropResult { Confirmed = false });

    public Task OpenExternalLinkAsync(string url) =>
        ShowModalWindowAsync(() => new OpenExternalLinkDialog(_mainVm, url));

    public async Task OpenFreeStoreItemsAsync(IReadOnlyList<StoreFreeItemDto>? initialItems = null)
    {
        bool dontShow = await ShowModalResultAsync(
            () => new FreeStoreItemDialog(_mainVm, initialItems),
            dlg => dlg.DoNotShowAgain,
            false);
        if (dontShow) _mainVm.UpdatePromptSuppression(suppressFreeStore: true);
    }

    public async Task OpenInventoryBundlesAsync(IReadOnlyList<InventoryBundleDto>? initialBundles = null)
    {
        bool dontShow = await ShowModalResultAsync(
            () => new InventoryBundleDialog(_mainVm, initialBundles),
            dlg => dlg.DoNotShowAgain,
            false);
        if (dontShow) _mainVm.UpdatePromptSuppression(suppressInventoryBundles: true);
    }

    public Task<AlertDialogResult> ShowAlertAsync(
        string title,
        string message,
        string confirmText = "确认",
        bool isDanger = true,
        bool showDoNotAskAgain = false,
        string doNotAskLabel = "不再提示") =>
        ShowModalResultAsync(
            () => new GlobalAlertDialog(_mainVm, title, message, confirmText, isDanger, showDoNotAskAgain, doNotAskLabel),
            dlg => dlg.BuildResult(),
            new AlertDialogResult { Confirmed = false });

    public Task<PromptDialogResult> ShowPromptAsync(
        string title,
        string description,
        string initialValue = "",
        string placeholder = "",
        string? regexPattern = null,
        string validationError = "输入格式无效，请检查后重试",
        string confirmText = "确认",
        bool allowEmpty = false) =>
        ShowModalResultAsync(
            () => new GlobalPromptDialog(_mainVm, title, description, initialValue, placeholder, regexPattern, validationError, confirmText, allowEmpty),
            dlg => dlg.BuildResult(),
            new PromptDialogResult { Confirmed = false });

    public Task<OtpDialogResult> ShowOtpAsync(string initialMode = "totp") =>
        ShowModalResultAsync(
            () => new GlobalOtpDialog(_mainVm, initialMode),
            dlg => dlg.BuildResult(),
            new OtpDialogResult { Confirmed = false });

    private Window GetActiveOwner()
    {
        for (int i = _modalOwners.Count - 1; i >= 0; i--)
        {
            Window candidate = _modalOwners[i];
            if (candidate.IsVisible) return candidate;
        }
        if (_mainDialogWindow != null && _mainDialogWindow.IsVisible)
        {
            return _mainDialogWindow;
        }
        return _mainWindow;
    }

    private Task ShowModalWindowAsync<TDialog>(Func<TDialog> factory) where TDialog : Window =>
        ShowModalResultAsync(factory, _ => true, false);

    private async Task<TResult> ShowModalResultAsync<TDialog, TResult>(Func<TDialog> factory, Func<TDialog, TResult> extractor, TResult fallback)
        where TDialog : Window
    {
        if (Application.Current?.ApplicationLifetime == null)
        {
            return fallback;
        }

        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            Window owner = GetActiveOwner();
            TDialog dlg = factory();
            _modalOwners.Add(dlg);
            EventHandler onClosed = (_, _) => _modalOwners.Remove(dlg);
            dlg.Closed += onClosed;
            try
            {
                await dlg.ShowDialog(owner);
                return extractor(dlg);
            }
            finally
            {
                dlg.Closed -= onClosed;
                _modalOwners.Remove(dlg);
            }
        });
    }
}
