using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace VRCX.Desktop.Models;

public enum DialogNavKind
{
    User,
    World,
    Avatar,
    Group,
    PreviousInstancesList,
    PreviousInstancesInfo
}

public enum DialogUiState
{
    Data,
    Loading,
    Empty,
    Error
}

public enum PreviousInstancesMode
{
    User,
    World,
    Group
}

public sealed record DialogNavEntry(
    DialogNavKind Kind,
    string TargetId,
    string Label,
    object? Payload = null,
    PreviousInstancesMode HistoryMode = PreviousInstancesMode.User);

public sealed record BreadcrumbChipItem(
    int StackIndex,
    DialogNavKind Kind,
    string TargetId,
    string Label,
    bool IsCurrent);

// ─────────────────────────────────────────────────────────────────────────────
// 1. World Dialog & Instance / Domain / Tags Models
// ─────────────────────────────────────────────────────────────────────────────

public sealed class WorldDetailPayload
{
    public string WorldId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AuthorId { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public string ThumbnailImageUrl { get; set; } = string.Empty;
    public string ReleaseStatus { get; set; } = "public";
    public string Featured { get; set; } = string.Empty;
    public int Capacity { get; set; }
    public int RecommendedCapacity { get; set; }
    public int Occupants { get; set; }
    public int PublicOccupants { get; set; }
    public int PrivateOccupants { get; set; }
    public int Favorites { get; set; }
    public int Visits { get; set; }
    public int Popularity { get; set; }
    public int Heat { get; set; }
    public int Version { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public string PublicationDate { get; set; } = string.Empty;
    public string LabsPublicationDate { get; set; } = string.Empty;
    public string Organization { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
    public List<string> DisabledPropAbilities { get; set; } = new();
    public List<string> UdonProducts { get; set; } = new();
    public List<string> VideoPlayerDomains { get; set; } = new();
    public List<WorldPlatformPackageItem> PlatformPackages { get; set; } = new();
    public List<WorldInstanceItem> Instances { get; set; } = new();
    public string RawJson { get; set; } = "{}";
}

public sealed class WorldPlatformPackageItem
{
    public string Platform { get; set; } = string.Empty;
    public string PlatformDisplay { get; set; } = string.Empty;
    public string SdkVersion { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string FileSizeText => FileSizeBytes > 0 ? $"{FileSizeBytes / (1024.0 * 1024.0):F2} MB" : "未知大小";
    public string AssetUrl { get; set; } = string.Empty;
}

public sealed partial class WorldInstanceItem : ObservableObject
{
    public string Location { get; set; } = string.Empty;
    public string WorldId { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string AccessTypeLabel { get; set; } = "公开";
    public string RegionCode { get; set; } = "usw";
    public string RegionLabel { get; set; } = "美国西部";
    public string RegionColorHex { get; set; } = "#3B82F6";
    public int UserCount { get; set; }
    public int Capacity { get; set; }
    public int FriendCount { get; set; }
    public int QueueSize { get; set; }
    public bool AgeGated { get; set; }
    public bool HasGroup { get; set; }
    public string GroupId { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;
    public string GroupShortCode { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string OwnerName { get; set; } = string.Empty;
    public string PhotonRegionText { get; set; } = string.Empty;
    public string SummaryLine => $"{UserCount}/{Capacity}" +
        (FriendCount > 0 ? $" · +{FriendCount}好友" : string.Empty) +
        (QueueSize > 0 ? $" · 排队{QueueSize}" : string.Empty) +
        (AgeGated ? " · 18+" : string.Empty);
    public ObservableCollection<UserInstancePlayerItem> Users { get; } = new();
}

public sealed class WorldTagsDraft
{
    public string WorldId { get; set; } = string.Empty;
    public bool DisableAvatarScaling { get; set; }
    public bool DisableFocusView { get; set; }
    public bool EnableWorldDebugMenu { get; set; }
    public string CustomTagsText { get; set; } = string.Empty;
    public bool WarnHorror { get; set; }
    public bool WarnGore { get; set; }
    public bool WarnViolence { get; set; }
    public bool WarnAdult { get; set; }
    public bool WarnSexuallySuggestive { get; set; }
    public bool AllowEmoji { get; set; } = true;
    public bool AllowStickers { get; set; } = true;
    public bool AllowPedestals { get; set; } = true;
    public bool AllowPrints { get; set; } = true;
    public bool AllowDrones { get; set; } = true;
    public bool AllowProps { get; set; } = true;
    public bool AllowThirdPerson { get; set; } = true;
    public bool AllowCustomLoading { get; set; } = true;
}

// ─────────────────────────────────────────────────────────────────────────────
// 2. Avatar Dialog & Style / Content Tags / Store Models
// ─────────────────────────────────────────────────────────────────────────────

public sealed class AvatarDetailPayload
{
    public string AvatarId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AuthorId { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public string ThumbnailImageUrl { get; set; } = string.Empty;
    public string ReleaseStatus { get; set; } = "private";
    public int Version { get; set; }
    public string PrimaryStyle { get; set; } = string.Empty;
    public string PrimaryStyleId { get; set; } = string.Empty;
    public string SecondaryStyle { get; set; } = string.Empty;
    public string SecondaryStyleId { get; set; } = string.Empty;
    public string PerformancePc { get; set; } = "中等";
    public string PerformanceAndroid { get; set; } = "较差";
    public long PcSizeBytes { get; set; }
    public long AndroidSizeBytes { get; set; }
    public bool HasImpostor { get; set; }
    public string ImpostorVersionText { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
    public List<string> AuthorTags { get; set; } = new();
    public List<WorldPlatformPackageItem> PlatformPackages { get; set; } = new();
    public string RawJson { get; set; } = "{}";
}

public sealed partial class BatchAvatarTagItem : ObservableObject
{
    public string AvatarId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ReleaseStatus { get; set; } = "private";
    public string ReleaseStatusLabel => ReleaseStatus == "public" ? "公开" : "私有";
    public string ThumbnailUrl { get; set; } = string.Empty;
    public List<string> ExistingTags { get; set; } = new();
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private Bitmap? _thumbnailBitmap;
}

// ─────────────────────────────────────────────────────────────────────────────
// 3. Group Dialog / Roles / Moderation / Events / Posts / Galleries / Transfer
// ─────────────────────────────────────────────────────────────────────────────

public sealed class GroupDetailPayload
{
    public string GroupId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ShortCode { get; set; } = string.Empty;
    public string Discriminator { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Rules { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string OwnerDisplayName { get; set; } = string.Empty;
    public string IconUrl { get; set; } = string.Empty;
    public string BannerUrl { get; set; } = string.Empty;
    public string Privacy { get; set; } = "default";
    public string JoinState { get; set; } = "open";
    public string MembershipStatus { get; set; } = "inactive"; // inactive / requested / invited / member
    public bool IsRepresenting { get; set; }
    public bool IsSubscribedToAnnouncements { get; set; }
    public string MyMemberVisibility { get; set; } = "visible";
    public int MemberCount { get; set; }
    public int OnlineMemberCount { get; set; }
    public bool IsVerified { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public List<string> Languages { get; set; } = new();
    public List<string> Links { get; set; } = new();
    public List<string> MyPermissions { get; set; } = new();
    public List<string> MyRoleIds { get; set; } = new();
    public GroupPostEntry? Announcement { get; set; }
    public List<GroupRoleEntry> Roles { get; set; } = new();
    public List<GroupPostEntry> Posts { get; set; } = new();
    public List<GroupCalendarEventEntry> Events { get; set; } = new();
    public List<GroupGalleryEntry> Galleries { get; set; } = new();
    public List<WorldInstanceItem> Instances { get; set; } = new();
    public string RawJson { get; set; } = "{}";

    public bool IsMember => string.Equals(MembershipStatus, "member", StringComparison.OrdinalIgnoreCase);
    public bool IsOwner(string? currentUserId) =>
        !string.IsNullOrWhiteSpace(currentUserId) &&
        string.Equals(OwnerId, currentUserId, StringComparison.OrdinalIgnoreCase);
    public bool HasAnyPermission(params string[] perms)
    {
        if (MyPermissions.Any(x => string.Equals(x, "*", StringComparison.Ordinal))) return true;
        foreach (string p in perms)
        {
            if (MyPermissions.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }
}

public sealed partial class GroupPostEntry : ObservableObject
{
    public string PostId { get; set; } = string.Empty;
    public string GroupId { get; set; } = string.Empty;
    public string AuthorId { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Visibility { get; set; } = "public";
    public string ImageId { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public List<string> RoleIds { get; set; } = new();
    public string CreatedAt { get; set; } = string.Empty;
    [ObservableProperty] private Bitmap? _imageBitmap;
}

public sealed class GroupCalendarEventEntry
{
    public string EventId { get; set; } = string.Empty;
    public string GroupId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = "hangout";
    public string CategoryLabel { get; set; } = "社交聚会";
    public string StartsAt { get; set; } = string.Empty;
    public string StartsAtDisplay { get; set; } = string.Empty;
    public string EndsAt { get; set; } = string.Empty;
    public string AccessType { get; set; } = "group";
    public int InterestedUserCount { get; set; }
    public bool IsFollowing { get; set; }
    public bool IsDraft { get; set; }
    public bool UsesInstanceOverflow { get; set; }
    public int CloseInstanceAfterEndMinutes { get; set; } = 15;
    public int GuestEarlyJoinMinutes { get; set; } = 5;
    public int HostEarlyJoinMinutes { get; set; } = 15;
    public string ImageId { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public List<string> Languages { get; set; } = new();
    public List<string> Platforms { get; set; } = new();
    public List<string> RoleIds { get; set; } = new();
}

public sealed partial class GroupRoleEntry : ObservableObject
{
    public string RoleId { get; set; } = string.Empty;
    public string GroupId { get; set; } = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private bool _isSelfAssignable;
    [ObservableProperty] private bool _requiresTwoFactor;
    [ObservableProperty] private bool _requiresPurchase;
    [ObservableProperty] private bool _isManagementRole;
    [ObservableProperty] private bool _isDefaultRole;
    [ObservableProperty] private int _order;
    [ObservableProperty] private bool _hasRole;
    public ObservableCollection<string> Permissions { get; } = new();
}

public sealed partial class GroupPermissionCheckItem : ObservableObject
{
    public string Key { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    [ObservableProperty] private bool _isAllowed;
}

public sealed partial class GroupMemberEntry : ObservableObject
{
    public string MemberId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ThumbnailUrl { get; set; } = string.Empty;
    public string RoleSummary { get; set; } = string.Empty;
    public List<string> RoleIds { get; set; } = new();
    public string ManagerNotes { get; set; } = string.Empty;
    public string JoinedAt { get; set; } = string.Empty;
    public string BannedAt { get; set; } = string.Empty;
    public string ExpiresAt { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string ActionType { get; set; } = string.Empty;
    public string ActorDisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string DisplayDetailNote => !string.IsNullOrWhiteSpace(Description) ? Description : ManagerNotes;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private Bitmap? _avatarBitmap;
}

public sealed partial class GroupGalleryImageEntry : ObservableObject
{
    public string FileId { get; set; } = string.Empty;
    public string ImageId { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public string GalleryId { get; set; } = string.Empty;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private Bitmap? _bitmap;
}

public sealed class GroupGalleryEntry
{
    public string GalleryId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool MembersOnly { get; set; }
    public List<GroupGalleryImageEntry> Images { get; } = new();
}

// ─────────────────────────────────────────────────────────────────────────────
// 4. Previous Instances List & Info + Gantt Timeline Models
// ─────────────────────────────────────────────────────────────────────────────

public sealed class PreviousInstanceRowItem
{
    public string Location { get; set; } = string.Empty;
    public string WorldId { get; set; } = string.Empty;
    public string WorldName { get; set; } = string.Empty;
    public string InstanceLabel { get; set; } = string.Empty;
    public string CreatorUserId { get; set; } = string.Empty;
    public string CreatorName { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string RawCreatedAt { get; set; } = string.Empty;
    public long DurationSeconds { get; set; }
    public string DurationText => FormatDuration(DurationSeconds);

    public static string FormatDuration(long sec)
    {
        if (sec <= 0) return "0 分钟";
        TimeSpan ts = TimeSpan.FromSeconds(sec);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes} 分钟 {ts.Seconds:D2} 秒";
    }
}

public sealed class PreviousInstancePlayerItem
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string JoinedAt { get; set; } = string.Empty;
    public string LeftAt { get; set; } = string.Empty;
    public string FriendMark { get; set; } = string.Empty;
    public int JoinCount { get; set; } = 1;
    public long StaySeconds { get; set; }
    public const double TimelineTrackWidth = 540.0;
    public DateTimeOffset? FirstJoinUtc { get; set; }
    public double TimelineStartRatio { get; set; }
    public double TimelineWidthRatio { get; set; } = 0.25;
    public Avalonia.Thickness TimelineBarMargin => new(Math.Round(Math.Clamp(TimelineStartRatio, 0, 0.97) * TimelineTrackWidth), 0, 0, 0);
    public double TimelineBarPixelWidth => Math.Max(8.0, Math.Round(Math.Clamp(TimelineWidthRatio, 0.02, 1.0 - Math.Clamp(TimelineStartRatio, 0, 0.97)) * TimelineTrackWidth));
    public string StayText => PreviousInstanceRowItem.FormatDuration(StaySeconds);
}

public sealed record AvatarStyleOption(string Id, string StyleName);

public sealed class ModerationReportConfigData
{
    public Dictionary<string, Dictionary<string, List<string>>> ReportOptions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, (string Text, int Order)> Categories { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Reasons { get; } = new(StringComparer.OrdinalIgnoreCase);
}

// ─────────────────────────────────────────────────────────────────────────────
// 5. Social / Invite / EditProfile / Crop / External / Store / Modals Models
// ─────────────────────────────────────────────────────────────────────────────

public sealed class UserProfileEditDraft
{
    public string UserId { get; set; } = string.Empty;
    public string Status { get; set; } = "active";
    public string StatusDescription { get; set; } = string.Empty;
    public List<string> StatusHistory { get; set; } = new();
    public string UserIconUrl { get; set; } = string.Empty;
    public string ProfilePicOverride { get; set; } = string.Empty;
    public string BannerMode { get; set; } = "customImage"; // customImage | color | avatarBanner
    public string BannerCustomUrl { get; set; } = string.Empty;
    public string BannerColor { get; set; } = string.Empty;
    public string Pronouns { get; set; } = string.Empty;
    public string Bio { get; set; } = string.Empty;
    public List<string> BioLinks { get; set; } = new();
    public List<string> LanguageTags { get; set; } = new();
    public string ActiveThemeId { get; set; } = "default";
    public List<(string Id, string Name)> Themes { get; set; } = new();
    public string BackgroundType { get; set; } = "texture"; // none / gradient / texture
    public string BackgroundTextureId { get; set; } = string.Empty;
    public string GradientStartHex { get; set; } = "#1E293B";
    public string GradientEndHex { get; set; } = "#475569";
    public string NameplateEffectId { get; set; } = string.Empty;
    public string ProfileEffectId { get; set; } = string.Empty;
    public string AvatarBorderId { get; set; } = string.Empty;
}

public sealed partial class FavoriteGroupChoiceItem : ObservableObject
{
    public string GroupKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string RawType { get; set; } = string.Empty;
    public bool IsLocal { get; set; }
    public int MaxCount { get; set; } = 100;
    public int CurrentCount { get; set; }
    public string FavoriteRecordId { get; set; } = string.Empty;
    [ObservableProperty] private bool _isChecked;
    public string DisplayWithQuota => IsLocal
        ? $"{DisplayName} ({CurrentCount})"
        : $"{DisplayName} ({CurrentCount} / {MaxCount})";
}

public sealed class EmojiCatalogItem
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Glyph { get; set; } = "✦";
    public string ImageUrl { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
}

public sealed class InviteMessageSlotDto
{
    public int Slot { get; set; }
    public string Message { get; set; } = string.Empty;
    public int RemainingCooldownMinutes { get; set; }
    public bool CanEdit => RemainingCooldownMinutes <= 0;
    public string CooldownText => RemainingCooldownMinutes > 0 ? $"{RemainingCooldownMinutes} 分钟" : "可编辑";
}

public sealed class StoreFreeItemDto
{
    public string ListingId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
}

public sealed class InventoryBundleDto
{
    public string InventoryId { get; set; } = string.Empty;
    public string TemplateId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
}

public sealed class ImageCropResult
{
    public bool Confirmed { get; init; }
    public string PngDataUrl { get; init; } = string.Empty;
    public byte[] PngBytes { get; init; } = Array.Empty<byte>();
    public int Width { get; init; }
    public int Height { get; init; }
    public bool AutoAdjustApplied { get; init; }
}

public sealed class AlertDialogResult
{
    public bool Confirmed { get; init; }
    public bool DoNotShowAgain { get; init; }
}

public sealed class PromptDialogResult
{
    public bool Confirmed { get; init; }
    public string Value { get; init; } = string.Empty;
}

public sealed class OtpDialogResult
{
    public bool Confirmed { get; init; }
    public string Code { get; init; } = string.Empty;
    public string Mode { get; init; } = "totp";
}
