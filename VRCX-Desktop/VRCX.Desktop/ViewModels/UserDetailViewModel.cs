using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.ViewModels;

public sealed partial class UserDetailViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly CloudWorkerClient _cloud;
    private readonly ImageCacheService _imageCache;
    private readonly DesktopConfig _config;
    private readonly Stack<FriendItem> _navHistory = new();
    private readonly object _ctsLock = new();
    private CancellationTokenSource _cts = new();

    private UserDetailFullPayload? _fullPayload;
    private readonly List<UserMutualFriendItem> _allMutuals = new();
    private readonly List<UserGroupCardItem> _allGroups = new();
    private readonly List<UserWorldCardItem> _allWorlds = new();
    private readonly List<UserAvatarCardItem> _allAvatars = new();
    private readonly List<UserFavoriteWorldGroupItem> _allFavWorldGroups = new();

    private bool _mutualLoaded;
    private bool _groupsLoaded;
    private bool _worldsLoaded;
    private bool _favWorldsLoaded;
    private bool _avatarsLoaded;
    private bool _activityLoaded;
    private int _disposed;

    public UserDetailViewModel(MainViewModel main, FriendItem initialFriend)
    {
        _main = main;
        _cloud = main.Cloud;
        _imageCache = main.ImageCache;
        _config = main.CurrentConfig;
        Languages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasLanguages));
        Badges.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasBadges));
        BioLinks.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasBioLinks));
        LoadInitialFriendState(initialFriend);
    }

    public string ThemeMode => _main.ThemeMode;
    public string ThemeColor => _main.ThemeColor;
    public int ThemeBrightness => _main.ThemeBrightness;

    [ObservableProperty] private string _userId = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAtUsername))]
    [NotifyPropertyChangedFor(nameof(AtUsernameText))]
    private string _displayName = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAtUsername))]
    [NotifyPropertyChangedFor(nameof(AtUsernameText))]
    private string _username = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPronouns))]
    private string _pronouns = string.Empty;
    [ObservableProperty] private string _status = "offline";
    [ObservableProperty] private string _statusLabel = "离线";
    [ObservableProperty] private string _statusDescription = string.Empty;
    [ObservableProperty] private string _statusColorHex = "#737F8D";
    [ObservableProperty] private string _trustRank = "Visitor";
    [ObservableProperty] private string _trustRankZh = "访客";
    [ObservableProperty] private string _trustColorHex = "#9CA3AF";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlatformBadge))]
    [NotifyPropertyChangedFor(nameof(IsPlatformPc))]
    [NotifyPropertyChangedFor(nameof(IsPlatformAndroid))]
    [NotifyPropertyChangedFor(nameof(IsPlatformIos))]
    [NotifyPropertyChangedFor(nameof(IsPlatformWeb))]
    private string _platformLabel = string.Empty;
    [ObservableProperty] private string _platformColorHex = "#64748B";
    [ObservableProperty] private string _location = "offline";
    [ObservableProperty] private string _bio = string.Empty;
    [ObservableProperty] private string _translatedBio = string.Empty;
    [ObservableProperty] private string _noteText = string.Empty;
    [ObservableProperty] private string _memoText = string.Empty;
    [ObservableProperty] private string _dateJoinedText = "—";
    [ObservableProperty] private string _dateJoinedTooltip = string.Empty;
    [ObservableProperty] private string _lastActivityText = "—";
    [ObservableProperty] private string _lastActivityTooltip = string.Empty;
    [ObservableProperty] private string _lastLoginText = "—";
    [ObservableProperty] private string _onlineForText = "—";
    [ObservableProperty] private string _onlineForTooltip = string.Empty;
    [ObservableProperty] private string _onlineForHeader = "离线时长";
    [ObservableProperty] private string _lastSeenText = "—";
    [ObservableProperty] private string _lastSeenTooltip = string.Empty;
    [ObservableProperty] private string _friendedHeader = "添加为好友的时间";
    [ObservableProperty] private string _friendedText = "—";
    [ObservableProperty] private string _friendedTooltip = string.Empty;
    [ObservableProperty] private string _joinCountText = "—";
    [ObservableProperty] private string _timeTogetherText = "—";
    [ObservableProperty] private string _timeTogetherTooltip = string.Empty;
    [ObservableProperty] private string _selfPlayTimeText = "—";
    [ObservableProperty] private string _selfPlayTimeTooltip = string.Empty;
    [ObservableProperty] private string _vrchatCreditsText = "—";
    [ObservableProperty] private bool _isLoadingCredits;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHomeWorld))]
    private string _homeWorldName = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiscord))]
    private string _discordHandle = string.Empty;
    [ObservableProperty] private bool _allowAvatarCopying;
    [ObservableProperty] private bool _isBoopingEnabled;
    [ObservableProperty] private bool _hasSharedConnectionsOptOut;
    [ObservableProperty] private bool _hasDiscordFriendsOptOut;
    [ObservableProperty] private bool _hasReducedProfileAnimations;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendNewFriendRequest))]
    [NotifyPropertyChangedFor(nameof(HasHomeWorld))]
    [NotifyPropertyChangedFor(nameof(ShowFavoriteStar))]
    [NotifyPropertyChangedFor(nameof(ShowSelfUsername))]
    [NotifyPropertyChangedFor(nameof(ShowMutualTab))]
    [NotifyPropertyChangedFor(nameof(ShowCurrentInstanceCard))]
    [NotifyPropertyChangedFor(nameof(HasMutualFriendsBadge))]
    [NotifyPropertyChangedFor(nameof(HasMutualGroupsBadge))]
    private bool _isSelf;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendNewFriendRequest))]
    [NotifyPropertyChangedFor(nameof(ShowFavoriteStar))]
    [NotifyPropertyChangedFor(nameof(ShowCurrentInstanceCard))]
    private bool _isFriend;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFavoriteStar))]
    private bool _isFavorite;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendNewFriendRequest))]
    private bool _incomingFriendRequest;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendNewFriendRequest))]
    private bool _outgoingFriendRequest;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlockMenuHeader))]
    private bool _isBlocked;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MuteMenuHeader))]
    private bool _isMuted;
    [ObservableProperty] private bool _isVrcPlus;
    [ObservableProperty] private bool _ageVerified;
    [ObservableProperty] private bool _isEconomyCreator;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCurrentInstanceCard))]
    private bool _isOnlineOrInRoom;
    [ObservableProperty] private bool _isPrivateRoom;
    [ObservableProperty] private bool _isRealWorldInstance;
    [ObservableProperty] private bool _canInviteSelf;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMutualCount))]
    [NotifyPropertyChangedFor(nameof(HasMutualFriendsBadge))]
    [NotifyPropertyChangedFor(nameof(MutualFriendsBadgeText))]
    [NotifyPropertyChangedFor(nameof(MutualSummaryBadge))]
    private int _mutualFriendCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMutualCount))]
    [NotifyPropertyChangedFor(nameof(HasMutualGroupsBadge))]
    [NotifyPropertyChangedFor(nameof(MutualGroupsBadgeText))]
    [NotifyPropertyChangedFor(nameof(MutualSummaryBadge))]
    private int _mutualGroupCount;
    [ObservableProperty] private string _instanceWorldName = string.Empty;
    [ObservableProperty] private string _instanceAccessLabel = string.Empty;
    [ObservableProperty] private string _instanceRegionCode = string.Empty;
    [ObservableProperty] private string _instanceRegionColorHex = "#64748B";
    [ObservableProperty] private string _instanceUsersCountText = string.Empty;
    [ObservableProperty] private string _currentAvatarTitle = "当前使用模型";
    [ObservableProperty] private string _currentAvatarId = string.Empty;
    [ObservableProperty] private string _homeWorldId = string.Empty;
    [ObservableProperty] private string _instanceGroupId = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentAvatarCard))]
    private string _currentAvatarSubtitle = string.Empty;
    [ObservableProperty] private string _representedGroupId = string.Empty;
    [ObservableProperty] private string _representedGroupName = string.Empty;
    [ObservableProperty] private string _representedGroupCountText = string.Empty;
    [ObservableProperty] private bool _hasRepresentedGroup;
    [ObservableProperty] private bool _representedGroupIsOwner;
    [ObservableProperty] private bool _isLoadingProfile;
    [ObservableProperty] private bool _hasProfileLoadError;
    [ObservableProperty] private string _profileLoadErrorText = string.Empty;
    [ObservableProperty] private bool _isTranslatingBio;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMutualEmpty))]
    [NotifyPropertyChangedFor(nameof(IsGroupsEmpty))]
    [NotifyPropertyChangedFor(nameof(IsWorldsEmpty))]
    [NotifyPropertyChangedFor(nameof(IsFavWorldsEmpty))]
    [NotifyPropertyChangedFor(nameof(IsAvatarsEmpty))]
    [NotifyPropertyChangedFor(nameof(IsActivityEmpty))]
    private bool _isRefreshingTab;
    [ObservableProperty] private string _rawJsonText = "{}";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomBannerColor))]
    private string _bannerFallbackHex = string.Empty;
    public bool HasCustomBannerColor => !string.IsNullOrWhiteSpace(BannerFallbackHex);
    [ObservableProperty] private string _feedbackMessage = string.Empty;
    [ObservableProperty] private bool _feedbackIsError;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingUnfriendConfirm))]
    private string _pendingUnfriendPrompt = string.Empty;
    public bool HasPendingUnfriendConfirm => !string.IsNullOrWhiteSpace(PendingUnfriendPrompt);
    public bool CanSendNewFriendRequest => !IsSelf && !IsFriend && !OutgoingFriendRequest && !IncomingFriendRequest;

    public void RequestUnfriendConfirm() => PendingUnfriendPrompt = $"确定要将「{DisplayName}」从好友列表中移除吗？";

    [RelayCommand]
    public async Task ConfirmUnfriendAsync()
    {
        PendingUnfriendPrompt = string.Empty;
        try { await UnfriendAsync(); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"移除好友操作失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public void CancelUnfriendConfirm() => PendingUnfriendPrompt = string.Empty;

    [ObservableProperty] private Bitmap? _avatarBitmap;
    [ObservableProperty] private Bitmap? _bannerBitmap;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvatarThumb))]
    [NotifyPropertyChangedFor(nameof(HasCurrentAvatarCard))]
    private Bitmap? _currentAvatarThumbBitmap;
    [ObservableProperty] private Bitmap? _instanceWorldThumbBitmap;
    [ObservableProperty] private Bitmap? _representedGroupIconBitmap;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRepresentedGroupBanner))]
    private Bitmap? _representedGroupBannerBitmap;
    [ObservableProperty] private Bitmap? _previewLightboxBitmap;
    [ObservableProperty] private bool _isLightboxOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabInfo))]
    [NotifyPropertyChangedFor(nameof(IsTabMutual))]
    [NotifyPropertyChangedFor(nameof(IsTabGroups))]
    [NotifyPropertyChangedFor(nameof(IsTabWorlds))]
    [NotifyPropertyChangedFor(nameof(IsTabFavWorlds))]
    [NotifyPropertyChangedFor(nameof(IsTabAvatars))]
    [NotifyPropertyChangedFor(nameof(IsTabActivity))]
    [NotifyPropertyChangedFor(nameof(IsTabJson))]
    private string _activeTab = "info";

    public bool IsTabInfo => ActiveTab == "info";
    public bool IsTabMutual => ActiveTab == "mutual";
    public bool IsTabGroups => ActiveTab == "groups";
    public bool IsTabWorlds => ActiveTab == "worlds";
    public bool IsTabFavWorlds => ActiveTab == "favWorlds";
    public bool IsTabAvatars => ActiveTab == "avatars";
    public bool IsTabActivity => ActiveTab == "activity";
    public bool IsTabJson => ActiveTab == "json";

    public bool CanGoBack => _navHistory.Count > 0;
    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);
    public bool ShowInlineFeedback => _navHost == null && HasFeedback;
    public bool ShowFavoriteStar => (!IsSelf && IsFriend) || IsFavorite;
    public bool ShowSelfUsername => IsSelf && !string.IsNullOrWhiteSpace(Username);
    public bool HasAtUsername => ShowSelfUsername;
    public string AtUsernameText => ShowSelfUsername ? Username : string.Empty;
    public bool ShowMutualTab => !IsSelf && !(_main.CurrentUser?.HasSharedConnectionsOptOut == true);
    public bool ShowCurrentInstanceCard => IsOnlineOrInRoom && (IsSelf || IsFriend);
    public bool ShowTranslateBioButton => !string.IsNullOrWhiteSpace(Bio) && _main.IsTranslationApiConfigured;
    public string StatusDisplayText => !string.IsNullOrWhiteSpace(StatusDescription) ? StatusDescription : StatusLabel;
    public bool HasNoteText => !string.IsNullOrWhiteSpace(NoteText);
    public bool HasMemoText => !string.IsNullOrWhiteSpace(MemoText);
    public string NoteDisplayText => HasNoteText ? NoteText : "—";
    public string MemoDisplayText => HasMemoText ? MemoText : "—";
    public string AllowAvatarCopyingLabel => AllowAvatarCopying ? "允许" : "不允许";
    public string BlockMenuHeader => IsBlocked ? "取消屏蔽用户" : "屏蔽用户";
    public string MuteMenuHeader => IsMuted ? "取消静音用户" : "静音用户";
    public bool HasPronouns => !string.IsNullOrWhiteSpace(Pronouns);
    public bool HasPlatformBadge => !string.IsNullOrWhiteSpace(PlatformLabel);
    public bool IsPlatformPc => string.Equals(PlatformLabel, "PC", StringComparison.OrdinalIgnoreCase);
    public bool IsPlatformAndroid => string.Equals(PlatformLabel, "Android", StringComparison.OrdinalIgnoreCase) || string.Equals(PlatformLabel, "Quest", StringComparison.OrdinalIgnoreCase);
    public bool IsPlatformIos => string.Equals(PlatformLabel, "iOS", StringComparison.OrdinalIgnoreCase);
    public bool IsPlatformWeb => HasPlatformBadge && !IsPlatformPc && !IsPlatformAndroid && !IsPlatformIos;
    public bool HasDiscord => !string.IsNullOrWhiteSpace(DiscordHandle);
    public bool HasMutualCount => MutualFriendCount > 0 || MutualGroupCount > 0;
    public bool HasMutualFriendsBadge => !IsSelf && MutualFriendCount > 0;
    public bool HasMutualGroupsBadge => !IsSelf && MutualGroupCount > 0;
    public string MutualFriendsBadgeText => $"共同好友 {MutualFriendCount}";
    public string MutualGroupsBadgeText => $"共同群组 {MutualGroupCount}";
    public bool HasHomeWorld => IsSelf && !string.IsNullOrWhiteSpace(HomeWorldName);
    public bool HasBioLinks => BioLinks.Count > 0;
    public bool HasBadges => Badges.Count > 0;
    public bool HasLanguages => Languages.Count > 0;
    public bool HasRepresentedGroupBanner => RepresentedGroupBannerBitmap != null;
    public bool HasAvatarThumb => CurrentAvatarThumbBitmap != null;
    public bool HasCurrentAvatarCard => HasAvatarThumb || !string.IsNullOrWhiteSpace(CurrentAvatarId) || !string.IsNullOrWhiteSpace(CurrentAvatarSubtitle);
    public bool IsMutualEmpty => !IsRefreshingTab && FilteredMutualFriends.Count == 0;
    public bool IsGroupsEmpty => !IsRefreshingTab && FilteredGroups.Count == 0;
    public bool IsWorldsEmpty => !IsRefreshingTab && FilteredWorlds.Count == 0;
    public bool IsFavWorldsEmpty => !IsRefreshingTab && ActiveFavGroupWorlds.Count == 0;
    public bool IsAvatarsEmpty => !IsRefreshingTab && FilteredAvatars.Count == 0;
    public bool IsActivityEmpty => !IsRefreshingTab && ActivitySummary.TotalEvents == 0;
    public string BioDisplay => string.IsNullOrWhiteSpace(TranslatedBio)
        ? (string.IsNullOrWhiteSpace(Bio) ? "—" : Bio)
        : TranslatedBio;
    public string MutualSummaryBadge => $"共同好友 {MutualFriendCount} · 共同群组 {MutualGroupCount}";
    public string GroupsTotalText => $"总共 {FilteredGroups.Count} 个";
    public string MutualTotalText => $"总共 {FilteredMutualFriends.Count} 个";
    public string WorldsTotalText => $"总共 {FilteredWorlds.Count} 个";
    public string AvatarsTotalText => $"总共 {FilteredAvatars.Count} 个";

    private long _initialOnlineForMs;
    private long _initialLocationAtMs;
    private bool _isOnlineRuntime;

    private static string ResolveWebStatusLabelZh(string? status, string? state, string? location)
    {
        bool offline = string.Equals(state, "offline", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(location, "offline", StringComparison.OrdinalIgnoreCase);
        if (offline) return "离线";
        return (status ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "join me" => "欢迎加入",
            "active" => "活跃中",
            "ask me" => "忙碌",
            "busy" => "请勿打扰",
            "offline" => "离线",
            _ => "活跃中"
        };
    }

    private static string ResolveWebPlatformLabel(string? platform) => (platform ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "standalonewindows" => "PC",
        "android" => "Android",
        "ios" => "iOS",
        "web" => "网页",
        _ => string.Empty
    };

    // Filter & sort controls per tab
    [ObservableProperty] private string _mutualSearchQuery = string.Empty;
    [ObservableProperty] private int _mutualSortIndex; // 0=alphabetical, 1=lastActive
    [ObservableProperty] private string _groupSearchQuery = string.Empty;
    [ObservableProperty] private int _groupSortIndex; // 0=alphabetical, 1=members
    [ObservableProperty] private string _worldSearchQuery = string.Empty;
    [ObservableProperty] private int _worldSortIndex; // 0=popularity, 1=name, 2=updated, 3=created, 4=favorites
    [ObservableProperty] private int _worldOrderIndex; // 0=descending, 1=ascending
    [ObservableProperty] private string _favWorldSearchQuery = string.Empty;
    [ObservableProperty] private string _selectedFavWorldGroupName = string.Empty;
    [ObservableProperty] private string _avatarSearchQuery = string.Empty;
    [ObservableProperty] private int _avatarReleaseFilterIndex; // 0=all, 1=public, 2=private
    [ObservableProperty] private int _avatarSortIndex; // 0=name, 1=updated, 2=created
    [ObservableProperty] private int _activityDaysIndex = 1; // 0=7d, 1=30d, 2=90d, 3=all
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActivityEmpty))]
    private UserActivityStatsSummary _activitySummary = new();

    public ObservableCollection<UserLanguageItem> Languages { get; } = new();
    public ObservableCollection<UserBadgeItem> Badges { get; } = new();
    public ObservableCollection<string> BioLinks { get; } = new();
    public ObservableCollection<UserInstancePlayerItem> InstancePlayers { get; } = new();
    public ObservableCollection<UserMutualFriendItem> FilteredMutualFriends { get; } = new();
    public ObservableCollection<UserGroupCardItem> FilteredGroups { get; } = new();
    public ObservableCollection<UserWorldCardItem> FilteredWorlds { get; } = new();
    public ObservableCollection<UserFavoriteWorldGroupItem> FavoriteWorldGroups { get; } = new();
    public ObservableCollection<UserWorldCardItem> ActiveFavGroupWorlds { get; } = new();
    public ObservableCollection<UserAvatarCardItem> FilteredAvatars { get; } = new();

    partial void OnBioChanged(string value)
    {
        OnPropertyChanged(nameof(BioDisplay));
        OnPropertyChanged(nameof(ShowTranslateBioButton));
    }
    partial void OnTranslatedBioChanged(string value) => OnPropertyChanged(nameof(BioDisplay));
    partial void OnStatusLabelChanged(string value) => OnPropertyChanged(nameof(StatusDisplayText));
    partial void OnStatusDescriptionChanged(string value) => OnPropertyChanged(nameof(StatusDisplayText));
    partial void OnNoteTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasNoteText));
        OnPropertyChanged(nameof(NoteDisplayText));
    }
    partial void OnMemoTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasMemoText));
        OnPropertyChanged(nameof(MemoDisplayText));
    }
    partial void OnAllowAvatarCopyingChanged(bool value) => OnPropertyChanged(nameof(AllowAvatarCopyingLabel));
    partial void OnHasSharedConnectionsOptOutChanged(bool value) => OnPropertyChanged(nameof(ShowMutualTab));
    partial void OnUsernameChanged(string value) => OnPropertyChanged(nameof(ShowSelfUsername));
    partial void OnFeedbackMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasFeedback));
        OnPropertyChanged(nameof(ShowInlineFeedback));
    }
    partial void OnMutualSearchQueryChanged(string value) => ApplyMutualFilters();
    partial void OnMutualSortIndexChanged(int value) => ApplyMutualFilters();
    partial void OnGroupSearchQueryChanged(string value) => ApplyGroupFilters();
    partial void OnGroupSortIndexChanged(int value) => ApplyGroupFilters();
    partial void OnWorldSearchQueryChanged(string value) => ApplyWorldFilters();
    partial void OnWorldSortIndexChanged(int value) => _ = ReloadWorldsTabAsync();
    partial void OnWorldOrderIndexChanged(int value) => _ = ReloadWorldsTabAsync();
    partial void OnFavWorldSearchQueryChanged(string value) => ApplyFavoriteWorldFilters();
    partial void OnSelectedFavWorldGroupNameChanged(string value) => ApplyFavoriteWorldFilters();
    partial void OnAvatarSearchQueryChanged(string value) => ApplyAvatarFilters();
    partial void OnAvatarReleaseFilterIndexChanged(int value) => ApplyAvatarFilters();
    partial void OnAvatarSortIndexChanged(int value) => ApplyAvatarFilters();
    partial void OnActivityDaysIndexChanged(int value) => _ = ReloadActivityTabAsync();

    private CancellationToken GetTokenSafe()
    {
        lock (_ctsLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new CancellationToken(canceled: true);
            }
            return _cts.Token;
        }
    }

    private CancellationToken ResetTokenSafe()
    {
        CancellationTokenSource old;
        CancellationTokenSource next;
        CancellationToken nextToken;
        lock (_ctsLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new CancellationToken(canceled: true);
            }
            old = _cts;
            next = new CancellationTokenSource();
            _cts = next;
            nextToken = next.Token;
        }
        try { old.Cancel(); } catch { /* ignore */ }
        try { old.Dispose(); } catch { /* ignore */ }
        return nextToken;
    }

    private void ClearLoadingIfActive(CancellationToken ct, string expectedUid)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) == 0 &&
                !ct.IsCancellationRequested &&
                string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase))
            {
                IsLoadingProfile = false;
            }
        });
    }

    private void ClearTabRefreshingIfActive(CancellationToken ct, string expectedUid)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) == 0 &&
                !ct.IsCancellationRequested &&
                string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase))
            {
                IsRefreshingTab = false;
            }
        });
    }

    private void LoadImageForCurrentUser(string? url, string expectedUserId, int decodeWidth, Action<Bitmap> assign)
    {
        if (string.IsNullOrWhiteSpace(url) || Volatile.Read(ref _disposed) != 0) return;
        CancellationToken token = GetTokenSafe();
        if (token.IsCancellationRequested) return;
        _imageCache.LoadInto(url, _config, bmp =>
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                token.IsCancellationRequested ||
                !string.Equals(UserId, expectedUserId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            assign(bmp);
        }, decodeWidth, token);
    }

    private void LoadInitialFriendState(FriendItem f)
    {
        _fullPayload = null;
        UserId = f.UserId;
        DisplayName = f.DisplayName;
        Username = string.Empty;
        Pronouns = f.Pronouns;
        Status = f.Status;
        StatusLabel = ResolveWebStatusLabelZh(f.Status, f.State, f.Location);
        StatusDescription = f.StatusDescription;
        StatusColorHex = f.StatusColorHex;
        TrustRank = f.TrustRank;
        TrustRankZh = f.TrustRankZh;
        TrustColorHex = f.TrustColorHex;
        PlatformLabel = f.IsOnline ? ResolveWebPlatformLabel(f.Platform) : string.Empty;
        PlatformColorHex = f.PlatformColorHex;
        Location = string.IsNullOrWhiteSpace(f.Location) ? "offline" : f.Location;
        Bio = f.Bio;
        TranslatedBio = string.Empty;
        IsTranslatingBio = false;
        NoteText = f.Note;
        MemoText = !string.IsNullOrWhiteSpace(f.Memo) ? f.Memo : _main.GetCachedUserMemo(f.UserId);
        IsSelf = string.Equals(f.UserId, _main.CurrentUser?.UserId, StringComparison.OrdinalIgnoreCase);
        IsFriend = !IsSelf && _main.AllFriends.Any(x => string.Equals(x.UserId, f.UserId, StringComparison.OrdinalIgnoreCase));
        IsFavorite = f.IsFavorite;
        IncomingFriendRequest = false;
        OutgoingFriendRequest = false;
        IsBlocked = false;
        IsMuted = false;
        IsVrcPlus = f.IsVrcPlus;
        AgeVerified = f.AgeVerified;
        IsEconomyCreator = false;
        AllowAvatarCopying = false;
        IsBoopingEnabled = false;
        HasSharedConnectionsOptOut = false;
        HasDiscordFriendsOptOut = false;
        HasReducedProfileAnimations = false;
        DiscordHandle = string.Empty;
        MutualFriendCount = 0;
        MutualGroupCount = 0;
        HomeWorldName = string.Empty;
        SelectedFavWorldGroupName = string.Empty;
        CurrentAvatarTitle = "正在使用的模型";
        CurrentAvatarSubtitle = string.Empty;
        TimeTogetherText = "—";
        TimeTogetherTooltip = string.Empty;
        SelfPlayTimeText = "—";
        SelfPlayTimeTooltip = string.Empty;
        VrchatCreditsText = "—";
        LastSeenText = "—";
        LastSeenTooltip = string.Empty;
        FriendedHeader = "添加为好友的时间";
        FriendedText = "—";
        FriendedTooltip = string.Empty;
        JoinCountText = "—";
        InstanceUsersCountText = string.Empty;
        IsRefreshingTab = false;
        PendingUnfriendPrompt = string.Empty;
        HasProfileLoadError = false;
        ProfileLoadErrorText = string.Empty;
        BannerFallbackHex = string.Empty;
        CurrentAvatarId = string.Empty;
        HomeWorldId = string.Empty;
        InstanceGroupId = string.Empty;
        ResetFullMediaUrls();
        BioLinks.Clear();
        Languages.Clear();
        Badges.Clear();
        AvatarBitmap = f.AvatarBitmap;
        BannerBitmap = null;
        CurrentAvatarThumbBitmap = null;
        InstanceWorldThumbBitmap = null;
        RepresentedGroupIconBitmap = null;
        RepresentedGroupBannerBitmap = null;
        HasRepresentedGroup = false;
        RepresentedGroupId = string.Empty;
        RepresentedGroupName = string.Empty;
        RepresentedGroupCountText = string.Empty;
        RepresentedGroupIsOwner = false;
        DateJoinedText = VrchatLocationParser.FormatTimeAgoZh(f.DateJoined);
        DateJoinedTooltip = VrchatLocationParser.FormatDateTimeLong(f.DateJoined);
        LastLoginText = VrchatLocationParser.FormatDateTimeLong(f.LastLogin);
        LastActivityText = VrchatLocationParser.FormatTimeAgoZh(f.LastActivity);
        LastActivityTooltip = BuildLastActivityTooltip(f.LastLogin, f.LastActivity);
        _initialOnlineForMs = f.OnlineForMs;
        _initialLocationAtMs = f.LocationAtMs;
        _isOnlineRuntime = f.IsOnline;
        ApplyOnlineForFromMs(f.IsOnline, f.OnlineForMs > 0 ? f.OnlineForMs : f.LocationAtMs);
        FeedbackMessage = string.Empty;
        FeedbackIsError = false;
        RawJsonText = "{}";
        UpdateLocationDerivedFlags(f.WorldName);

        if (AvatarBitmap == null && !string.IsNullOrWhiteSpace(f.AvatarThumbnailUrl))
        {
            string expectedUid = UserId;
            LoadImageForCurrentUser(f.AvatarThumbnailUrl, expectedUid, 256, bmp => AvatarBitmap = bmp);
        }
    }

    private void UpdateLocationDerivedFlags(string? worldNameHint = null)
    {
        ParsedLocationInfo parsed = VrchatLocationParser.ParseLocation(Location);
        IsOnlineOrInRoom = IsSelf || !parsed.IsOffline;
        IsPrivateRoom = parsed.IsPrivate;
        IsRealWorldInstance = parsed.IsRealInstance;
        CanInviteSelf = parsed.IsRealInstance;
        InstanceAccessLabel = parsed.AccessTypeLabelZh;
        InstanceRegionCode = parsed.RegionUpper;
        InstanceRegionColorHex = parsed.RegionColorHex;
        if (parsed.IsOffline) InstanceWorldName = "离线";
        else if (parsed.IsPrivate) InstanceWorldName = "位于私人房间";
        else if (parsed.IsTraveling) InstanceWorldName = "正在传送";
        else InstanceWorldName = !string.IsNullOrWhiteSpace(worldNameHint) ? worldNameHint : parsed.WorldId;
    }

    public async Task InitializeAndLoadAsync()
    {
        CancellationToken ct = GetTokenSafe();
        string expectedUid = UserId;
        IsLoadingProfile = true;
        HasProfileLoadError = false;
        ProfileLoadErrorText = string.Empty;
        try
        {
            Task<UserDetailFullPayload?> detailTask = _cloud.FetchUserDetailFullAsync(_config, expectedUid, IsSelf, ct);
            Task<GroupSummaryInfo?> repTask = _cloud.FetchUserRepresentedGroupAsync(_config, expectedUid, ct);
            Task<(int MutualFriends, int MutualGroups)> mutualCountTask =
                (IsSelf || _main.CurrentUser?.HasSharedConnectionsOptOut == true)
                    ? Task.FromResult((0, 0))
                    : _cloud.FetchUserMutualCountsAsync(_config, expectedUid, ct);

            await Task.WhenAll(detailTask, repTask, mutualCountTask).ConfigureAwait(false);
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

            UserDetailFullPayload? payload = detailTask.Result;
            GroupSummaryInfo? repGroup = repTask.Result;
            var counts = mutualCountTask.Result;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || !string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                if (payload != null)
                {
                    ApplyFullPayload(payload);
                }
                else
                {
                    HasProfileLoadError = true;
                    ProfileLoadErrorText = "未能获取完整用户资料，请检查网络连接或登录状态。";
                }
                ApplyRepresentedGroup(repGroup);
                if (!IsSelf)
                {
                    MutualFriendCount = counts.MutualFriends;
                    MutualGroupCount = counts.MutualGroups;
                    OnPropertyChanged(nameof(HasMutualCount));
                    OnPropertyChanged(nameof(MutualSummaryBadge));
                }
                IsLoadingProfile = false;
            });

            if (payload != null && string.IsNullOrWhiteSpace(payload.CurrentAvatarName) &&
                !string.IsNullOrWhiteSpace(payload.CurrentAvatarId))
            {
                var avatarMeta = await _cloud.FetchAvatarMetaSummaryAsync(_config, payload.CurrentAvatarId, ct).ConfigureAwait(false);
                if (avatarMeta != null && !string.IsNullOrWhiteSpace(avatarMeta.Value.Name))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ct.IsCancellationRequested || !string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                        CurrentAvatarTitle = avatarMeta.Value.Name;
                    });
                }
            }

            if (payload != null && VrchatLocationParser.ParseLocation(payload.Location).IsRealInstance)
            {
                await LoadCurrentInstanceDetailsAsync(payload.Location, expectedUid, ct).ConfigureAwait(false);
            }
            else if (IsRealWorldInstance)
            {
                await LoadCurrentInstanceDetailsAsync(Location, expectedUid, ct).ConfigureAwait(false);
            }

            if (IsSelf && payload != null && !string.IsNullOrWhiteSpace(payload.HomeLocation))
            {
                WorldSummaryInfo? homeWorld = await _cloud.FetchWorldSummaryAsync(_config, payload.HomeLocation, ct: ct).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested || !string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                    HomeWorldName = homeWorld?.Name ?? payload.HomeLocation;
                    OnPropertyChanged(nameof(HasHomeWorld));
                });
            }

            // 1:1 Web UserDialogInfoTab: load authoritative VRCX Info stats (`/api/gamelog/stats?kind=user` + `/api/friend-log/history`),
            // and for self also load VRChat Credits balance (`user/{id}/economy/balance`) and clientConfig (`users/{id}/clientConfig`).
            string nameHint = payload?.DisplayName ?? DisplayName;
            Task<UserVrcxInfoStats> vrcxInfoTask = _cloud.FetchUserVrcxInfoStatsAsync(_config, expectedUid, IsSelf, nameHint, ct);
            Task<int?> creditsTask = IsSelf ? _cloud.FetchUserVrchatCreditsAsync(_config, expectedUid, ct) : Task.FromResult<int?>(null);
            Task<bool?> clientConfigTask = IsSelf ? _cloud.FetchUserClientConfigAsync(_config, expectedUid, ct) : Task.FromResult<bool?>(null);
            await Task.WhenAll(vrcxInfoTask, creditsTask, clientConfigTask).ConfigureAwait(false);
            UserVrcxInfoStats vrcxStats = vrcxInfoTask.Result;
            int? credits = creditsTask.Result;
            bool? reduceDecorAnim = clientConfigTask.Result;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || !string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                ApplyVrcxInfoStats(vrcxStats);
                if (IsSelf)
                {
                    VrchatCreditsText = credits.HasValue ? credits.Value.ToString("N0") : "—";
                    if (reduceDecorAnim.HasValue)
                    {
                        HasReducedProfileAnimations = reduceDecorAnim.Value;
                    }
                }
            });
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || !string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                HasProfileLoadError = true;
                ProfileLoadErrorText = $"加载用户资料失败：{MainViewModel.FormatFriendlyError(ex)}";
            });
        }
        finally
        {
            ClearLoadingIfActive(ct, expectedUid);
        }
    }

    private void ApplyFullPayload(UserDetailFullPayload p)
    {
        _fullPayload = p;
        string expectedUid = p.UserId;
        DisplayName = p.DisplayName;
        Username = p.Username;
        Pronouns = p.Pronouns;
        OnPropertyChanged(nameof(HasPronouns));
        Status = p.Status;
        StatusDescription = p.StatusDescription;
        TrustRank = p.TrustRank;
        TrustRankZh = FriendItem.ResolveTrustRankZh(p.TrustRank);
        TrustColorHex = p.TrustColorHex;
        IsVrcPlus = p.IsVrcPlus;
        AgeVerified = p.AgeVerified;
        IsEconomyCreator = p.IsEconomyCreator;
        AllowAvatarCopying = p.AllowAvatarCopying;
        IsBoopingEnabled = p.IsBoopingEnabled;
        HasSharedConnectionsOptOut = p.HasSharedConnectionsOptOut;
        HasDiscordFriendsOptOut = p.HasDiscordFriendsOptOut;
        IsFriend = !IsSelf && (p.IsFriend || _main.AllFriends.Any(x => string.Equals(x.UserId, p.UserId, StringComparison.OrdinalIgnoreCase)));
        IncomingFriendRequest = string.Equals(p.FriendRequestStatus, "incoming", StringComparison.OrdinalIgnoreCase);
        OutgoingFriendRequest = string.Equals(p.FriendRequestStatus, "outgoing", StringComparison.OrdinalIgnoreCase);
        IsBlocked = p.IsBlocked;
        IsMuted = p.IsMuted;
        DiscordHandle = p.DiscordHandle;
        OnPropertyChanged(nameof(HasDiscord));

        var probeFriend = new FriendItem { State = p.State, Status = p.Status, Location = p.Location, Platform = p.Platform };
        StatusLabel = ResolveWebStatusLabelZh(p.Status, p.State, p.Location);
        StatusColorHex = probeFriend.StatusColorHex;
        PlatformLabel = probeFriend.IsOnline ? ResolveWebPlatformLabel(p.Platform) : string.Empty;
        PlatformColorHex = probeFriend.PlatformColorHex;
        OnPropertyChanged(nameof(HasPlatformBadge));

        Location = p.Location;
        HomeWorldId = p.HomeLocation;
        CurrentAvatarId = p.CurrentAvatarId;
        var parsedLoc = VrchatLocationParser.ParseLocation(p.Location);
        InstanceGroupId = parsedLoc.GroupId ?? string.Empty;
        UpdateLocationDerivedFlags(InstanceWorldName);

        Bio = p.Bio;
        if (!string.IsNullOrWhiteSpace(p.Note)) NoteText = p.Note;
        DateJoinedText = VrchatLocationParser.FormatTimeAgoZh(p.DateJoined);
        DateJoinedTooltip = VrchatLocationParser.FormatDateTimeLong(p.DateJoined);
        LastActivityText = VrchatLocationParser.FormatTimeAgoZh(p.LastActivity);
        LastLoginText = VrchatLocationParser.FormatDateTimeLong(p.LastLogin);
        LastActivityTooltip = BuildLastActivityTooltip(p.LastLogin, p.LastActivity);
        if (probeFriend.IsOnline != _isOnlineRuntime)
        {
            _isOnlineRuntime = probeFriend.IsOnline;
            _initialOnlineForMs = 0;
            _initialLocationAtMs = 0;
            ApplyOnlineForFromMs(_isOnlineRuntime, 0);
        }
        else
        {
            OnlineForHeader = _isOnlineRuntime ? "本次在线时长" : "离线时长";
        }
        RawJsonText = p.RawJsonPretty;

        string bc = (p.BannerColor ?? string.Empty).Trim();
        if (bc.StartsWith('#') && bc.Length is 7 or 9)
        {
            BannerFallbackHex = bc;
        }
        else if (bc.Length is 6 or 8 && !bc.StartsWith('#'))
        {
            BannerFallbackHex = "#" + bc;
        }
        else
        {
            BannerFallbackHex = string.Empty;
        }

        BioLinks.Clear();
        foreach (string link in p.BioLinks) BioLinks.Add(link);
        OnPropertyChanged(nameof(HasBioLinks));

        Languages.Clear();
        foreach (var l in p.Languages) Languages.Add(l);
        OnPropertyChanged(nameof(HasLanguages));

        Badges.Clear();
        foreach (UserBadgeItem b in p.Badges)
        {
            Badges.Add(b);
            if (!string.IsNullOrWhiteSpace(b.BadgeImageUrl))
            {
                UserBadgeItem cap = b;
                LoadImageForCurrentUser(b.BadgeImageUrl, expectedUid, 128, bmp => cap.BadgeBitmap = bmp);
            }
        }
        OnPropertyChanged(nameof(HasBadges));

        string thumbUrl = VrchatImageUrlHelper.ResolveUserAvatarThumbUrl(
            p.UserIconUrl, p.ProfilePicOverrideThumbnailUrl, p.ProfilePicOverrideUrl, p.CurrentAvatarThumbnailUrl, p.CurrentAvatarImageUrl, 256);
        FullAvatarUrl = VrchatImageUrlHelper.ResolveUserAvatarThumbUrl(
            p.UserIconUrl, p.ProfilePicOverrideThumbnailUrl, p.ProfilePicOverrideUrl, p.CurrentAvatarThumbnailUrl, p.CurrentAvatarImageUrl, 1024);
        if (!string.IsNullOrWhiteSpace(thumbUrl))
        {
            LoadImageForCurrentUser(thumbUrl, expectedUid, 256, bmp => AvatarBitmap = bmp);
        }

        string bannerUrl = p.BannerUrl;
        FullBannerUrl = bannerUrl;
        if (!string.IsNullOrWhiteSpace(bannerUrl))
        {
            LoadImageForCurrentUser(bannerUrl, expectedUid, 720, bmp => BannerBitmap = bmp);
        }

        if (!string.IsNullOrWhiteSpace(p.CurrentAvatarName))
        {
            CurrentAvatarTitle = p.CurrentAvatarName;
        }
        // 1:1 Web: display avatar content tags cleanly (never invent `{author} · 允许克隆模型` subtitle).
        var contentTags = p.CurrentAvatarTags
            .Where(t => t.StartsWith("content_", StringComparison.OrdinalIgnoreCase))
            .Select(t => t["content_".Length..])
            .Take(5)
            .ToList();
        CurrentAvatarSubtitle = contentTags.Count > 0 ? string.Join(" · ", contentTags) : string.Empty;

        string avatarPreview = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(
            !string.IsNullOrWhiteSpace(p.CurrentAvatarThumbnailUrl) ? p.CurrentAvatarThumbnailUrl : p.CurrentAvatarImageUrl, 256);
        FullCurrentAvatarThumbUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(
            !string.IsNullOrWhiteSpace(p.CurrentAvatarImageUrl) ? p.CurrentAvatarImageUrl : p.CurrentAvatarThumbnailUrl, 1024);
        if (!string.IsNullOrWhiteSpace(avatarPreview))
        {
            LoadImageForCurrentUser(avatarPreview, expectedUid, 256, bmp =>
            {
                CurrentAvatarThumbBitmap = bmp;
                OnPropertyChanged(nameof(HasAvatarThumb));
            });
        }
    }

    private void ApplyOnlineForFromMs(bool isOnline, long sinceEpochMs)
    {
        OnlineForHeader = isOnline ? "本次在线时长" : "离线时长";
        if (sinceEpochMs > 0)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long elapsedMs = Math.Max(0, nowMs - sinceEpochMs);
            OnlineForText = VrchatLocationParser.FormatDurationAgoZh(elapsedMs, allowZeroSeconds: true);
            OnlineForTooltip = DateTimeOffset.FromUnixTimeMilliseconds(sinceEpochMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
        else
        {
            OnlineForText = "—";
            OnlineForTooltip = string.Empty;
        }
    }

    internal void ApplyVrcxInfoStats(UserVrcxInfoStats stats, DateTimeOffset? nowUtc = null)
    {
        // 1. Online / Offline duration fallback from cloud `lastPresenceAt` only when it matches current live online/offline state
        if (_initialOnlineForMs <= 0 && _initialLocationAtMs <= 0 && !string.IsNullOrWhiteSpace(stats.LastPresenceAtIso))
        {
            bool hasKnownPresenceType = string.Equals(stats.LastPresenceType, "Online", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(stats.LastPresenceType, "Offline", StringComparison.OrdinalIgnoreCase);
            bool presenceOnline = string.Equals(stats.LastPresenceType, "Online", StringComparison.OrdinalIgnoreCase);
            if (hasKnownPresenceType && presenceOnline == _isOnlineRuntime)
            {
                OnlineForHeader = presenceOnline ? "本次在线时长" : "离线时长";
                OnlineForText = VrchatLocationParser.FormatTimeAgoZh(stats.LastPresenceAtIso, nowUtc);
                OnlineForTooltip = VrchatLocationParser.FormatDateTimeLong(stats.LastPresenceAtIso);
            }
        }

        if (IsSelf)
        {
            // Self view: `总在线时长` (Web `dialog.user.info.play_time`)
            SelfPlayTimeText = stats.TimeSpentMs > 0
                ? VrchatLocationParser.FormatDurationAgoZh(stats.TimeSpentMs)
                : "—";
            SelfPlayTimeTooltip = stats.TimeSpentMs > 0
                ? VrchatLocationParser.FormatDurationExactZh(stats.TimeSpentMs)
                : string.Empty;
            return;
        }

        // 2. Last seen: strictly from `/api/gamelog/stats` (use `secondLastSeen` when currently in same instance)
        bool inSameInstance = !string.IsNullOrWhiteSpace(Location) &&
                              !string.IsNullOrWhiteSpace(_main.CurrentInstanceLocation) &&
                              string.Equals(Location, _main.CurrentInstanceLocation, StringComparison.OrdinalIgnoreCase);
        string effectiveLastSeen = inSameInstance && !string.IsNullOrWhiteSpace(stats.SecondLastSeenIso)
            ? stats.SecondLastSeenIso
            : stats.LastSeenIso;
        LastSeenText = !string.IsNullOrWhiteSpace(effectiveLastSeen)
            ? VrchatLocationParser.FormatTimeAgoZh(effectiveLastSeen, nowUtc)
            : "—";
        LastSeenTooltip = !string.IsNullOrWhiteSpace(effectiveLastSeen)
            ? VrchatLocationParser.FormatDateTimeLong(effectiveLastSeen)
            : string.Empty;

        // 3. Date friended / unfriended: strictly from `/api/friend-log/history`
        bool latestIsUnfriend = string.Equals(stats.LatestFriendLogType, "Unfriend", StringComparison.OrdinalIgnoreCase);
        FriendedHeader = latestIsUnfriend ? "删除好友的时间" : "添加为好友的时间";
        FriendedText = !string.IsNullOrWhiteSpace(stats.LatestFriendLogAtIso)
            ? VrchatLocationParser.FormatTimeAgoZh(stats.LatestFriendLogAtIso, nowUtc)
            : "—";
        FriendedTooltip = stats.FriendLogHistoryLines.Count > 0
            ? string.Join("\n", stats.FriendLogHistoryLines)
            : VrchatLocationParser.FormatDateTimeLong(stats.LatestFriendLogAtIso);

        // 4. Time together (`一起游玩的时长`)
        TimeTogetherText = stats.TimeSpentMs > 0
            ? VrchatLocationParser.FormatDurationAgoZh(stats.TimeSpentMs)
            : "—";
        TimeTogetherTooltip = stats.TimeSpentMs > 0
            ? VrchatLocationParser.FormatDurationExactZh(stats.TimeSpentMs)
            : string.Empty;

        // 5. Seen count (`见面的次数`)
        JoinCountText = stats.JoinCount > 0 ? stats.JoinCount.ToString() : "—";
    }

    private static string BuildLastActivityTooltip(string? lastLogin, string? lastActivity)
    {
        string loginLong = VrchatLocationParser.FormatDateTimeLong(lastLogin);
        string actLong = VrchatLocationParser.FormatDateTimeLong(lastActivity);
        if (!string.IsNullOrEmpty(loginLong) && !string.IsNullOrEmpty(actLong))
        {
            return $"最后登录时间：{loginLong}\n最后活动时间：{actLong}";
        }
        if (!string.IsNullOrEmpty(loginLong)) return $"最后登录时间：{loginLong}";
        if (!string.IsNullOrEmpty(actLong)) return $"最后活动时间：{actLong}";
        return string.Empty;
    }

    [RelayCommand]
    public async Task RefreshSelfCreditsAsync()
    {
        if (!IsSelf || IsLoadingCredits) return;
        IsLoadingCredits = true;
        try
        {
            int? credits = await _cloud.FetchUserVrchatCreditsAsync(_config, UserId, GetTokenSafe());
            VrchatCreditsText = credits.HasValue ? credits.Value.ToString("N0") : "—";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch { /* ignore */ }
        finally { IsLoadingCredits = false; }
    }

    private void ApplyRepresentedGroup(GroupSummaryInfo? rep)
    {
        if (rep == null || string.IsNullOrWhiteSpace(rep.Name))
        {
            HasRepresentedGroup = false;
            RepresentedGroupId = string.Empty;
            return;
        }
        string expectedUid = UserId;
        HasRepresentedGroup = true;
        RepresentedGroupId = rep.GroupId;
        RepresentedGroupName = rep.Name;
        RepresentedGroupCountText = $"({rep.MemberCount:N0})";
        RepresentedGroupIsOwner = string.Equals(rep.OwnerId, expectedUid, StringComparison.OrdinalIgnoreCase);

        FullRepresentedGroupIconUrl = rep.IconUrl;
        FullRepresentedGroupBannerUrl = rep.BannerUrl;
        if (!string.IsNullOrWhiteSpace(rep.IconUrl))
        {
            LoadImageForCurrentUser(rep.IconUrl, expectedUid, 128, bmp => RepresentedGroupIconBitmap = bmp);
        }
        if (!string.IsNullOrWhiteSpace(rep.BannerUrl))
        {
            LoadImageForCurrentUser(rep.BannerUrl, expectedUid, 720, bmp =>
            {
                RepresentedGroupBannerBitmap = bmp;
                OnPropertyChanged(nameof(HasRepresentedGroupBanner));
            });
            // 1:1 Web: NEVER overwrite user's own empty banner with their represented group's banner!
        }
    }

    private async Task LoadCurrentInstanceDetailsAsync(string loc, string expectedUid, CancellationToken ct)
    {
        ParsedLocationInfo parsed = VrchatLocationParser.ParseLocation(loc);
        if (!parsed.IsRealInstance || string.IsNullOrWhiteSpace(parsed.WorldId)) return;

        Task<WorldSummaryInfo?> worldTask = _cloud.FetchWorldSummaryAsync(_config, parsed.WorldId, ct: ct);
        Task<InstanceSummaryInfo?> instTask = _cloud.FetchInstanceSummaryAsync(_config, loc, ct);
        await Task.WhenAll(worldTask, instTask).ConfigureAwait(false);

        WorldSummaryInfo? w = instTask.Result?.World ?? worldTask.Result;
        InstanceSummaryInfo? inst = instTask.Result;

        Dispatcher.UIThread.Post(() =>
        {
            if (ct.IsCancellationRequested || !string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
            if (w != null && !string.IsNullOrWhiteSpace(w.Name))
            {
                InstanceWorldName = w.Name;
                if (!string.IsNullOrWhiteSpace(w.ThumbnailImageUrl))
                {
                    FullInstanceWorldThumbUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(w.ThumbnailImageUrl, 1024);
                    LoadImageForCurrentUser(w.ThumbnailImageUrl, expectedUid, 256, bmp => InstanceWorldThumbBitmap = bmp);
                }
            }
            if (inst != null)
            {
                InstanceUsersCountText = inst.Capacity > 0 ? $"{inst.UserCount} / {inst.Capacity} 人" : $"{inst.UserCount} 人";
                InstancePlayers.Clear();
                foreach (UserInstancePlayerItem pl in inst.Users)
                {
                    InstancePlayers.Add(pl);
                    if (!string.IsNullOrWhiteSpace(pl.AvatarThumbnailUrl))
                    {
                        UserInstancePlayerItem cap = pl;
                        LoadImageForCurrentUser(pl.AvatarThumbnailUrl, expectedUid, 128, bmp => cap.AvatarBitmap = bmp);
                    }
                }
            }
        });
    }

    // --- Tab Switching & Lazy Tab Loaders ---

    [RelayCommand]
    public async Task SelectTabAsync(string? tabKey)
    {
        if (string.IsNullOrWhiteSpace(tabKey)) return;
        ActiveTab = tabKey;

        try
        {
            switch (tabKey)
            {
                case "mutual" when !_mutualLoaded:
                    await ReloadMutualTabAsync();
                    break;
                case "groups" when !_groupsLoaded:
                    await ReloadGroupsTabAsync();
                    break;
                case "worlds" when !_worldsLoaded:
                    await ReloadWorldsTabAsync();
                    break;
                case "favWorlds" when !_favWorldsLoaded:
                    await ReloadFavWorldsTabAsync();
                    break;
                case "avatars" when !_avatarsLoaded:
                    await ReloadAvatarsTabAsync();
                    break;
                case "activity" when !_activityLoaded:
                    await ReloadActivityTabAsync();
                    break;
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"切换标签页失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task RefreshActiveProfileAsync()
    {
        try
        {
            HasProfileLoadError = false;
            ProfileLoadErrorText = string.Empty;
            FeedbackMessage = string.Empty;
            FeedbackIsError = false;
            _mutualLoaded = _groupsLoaded = _worldsLoaded = _favWorldsLoaded = _avatarsLoaded = _activityLoaded = false;
            await InitializeAndLoadAsync();
            await SelectTabAsync(ActiveTab);
            if (!HasProfileLoadError && !FeedbackIsError)
            {
                SetFeedback("已刷新用户最新资料", false);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"刷新用户资料失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task ReloadMutualTabAsync()
    {
        CancellationToken ct = GetTokenSafe();
        string expectedUid = UserId;
        IsRefreshingTab = true;
        try
        {
            var rows = await _cloud.FetchUserMutualFriendsAsync(_config, expectedUid, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            _mutualLoaded = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (!string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                _allMutuals.Clear();
                _allMutuals.AddRange(rows);
                MutualFriendCount = Math.Max(MutualFriendCount, rows.Count);
                OnPropertyChanged(nameof(HasMutualCount));
                OnPropertyChanged(nameof(MutualSummaryBadge));
                ApplyMutualFilters();
            });
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => SetFeedback($"加载共同好友失败：{MainViewModel.FormatFriendlyError(ex)}", true)); }
        finally { ClearTabRefreshingIfActive(ct, expectedUid); }
    }

    private void ApplyMutualFilters()
    {
        string expectedUid = UserId;
        string q = (MutualSearchQuery ?? string.Empty).Trim();
        IEnumerable<UserMutualFriendItem> seq = _allMutuals;
        if (!string.IsNullOrEmpty(q))
        {
            seq = seq.Where(x => x.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        seq = MutualSortIndex == 1
            ? seq.OrderByDescending(x => x.LastActivity, StringComparer.OrdinalIgnoreCase)
            : seq.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase);

        FilteredMutualFriends.Clear();
        foreach (UserMutualFriendItem item in seq)
        {
            FilteredMutualFriends.Add(item);
            if (item.AvatarBitmap == null && !string.IsNullOrWhiteSpace(item.AvatarThumbnailUrl))
            {
                UserMutualFriendItem cap = item;
                LoadImageForCurrentUser(cap.AvatarThumbnailUrl, expectedUid, 128, bmp => cap.AvatarBitmap = bmp);
            }
        }
        OnPropertyChanged(nameof(MutualTotalText));
        OnPropertyChanged(nameof(IsMutualEmpty));
    }

    [RelayCommand]
    public async Task ReloadGroupsTabAsync()
    {
        CancellationToken ct = GetTokenSafe();
        string expectedUid = UserId;
        IsRefreshingTab = true;
        try
        {
            var rows = await _cloud.FetchUserGroupsAsync(_config, expectedUid, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            _groupsLoaded = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (!string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                _allGroups.Clear();
                _allGroups.AddRange(rows);
                ApplyGroupFilters();
            });
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => SetFeedback($"加载群组列表失败：{MainViewModel.FormatFriendlyError(ex)}", true)); }
        finally { ClearTabRefreshingIfActive(ct, expectedUid); }
    }

    private void ApplyGroupFilters()
    {
        string expectedUid = UserId;
        string q = (GroupSearchQuery ?? string.Empty).Trim();
        IEnumerable<UserGroupCardItem> seq = _allGroups;
        if (!string.IsNullOrEmpty(q))
        {
            seq = seq.Where(x => x.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        seq = GroupSortIndex == 1
            ? seq.OrderByDescending(x => x.MemberCount)
            : seq.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase);

        FilteredGroups.Clear();
        foreach (UserGroupCardItem g in seq)
        {
            FilteredGroups.Add(g);
            if (g.IconBitmap == null && !string.IsNullOrWhiteSpace(g.IconUrl))
            {
                UserGroupCardItem cap = g;
                LoadImageForCurrentUser(cap.IconUrl, expectedUid, 128, bmp => cap.IconBitmap = bmp);
            }
        }
        OnPropertyChanged(nameof(GroupsTotalText));
        OnPropertyChanged(nameof(IsGroupsEmpty));
    }

    [RelayCommand]
    public async Task ReloadWorldsTabAsync()
    {
        CancellationToken ct = GetTokenSafe();
        string expectedUid = UserId;
        IsRefreshingTab = true;
        try
        {
            string sort = WorldSortIndex switch
            {
                1 => "name",
                2 => "updated",
                3 => "created",
                4 => "favorites",
                _ => "popularity"
            };
            string order = WorldOrderIndex == 1 ? "ascending" : "descending";
            var rows = await _cloud.FetchUserWorldsAsync(_config, expectedUid, IsSelf, sort, order, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            _worldsLoaded = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (!string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                _allWorlds.Clear();
                _allWorlds.AddRange(rows);
                ApplyWorldFilters();
            });
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => SetFeedback($"加载世界列表失败：{MainViewModel.FormatFriendlyError(ex)}", true)); }
        finally { ClearTabRefreshingIfActive(ct, expectedUid); }
    }

    private void ApplyWorldFilters()
    {
        string expectedUid = UserId;
        string q = (WorldSearchQuery ?? string.Empty).Trim();
        IEnumerable<UserWorldCardItem> seq = string.IsNullOrEmpty(q)
            ? _allWorlds
            : _allWorlds.Where(w => w.Name.Contains(q, StringComparison.OrdinalIgnoreCase));

        FilteredWorlds.Clear();
        foreach (UserWorldCardItem w in seq)
        {
            FilteredWorlds.Add(w);
            if (w.ThumbnailBitmap == null && !string.IsNullOrWhiteSpace(w.ThumbnailUrl))
            {
                UserWorldCardItem cap = w;
                LoadImageForCurrentUser(cap.ThumbnailUrl, expectedUid, 128, bmp => cap.ThumbnailBitmap = bmp);
            }
        }
        OnPropertyChanged(nameof(WorldsTotalText));
        OnPropertyChanged(nameof(IsWorldsEmpty));
    }

    [RelayCommand]
    public async Task ReloadFavWorldsTabAsync()
    {
        CancellationToken ct = GetTokenSafe();
        string expectedUid = UserId;
        IsRefreshingTab = true;
        try
        {
            var groups = await _cloud.FetchUserFavoriteWorldsAsync(_config, expectedUid, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            _favWorldsLoaded = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (!string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                _allFavWorldGroups.Clear();
                _allFavWorldGroups.AddRange(groups);
                FavoriteWorldGroups.Clear();
                foreach (UserFavoriteWorldGroupItem g in groups) FavoriteWorldGroups.Add(g);
                if (string.IsNullOrWhiteSpace(SelectedFavWorldGroupName) && groups.Count > 0)
                {
                    SelectedFavWorldGroupName = groups[0].GroupName;
                }
                foreach (var g in FavoriteWorldGroups)
                {
                    g.IsSelected = string.Equals(g.GroupName, SelectedFavWorldGroupName, StringComparison.OrdinalIgnoreCase);
                }
                ApplyFavoriteWorldFilters();
            });
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => SetFeedback($"加载收藏世界失败：{MainViewModel.FormatFriendlyError(ex)}", true)); }
        finally { ClearTabRefreshingIfActive(ct, expectedUid); }
    }

    [RelayCommand]
    public void SelectFavWorldGroup(string? groupName)
    {
        if (!string.IsNullOrWhiteSpace(groupName))
        {
            SelectedFavWorldGroupName = groupName;
            foreach (var g in FavoriteWorldGroups)
            {
                g.IsSelected = string.Equals(g.GroupName, groupName, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private void ApplyFavoriteWorldFilters()
    {
        string expectedUid = UserId;
        string q = (FavWorldSearchQuery ?? string.Empty).Trim();
        IEnumerable<UserWorldCardItem> source;
        if (!string.IsNullOrEmpty(q))
        {
            source = _allFavWorldGroups.SelectMany(g => g.Worlds)
                .Where(w => w.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            UserFavoriteWorldGroupItem? active = _allFavWorldGroups.FirstOrDefault(g =>
                string.Equals(g.GroupName, SelectedFavWorldGroupName, StringComparison.OrdinalIgnoreCase))
                ?? _allFavWorldGroups.FirstOrDefault();
            source = active?.Worlds ?? Enumerable.Empty<UserWorldCardItem>();
        }

        ActiveFavGroupWorlds.Clear();
        foreach (UserWorldCardItem w in source)
        {
            ActiveFavGroupWorlds.Add(w);
            if (w.ThumbnailBitmap == null && !string.IsNullOrWhiteSpace(w.ThumbnailUrl))
            {
                UserWorldCardItem cap = w;
                LoadImageForCurrentUser(cap.ThumbnailUrl, expectedUid, 128, bmp => cap.ThumbnailBitmap = bmp);
            }
        }
        OnPropertyChanged(nameof(IsFavWorldsEmpty));
    }

    [RelayCommand]
    public async Task ReloadAvatarsTabAsync()
    {
        CancellationToken ct = GetTokenSafe();
        string expectedUid = UserId;
        IsRefreshingTab = true;
        try
        {
            var rows = await _cloud.FetchAvatarsForUserAsync(_config, expectedUid, IsSelf, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            _avatarsLoaded = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (!string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                _allAvatars.Clear();
                _allAvatars.AddRange(rows);
                ApplyAvatarFilters();
            });
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => SetFeedback($"加载模型列表失败：{MainViewModel.FormatFriendlyError(ex)}", true)); }
        finally { ClearTabRefreshingIfActive(ct, expectedUid); }
    }

    private void ApplyAvatarFilters()
    {
        string expectedUid = UserId;
        string q = (AvatarSearchQuery ?? string.Empty).Trim();
        IEnumerable<UserAvatarCardItem> seq = _allAvatars;
        if (IsSelf && AvatarReleaseFilterIndex == 1)
        {
            seq = seq.Where(a => string.Equals(a.ReleaseStatus, "public", StringComparison.OrdinalIgnoreCase));
        }
        else if (IsSelf && AvatarReleaseFilterIndex == 2)
        {
            seq = seq.Where(a => string.Equals(a.ReleaseStatus, "private", StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrEmpty(q))
        {
            seq = seq.Where(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        seq = AvatarSortIndex switch
        {
            1 => seq.OrderByDescending(a => a.UpdatedAt, StringComparer.OrdinalIgnoreCase),
            2 => seq.OrderByDescending(a => a.CreatedAt, StringComparer.OrdinalIgnoreCase),
            _ => seq.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
        };

        FilteredAvatars.Clear();
        foreach (UserAvatarCardItem a in seq)
        {
            FilteredAvatars.Add(a);
            if (a.ThumbnailBitmap == null && !string.IsNullOrWhiteSpace(a.ThumbnailUrl))
            {
                UserAvatarCardItem cap = a;
                LoadImageForCurrentUser(cap.ThumbnailUrl, expectedUid, 128, bmp => cap.ThumbnailBitmap = bmp);
            }
        }
        OnPropertyChanged(nameof(AvatarsTotalText));
        OnPropertyChanged(nameof(IsAvatarsEmpty));
    }

    [RelayCommand]
    public async Task ReloadActivityTabAsync()
    {
        CancellationToken ct = GetTokenSafe();
        string expectedUid = UserId;
        string nameHint = DisplayName;
        IsRefreshingTab = true;
        try
        {
            int days = ActivityDaysIndex switch { 0 => 7, 1 => 30, 2 => 90, _ => 0 };
            UserActivityStatsSummary stats = await _cloud.FetchUserActivitySummaryAsync(_config, expectedUid, IsSelf, days, ct, nameHint).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            _activityLoaded = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (!string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
                ActivitySummary = stats;
            });
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => SetFeedback($"加载活动统计失败：{MainViewModel.FormatFriendlyError(ex)}", true)); }
        finally { ClearTabRefreshingIfActive(ct, expectedUid); }
    }

    // --- Navigation Within Dialog ---

    public async Task NavigateToUserAsync(string targetUserId, string? targetDisplayName = null)
    {
        if (string.IsNullOrWhiteSpace(targetUserId) || string.Equals(targetUserId, UserId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (_navHost != null)
        {
            await _navHost.OpenUserByIdAsync(targetUserId, targetDisplayName);
            return;
        }
        try
        {
            _navHistory.Push(new FriendItem
            {
                UserId = UserId,
                DisplayName = DisplayName,
                Status = Status,
                StatusDescription = StatusDescription,
                Location = Location,
                TrustRank = TrustRank,
                TrustColorHex = TrustColorHex,
                AvatarBitmap = AvatarBitmap,
                Bio = Bio,
                Memo = MemoText,
                Note = NoteText
            });
            OnPropertyChanged(nameof(CanGoBack));

            FriendItem? known = _main.AllFriends.FirstOrDefault(x => string.Equals(x.UserId, targetUserId, StringComparison.OrdinalIgnoreCase));
            await SwitchTargetFriendAsync(known ?? new FriendItem { UserId = targetUserId, DisplayName = targetDisplayName ?? targetUserId });
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"切换用户资料失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task GoBackUserAsync()
    {
        if (_navHistory.Count == 0) return;
        try
        {
            FriendItem prev = _navHistory.Pop();
            OnPropertyChanged(nameof(CanGoBack));
            await SwitchTargetFriendAsync(prev);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"返回上一用户失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    private async Task SwitchTargetFriendAsync(FriendItem next)
    {
        try
        {
            ResetTokenSafe();
            _mutualLoaded = _groupsLoaded = _worldsLoaded = _favWorldsLoaded = _avatarsLoaded = _activityLoaded = false;
            MutualSearchQuery = string.Empty;
            GroupSearchQuery = string.Empty;
            WorldSearchQuery = string.Empty;
            FavWorldSearchQuery = string.Empty;
            AvatarSearchQuery = string.Empty;
            _allMutuals.Clear(); FilteredMutualFriends.Clear();
            _allGroups.Clear(); FilteredGroups.Clear();
            _allWorlds.Clear(); FilteredWorlds.Clear();
            _allFavWorldGroups.Clear(); FavoriteWorldGroups.Clear(); ActiveFavGroupWorlds.Clear();
            _allAvatars.Clear(); FilteredAvatars.Clear();
            InstancePlayers.Clear();
            ActivitySummary = new UserActivityStatsSummary();
            LoadInitialFriendState(next);
            await InitializeAndLoadAsync();
            if (IsSelf && ActiveTab == "mutual") ActiveTab = "info";
            await SelectTabAsync(ActiveTab);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"切换目标用户失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    // --- Interactive Mutations (Notes, Memos, Friend Requests, Invites, Privacy, Lightbox) ---

    [RelayCommand]
    public async Task SaveNoteAsync()
    {
        try
        {
            var (ok, msg) = await _cloud.SaveVrchatUserNoteAsync(_config, UserId, NoteText, GetTokenSafe());
            SetFeedback(msg, !ok);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"保存线上备注失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task SaveMemoAsync()
    {
        try
        {
            await _main.SaveUserMemoFromDialogAsync(UserId, MemoText);
            SetFeedback("本地/云端个人备注已保存", false);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"保存个人备注失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task TranslateBioAsync()
    {
        if (string.IsNullOrWhiteSpace(Bio) || IsTranslatingBio) return;
        string expectedUid = UserId;
        IsTranslatingBio = true;
        try
        {
            if (!string.IsNullOrWhiteSpace(TranslatedBio))
            {
                TranslatedBio = string.Empty;
                return;
            }
            await _main.EnsureCloudTranslationApiLoadedAsync();
            string targetLang = string.IsNullOrWhiteSpace(_main.CloudTranslationApi?.BioLanguage)
                ? "zh-CN"
                : _main.CloudTranslationApi!.BioLanguage;
            CloudTranslationResult tr = await _cloud.TranslateTextUnifiedAsync(
                _config,
                _main.CloudTranslationApi ?? new CloudTranslationApiConfigDto(),
                Bio,
                targetLang,
                sourceLang: "auto",
                allowWhenDisabled: true,
                ct: GetTokenSafe());
            if (tr.Quota != null)
            {
                _main.MergeWorkersAiQuota(tr.Quota);
            }
            if (!string.Equals(UserId, expectedUid, StringComparison.OrdinalIgnoreCase)) return;
            if (tr.Ok && !string.IsNullOrWhiteSpace(tr.TranslatedText))
            {
                TranslatedBio = tr.TranslatedText;
            }
            else
            {
                SetFeedback(string.IsNullOrWhiteSpace(tr.ErrorMessage) ? "翻译结果为空，请检查云端翻译服务配置" : tr.ErrorMessage, true);
            }
        }
        catch (CloudUnauthorizedException uex)
        {
            SetFeedback(uex.Message, true);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            SetFeedback($"翻译简介失败：{MainViewModel.FormatFriendlyError(ex)}", true);
        }
        finally
        {
            IsTranslatingBio = false;
        }
    }

    [RelayCommand]
    public void LaunchFriendWorld() => _main.LaunchWorldLocation(Location);

    [RelayCommand]
    public async Task SelfInviteWorldAsync()
    {
        try
        {
            var (ok, msg) = await _cloud.SelfInviteToInstanceAsync(_config, Location, GetTokenSafe());
            SetFeedback(msg, !ok);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"邀请自己失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task RefreshInstanceAsync()
    {
        if (!IsRealWorldInstance) return;
        try
        {
            await LoadCurrentInstanceDetailsAsync(Location, UserId, GetTokenSafe());
            SetFeedback("已刷新当前房间玩家与人数", false);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"刷新房间失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task RequestInviteAsync()
    {
        try
        {
            var (ok, msg) = await _cloud.RequestInviteFromUserAsync(_config, UserId, ct: GetTokenSafe());
            SetFeedback(msg, !ok);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"发送加入申请失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task InviteToMyRoomAsync()
    {
        try
        {
            var (ok, msg) = await _cloud.InviteUserToInstanceAsync(_config, UserId, _main.CurrentInstanceLocation, _main.CurrentInstanceWorldName, ct: GetTokenSafe());
            SetFeedback(msg, !ok);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"发送邀请失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task SendBoopAsync()
    {
        try
        {
            var (ok, msg) = await _cloud.SendBoopAsync(_config, UserId, ct: GetTokenSafe());
            SetFeedback(msg, !ok);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"发送戳一戳失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task SendFriendRequestAsync()
    {
        try
        {
            var (ok, msg) = await _cloud.SendFriendRequestAsync(_config, UserId, GetTokenSafe());
            if (ok) OutgoingFriendRequest = true;
            SetFeedback(msg, !ok);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"发送好友申请失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task AcceptIncomingFriendRequestAsync()
    {
        try
        {
            var (ok, msg) = await _cloud.SendFriendRequestAsync(_config, UserId, GetTokenSafe());
            if (ok)
            {
                IncomingFriendRequest = false;
                IsFriend = true;
                SetFeedback("已通过好友申请", false);
                _ = _main.LoadDirectVrchatFriendsWithParityAsync();
            }
            else
            {
                SetFeedback(msg, true);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"通过好友申请失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task DeclineIncomingFriendRequestAsync()
    {
        try
        {
            var (ok, msg) = await _cloud.CancelFriendRequestAsync(_config, UserId, GetTokenSafe());
            if (ok)
            {
                IncomingFriendRequest = false;
                SetFeedback("已忽略/取消对方好友申请", false);
            }
            else
            {
                SetFeedback(msg, true);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"处理好友申请失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task CancelFriendRequestAsync()
    {
        try
        {
            var (ok, msg) = await _cloud.CancelFriendRequestAsync(_config, UserId, GetTokenSafe());
            if (ok) OutgoingFriendRequest = false;
            SetFeedback(msg, !ok);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"取消好友申请失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task UnfriendAsync()
    {
        try
        {
            bool ok = await _cloud.UnfriendUserAsync(_config, UserId, GetTokenSafe());
            if (ok)
            {
                IsFriend = false;
                _main.InvalidateSwrCacheKey("friends_full");
                SetFeedback("已成功删除好友", false);
                _ = _main.LoadDirectVrchatFriendsWithParityAsync();
            }
            else
            {
                SetFeedback("删除好友失败", true);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"删除好友失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task ToggleBlockUserAsync()
    {
        try
        {
            CancellationToken ct = GetTokenSafe();
            if (IsBlocked)
            {
                bool ok = await _cloud.DeleteModerationAsync(_config, UserId, "block", ct);
                if (ok)
                {
                    IsBlocked = false;
                    _main.InvalidateSwrCacheKey("moderation");
                }
                SetFeedback(ok ? "已取消屏蔽" : "操作失败", !ok);
            }
            else
            {
                var (ok, msg, _) = await _cloud.AddPlayerModerationAsync(_config, UserId, "block", _main.CurrentUser?.UserId, ct);
                if (ok)
                {
                    IsBlocked = true;
                    _main.InvalidateSwrCacheKey("moderation");
                }
                SetFeedback(msg, !ok);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"操作失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task ToggleMuteUserAsync()
    {
        try
        {
            CancellationToken ct = GetTokenSafe();
            if (IsMuted)
            {
                bool ok = await _cloud.DeleteModerationAsync(_config, UserId, "mute", ct);
                if (ok)
                {
                    IsMuted = false;
                    _main.InvalidateSwrCacheKey("moderation");
                }
                SetFeedback(ok ? "已取消静音" : "操作失败", !ok);
            }
            else
            {
                var (ok, msg, _) = await _cloud.AddPlayerModerationAsync(_config, UserId, "mute", _main.CurrentUser?.UserId, ct);
                if (ok)
                {
                    IsMuted = true;
                    _main.InvalidateSwrCacheKey("moderation");
                }
                SetFeedback(msg, !ok);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"操作失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task ToggleFavoriteAsync()
    {
        try
        {
            bool wasFav = IsFavorite;
            var target = _main.AllFriends.FirstOrDefault(x => string.Equals(x.UserId, UserId, StringComparison.OrdinalIgnoreCase))
                         ?? new FriendItem { UserId = UserId, DisplayName = DisplayName, IsFavorite = IsFavorite };
            await _main.ToggleFavoriteFriendAsync(target);
            IsFavorite = target.IsFavorite;
            if (IsFavorite != wasFav)
            {
                SetFeedback(IsFavorite ? "已将好友加入收藏" : "已从收藏移除", false);
            }
            else
            {
                string err = !string.IsNullOrWhiteSpace(_main.GlobalErrorMessage)
                    ? _main.GlobalErrorMessage
                    : "收藏状态未改变，请稍后重试";
                SetFeedback(err, true);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"收藏操作失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task ToggleSelfPrivacyOptionAsync(string? option)
    {
        if (!IsSelf || string.IsNullOrWhiteSpace(option)) return;
        try
        {
            if (string.Equals(option, "hasReducedProfileAnimations", StringComparison.Ordinal))
            {
                bool nextReduced = !HasReducedProfileAnimations;
                var (cfgOk, cfgMsg) = await _cloud.UpdateUserClientConfigAsync(
                    _config,
                    UserId,
                    new { accessReduceDecorAnim = nextReduced },
                    GetTokenSafe());
                if (cfgOk)
                {
                    HasReducedProfileAnimations = nextReduced;
                }
                SetFeedback(cfgMsg, !cfgOk);
                return;
            }

            object? patch = option switch
            {
                "allowAvatarCopying" => new { allowAvatarCopying = !AllowAvatarCopying },
                "isBoopingEnabled" => new { isBoopingEnabled = !IsBoopingEnabled },
                "hasSharedConnectionsOptOut" => new { hasSharedConnectionsOptOut = !HasSharedConnectionsOptOut },
                "hasDiscordFriendsOptOut" => new { hasDiscordFriendsOptOut = !HasDiscordFriendsOptOut },
                _ => null
            };
            if (patch == null) return;
            var (ok, msg) = await _cloud.UpdateCurrentUserAsync(_config, UserId, patch, GetTokenSafe());
            if (ok)
            {
                switch (option)
                {
                    case "allowAvatarCopying": AllowAvatarCopying = !AllowAvatarCopying; break;
                    case "isBoopingEnabled": IsBoopingEnabled = !IsBoopingEnabled; break;
                    case "hasSharedConnectionsOptOut":
                        HasSharedConnectionsOptOut = !HasSharedConnectionsOptOut;
                        if (_main.CurrentUser != null)
                        {
                            _main.CurrentUser.HasSharedConnectionsOptOut = HasSharedConnectionsOptOut;
                        }
                        break;
                    case "hasDiscordFriendsOptOut": HasDiscordFriendsOptOut = !HasDiscordFriendsOptOut; break;
                }
            }
            SetFeedback(msg, !ok);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { SetFeedback($"修改隐私设置失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    public void OpenLightbox(Bitmap? bmp)
    {
        if (bmp == null) return;
        PreviewLightboxBitmap = bmp;
        IsLightboxOpen = true;
    }

    [RelayCommand]
    public void CloseLightbox()
    {
        IsLightboxOpen = false;
        PreviewLightboxBitmap = null;
    }

    public bool OpenExternalUrl(string? url)
    {
        string clean = url?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(clean) ||
            !Uri.TryCreate(clean, UriKind.Absolute, out Uri? parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = parsed.AbsoluteUri, UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void LaunchWorldById(string? worldId)
    {
        if (string.IsNullOrWhiteSpace(worldId)) return;
        string cleanId = worldId.Trim();
        if (cleanId.Contains(':', StringComparison.Ordinal))
        {
            _main.LaunchWorldLocation(cleanId);
            return;
        }
        bool opened = OpenExternalUrl($"https://vrchat.com/home/world/{Uri.EscapeDataString(cleanId)}");
        SetFeedback(opened ? $"已在浏览器打开世界主页：{cleanId}" : $"无法打开系统浏览器，世界 ID：{cleanId}", !opened);
    }

    private void SetFeedback(string message, bool isError)
    {
        FeedbackMessage = message;
        FeedbackIsError = isError;
        if (!string.IsNullOrWhiteSpace(message))
        {
            _navHost?.ShowToast(message, isError);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CancellationTokenSource old;
        lock (_ctsLock)
        {
            old = _cts;
        }
        try { old.Cancel(); } catch { /* ignore */ }
        try { old.Dispose(); } catch { /* ignore */ }
    }
}
