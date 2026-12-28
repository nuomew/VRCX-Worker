using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.Models;

public sealed partial class NavItemModel : ObservableObject
{
    public string Key { get; init; } = string.Empty;
    public string TargetPageKey { get; init; } = string.Empty;
    public string SubTab { get; init; } = string.Empty;
    public Geometry? IconGeometry { get; init; }
    public string LabelKey { get; init; } = string.Empty;
    public bool IsFolder { get; init; }
    public bool IsDirectAccess { get; init; }
    public string ShortcutKey1 { get; init; } = string.Empty;
    public string ShortcutKey2 { get; init; } = string.Empty;
    public bool HasShortcut => !string.IsNullOrEmpty(ShortcutKey1);
    public ObservableCollection<NavItemModel> Children { get; } = new();

    [ObservableProperty] private string _label = string.Empty;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _hasActiveChild;
    [ObservableProperty] private int _badgeCount;

    public bool IsHighlighted => IsActive || HasActiveChild;
    public bool ShowExpandedChildren => IsFolder && IsExpanded;

    partial void OnIsActiveChanged(bool value) => OnPropertyChanged(nameof(IsHighlighted));
    partial void OnHasActiveChildChanged(bool value) => OnPropertyChanged(nameof(IsHighlighted));
    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ShowExpandedChildren));
}

public sealed partial class FriendItem : ObservableObject
{
    public string UserId { get; set; } = string.Empty;
    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnline))]
    [NotifyPropertyChangedFor(nameof(IsActiveWeb))]
    [NotifyPropertyChangedFor(nameof(StatusColorHex))]
    [NotifyPropertyChangedFor(nameof(LocationCardDotColorHex))]
    [NotifyPropertyChangedFor(nameof(StatusLabelZh))]
    [NotifyPropertyChangedFor(nameof(StatusOrDescription))]
    [NotifyPropertyChangedFor(nameof(LocationDisplay))]
    [NotifyPropertyChangedFor(nameof(SidebarSubtitleFlat))]
    [NotifyPropertyChangedFor(nameof(SidebarSubtitleGrouped))]
    [NotifyPropertyChangedFor(nameof(HasSidebarSubtitleFlat))]
    [NotifyPropertyChangedFor(nameof(HasSidebarSubtitleGrouped))]
    [NotifyPropertyChangedFor(nameof(ShowWorldBackgroundOnFriendCard))]
    private string _state = string.Empty; // online | active | offline

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnline))]
    [NotifyPropertyChangedFor(nameof(IsActiveWeb))]
    [NotifyPropertyChangedFor(nameof(StatusColorHex))]
    [NotifyPropertyChangedFor(nameof(LocationCardDotColorHex))]
    [NotifyPropertyChangedFor(nameof(StatusLabelZh))]
    [NotifyPropertyChangedFor(nameof(StatusOrDescription))]
    private string _status = "offline"; // active | join me | ask me | busy | offline

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusOrDescription))]
    [NotifyPropertyChangedFor(nameof(HasStatusDescription))]
    [NotifyPropertyChangedFor(nameof(SidebarSubtitleFlat))]
    [NotifyPropertyChangedFor(nameof(SidebarSubtitleGrouped))]
    [NotifyPropertyChangedFor(nameof(HasSidebarSubtitleFlat))]
    [NotifyPropertyChangedFor(nameof(HasSidebarSubtitleGrouped))]
    private string _statusDescription = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnline))]
    [NotifyPropertyChangedFor(nameof(IsActiveWeb))]
    [NotifyPropertyChangedFor(nameof(StatusColorHex))]
    [NotifyPropertyChangedFor(nameof(LocationCardDotColorHex))]
    [NotifyPropertyChangedFor(nameof(StatusLabelZh))]
    [NotifyPropertyChangedFor(nameof(LocationDisplay))]
    [NotifyPropertyChangedFor(nameof(ParsedLocation))]
    [NotifyPropertyChangedFor(nameof(RegionCode))]
    [NotifyPropertyChangedFor(nameof(RegionColorHex))]
    [NotifyPropertyChangedFor(nameof(AccessTypeLabelZh))]
    [NotifyPropertyChangedFor(nameof(HasRegionBadge))]
    [NotifyPropertyChangedFor(nameof(IsRealWorldLocation))]
    [NotifyPropertyChangedFor(nameof(HasRealWorldId))]
    [NotifyPropertyChangedFor(nameof(CanInviteSelfToInstance))]
    [NotifyPropertyChangedFor(nameof(SidebarSubtitleFlat))]
    [NotifyPropertyChangedFor(nameof(SidebarSubtitleGrouped))]
    [NotifyPropertyChangedFor(nameof(HasSidebarSubtitleFlat))]
    [NotifyPropertyChangedFor(nameof(HasSidebarSubtitleGrouped))]
    [NotifyPropertyChangedFor(nameof(EffectiveBackgroundWorldId))]
    [NotifyPropertyChangedFor(nameof(ShowWorldBackgroundOnFriendCard))]
    private string _location = "offline";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveBackgroundWorldId))]
    [NotifyPropertyChangedFor(nameof(ShowWorldBackgroundOnFriendCard))]
    private string _travelingToLocation = string.Empty;

    [ObservableProperty] private string _worldId = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocationDisplay))]
    [NotifyPropertyChangedFor(nameof(SidebarSubtitleFlat))]
    private string _worldName = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocationDisplay))]
    [NotifyPropertyChangedFor(nameof(SidebarSubtitleFlat))]
    private string _groupName = string.Empty;
    [ObservableProperty] private string _worldThumbnailUrl = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWorldBackground))]
    [NotifyPropertyChangedFor(nameof(ShowWorldBackgroundOnFriendCard))]
    private Bitmap? _worldBackgroundBitmap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnline))]
    [NotifyPropertyChangedFor(nameof(IsActiveWeb))]
    [NotifyPropertyChangedFor(nameof(PlatformLabel))]
    [NotifyPropertyChangedFor(nameof(HasPlatformBadge))]
    [NotifyPropertyChangedFor(nameof(ShowWorldBackgroundOnFriendCard))]
    private string _platform = string.Empty;
    [ObservableProperty] private string _lastPlatform = string.Empty;
    [ObservableProperty] private string _bio = string.Empty;
    [ObservableProperty] private string _note = string.Empty;
    [ObservableProperty] private string _memo = string.Empty;
    [ObservableProperty] private string _pronouns = string.Empty;
    [ObservableProperty] private string _developerType = string.Empty;
    [ObservableProperty] private bool _ageVerified;
    [ObservableProperty] private bool _isVrcPlus;
    [ObservableProperty] private string _trustRank = "Visitor";
    [ObservableProperty] private string _trustColorHex = "#CCCCCC";
    [ObservableProperty] private string _userIconUrl = string.Empty;
    [ObservableProperty] private string _profilePicOverrideUrl = string.Empty;
    [ObservableProperty] private string _currentAvatarImageUrl = string.Empty;
    [ObservableProperty] private string _avatarThumbnailUrl = string.Empty;
    [ObservableProperty] private string _fullAvatarImageUrl = string.Empty;
    [ObservableProperty] private string _bannerUrl = string.Empty;
    [ObservableProperty] private string _bannerColor = string.Empty;
    [ObservableProperty] private string _lastLogin = string.Empty;
    [ObservableProperty] private string _lastActivity = string.Empty;
    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private string _favoriteGroup = string.Empty;
    [ObservableProperty] private Bitmap? _avatarBitmap;
    [ObservableProperty] private bool _isSelectedForBulk;
    [ObservableProperty] private int _rowNumber;
    [ObservableProperty] private string _languagesLabel = string.Empty;
    [ObservableProperty] private string _socialLinksLabel = string.Empty;
    [ObservableProperty] private int _sharedFriendsCount;
    [ObservableProperty] private string _timeSpentTogetherText = "—";
    [ObservableProperty] private string _lastSeenText = "—";
    [ObservableProperty] private string _dateJoined = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnlineDurationText))]
    [NotifyPropertyChangedFor(nameof(HasOnlineDuration))]
    [NotifyPropertyChangedFor(nameof(SidebarSubtitleGrouped))]
    [NotifyPropertyChangedFor(nameof(HasSidebarSubtitleGrouped))]
    private long _onlineForMs;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnlineDurationText))]
    [NotifyPropertyChangedFor(nameof(HasOnlineDuration))]
    [NotifyPropertyChangedFor(nameof(SidebarSubtitleGrouped))]
    [NotifyPropertyChangedFor(nameof(HasSidebarSubtitleGrouped))]
    private long _locationAtMs;

    public List<string> BioLinks { get; set; } = new();
    public List<string> Tags { get; set; } = new();

    public string DateJoinedShort => string.IsNullOrWhiteSpace(DateJoined) ? "—" : (DateJoined.Length >= 10 ? DateJoined[..10] : DateJoined);
    public string LastLoginShort => FeedEntryItem.FormatShortTime(LastLogin);
    public string TrustRankZh => ResolveTrustRankZh(TrustRank);
    public string StatusOrDescription => !string.IsNullOrWhiteSpace(StatusDescription) ? StatusDescription : StatusLabelZh;
    public bool HasStatusDescription => !string.IsNullOrWhiteSpace(StatusDescription);
    public bool HasWorldBackground => WorldBackgroundBitmap != null;
    public string EffectiveBackgroundWorldId
    {
        get
        {
            if (IsRealWorldLocation && !string.IsNullOrWhiteSpace(ParsedLocation.WorldId))
            {
                return ParsedLocation.WorldId;
            }
            if (string.Equals(Location, "traveling", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(TravelingToLocation))
            {
                return VrchatLocationParser.ParseLocation(TravelingToLocation).WorldId ?? string.Empty;
            }
            return string.Empty;
        }
    }
    public bool ShowWorldBackgroundOnFriendCard =>
        IsOnline && !string.IsNullOrWhiteSpace(EffectiveBackgroundWorldId) && WorldBackgroundBitmap != null;
    public ParsedLocationInfo ParsedLocation => VrchatLocationParser.ParseLocation(Location);
    public string RegionCode => ParsedLocation.RegionUpper;
    public string RegionColorHex => ParsedLocation.RegionColorHex;
    public string AccessTypeLabelZh => ParsedLocation.AccessTypeLabelZh;
    public bool IsRealWorldLocation => ParsedLocation.IsRealInstance;
    public bool HasRealWorldId => !string.IsNullOrWhiteSpace(ParsedLocation.WorldId);
    public bool CanInviteSelfToInstance => VrchatLocationParser.CanInviteSelf(Location);
    public bool HasRegionBadge => IsOnline && !string.IsNullOrWhiteSpace(RegionCode);
    public bool HasPlatformBadge => IsOnline && !string.IsNullOrWhiteSpace(PlatformLabel);
    public bool HasOnlineDuration => IsOnline && !string.IsNullOrEmpty(OnlineDurationText);
    public string OnlineDurationText => LocationAtMs > 0
        ? VrchatLocationParser.FormatElapsedSinceMs(LocationAtMs)
        : (OnlineForMs > 0 ? VrchatLocationParser.FormatElapsedSinceMs(OnlineForMs) : string.Empty);

    /// <summary>1:1 Web `FriendsLocationsCard.vue` dot color (including status-tinted hollow ring for active web users).</summary>
    public string LocationCardDotColorHex
    {
        get
        {
            if (!IsOnline && !IsActiveWeb) return "#737F8D";
            return (Status ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "join me" => "#00B8FF",
                "ask me" => "#E97C03",
                "busy" => "#C80928",
                "active" => "#2ED319",
                _ => IsActiveWeb ? "#2ED319" : "#2ED319"
            };
        }
    }

    public string StatusLabelZh
    {
        get
        {
            if (!IsOnline && IsActiveWeb) return "网页活跃";
            if (!IsOnline) return "离线";
            return ResolveStatusLabelZh(Status);
        }
    }

    public static string ResolveStatusLabelZh(string? status) => (status ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "join me" => "欢迎加入",
        "ask me" => "请求加入",
        "busy" => "忙碌",
        "active" => "在线",
        _ => "在线"
    };

    public bool IsOnline
    {
        get
        {
            if (string.Equals(Platform, "web", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Location, "active", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (string.Equals(State, "online", StringComparison.OrdinalIgnoreCase)) return true;
            return !string.IsNullOrWhiteSpace(Location) &&
                   !Location.Equals("offline", StringComparison.OrdinalIgnoreCase) &&
                   !Location.Equals("active", StringComparison.OrdinalIgnoreCase);
        }
    }

    public bool IsActiveWeb =>
        !IsOnline &&
        (string.Equals(State, "active", StringComparison.OrdinalIgnoreCase) ||
         Location.Equals("active", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(Platform, "web", StringComparison.OrdinalIgnoreCase));

    public string StatusColorHex => ResolveStatusColor(Status, IsOnline, IsActiveWeb);

    public string PlatformLabel => Platform.ToLowerInvariant() switch
    {
        "standalonewindows" => "PC",
        "android" => "Quest",
        "ios" => "iOS",
        "web" or "offline" => "",
        _ => string.IsNullOrWhiteSpace(Platform) ? "" : Platform
    };

    public string PlatformColorHex => Platform.ToLowerInvariant() switch
    {
        "standalonewindows" => "#0078D4",
        "android" => "#3DDC84",
        "ios" => "#8E8E93",
        _ => "#64748B"
    };

    public string LocationDisplay
    {
        get
        {
            if (!IsOnline) return IsActiveWeb ? "网页活跃" : "离线";
            return VrchatLocationParser.FormatLocationDisplayText(Location, WorldName, GroupName);
        }
    }

    /// <summary>1:1 Web `FriendItem.vue` subtitle when flat (shows location for online, statusDescription for active/offline).</summary>
    public string SidebarSubtitleFlat => IsOnline
        ? LocationDisplay
        : (StatusDescription ?? string.Empty).Trim();

    /// <summary>1:1 Web `FriendItem.vue` subtitle inside instance groups (shows timer if available + optional statusDescription).</summary>
    public string SidebarSubtitleGrouped
    {
        get
        {
            if (!IsOnline) return (StatusDescription ?? string.Empty).Trim();
            string dur = OnlineDurationText;
            if (!string.IsNullOrEmpty(dur)) return dur;
            return !string.IsNullOrWhiteSpace(StatusDescription) ? StatusDescription.Trim() : AccessTypeLabelZh;
        }
    }

    public bool HasSidebarSubtitleFlat => !string.IsNullOrWhiteSpace(SidebarSubtitleFlat);
    public bool HasSidebarSubtitleGrouped => !string.IsNullOrWhiteSpace(SidebarSubtitleGrouped);

    public void RefreshDurationTick()
    {
        OnPropertyChanged(nameof(OnlineDurationText));
        OnPropertyChanged(nameof(HasOnlineDuration));
        OnPropertyChanged(nameof(SidebarSubtitleGrouped));
        OnPropertyChanged(nameof(HasSidebarSubtitleGrouped));
    }

    public static string ResolveTrustRankZh(string? rank) => (rank ?? string.Empty).Trim() switch
    {
        "Moderator" => "管理员",
        "Trusted" or "Trusted User" => "信任用户",
        "Known" or "Known User" => "知名用户",
        "User" => "普通用户",
        "New User" => "新手用户",
        "Visitor" => "访客",
        _ => string.IsNullOrWhiteSpace(rank) ? "访客" : rank
    };

    public static string ResolveStatusColor(string? status, bool isOnline, bool isActiveWeb)
    {
        if (!isOnline && !isActiveWeb) return "#737F8D";
        if (!isOnline && isActiveWeb) return "#F4E05E";
        return (status ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "join me" => "#00B8FF",
            "ask me" => "#E97C03",
            "busy" => "#C80928",
            "active" => "#2ED319",
            _ => "#2ED319"
        };
    }

    public static (string Rank, string ColorHex) ResolveTrustFromTags(IEnumerable<string?>? tags)
    {
        if (tags == null) return ("Visitor", "#9CA3AF");
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? t in tags)
        {
            if (!string.IsNullOrWhiteSpace(t)) set.Add(t);
        }
        if (set.Contains("admin_moderator")) return ("Moderator", "#B52626");
        if (set.Contains("system_trust_legend") || set.Contains("system_trust_veteran")) return ("Trusted", "#8143E6");
        if (set.Contains("system_trust_trusted")) return ("Known", "#FF7B42");
        if (set.Contains("system_trust_known")) return ("User", "#2BCF5C");
        if (set.Contains("system_trust_basic")) return ("New User", "#1778FF");
        return ("Visitor", "#9CA3AF");
    }
}

public sealed partial class WorldLocationGroup : ObservableObject
{
    public string Location { get; set; } = string.Empty;
    public string WorldId { get; set; } = string.Empty;
    public string GroupId { get; set; } = string.Empty;
    [ObservableProperty] private string _worldName = string.Empty;
    [ObservableProperty] private string _worldDisplayTitle = string.Empty;
    [ObservableProperty] private string _instanceLabel = string.Empty;
    [ObservableProperty] private string _accessTypeLabel = string.Empty;
    [ObservableProperty] private string _regionCode = string.Empty;
    [ObservableProperty] private string _regionColorHex = "#64748B";
    [ObservableProperty] private bool _isPrivateRoom;
    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty] private string _thumbnailUrl = string.Empty;
    [ObservableProperty] private Bitmap? _thumbnailBitmap;
    public ObservableCollection<FriendItem> Friends { get; } = new();
    public int FriendCount => Friends.Count;
    public string CountText => $"({Friends.Count})";
    public string EffectiveDisplayTitle => !string.IsNullOrWhiteSpace(WorldDisplayTitle) ? WorldDisplayTitle : WorldName;
    public bool HasRegion => !string.IsNullOrWhiteSpace(RegionCode);
    public bool HasAccessType => !string.IsNullOrWhiteSpace(AccessTypeLabel);
    public bool CanLaunch => VrchatLocationParser.CanInviteSelf(Location);
}

public sealed class FeedQueryRequest
{
    public IReadOnlyList<string> Types { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> VipList { get; init; } = Array.Empty<string>();
    public string Search { get; init; } = string.Empty;
    public int Limit { get; init; } = 21;
    public string DateFrom { get; init; } = string.Empty;
    public string DateTo { get; init; } = string.Empty;
    public string BeforeCreatedAt { get; init; } = string.Empty;
    public bool BeforeInclusive { get; init; }
}

public sealed class BioLinkDiffEntry
{
    public string Url { get; init; } = string.Empty;
    public string Prefix { get; init; } = string.Empty;
    public string ColorHex { get; init; } = "#3B82F6";
    public bool IsRemoved { get; init; }
}

public sealed partial class FeedEntryItem : ObservableObject
{
    public long Id { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string LocalTimeText => FormatShortTime(CreatedAt);
    public string FullLocalTimeText => FormatFullTime(CreatedAt);
    public string Type { get; set; } = string.Empty; // Online | Offline | GPS | Status | Bio | Avatar
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public string PreviousLocation { get; set; } = string.Empty;
    public string WorldName { get; set; } = string.Empty;
    public string PreviousWorldName { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PreviousStatus { get; set; } = string.Empty;
    public string StatusDescription { get; set; } = string.Empty;
    public string PreviousStatusDescription { get; set; } = string.Empty;
    public string AvatarName { get; set; } = string.Empty;
    public string PreviousAvatarName { get; set; } = string.Empty;
    public string CurrentAvatarImageUrl { get; set; } = string.Empty;
    public string CurrentAvatarThumbnailImageUrl { get; set; } = string.Empty;
    public string PreviousCurrentAvatarImageUrl { get; set; } = string.Empty;
    public string PreviousCurrentAvatarThumbnailImageUrl { get; set; } = string.Empty;
    public string Bio { get; set; } = string.Empty;
    public string PreviousBio { get; set; } = string.Empty;
    public List<string> BioLinks { get; set; } = new();
    public List<string> PreviousBioLinks { get; set; } = new();

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private Bitmap? _currentAvatarBitmap;
    [ObservableProperty] private Bitmap? _previousAvatarBitmap;

    public bool IsGpsType => string.Equals(Type, "GPS", StringComparison.OrdinalIgnoreCase);
    public bool IsOnlineType => string.Equals(Type, "Online", StringComparison.OrdinalIgnoreCase);
    public bool IsOfflineType => string.Equals(Type, "Offline", StringComparison.OrdinalIgnoreCase);
    public bool IsLocationType => IsGpsType || IsOnlineType || IsOfflineType;
    public bool IsStatusType => string.Equals(Type, "Status", StringComparison.OrdinalIgnoreCase);
    public bool IsAvatarType => string.Equals(Type, "Avatar", StringComparison.OrdinalIgnoreCase);
    public bool IsBioType => string.Equals(Type, "Bio", StringComparison.OrdinalIgnoreCase);
    public bool IsOtherType => !IsLocationType && !IsStatusType && !IsAvatarType && !IsBioType;

    public bool HasLocation => !string.IsNullOrWhiteSpace(Location);
    public bool HasPreviousLocation => !string.IsNullOrWhiteSpace(PreviousLocation);
    public bool HasPreviousAvatar =>
        !string.IsNullOrWhiteSpace(PreviousAvatarName) ||
        !string.IsNullOrWhiteSpace(PreviousCurrentAvatarThumbnailImageUrl) ||
        !string.IsNullOrWhiteSpace(PreviousCurrentAvatarImageUrl) ||
        PreviousAvatarBitmap != null;
    public bool HasCurrentAvatar =>
        !string.IsNullOrWhiteSpace(AvatarName) ||
        !string.IsNullOrWhiteSpace(CurrentAvatarThumbnailImageUrl) ||
        !string.IsNullOrWhiteSpace(CurrentAvatarImageUrl) ||
        CurrentAvatarBitmap != null;
    public bool HasDuration => DurationMs > 0;
    public string DurationText => Services.Batch1ImageProcessor.FormatFeedDuration(DurationMs);
    public bool HasBioLinks => BioLinks.Count > 0 || PreviousBioLinks.Count > 0;
    public string BioLinksText => BioLinks.Count > 0 ? string.Join("\n", BioLinks) : string.Empty;
    public List<BioLinkDiffEntry> BioLinkDiffItems => BuildBioLinkDiffItems();
    public bool HasBioLinkDiffItems => BioLinkDiffItems.Count > 0;
    public string BioDiffText => Services.Batch1ImageProcessor.BuildBioDiffDisplay(PreviousBio, Bio);
    public string BioSnippetText => (Bio ?? string.Empty).Replace("\r\n", " ").Replace('\n', ' ').Trim();
    public string ExpandFallbackText => !string.IsNullOrWhiteSpace(Detail) ? Detail : "暂无更多详细信息";
    public bool ShowExpandFallback =>
        IsOtherType ||
        (IsLocationType && !HasLocation && !HasPreviousLocation) ||
        (IsAvatarType && !HasPreviousAvatar && !HasCurrentAvatar) ||
        (IsBioType && string.IsNullOrWhiteSpace(BioDiffText) && !HasBioLinkDiffItems);

    public string LocationDisplayText => FormatLocationDisplay(Location, WorldName, GroupName);
    public string PreviousLocationDisplayText => FormatLocationDisplay(PreviousLocation, PreviousWorldName, string.Empty);
    public bool CanOpenLocation => !string.IsNullOrWhiteSpace(VrchatLocationParser.ParseLocation(Location).WorldId);
    public bool CanOpenPreviousLocation => !string.IsNullOrWhiteSpace(VrchatLocationParser.ParseLocation(PreviousLocation).WorldId);

    public string StatusColorHex => ResolveFeedStatusColor(Status);
    public string PreviousStatusColorHex => ResolveFeedStatusColor(PreviousStatus);
    public bool IsStatusOnlyDotChange =>
        IsStatusType &&
        string.Equals((StatusDescription ?? string.Empty).Trim(), (PreviousStatusDescription ?? string.Empty).Trim(), StringComparison.Ordinal);
    public bool IsStatusWithDescription => IsStatusType && !IsStatusOnlyDotChange;

    public string TypeColorHex => Type switch
    {
        "Online" => "#2ED319",
        "Offline" => "#737F8D",
        "GPS" => "#009FE8",
        "Status" => "#E97C03",
        "Bio" => "#A855F7",
        "Avatar" => "#EC4899",
        _ => "#64748B"
    };

    public string TypeLabelZh => Type switch
    {
        "GPS" => "位置变动",
        "Online" => "上线",
        "Offline" => "下线",
        "Status" => "状态变动",
        "Avatar" => "模型变动",
        "Bio" => "简介变更",
        _ => Type
    };

    private List<BioLinkDiffEntry> BuildBioLinkDiffItems()
    {
        var prev = (PreviousBioLinks ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();
        var curr = (BioLinks ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();
        var list = new List<BioLinkDiffEntry>();
        if (prev.Count == 0 && curr.Count == 0) return list;
        if (prev.Count == 0 || prev.SequenceEqual(curr, StringComparer.Ordinal))
        {
            foreach (string u in curr)
            {
                list.Add(new BioLinkDiffEntry { Url = u, Prefix = string.Empty, ColorHex = "#3B82F6", IsRemoved = false });
            }
            return list;
        }
        var prevSet = new HashSet<string>(prev, StringComparer.Ordinal);
        var currSet = new HashSet<string>(curr, StringComparer.Ordinal);
        foreach (string u in prev)
        {
            if (!currSet.Contains(u))
            {
                list.Add(new BioLinkDiffEntry { Url = u, Prefix = "- ", ColorHex = "#EF4444", IsRemoved = true });
            }
        }
        foreach (string u in curr)
        {
            bool added = !prevSet.Contains(u);
            list.Add(new BioLinkDiffEntry
            {
                Url = u,
                Prefix = added ? "+ " : string.Empty,
                ColorHex = added ? "#22C55E" : "#3B82F6",
                IsRemoved = false
            });
        }
        return list;
    }

    private static string ResolveFeedStatusColor(string? status)
    {
        string normalized = (status ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized) || normalized == "offline") return "#737F8D";
        return FriendItem.ResolveStatusColor(normalized, isOnline: true, isActiveWeb: false);
    }

    private static string FormatLocationDisplay(string? location, string? worldName, string? groupName)
    {
        string raw = (location ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        if (string.Equals(raw, "private", StringComparison.OrdinalIgnoreCase)) return "私人房间";
        if (string.Equals(raw, "traveling", StringComparison.OrdinalIgnoreCase)) return "正在传送";
        if (string.Equals(raw, "offline", StringComparison.OrdinalIgnoreCase)) return "离线";
        var parsed = VrchatLocationParser.ParseLocation(raw);
        string title = !string.IsNullOrWhiteSpace(worldName)
            ? worldName.Trim()
            : (!string.IsNullOrWhiteSpace(parsed.WorldId) ? parsed.WorldId : raw);
        var suffix = new List<string>();
        if (!string.IsNullOrWhiteSpace(parsed.InstanceName)) suffix.Add("#" + parsed.InstanceName);
        if (!string.IsNullOrWhiteSpace(parsed.AccessTypeLabelZh)) suffix.Add(parsed.AccessTypeLabelZh);
        if (!string.IsNullOrWhiteSpace(parsed.RegionUpper)) suffix.Add(parsed.RegionUpper);
        if (!string.IsNullOrWhiteSpace(groupName)) suffix.Add(groupName.Trim());
        return suffix.Count > 0 ? $"{title} ({string.Join(" · ", suffix)})" : title;
    }

    public static string FormatShortTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        if (DateTimeOffset.TryParse(iso, out DateTimeOffset dto))
        {
            return dto.ToLocalTime().ToString("MM-dd HH:mm:ss");
        }
        return iso;
    }

    public static string FormatFullTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        if (DateTimeOffset.TryParse(iso, out DateTimeOffset dto))
        {
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
        return iso;
    }
}

public sealed class GameLogQueryRequest
{
    public IReadOnlyList<string> Types { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> VipList { get; init; } = Array.Empty<string>();
    public string Search { get; init; } = string.Empty;
    public string ExcludeUserId { get; init; } = string.Empty;
    public int Limit { get; init; } = 21;
    public string DateFrom { get; init; } = string.Empty;
    public string DateTo { get; init; } = string.Empty;
    public string BeforeCreatedAt { get; init; } = string.Empty;
    public bool BeforeInclusive { get; init; }
}

public sealed class HistoryDateMonthItem
{
    public string Month { get; init; } = string.Empty; // YYYY-MM
    public int ApproxRows { get; init; }
    public string DisplayLabel => ApproxRows > 0 ? $"{Month}（约 {ApproxRows} 条）" : Month;
}

public sealed class HistoryDatesResponse
{
    public string Scope { get; init; } = string.Empty;
    public List<HistoryDateMonthItem> Months { get; init; } = new();
    public string MinMonth { get; init; } = string.Empty;
    public string MaxMonth { get; init; } = string.Empty;
    public string ActiveMonth { get; init; } = string.Empty;
    public List<string> Days { get; init; } = new();
    public bool DaysPartial { get; init; }
    public string LatestDay { get; init; } = string.Empty;
    public string EarliestDay { get; init; } = string.Empty;
}

public sealed class PaginationPageButtonItem
{
    public int PageNumber { get; init; }
    public bool IsEllipsis { get; init; }
    public bool IsCurrent { get; init; }
    public string Label => IsEllipsis ? "…" : PageNumber.ToString();
    public bool IsPageButton => !IsEllipsis;
}

public sealed class CalendarDayCellItem
{
    public string DateKey { get; init; } = string.Empty; // YYYY-MM-DD or "" for padding cell
    public string DayText { get; init; } = string.Empty;
    public bool IsPlaceholder { get; init; }
    public bool IsRecorded { get; init; }
    public bool IsSelected { get; init; }
    public bool IsEnabled => !IsPlaceholder && IsRecorded;
}

public sealed class CalendarMonthCellItem
{
    public string MonthKey { get; init; } = string.Empty; // YYYY-MM
    public string Label { get; init; } = string.Empty;    // 1月 .. 12月
    public int ApproxRows { get; init; }
    public bool IsRecorded { get; init; }
    public bool IsSelected { get; init; }
    public bool HasApproxRows => ApproxRows > 0;
    public string ApproxRowsText => ApproxRows >= 10000
        ? $"{ApproxRows / 1000.0:F0}k"
        : (ApproxRows >= 1000 ? $"{ApproxRows / 1000.0:F1}k" : (ApproxRows > 0 ? ApproxRows.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty));
}

public sealed class CalendarYearMonthGroupItem
{
    public string Year { get; init; } = string.Empty;
    public List<CalendarMonthCellItem> Months { get; init; } = new();
}

public sealed partial class FriendsLocationFavoriteGroup : ObservableObject
{
    public string GroupKey { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    [ObservableProperty] private bool _isCollapsed;
    public ObservableCollection<FriendItem> Friends { get; } = new();
    public int FriendCount => Friends.Count;
    public string CountText => $"({Friends.Count})";
    public bool IsExpanded => !IsCollapsed;
    partial void OnIsCollapsedChanged(bool value) => OnPropertyChanged(nameof(IsExpanded));
}

public sealed class GameLogRowItem
{
    public long Id { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string LocalTimeText => FeedEntryItem.FormatShortTime(CreatedAt);
    public string FullLocalTimeText => FeedEntryItem.FormatFullTime(CreatedAt);
    public string Type { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string WorldId { get; set; } = string.Empty;
    public string WorldName { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string VideoUrl { get; set; } = string.Empty;
    public string VideoName { get; set; } = string.Empty;
    public string VideoId { get; set; } = string.Empty;
    public string ResourceUrl { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    [Newtonsoft.Json.JsonIgnore]
    public int DurationSeconds
    {
        get => (int)Math.Clamp(DurationMs / 1000L, 0L, int.MaxValue);
        set => DurationMs = Math.Max(0, value) * 1000L;
    }
    public bool IsFriend { get; set; }
    public bool IsFavorite { get; set; }
    public string DurationText => Services.Batch1ImageProcessor.FormatGameLogDurationMs(DurationMs);

    public bool IsLocationRow => string.Equals(Type, "Location", StringComparison.OrdinalIgnoreCase);
    public bool IsVideoPlayRow => string.Equals(Type, "VideoPlay", StringComparison.OrdinalIgnoreCase);
    public bool IsJoinOrLeaveRow =>
        string.Equals(Type, "OnPlayerJoined", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Type, "OnPlayerLeft", StringComparison.OrdinalIgnoreCase);
    public bool IsResourceLoadRow =>
        string.Equals(Type, "StringLoad", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Type, "ImageLoad", StringComparison.OrdinalIgnoreCase);

    public string LocationDisplayText => FormatLocationDisplay(Location, WorldName, GroupName);
    public bool CanOpenLocation => IsLocationRow && !string.IsNullOrWhiteSpace(VrchatLocationParser.ParseLocation(Location).WorldId);
    public bool HasClickableBadgeLocation => !IsLocationRow && !string.IsNullOrWhiteSpace(VrchatLocationParser.ParseLocation(Location).WorldId);
    public bool CanOpenVideoUrl =>
        IsVideoPlayRow &&
        !string.IsNullOrWhiteSpace(VideoUrl) &&
        !string.Equals(VideoId, "PopcornPalace", StringComparison.OrdinalIgnoreCase);
    public bool CanOpenResourceUrl => IsResourceLoadRow && !string.IsNullOrWhiteSpace(ResourceUrl);

    /// <summary>1:1 Web `GameLog/columns.jsx`: detail column is intentionally blank for OnPlayerJoined/OnPlayerLeft.</summary>
    public string TableDetailText => Services.Batch1ImageProcessor.FormatGameLogTableDetail(this);
    public bool ShowPlainTableDetail => !CanOpenLocation && !CanOpenVideoUrl && !CanOpenResourceUrl && !string.IsNullOrWhiteSpace(TableDetailText);

    public bool ShowUserButton => !string.IsNullOrWhiteSpace(DisplayName);
    public bool HasUserRelation => IsFriend || IsFavorite;
    public string UserRelationGlyph => IsFavorite ? "★" : (IsFriend ? "●" : string.Empty);
    public string UserRelationColorHex => IsFavorite ? "#F59E0B" : "#22C55E";

    public string TypeColorHex => Type switch
    {
        "Location" => "#009FE8",
        "OnPlayerJoined" => "#2ED319",
        "OnPlayerLeft" => "#EF4444",
        "PortalSpawn" => "#A855F7",
        "VideoPlay" => "#E97C03",
        _ => "#94A3B8"
    };

    public string TypeLabelZh => Type switch
    {
        "Location" => "位置变动",
        "OnPlayerJoined" => "玩家加入",
        "OnPlayerLeft" => "玩家离开",
        "VideoPlay" => "视频播放",
        "Event" => "事件",
        "External" => "外部事件",
        "StringLoad" => "字符串加载",
        "ImageLoad" => "图片加载",
        "PortalSpawn" => "传送门",
        _ => Type
    };

    public bool CanDeleteRow =>
        !string.Equals(Type, "OnPlayerJoined", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(Type, "OnPlayerLeft", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(Type, "Location", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(Type, "PortalSpawn", StringComparison.OrdinalIgnoreCase);

    internal static string FormatLocationDisplay(string? location, string? worldName, string? groupName)
    {
        string raw = (location ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw)) return (worldName ?? string.Empty).Trim();
        if (string.Equals(raw, "private", StringComparison.OrdinalIgnoreCase)) return "私人房间";
        if (string.Equals(raw, "traveling", StringComparison.OrdinalIgnoreCase)) return "正在传送";
        if (string.Equals(raw, "offline", StringComparison.OrdinalIgnoreCase)) return "离线";
        var parsed = VrchatLocationParser.ParseLocation(raw);
        string title = !string.IsNullOrWhiteSpace(worldName)
            ? worldName.Trim()
            : (!string.IsNullOrWhiteSpace(parsed.WorldId) ? parsed.WorldId : raw);
        var suffix = new List<string>();
        if (!string.IsNullOrWhiteSpace(parsed.InstanceName)) suffix.Add("#" + parsed.InstanceName);
        if (!string.IsNullOrWhiteSpace(parsed.AccessTypeLabelZh)) suffix.Add(parsed.AccessTypeLabelZh);
        if (!string.IsNullOrWhiteSpace(parsed.RegionUpper)) suffix.Add(parsed.RegionUpper);
        if (!string.IsNullOrWhiteSpace(groupName)) suffix.Add(groupName.Trim());
        return suffix.Count > 0 ? $"{title} ({string.Join(" · ", suffix)})" : title;
    }
}

public sealed partial class InstancePlayerItem : ObservableObject
{
    public string UserId { get; set; } = string.Empty;
    [ObservableProperty] private string _displayName = string.Empty;
    public string JoinedAt { get; set; } = string.Empty;
    public long JoinedAtUtcMs { get; set; }
    public string JoinedTimeText => FeedEntryItem.FormatShortTime(JoinedAt);
    public string DurationText
    {
        get
        {
            if (JoinedAtUtcMs > 0)
            {
                long elapsedMs = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - JoinedAtUtcMs);
                TimeSpan span = TimeSpan.FromMilliseconds(elapsedMs);
                int totalHours = (int)span.TotalHours;
                return $"{totalHours:00}:{span.Minutes:00}:{span.Seconds:00}";
            }
            if (DateTimeOffset.TryParse(JoinedAt, out DateTimeOffset dto))
            {
                TimeSpan diff = DateTimeOffset.UtcNow - dto.ToUniversalTime();
                if (diff < TimeSpan.Zero) diff = TimeSpan.Zero;
                int totalHours = (int)diff.TotalHours;
                return $"{totalHours:00}:{diff.Minutes:00}:{diff.Seconds:00}";
            }
            return "00:00:00";
        }
    }

    [ObservableProperty] private bool _isSelf;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RelationIconText))]
    [NotifyPropertyChangedFor(nameof(RelationIconColorHex))]
    [NotifyPropertyChangedFor(nameof(HasRelationIcon))]
    [NotifyPropertyChangedFor(nameof(RelationTooltip))]
    private bool _isFriend;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RelationIconText))]
    [NotifyPropertyChangedFor(nameof(RelationIconColorHex))]
    [NotifyPropertyChangedFor(nameof(HasRelationIcon))]
    [NotifyPropertyChangedFor(nameof(RelationTooltip))]
    private bool _isFavorite;
    [ObservableProperty] private bool _isMaster;
    [ObservableProperty] private bool _isModerator;
    [ObservableProperty] private bool _isBlocked;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _ageVerified;
    [ObservableProperty] private string _status = "active";
    [ObservableProperty] private string _statusColorHex = "#2ED319";
    [ObservableProperty] private string _statusDescription = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPcPlatform))]
    [NotifyPropertyChangedFor(nameof(IsAndroidPlatform))]
    [NotifyPropertyChangedFor(nameof(IsIosPlatform))]
    [NotifyPropertyChangedFor(nameof(HasKnownPlatformIcon))]
    [NotifyPropertyChangedFor(nameof(PlatformColorHex))]
    private string _platformRaw = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPcPlatform))]
    [NotifyPropertyChangedFor(nameof(IsAndroidPlatform))]
    [NotifyPropertyChangedFor(nameof(IsIosPlatform))]
    [NotifyPropertyChangedFor(nameof(HasKnownPlatformIcon))]
    [NotifyPropertyChangedFor(nameof(PlatformColorHex))]
    private string _platformText = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TrustRankZh))]
    [NotifyPropertyChangedFor(nameof(TrustSortNum))]
    private string _trustRank = string.Empty;
    public string TrustRankZh => string.IsNullOrWhiteSpace(TrustRank) ? string.Empty : FriendItem.ResolveTrustRankZh(TrustRank);
    public int TrustSortNum => (TrustRank ?? string.Empty).Trim() switch
    {
        "Moderator" => 6,
        "Trusted" or "Trusted User" => 5,
        "Known" or "Known User" => 4,
        "User" => 3,
        "New User" => 2,
        "Visitor" => 1,
        _ => 0
    };
    [ObservableProperty] private string _trustColorHex = "#9CA3AF";
    [ObservableProperty] private string _languagesLabel = string.Empty;
    [ObservableProperty] private string _socialLinksLabel = string.Empty;
    public ObservableCollection<string> BioLinks { get; } = new();
    public ObservableCollection<string> VisibleBioLinks { get; } = new();
    public bool HasBioLinks => BioLinks.Count > 0;
    [ObservableProperty] private string _avatarThumbnailUrl = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvatarBitmap))]
    private Bitmap? _avatarBitmap;
    public bool HasAvatarBitmap => AvatarBitmap != null;
    [ObservableProperty] private string _note = string.Empty;
    [ObservableProperty] private string _memo = string.Empty;

    public bool IsPcPlatform =>
        string.Equals(PlatformRaw, "standalonewindows", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(PlatformText, "PC", StringComparison.OrdinalIgnoreCase);
    public bool IsAndroidPlatform =>
        string.Equals(PlatformRaw, "android", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(PlatformText, "Quest", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(PlatformText, "Android", StringComparison.OrdinalIgnoreCase);
    public bool IsIosPlatform =>
        string.Equals(PlatformRaw, "ios", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(PlatformText, "iOS", StringComparison.OrdinalIgnoreCase);
    public bool HasKnownPlatformIcon => IsPcPlatform || IsAndroidPlatform || IsIosPlatform;
    public string PlatformColorHex => IsPcPlatform
        ? "#0078D4"
        : (IsAndroidPlatform ? "#3DDC84" : (IsIosPlatform ? "#8E8E93" : "#9CA3AF"));

    public string RelationIconText => IsFavorite ? "★" : (IsFriend ? "●" : string.Empty);
    public string RelationIconColorHex => IsFavorite ? "#F59E0B" : "#22C55E";
    public bool HasRelationIcon => IsFavorite || IsFriend;
    public string RelationTooltip => IsFavorite ? "收藏好友" : (IsFriend ? "好友" : string.Empty);

    public void RefreshDurationTick() => OnPropertyChanged(nameof(DurationText));

    public void SetBioLinks(IEnumerable<string>? links)
    {
        BioLinks.Clear();
        VisibleBioLinks.Clear();
        if (links != null)
        {
            foreach (string link in links)
            {
                string clean = (link ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(clean) && !BioLinks.Contains(clean))
                {
                    BioLinks.Add(clean);
                    if (VisibleBioLinks.Count < 3) VisibleBioLinks.Add(clean);
                }
            }
        }
        SocialLinksLabel = BioLinks.Count > 0 ? $"{BioLinks.Count}" : string.Empty;
        OnPropertyChanged(nameof(HasBioLinks));
    }
}

public sealed class FriendLogRowItem
{
    public long Id { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string LocalTimeText => FeedEntryItem.FormatShortTime(CreatedAt);
    public string Type { get; set; } = string.Empty;
    public string TypeLabelZh => Type switch
    {
        "Friend" => "新的好友",
        "Unfriend" => "删除好友",
        "FriendRequest" => "发送好友申请",
        "CancelFriendRequest" => "取消好友申请",
        "DisplayName" => "昵称变动",
        "TrustLevel" => "等级变动",
        _ => Type
    };
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string PreviousValue { get; set; } = string.Empty;
    public string NewValue { get; set; } = string.Empty;
    public string Detail => string.IsNullOrWhiteSpace(PreviousValue)
        ? NewValue
        : $"{PreviousValue} → {NewValue}";
    public string DisplayWithChange => string.IsNullOrWhiteSpace(Detail)
        ? DisplayName
        : $"{DisplayName} ({Detail})";
}

public sealed class ModerationRowItem
{
    public string TargetUserId { get; set; } = string.Empty;
    public string TargetDisplayName { get; set; } = string.Empty;
    public string SourceUserId { get; set; } = string.Empty;
    public string SourceDisplayName { get; set; } = string.Empty;
    public bool IsOwnedByMe { get; set; } = true;
    public string Type { get; set; } = string.Empty;
    public string TypeLabelZh => Type.ToLowerInvariant() switch
    {
        "block" => "屏蔽",
        "unblock" => "解除屏蔽",
        "mute" => "静音",
        "unmute" => "取消静音",
        "mutechat" => "静音聊天",
        "unmutechat" => "取消静音聊天",
        "hideavatar" => "隐藏模型",
        "showavatar" => "显示模型",
        "interactoff" => "关闭交互",
        "interacton" => "开启交互",
        _ => Type
    };
    public string CreatedAt { get; set; } = string.Empty;
    public string LocalTimeText => FeedEntryItem.FormatShortTime(CreatedAt);
}

public sealed partial class NotificationRowItem : ObservableObject
{
    public string Id { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public string CreatedAt { get; set; } = string.Empty;
    public string LocalTimeText => FeedEntryItem.FormatShortTime(CreatedAt);
    public string Type { get; set; } = string.Empty;
    public string TypeLabelZh => Type switch
    {
        "friendRequest" => "好友请求",
        "invite" => "邀请",
        "requestInvite" => "请求邀请",
        "inviteResponse" => "邀请回复",
        "requestInviteResponse" => "请求回复",
        "group.invite" or "group" => "群组邀请",
        "group.announcement" or "announcement" => "公告",
        "boop" => "戳一戳",
        _ => Type
    };
    public string SenderUserId { get; set; } = string.Empty;
    public string SenderUsername { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    [ObservableProperty] private Bitmap? _coverBitmap;
    public string Message { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string MessageOrDetail => !string.IsNullOrWhiteSpace(Message) ? Message : Detail;
    public bool CanAcceptFriend => string.Equals(Type, "friendRequest", StringComparison.OrdinalIgnoreCase);
    public bool CanRespondInvite =>
        string.Equals(Type, "invite", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Type, "requestInvite", StringComparison.OrdinalIgnoreCase);
}

public sealed class GameLogSessionMemberItem
{
    public string DisplayName { get; init; } = string.Empty;
    public string UserId { get; init; } = string.Empty;
    public string CreatedAt { get; init; } = string.Empty;
    public bool IsFriend { get; init; }
    public bool IsFavorite { get; init; }
    public bool HasRelation => IsFriend || IsFavorite;
    public string RelationGlyph => IsFavorite ? "★" : (IsFriend ? "●" : string.Empty);
    public string RelationColorHex => IsFavorite ? "#F59E0B" : "#22C55E";
}

public sealed partial class GameLogSessionEventItem : ObservableObject
{
    public string Type { get; init; } = string.Empty; // JoinGroup | LeftGroup | OnPlayerJoined | OnPlayerLeft | VideoPlay
    public string CreatedAt { get; init; } = string.Empty;
    public string LocalTimeText => FeedEntryItem.FormatShortTime(CreatedAt);
    public string FullLocalTimeText => FeedEntryItem.FormatFullTime(CreatedAt);
    public string DisplayName { get; init; } = string.Empty;
    public string UserId { get; init; } = string.Empty;
    public string Location { get; init; } = string.Empty;
    public string VideoUrl { get; init; } = string.Empty;
    public string VideoName { get; init; } = string.Empty;
    public string VideoId { get; init; } = string.Empty;
    public int PlayCount { get; init; } = 1;
    public int Count { get; init; }
    public bool IsFriend { get; init; }
    public bool IsFavorite { get; init; }
    public ObservableCollection<GameLogSessionMemberItem> Members { get; } = new();

    [ObservableProperty] private bool _isExpanded;

    public bool IsJoinGroup => string.Equals(Type, "JoinGroup", StringComparison.Ordinal);
    public bool IsLeftGroup => string.Equals(Type, "LeftGroup", StringComparison.Ordinal);
    public bool IsAggregatedGroup => IsJoinGroup || IsLeftGroup;
    public bool IsSingleJoin => string.Equals(Type, "OnPlayerJoined", StringComparison.Ordinal);
    public bool IsSingleLeft => string.Equals(Type, "OnPlayerLeft", StringComparison.Ordinal);
    public bool IsVideoPlay => string.Equals(Type, "VideoPlay", StringComparison.Ordinal);
    public bool IsMutedStyle => IsLeftGroup || IsSingleLeft;

    public string BadgeLabel => Type switch
    {
        "JoinGroup" or "OnPlayerJoined" => "玩家加入",
        "LeftGroup" or "OnPlayerLeft" => "玩家离开",
        "VideoPlay" => "视频播放",
        _ => Type
    };

    public string GroupSummaryText => IsJoinGroup
        ? $"{Count} 位玩家加入"
        : (IsLeftGroup ? $"{Count} 位玩家离开" : string.Empty);

    public string VideoLabel => !string.IsNullOrWhiteSpace(VideoName) ? VideoName : VideoUrl;
    public bool CanOpenVideoUrl =>
        IsVideoPlay &&
        !string.IsNullOrWhiteSpace(VideoUrl) &&
        !string.Equals(VideoId, "PopcornPalace", StringComparison.OrdinalIgnoreCase);
    public bool HasMultiplePlays => IsVideoPlay && PlayCount > 1;
    public string PlayCountBadgeText => $"×{PlayCount}";
    public bool HasDisplayName => !string.IsNullOrWhiteSpace(DisplayName);
    public bool HasRelation => IsFriend || IsFavorite;
    public string RelationGlyph => IsFavorite ? "★" : (IsFriend ? "●" : string.Empty);
    public string RelationColorHex => IsFavorite ? "#F59E0B" : "#22C55E";
}

public sealed partial class GameLogSessionGroup : ObservableObject
{
    public long Id { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string WorldId { get; set; } = string.Empty;
    public string WorldName { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public bool IsLatest { get; set; }
    public bool IsGameRunning { get; set; }

    [ObservableProperty] private bool _isCollapsed;

    public string LocationDisplayText => GameLogRowItem.FormatLocationDisplay(Location, WorldName, GroupName);
    public string StartTimeText => FeedEntryItem.FormatFullTime(CreatedAt);
    public string DurationText => Services.Batch1ImageProcessor.FormatGameLogDurationMs(DurationMs);
    public bool HasDuration => DurationMs > 0 && !string.IsNullOrWhiteSpace(DurationText);
    public bool ShowCurrentBadge => IsLatest && IsGameRunning && !HasDuration;
    public bool HasEvents => Events.Count > 0;
    public bool ShowEventsList => !IsCollapsed && Events.Count > 0;
    public bool ShowCollapsedChevron => IsCollapsed && Events.Count > 0;
    public bool CanOpenLocation => !string.IsNullOrWhiteSpace(VrchatLocationParser.ParseLocation(Location).WorldId);
    public bool CanLaunch => !string.IsNullOrWhiteSpace(Location) && Location.StartsWith("wrld_", StringComparison.Ordinal);

    public int JoinCount { get; set; }
    public int LeaveCount { get; set; }
    public int VideoCount { get; set; }
    public int PlayerEventCount => JoinCount + LeaveCount;
    public bool HasJoinCount => JoinCount > 0;
    public bool HasLeaveCount => LeaveCount > 0;
    public bool HasVideoCount => VideoCount > 0;
    public ObservableCollection<GameLogSessionEventItem> Events { get; } = new();

    partial void OnIsCollapsedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEventsList));
        OnPropertyChanged(nameof(ShowCollapsedChevron));
    }
}

public sealed partial class FavoriteGroupSummary : ObservableObject
{
    public string Key { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Category { get; set; } = "friend";
    public string RawType { get; set; } = string.Empty;
    public bool IsLocal { get; set; }
    public string VisibilityLabel { get; set; } = "仅自己可见";
    public int Count { get; set; }
    public int Capacity { get; set; } = 100;
    public string CountRatioText => IsLocal ? $"{Count}" : $"{Count} / {Capacity}";
    [ObservableProperty] private bool _isSelected;
}

public sealed class OnlineFavoritesBundle
{
    public List<FavoriteGroupSummary> Groups { get; } = new();
    public List<FavoriteCardItem> Items { get; } = new();
    public bool OnlineLoadSucceeded { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
}

public sealed class LocalCloudFavoritesBundle
{
    public bool CloudLoadSucceeded { get; set; }
    public List<FavoriteCardItem> Friends { get; } = new();
    public List<FavoriteCardItem> Worlds { get; } = new();
    public List<FavoriteCardItem> Avatars { get; } = new();
}

public sealed partial class FavoriteCardItem : ObservableObject
{
    public string Id { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string Category { get; set; } = "friend"; // friend | world | avatar
    public string GroupName { get; set; } = string.Empty;
    public bool IsLocal { get; set; }
    public int OnlineCount { get; set; }
    [ObservableProperty] private bool _isSelectedForEdit;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _subtitle = string.Empty;
    [ObservableProperty] private string _thumbnailUrl = string.Empty;
    [ObservableProperty] private Bitmap? _thumbnailBitmap;
    public bool IsWorld => string.Equals(Category, "world", StringComparison.OrdinalIgnoreCase);
    public bool IsAvatar => string.Equals(Category, "avatar", StringComparison.OrdinalIgnoreCase);
    public bool IsFriend => string.Equals(Category, "friend", StringComparison.OrdinalIgnoreCase);
}

public sealed partial class AvatarCardItem : ObservableObject
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string ReleaseStatus { get; set; } = string.Empty;
    public string PlatformsLabel { get; set; } = "PC";
    public string PerformanceLabel { get; set; } = "Good";
    public string VersionLabel { get; set; } = "v1";
    public string TagsLabel { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
    public string CreatedAt { get; set; } = string.Empty;
    public string CreatedAtText => FeedEntryItem.FormatShortTime(CreatedAt);
    public string UpdatedAt { get; set; } = string.Empty;
    public string UpdatedAtText => FeedEntryItem.FormatShortTime(UpdatedAt);
    public string Description { get; set; } = string.Empty;
    public string ThumbnailUrl { get; set; } = string.Empty;
    [ObservableProperty] private Bitmap? _thumbnailBitmap;
    [ObservableProperty] private bool _isCurrent;
    public bool IsPublic => string.Equals(ReleaseStatus, "public", StringComparison.OrdinalIgnoreCase);
    public string ReleaseStatusZh => IsPublic ? "公开" : "私有";
    public string ReleaseBadgeColorHex => IsPublic ? "#16A34A" : "#64748B";
    public string CurrentBorderColorHex => IsCurrent ? "#22C55E" : "#00000000";
    public bool SupportsPc => PlatformsLabel.Contains("PC", StringComparison.OrdinalIgnoreCase);
    public bool SupportsAndroid => PlatformsLabel.Contains("Android", StringComparison.OrdinalIgnoreCase) || PlatformsLabel.Contains("Quest", StringComparison.OrdinalIgnoreCase);
    public bool SupportsIos => PlatformsLabel.Contains("iOS", StringComparison.OrdinalIgnoreCase);
}

public sealed partial class SearchResultCard : ObservableObject
{
    public string Kind { get; set; } = "user"; // user | world | avatar | group | listing
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Extra { get; set; } = string.Empty;
    public string TrustColorHex { get; set; } = "#9CA3AF";
    public string ThumbnailUrl { get; set; } = string.Empty;
    [ObservableProperty] private Bitmap? _thumbnailBitmap;
    public bool IsUser => string.Equals(Kind, "user", StringComparison.OrdinalIgnoreCase);
    public bool IsWorld => string.Equals(Kind, "world", StringComparison.OrdinalIgnoreCase);
    public bool IsAvatar => string.Equals(Kind, "avatar", StringComparison.OrdinalIgnoreCase);
    public bool IsGroup => string.Equals(Kind, "group", StringComparison.OrdinalIgnoreCase);
    public bool IsListing => string.Equals(Kind, "listing", StringComparison.OrdinalIgnoreCase);
}

public sealed class HotWorldStatItem
{
    public int Rank { get; set; }
    public string RankText => $"#{Rank}";
    public string WorldId { get; set; } = string.Empty;
    public string WorldName { get; set; } = string.Empty;
    public int VisitCount { get; set; }
    public int UniqueFriends { get; set; }
    public string Trend { get; set; } = "stable";
    public double Ratio { get; set; }
    public double PercentValue => Math.Clamp(Ratio * 100.0, 4.0, 100.0);
    public double BarWidth => Math.Clamp(Ratio * 340.0, 14.0, 340.0);
    public string TrendArrow => Trend switch
    {
        "rising" => "↗",
        "cooling" => "↘",
        _ => ""
    };
    public string TrendSymbol => Trend switch
    {
        "rising" => "↗ 上升",
        "cooling" => "↘ 降温",
        _ => "— 平稳"
    };
    public string TrendColorHex => Trend switch
    {
        "rising" => "#22C55E",
        "cooling" => "#38BDF8",
        _ => "#71717A"
    };
    public string StatsSummary => $"{UniqueFriends} 位好友 · {VisitCount} 次访问";
}

public sealed class HotWorldVisitorItem
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int VisitCount { get; set; }
    public string LastVisitedText { get; set; } = string.Empty;
}

public sealed class GalleryDateGroup
{
    public string DateHeading { get; set; } = string.Empty;
    public string SummaryText => $"{Items.Count} 张照片";
    public ObservableCollection<CloudScreenshotItem> Items { get; } = new();
}

public sealed class MutualFriendStatItem
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string TrustRank { get; set; } = string.Empty;
    public string TrustColorHex { get; set; } = "#9CA3AF";
    public string WorldName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string StatusColorHex { get; set; } = "#737F8D";
    public int SharedRoomScore { get; set; }
}

public sealed partial class ActivitySliceItem : ObservableObject
{
    public long Id { get; set; }
    public string WorldId { get; set; } = string.Empty;
    [ObservableProperty] private string _worldName = string.Empty;
    public string Location { get; set; } = string.Empty;
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public long DurationMs { get; set; }
    [ObservableProperty] private bool _isFilteredOut;
    public string SessionKey { get; set; } = string.Empty;
    public int DurationMinutes => Math.Max(1, (int)Math.Round(EffectiveDurationMs / 60000.0));
    public long EffectiveDurationMs => DurationMs > 0
        ? DurationMs
        : Math.Max(0, (long)(EndTime - StartTime).TotalMilliseconds);
    public string TimeRangeText => $"{StartTime.ToLocalTime():HH:mm} - {EndTime.ToLocalTime():HH:mm} ({DurationMinutes}m)";
}

public sealed class InstanceActivityPlayerRow
{
    public long Id { get; set; }
    public string Location { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public DateTimeOffset JoinTime { get; set; }
    public DateTimeOffset LeaveTime { get; set; }
    public long DurationMs { get; set; }
    public bool IsFriend { get; set; }
    public bool IsFavorite { get; set; }
    public string CreatedAtIso { get; set; } = string.Empty;
}

public sealed partial class InstanceActivityDetailGroup : ObservableObject
{
    public string SessionKey { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public string WorldId { get; set; } = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLocationText))]
    private string _worldName = string.Empty;
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public List<InstanceActivityPlayerRow> Rows { get; set; } = new();
    public int UniquePlayerCount { get; set; }
    public bool HasFriend { get; set; }
    public bool IsSolo => Rows.Count <= 1 || UniquePlayerCount <= 1;
    public string DisplayLocationText => GameLogRowItem.FormatLocationDisplay(Location, WorldName, string.Empty);
}

public sealed class InstanceActivityFetchResult
{
    public List<InstanceActivityPlayerRow> CurrentUserRows { get; } = new();
    public Dictionary<string, List<InstanceActivityPlayerRow>> DetailByLocation { get; } = new(StringComparer.Ordinal);
}

public sealed partial class CloudScreenshotItem : ObservableObject
{
    public string Id { get; set; } = string.Empty;
    public string TakenAt { get; set; } = string.Empty;
    public string DateGroup => DateTimeOffset.TryParse(TakenAt, out DateTimeOffset dto)
        ? dto.ToLocalTime().ToString("yyyy-MM-dd")
        : "Unknown";
    public string DisplayTime => FeedEntryItem.FormatShortTime(TakenAt);
    public string WorldName { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    [ObservableProperty] private Bitmap? _imageBitmap;
}

public sealed partial class OscChatMessageItem : ObservableObject
{
    public string Id { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string Direction { get; set; } = "web_to_vrc"; // web_to_vrc | desktop_sync | peer_incoming
    public string SenderName { get; set; } = string.Empty;
    public string SourceText { get; set; } = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrimaryText))]
    [NotifyPropertyChangedFor(nameof(ShowSecondarySource))]
    [NotifyPropertyChangedFor(nameof(ShowSecondaryTranslation))]
    private string _translatedText = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrimaryText))]
    [NotifyPropertyChangedFor(nameof(ShowSecondarySource))]
    [NotifyPropertyChangedFor(nameof(ShowSecondaryTranslation))]
    private string _sentText = string.Empty;
    public string SourceLang { get; set; } = "auto";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTargetLang))]
    [NotifyPropertyChangedFor(nameof(TargetLangLabel))]
    [NotifyPropertyChangedFor(nameof(MetaTooltip))]
    private string _targetLang = string.Empty;
    public string DisplayMode { get; set; } = "translated_and_source";
    public int OscPort { get; set; } = 9000;
    public bool Immediate { get; set; } = true;
    public bool PlaySfx { get; set; } = true;
    public string CmdId { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLabelZh))]
    [NotifyPropertyChangedFor(nameof(StatusColorHex))]
    [NotifyPropertyChangedFor(nameof(IsStatusFailed))]
    [NotifyPropertyChangedFor(nameof(ShowSelfNormalTint))]
    private string _status = "synced"; // sent | dispatched | synced | failed | queued

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    [NotifyPropertyChangedFor(nameof(MetaTooltip))]
    private string _errorMessage = string.Empty;

    [ObservableProperty] private bool _isTranslating;

    public bool IsSelfMessage => !string.Equals(Direction, "peer_incoming", StringComparison.OrdinalIgnoreCase);
    public bool IsPeerMessage => !IsSelfMessage;
    public bool HasSenderName => IsPeerMessage && !string.IsNullOrWhiteSpace(SenderName);
    public Avalonia.Layout.HorizontalAlignment BubbleAlignment =>
        IsSelfMessage ? Avalonia.Layout.HorizontalAlignment.Right : Avalonia.Layout.HorizontalAlignment.Left;
    public Avalonia.CornerRadius BubbleCornerRadius =>
        IsSelfMessage ? new Avalonia.CornerRadius(16, 16, 4, 16) : new Avalonia.CornerRadius(16, 16, 16, 4);

    public string PrimaryText =>
        !string.IsNullOrWhiteSpace(SentText) ? SentText
        : (!string.IsNullOrWhiteSpace(TranslatedText) ? TranslatedText : SourceText);

    public bool ShowSecondarySource =>
        !string.IsNullOrWhiteSpace(SourceText) &&
        !string.Equals(PrimaryText, SourceText, StringComparison.Ordinal) &&
        !PrimaryText.Contains(SourceText, StringComparison.Ordinal);

    public bool ShowSecondaryTranslation =>
        !ShowSecondarySource &&
        !string.IsNullOrWhiteSpace(TranslatedText) &&
        !string.Equals(PrimaryText, TranslatedText, StringComparison.Ordinal) &&
        !PrimaryText.Contains(TranslatedText, StringComparison.Ordinal);

    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasTargetLang => !string.IsNullOrWhiteSpace(TargetLang);
    public string TargetLangLabel => Services.Batch1ImageProcessor.GetChatLanguageLabel(TargetLang, string.Empty);
    public bool HasCustomOscPort => OscPort is >= 1024 and <= 65535 && OscPort != Services.Batch1ImageProcessor.DefaultOscSendPort;
    public string CustomOscPortText => $":{OscPort}";
    public string LocalTimeText => Services.Batch1ImageProcessor.FormatChatDateTimeShort(CreatedAt);

    public bool IsStatusFailed => string.Equals(Status, "failed", StringComparison.OrdinalIgnoreCase);
    public bool ShowSelfNormalTint => IsSelfMessage && !IsStatusFailed;

    public string StatusLabelZh => Status?.ToLowerInvariant() switch
    {
        "sent" => "已送达 VRChat",
        "dispatched" => "已下发伴侣",
        "synced" => "已同步",
        "failed" => "发送失败",
        _ => "等待伴侣执行"
    };

    public string StatusColorHex => Status?.ToLowerInvariant() switch
    {
        "sent" => "#22C55E",
        "synced" => "#0EA5E9",
        "dispatched" => "#6366F1",
        "failed" => "#EF4444",
        _ => "#F59E0B"
    };

    public string MetaTooltip
    {
        get
        {
            var parts = new List<string>
            {
                string.Equals(Direction, "web_to_vrc", StringComparison.OrdinalIgnoreCase) ? "网页 → VRChat OSC" : "桌面 OSC 同步"
            };
            if (!string.IsNullOrWhiteSpace(TargetLang))
            {
                parts.Add($"{Services.Batch1ImageProcessor.GetChatLanguageLabel(SourceLang)} → {TargetLangLabel}");
            }
            parts.Add($"OSC :{(OscPort is >= 1024 and <= 65535 ? OscPort : 9000)}");
            string full = Services.Batch1ImageProcessor.FormatWorldLongTimestamp(CreatedAt);
            if (!string.IsNullOrWhiteSpace(full) && full != "—") parts.Add(full);
            if (!string.IsNullOrWhiteSpace(ErrorMessage)) parts.Add(ErrorMessage);
            return string.Join(" · ", parts);
        }
    }
}

public sealed class ChatAgentOscState
{
    public bool Enabled { get; set; } = true;
    public int SendPort { get; set; } = 9000;
    public bool ListenEnabled { get; set; }
    public int ListenPort { get; set; } = 9002;
    public bool ForwardToVrchat { get; set; } = true;
    public string ListenError { get; set; } = string.Empty;
}

public sealed class ChatAgentDeviceItem
{
    public const string LocalDirectVirtualId = "__local__";

    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = "Windows PC";
    public string MachineName { get; set; } = string.Empty;
    public bool Online { get; set; }
    public bool RealtimeConnected { get; set; }
    public bool VrcRunning { get; set; }
    public bool IsLocalMachine { get; set; }
    public string LastSeenAt { get; set; } = string.Empty;
    public ChatAgentOscState Osc { get; set; } = new();

    public bool IsLocalDirectOption => string.Equals(DeviceId, LocalDirectVirtualId, StringComparison.Ordinal);

    public string DisplayWithStatus
    {
        get
        {
            if (IsLocalDirectOption) return "本机直连 (127.0.0.1)";
            if (string.IsNullOrEmpty(DeviceId)) return DeviceName;
            if (IsLocalMachine)
            {
                return VrcRunning
                    ? $"{DeviceName}（本机 · 直连 · VRChat 运行中）"
                    : $"{DeviceName}（本机 · 本地直连）";
            }
            string remoteState = RealtimeConnected ? "实时直连" : (Online ? "在线" : "离线");
            return $"{DeviceName}（异地云端 · {remoteState}）";
        }
    }
}

public sealed class ChatTranslatorCloudConfigDto
{
    public bool OscEnabled { get; set; } = true;
    public int OscSendPort { get; set; } = 9000;
    public bool OscListenEnabled { get; set; }
    public int OscListenPort { get; set; } = 9002;
    public bool OscForwardToVrchat { get; set; } = true;
    public bool TranslateEnabled { get; set; }
    public string SourceLang { get; set; } = "auto";
    public string TargetLang { get; set; } = "en";
    public string DisplayMode { get; set; } = "translated_and_source";
    public bool Immediate { get; set; } = true;
    public bool PlaySfx { get; set; } = true;
    public bool SyncTyping { get; set; }
    public bool AutoTranslateDesktop { get; set; }
    public string TargetDeviceId { get; set; } = string.Empty;
}

public sealed class WorkersAiDailyQuotaDto
{
    public string UtcDate { get; set; } = string.Empty;
    public string ResetAtUtc { get; set; } = string.Empty;
    public bool AiBound { get; set; } = true;
    public double DailyFreeNeurons { get; set; } = 10_000;
    public double UsedNeurons { get; set; }
    public double RemainingNeurons { get; set; } = 10_000;
    public double RemainingPercent { get; set; } = 100;
    public int RequestsToday { get; set; }
    public int CachedHitsToday { get; set; }
    public bool Exhausted { get; set; }
}

public sealed class CloudTranslationApiConfigDto
{
    public string BioLanguage { get; set; } = "zh-CN";
    public bool TranslationApiEnabled { get; set; } = true;
    public string TranslationApiType { get; set; } = "cloudflare"; // cloudflare | google | openai
    public string TranslationApiKey { get; set; } = string.Empty;
    public string TranslationGoogleApiKey { get; set; } = string.Empty;
    public string TranslationApiEndpoint { get; set; } = "https://api.openai.com/v1/chat/completions";
    public string TranslationApiModel { get; set; } = "gpt-4o-mini";
    public string TranslationApiPrompt { get; set; } = string.Empty;
    public string TranslationCloudflareModel { get; set; } = "@cf/zai-org/glm-4.7-flash";
    public string TranslationCloudflarePrompt { get; set; } = string.Empty;

    public CloudTranslationApiConfigDto Clone() => new()
    {
        BioLanguage = BioLanguage,
        TranslationApiEnabled = TranslationApiEnabled,
        TranslationApiType = TranslationApiType,
        TranslationApiKey = TranslationApiKey,
        TranslationGoogleApiKey = TranslationGoogleApiKey,
        TranslationApiEndpoint = TranslationApiEndpoint,
        TranslationApiModel = TranslationApiModel,
        TranslationApiPrompt = TranslationApiPrompt,
        TranslationCloudflareModel = TranslationCloudflareModel,
        TranslationCloudflarePrompt = TranslationCloudflarePrompt
    };
}

public sealed class ChatMessagesPageResult
{
    public List<OscChatMessageItem> Messages { get; set; } = new();
    public bool HasMore { get; set; }
    public string NextBefore { get; set; } = string.Empty;
    public string NextBeforeId { get; set; } = string.Empty;
    public List<ChatAgentDeviceItem>? Devices { get; set; }
    public ChatTranslatorCloudConfigDto? Config { get; set; }
    public WorkersAiDailyQuotaDto? WorkersAiQuota { get; set; }
    public bool ChatDbDedicated { get; set; } = true;
}

public sealed class CloudChatSendResult
{
    public bool Ok { get; set; }
    public OscChatMessageItem? Message { get; set; }
    public string DeliveryStatus { get; set; } = "skipped"; // dispatched | queued | skipped | failed
    public string ErrorMessage { get; set; } = string.Empty;
}

public sealed class CloudTranslationResult
{
    public bool Ok { get; set; }
    public string TranslatedText { get; set; } = string.Empty;
    public string ErrorMessage { get; set; } = string.Empty;
    public WorkersAiDailyQuotaDto? Quota { get; set; }
    public bool QuotaExhausted { get; set; }
    public bool Unauthorized { get; set; }
}

public sealed class CloudDeviceItem
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string LastSeenAt { get; set; } = string.Empty;
    public string LastSeenText => FeedEntryItem.FormatShortTime(LastSeenAt);
    public bool IsOnline { get; set; }
    public bool VrcRunning { get; set; }
    public bool SteamVrRunning { get; set; }
}

public sealed class CloudDbQuotaItem
{
    public string Name { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public double UsagePercent { get; set; }
    public string SizeText => FormatBytes(SizeBytes);

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return $"{v:0.##} {units[i]}";
    }
}

public sealed class CurrentUserProfile
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Status { get; set; } = "active";
    public string StatusDescription { get; set; } = string.Empty;
    public string Bio { get; set; } = string.Empty;
    public string CurrentAvatarId { get; set; } = string.Empty;
    public string AvatarThumbnailUrl { get; set; } = string.Empty;
    public string FullAvatarImageUrl { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public string HomeLocation { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public string LastPlatform { get; set; } = string.Empty;
    public string LanguagesLabel { get; set; } = string.Empty;
    public List<string> BioLinks { get; set; } = new();
    public bool AgeVerified { get; set; }
    public bool HasSharedConnectionsOptOut { get; set; }
    public string Note { get; set; } = string.Empty;
    public bool IsVrcPlusSupporter { get; set; }
    public string TrustRank { get; set; } = "User";
    public string TrustColorHex { get; set; } = "#2BCF5C";
    public HashSet<string> OnlineFriendIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ActiveFriendIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> OfflineFriendIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class RssSnapshotBundle
{
    public bool Changed { get; set; }
    public string SyncedAt { get; set; } = string.Empty;
    public string? GameLogWatermark { get; set; }
    public int ChunksFetched { get; set; }
    public CurrentUserProfile? CurrentUser { get; set; }
    public List<FriendItem> Friends { get; } = new();
    public List<FeedEntryItem> Feed { get; } = new();
    public List<NotificationRowItem> Notifications { get; } = new();
    public long TotalUptimeSeconds { get; set; }
    public int SyncIntervalSeconds { get; set; } = 60;
    public int WebSyncIntervalSeconds { get; set; } = 300;
    public bool IsStandaloneServer { get; set; }
}

// --- Full 25-Tool Web Parity Models (AvatarSearch, Groups, Store, Purchases, InviteMessages, Reports, InfoPush, Exports, Registry) ---

public sealed partial class PublicAvatarSearchCard : ObservableObject
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AuthorId { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string PlatformText { get; set; } = "PC";
    public string ReleaseStatus { get; set; } = "public";
    public string ThumbnailUrl { get; set; } = string.Empty;
    [ObservableProperty] private Bitmap? _thumbnailBitmap;
}

public sealed class GroupCalendarEventItem
{
    public string EventId { get; set; } = string.Empty;
    public string GroupId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string StartsAt { get; set; } = string.Empty;
    public string EndsAt { get; set; } = string.Empty;
    public string AccessType { get; set; } = string.Empty;
    public string TimeWindowText => $"{FeedEntryItem.FormatShortTime(StartsAt)} ~ {FeedEntryItem.FormatShortTime(EndsAt)}";
}

public sealed class GroupStatusRowItem
{
    public string GroupId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ShortCode { get; set; } = string.Empty;
    public int MemberCount { get; set; }
    public string Description { get; set; } = string.Empty;
    public string MembershipStatus { get; set; } = string.Empty; // userblocked | invited
}

public sealed class StoreListingItem
{
    public string ListingId { get; set; } = string.Empty;
    public string ShelfTitle { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int PriceCredits { get; set; }
    public bool IsOwned { get; set; }
    public string PriceText => IsOwned ? "已拥有" : (PriceCredits > 0 ? $"{PriceCredits:N0} VRC+" : "免费 / 查看");
}

public sealed class PurchaseTransactionItem
{
    public string TransactionId { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string LocalTimeText => FeedEntryItem.FormatShortTime(CreatedAt);
    public string Status { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public string AmountText { get; set; } = string.Empty;
}

public sealed partial class InviteMessageSlotItem : ObservableObject
{
    public string MessageType { get; set; } = "message"; // message | request | requestResponse | response
    public int Slot { get; set; }
    [ObservableProperty] private string _message = string.Empty;
    public bool CanEdit { get; set; } = true;
    public int RemainingCooldownMinutes { get; set; }
    public string SlotLabel => $"#{Slot}";
    public string CooldownText => RemainingCooldownMinutes > 0 ? $"冷却中 {RemainingCooldownMinutes}m" : "可编辑";
}

public sealed class ModerationReportRowItem
{
    public string Id { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string LocalTimeText => FeedEntryItem.FormatShortTime(CreatedAt);
    public string Category { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string TargetDisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

public sealed class InfoPushRowItem
{
    public string Id { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string StartDate { get; set; } = string.Empty;
    public string EndDate { get; set; } = string.Empty;
    public string DateText => FeedEntryItem.FormatShortTime(StartDate);
}

public sealed class DiscordNameMatchItem
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string DiscordHandle { get; set; } = string.Empty;
    public string SourceField { get; set; } = string.Empty;
}

public sealed class RegistryBackupRecord
{
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string CreatedAtText { get; set; } = string.Empty;
    public int ValueCount { get; set; }
    public string SummaryText => $"{CreatedAtText} · {ValueCount} 项键值";
}

public sealed class MutualFriendEdge
{
    public string SourceUserId { get; set; } = string.Empty;
    public string TargetUserId { get; set; } = string.Empty;
    public int Weight { get; set; } = 1;
}

public sealed partial class VrchatGalleryFileItem : ObservableObject
{
    public string Id { get; set; } = string.Empty;
    public string Category { get; set; } = "gallery"; // gallery | icons | emojis | stickers | prints | inventory
    public string Name { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string CreatedAtText => FeedEntryItem.FormatShortTime(CreatedAt);
    public bool CanDelete => !string.Equals(Category, "inventory", StringComparison.OrdinalIgnoreCase);
    [ObservableProperty] private Bitmap? _imageBitmap;
}

public sealed partial class ActiveGroupInstanceItem : ObservableObject
{
    public string GroupId { get; set; } = string.Empty;
    [ObservableProperty] private string _groupName = string.Empty;
    [ObservableProperty] private string _worldName = string.Empty;
    public string Location { get; set; } = string.Empty;
    public int MemberCount { get; set; }
    public int Capacity { get; set; }
    [ObservableProperty] private string _groupIconUrl = string.Empty;
    [ObservableProperty] private Bitmap? _groupIconBitmap;
    public string AccessTypeLabel => VrchatLocationParser.ParseLocation(Location).AccessTypeLabelZh;
    public string RegionCode => VrchatLocationParser.ParseLocation(Location).RegionUpper;
    public string CountBadgeText => Capacity > 0 ? $"({MemberCount}/{Capacity})" : $"({MemberCount})";
    public string SummaryText => string.IsNullOrWhiteSpace(AccessTypeLabel) ? WorldName : $"{WorldName} · {AccessTypeLabel}";
}

public sealed partial class SavedVrchatCredentialRecord : ObservableObject
{
    public string UserId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string AvatarUrl { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;

    [Newtonsoft.Json.JsonIgnore]
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvatarBitmap))]
    private Bitmap? _avatarBitmap;

    [Newtonsoft.Json.JsonIgnore]
    public bool HasAvatarBitmap => AvatarBitmap != null;
}

public sealed class CloudProbeResult
{
    public bool Ok { get; set; }
    public bool Unauthorized { get; set; }
    public bool RequiresPasscode { get; set; }
    public bool RequiresTotp { get; set; }
    public bool RequiresStaticPasscode { get; set; }
    public bool SuggestPasscodeFallback { get; set; }
    public bool IsLegacyWorker { get; set; }
    public string NormalizedCloudUrl { get; set; } = string.Empty;
    public string AuthMode { get; set; } = string.Empty;
    public string SessionCookie { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed partial class CustomNavEntryOption : ObservableObject
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public Geometry? IconGeometry { get; set; }
    [ObservableProperty] private bool _isVisible = true;
}

public enum VrchatSessionProbeStatus
{
    SignedIn,
    Unauthenticated,
    TransientError
}

public sealed class VrchatSessionProbeResult
{
    public VrchatSessionProbeStatus Status { get; init; }
    public CurrentUserProfile? User { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
    public bool IsCloudFallbackDisabled { get; init; }
}

public enum VrchatHandoffTarget
{
    MainWorkspace,
    Stage2VrchatLogin,
    Stage1CloudGateRetry,
    KeepCurrentWorkspaceWithError
}

public sealed class VrchatSessionHandoffDecision
{
    public VrchatHandoffTarget Target { get; init; }
    public bool NextCloudAuthenticated { get; init; }
    public bool NextVrchatLoggedIn { get; init; }
    public bool ClearLoginFeedback { get; init; }
    public string GateErrorMessage { get; init; } = string.Empty;
    public string GlobalErrorMessage { get; init; } = string.Empty;
}

/// <summary>
/// Pure, unit-testable state-transition evaluator shared by `InitializeAsync` and `ApplySavedConnectionConfigAsync`
/// so Stage 1 -> Main Workspace handoff never flashes Stage 2, same-origin transient errors never kick out signed-in
/// users, and cross-origin transient errors never leave an empty main-workspace shell.
/// </summary>
public static class DesktopSessionHandoffEvaluator
{
    public static VrchatSessionHandoffDecision Evaluate(
        VrchatSessionProbeResult probe,
        bool wasCloudAuthenticated,
        bool wasVrchatLoggedIn,
        bool switchedOrigin)
    {
        if (probe.Status == VrchatSessionProbeStatus.SignedIn && probe.User != null)
        {
            return new VrchatSessionHandoffDecision
            {
                Target = VrchatHandoffTarget.MainWorkspace,
                NextCloudAuthenticated = true,
                NextVrchatLoggedIn = true,
                ClearLoginFeedback = true
            };
        }

        if (probe.Status == VrchatSessionProbeStatus.Unauthenticated)
        {
            return new VrchatSessionHandoffDecision
            {
                Target = VrchatHandoffTarget.Stage2VrchatLogin,
                NextCloudAuthenticated = true,
                NextVrchatLoggedIn = false,
                ClearLoginFeedback = true
            };
        }

        string err = string.IsNullOrWhiteSpace(probe.ErrorMessage)
            ? "同步云端 VRChat 会话状态暂时失败，请检查网络或稍后重试。"
            : probe.ErrorMessage;

        // Same-origin settings save while already inside Main Workspace: keep workspace alive and surface non-fatal banner
        if (wasCloudAuthenticated && wasVrchatLoggedIn && !switchedOrigin)
        {
            return new VrchatSessionHandoffDecision
            {
                Target = VrchatHandoffTarget.KeepCurrentWorkspaceWithError,
                NextCloudAuthenticated = true,
                NextVrchatLoggedIn = true,
                GlobalErrorMessage = err
            };
        }

        // Stage 1 startup/connect or cross-origin switch encountering a transient/503 error:
        // stay cleanly at Stage 1 with actionable retry message instead of flashing an empty login page or empty workspace shell
        return new VrchatSessionHandoffDecision
        {
            Target = VrchatHandoffTarget.Stage1CloudGateRetry,
            NextCloudAuthenticated = false,
            NextVrchatLoggedIn = false,
            ClearLoginFeedback = true,
            GateErrorMessage = $"云端认证已通过，但同步云端 VRChat 会话失败：{err}"
        };
    }
}
