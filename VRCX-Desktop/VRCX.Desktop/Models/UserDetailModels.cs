using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.Models;

public sealed class WorldSummaryInfo
{
    public string WorldId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AuthorId { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string ThumbnailImageUrl { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public int Capacity { get; set; }
    public int Occupants { get; set; }
    public string ReleaseStatus { get; set; } = "public";
    public string ReleaseStatusDisplay => ReleaseStatus switch
    {
        "public" => "公开",
        "private" => "私有",
        "hidden" => "隐藏",
        _ => ReleaseStatus
    };
    public List<string> Tags { get; set; } = new();
    public DateTimeOffset FetchedAtUtc { get; set; }
}

public sealed class GroupSummaryInfo
{
    public string GroupId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ShortCode { get; set; } = string.Empty;
    public string Discriminator { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public int MemberCount { get; set; }
    public string IconUrl { get; set; } = string.Empty;
    public string BannerUrl { get; set; } = string.Empty;
    public bool IsRepresenting { get; set; }
    public DateTimeOffset FetchedAtUtc { get; set; }
}

public sealed class InstanceSummaryInfo
{
    public string Location { get; set; } = string.Empty;
    public string WorldId { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ShortName { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public int UserCount { get; set; }
    public int Capacity { get; set; }
    public int FriendCount { get; set; }
    public int QueueSize { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string ClosedAt { get; set; } = string.Empty;
    public WorldSummaryInfo? World { get; set; }
    public List<UserInstancePlayerItem> Users { get; set; } = new();
}

public sealed partial class UserInstancePlayerItem : ObservableObject
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string TrustColorHex { get; set; } = "#CCCCCC";
    public string Status { get; set; } = "active";
    public string StatusColorHex { get; set; } = "#2ED319";
    public string AvatarThumbnailUrl { get; set; } = string.Empty;
    public bool IsCreator { get; set; }
    [ObservableProperty] private Bitmap? _avatarBitmap;
}

public sealed partial class UserBadgeItem : ObservableObject
{
    public string BadgeId { get; set; } = string.Empty;
    public string BadgeName { get; set; } = string.Empty;
    public string BadgeDescription { get; set; } = string.Empty;
    public string BadgeImageUrl { get; set; } = string.Empty;
    public string AssignedAt { get; set; } = string.Empty;
    public bool Hidden { get; set; }
    public bool Showcased { get; set; }
    [ObservableProperty] private Bitmap? _badgeBitmap;
}

public sealed partial class UserMutualFriendItem : ObservableObject
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string TrustColorHex { get; set; } = "#CCCCCC";
    public string AvatarThumbnailUrl { get; set; } = string.Empty;
    public string LastActivity { get; set; } = string.Empty;
    public int SortOrderIndex { get; set; }
    [ObservableProperty] private Bitmap? _avatarBitmap;
}

public sealed partial class UserGroupCardItem : ObservableObject
{
    public string GroupId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ShortCode { get; set; } = string.Empty;
    public int MemberCount { get; set; }
    public string IconUrl { get; set; } = string.Empty;
    public string BannerUrl { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public bool IsRepresenting { get; set; }
    public bool IsMutual { get; set; }
    public string MemberVisibility { get; set; } = "visible";
    public string CountText => $"({MemberCount:N0})";
    [ObservableProperty] private Bitmap? _iconBitmap;
}

public sealed partial class UserWorldCardItem : ObservableObject
{
    public string WorldId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AuthorId { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string ReleaseStatus { get; set; } = "public";
    public string ReleaseStatusDisplay => ReleaseStatus switch
    {
        "public" => "公开",
        "private" => "私有",
        "hidden" => "隐藏",
        _ => ReleaseStatus
    };
    public int Occupants { get; set; }
    public int Favorites { get; set; }
    public string UpdatedAt { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string ThumbnailUrl { get; set; } = string.Empty;
    public string OccupantsText => Occupants > 0 ? $"({Occupants})" : string.Empty;
    [ObservableProperty] private Bitmap? _thumbnailBitmap;
}

public sealed partial class UserFavoriteWorldGroupItem : ObservableObject
{
    public string GroupName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Visibility { get; set; } = "private";
    public int MaxCount { get; set; } = 100;
    [ObservableProperty] private bool _isSelected;
    public List<UserWorldCardItem> Worlds { get; } = new();
    public string CountBadge => $"{Worlds.Count}/{MaxCount}";
}

public sealed partial class UserAvatarCardItem : ObservableObject
{
    public string AvatarId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string ReleaseStatus { get; set; } = "public";
    public string ReleaseStatusDisplay => ReleaseStatus switch
    {
        "public" => "公开",
        "private" => "私有",
        "hidden" => "隐藏",
        _ => ReleaseStatus
    };
    public string UpdatedAt { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string ThumbnailUrl { get; set; } = string.Empty;
    [ObservableProperty] private Bitmap? _thumbnailBitmap;
}

public sealed record UserLanguageItem(string Key, string Label);

public sealed record ActivityBarItem(string Label, int Count, double Ratio);

public sealed class UserVrcxInfoStats
{
    public int JoinCount { get; set; }
    public long TimeSpentMs { get; set; }
    public string LastSeenIso { get; set; } = string.Empty;
    public string SecondLastSeenIso { get; set; } = string.Empty;
    public string LastPresenceType { get; set; } = string.Empty;
    public string LastPresenceAtIso { get; set; } = string.Empty;
    public string LatestFriendLogType { get; set; } = string.Empty; // Friend | Unfriend
    public string LatestFriendLogAtIso { get; set; } = string.Empty;
    public List<string> FriendLogHistoryLines { get; } = new();
}

public sealed class UserActivityStatsSummary
{
    public int TotalEvents { get; set; }
    public string PeakDayLabel { get; set; } = "—";
    public string PeakHourLabel { get; set; } = "—";
    public string LastSeenIso { get; set; } = string.Empty;
    public int JoinCount { get; set; }
    public int TimeTogetherMinutes { get; set; }
    public List<ActivityBarItem> DailyBars { get; } = new();
    public List<ActivityBarItem> HourlyBars { get; } = new();
}

public sealed class UserDetailFullPayload
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string State { get; set; } = "offline";
    public string Status { get; set; } = "offline";
    public string StatusDescription { get; set; } = string.Empty;
    public string Bio { get; set; } = string.Empty;
    public List<string> BioLinks { get; set; } = new();
    public string Note { get; set; } = string.Empty;
    public string Pronouns { get; set; } = string.Empty;
    public string Location { get; set; } = "offline";
    public string TravelingToLocation { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public string LastPlatform { get; set; } = string.Empty;
    public string LastActivity { get; set; } = string.Empty;
    public string LastLogin { get; set; } = string.Empty;
    public string DateJoined { get; set; } = string.Empty;
    public bool IsFriend { get; set; }
    public string FriendKey { get; set; } = string.Empty;
    public string FriendRequestStatus { get; set; } = string.Empty; // none | incoming | outgoing
    public bool AllowAvatarCopying { get; set; }
    public bool IsBoopingEnabled { get; set; }
    public bool HasSharedConnectionsOptOut { get; set; }
    public bool HasDiscordFriendsOptOut { get; set; }
    public bool HasReducedProfileAnimations { get; set; }
    public bool AgeVerified { get; set; }
    public string AgeVerificationStatus { get; set; } = string.Empty;
    public bool IsEconomyCreator { get; set; }
    public string DiscordHandle { get; set; } = string.Empty;
    public string DiscordId { get; set; } = string.Empty;
    public string TrustRank { get; set; } = "Visitor";
    public string TrustColorHex { get; set; } = "#9CA3AF";
    public bool IsVrcPlus { get; set; }
    public bool IsModerator { get; set; }
    public string UserIconUrl { get; set; } = string.Empty;
    public string ProfilePicOverrideUrl { get; set; } = string.Empty;
    public string ProfilePicOverrideThumbnailUrl { get; set; } = string.Empty;
    public string CurrentAvatarImageUrl { get; set; } = string.Empty;
    public string CurrentAvatarThumbnailUrl { get; set; } = string.Empty;
    public List<string> CurrentAvatarTags { get; set; } = new();
    public string CurrentAvatarId { get; set; } = string.Empty;
    public string CurrentAvatarName { get; set; } = string.Empty;
    public string FallbackAvatar { get; set; } = string.Empty;
    public bool IsBlocked { get; set; }
    public bool IsMuted { get; set; }
    public string HomeLocation { get; set; } = string.Empty;
    public string BannerUrl { get; set; } = string.Empty;
    public string BannerColor { get; set; } = string.Empty;
    public List<UserLanguageItem> Languages { get; set; } = new();
    public List<UserBadgeItem> Badges { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    public string RawJsonPretty { get; set; } = "{}";
}
