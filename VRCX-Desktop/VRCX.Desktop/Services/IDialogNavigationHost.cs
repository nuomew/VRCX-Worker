using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using VRCX.Desktop.Models;

namespace VRCX.Desktop.Services;

/// <summary>
/// Clean abstraction decoupling ViewModels from Avalonia Window/Dialog concrete classes
/// for full headless testability and multi-type stack navigation.
/// </summary>
public interface IDialogNavigationHost
{
    void ShowToast(string message, bool isError = false);

    Task OpenUserAsync(FriendItem friend, bool resetStack = false);
    Task OpenUserByIdAsync(string userId, string? displayName = null, bool resetStack = false);
    Task OpenWorldAsync(string worldId, string? worldName = null, string? priorityLocation = null, bool resetStack = false);
    Task OpenAvatarAsync(string avatarId, string? avatarName = null, bool resetStack = false);
    Task OpenGroupAsync(string groupId, string? groupName = null, bool resetStack = false);
    Task OpenPreviousInstancesListAsync(PreviousInstancesMode mode, string targetId, string title, string? displayName = null);
    Task OpenPreviousInstanceInfoAsync(string location, string worldTitle);

    Task OpenGroupRolesAsync(GroupDetailPayload group, Action? onUpdated = null);
    Task OpenGroupModerationAsync(GroupDetailPayload group, int initialTab = 0);

    Task OpenEditProfileAsync(Action? onUpdated = null);
    Task OpenEditNoteAndMemoAsync(string entityKind, string targetId, string displayName, string currentNote, string currentMemo, Action<string, string>? onSaved = null);
    Task OpenChooseFavoriteGroupAsync(string kind, string targetId, string displayName, Action<bool>? onUpdated = null);
    Task OpenSendBoopAsync(string userId, string displayName);
    Task OpenModerationReportAsync(string contentType, string contentId, string displayName);
    Task OpenModerateGroupPickerAsync(string userId, string displayName);
    Task OpenInviteGroupAsync(string? presetGroupId, string? presetUserId, string? presetUserName);

    Task OpenNewInstanceAsync(string worldId, string worldName, Action? onCreated = null);
    Task OpenLaunchAsync(string location, string worldName);
    Task OpenSetWorldTagsAsync(WorldDetailPayload world, Action? onSaved = null);
    Task OpenWorldAllowedDomainsAsync(WorldDetailPayload world, Action? onSaved = null);
    Task OpenInstanceAnnouncementAsync(string location, Action? onSent = null);
    Task OpenInstanceCalendarLinkAsync(string location, string groupId, string? currentEventId, Action? onUpdated = null);

    Task OpenInviteDialogAsync(string worldLocation, string worldName, IReadOnlyList<(string UserId, string DisplayName)>? presetUsers = null);
    Task OpenSendInviteMessageDialogAsync(string targetUserId, string targetDisplayName, string worldLocation, string worldName, bool isRequestInvite, IReadOnlyList<(string UserId, string DisplayName)>? batchUsers = null);
    Task OpenEditAndSendInviteAsync(string msgType, InviteMessageSlotItem slot, string worldLocation, string worldName, IReadOnlyList<(string UserId, string DisplayName)> recipients, string? photoDataUrl);
    Task OpenSendInviteConfirmAsync(bool isRequestInvite, InviteMessageSlotItem slot, string worldLocation, string worldName, IReadOnlyList<(string UserId, string DisplayName)> recipients, string? photoDataUrl);

    Task OpenSetAvatarStylesAsync(AvatarDetailPayload avatar, Action? onSaved = null);
    Task OpenSetAvatarTagsAsync(IReadOnlyList<BatchAvatarTagItem> avatars, Action? onSaved = null);
    Task OpenGroupEditAsync(GroupDetailPayload? existing, Action? onSaved = null);
    Task OpenGroupEventEditAsync(string groupId, GroupCalendarEventEntry? existing, Action? onSaved = null);
    Task OpenGroupPostEditAsync(string groupId, IReadOnlyList<GroupRoleEntry> roles, GroupPostEntry? existing, Action? onSaved = null);
    Task OpenGroupTransferAsync(GroupDetailPayload group, Action? onTransferred = null);
    Task<(bool Confirmed, string FileId, string ImageUrl)> OpenGallerySelectAsync(string? groupId = null);

    Task OpenGroupModerationExportAsync(string groupId, string groupName, bool isBansMode, IReadOnlyList<GroupMemberEntry> rows);
    Task OpenGroupModerationImportBansAsync(string groupId, Action? onCompleted = null);

    Task OpenFullscreenPreviewAsync(Bitmap? bitmap, string? imageUrl = null);
    Task<ImageCropResult> OpenImageCropAsync(Bitmap? initialBitmap = null, string title = "裁剪并上传图片 (4:3)");
    Task OpenExternalLinkAsync(string url);
    Task OpenFreeStoreItemsAsync(IReadOnlyList<StoreFreeItemDto>? initialItems = null);
    Task OpenInventoryBundlesAsync(IReadOnlyList<InventoryBundleDto>? initialBundles = null);

    Task<AlertDialogResult> ShowAlertAsync(string title, string message, string confirmText = "确认", bool isDanger = true, bool showDoNotAskAgain = false, string doNotAskLabel = "不再提示");
    Task<PromptDialogResult> ShowPromptAsync(string title, string description, string initialValue = "", string placeholder = "", string? regexPattern = null, string validationError = "输入格式无效", string confirmText = "确认", bool allowEmpty = false);
    Task<OtpDialogResult> ShowOtpAsync(string initialMode = "totp");
}
