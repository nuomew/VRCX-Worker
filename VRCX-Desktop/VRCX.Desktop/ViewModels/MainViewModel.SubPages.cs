using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json;
using VRCX.Desktop.Models;
using VRCX.Desktop.Shared;
using VRCX.SyncPlugin;

namespace VRCX.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // --- Shared Inline Confirmation Guard (for Destructive / High-Impact Actions) ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingConfirmAction))]
    private string _pendingConfirmMessage = string.Empty;
    private Func<Task>? _pendingConfirmCallback;
    public bool HasPendingConfirmAction => !string.IsNullOrWhiteSpace(PendingConfirmMessage);

    public void RequestConfirmAction(string message, Func<Task> onConfirm)
    {
        PendingConfirmMessage = message;
        _pendingConfirmCallback = onConfirm;
    }

    [RelayCommand]
    public async Task ConfirmPendingActionAsync()
    {
        Func<Task>? cb = _pendingConfirmCallback;
        PendingConfirmMessage = string.Empty;
        _pendingConfirmCallback = null;
        if (cb == null) return;
        try { await cb(); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public void CancelPendingAction()
    {
        PendingConfirmMessage = string.Empty;
        _pendingConfirmCallback = null;
    }

    // --- 1. Friends Locations (1:1 Web FriendsLocations.vue Single-Friend 4-Col Grid + Same-Instance Grouping) ---
    public ObservableCollection<FriendItem> FilteredLocationFriends { get; } = new();
    public ObservableCollection<WorldLocationGroup> SameInstanceWorldGroups { get; } = new();
    [ObservableProperty] private string _friendsLocationSegment = "online"; // online | favorite | same-instance | active | offline
    [ObservableProperty] private string _friendsLocationSearch = string.Empty;
    [ObservableProperty] private bool _friendsLocationShowSameInstance;
    [ObservableProperty] private bool _friendsLocationShowStatusDesc = true;
    [ObservableProperty] private double _friendsLocationCardScale = 100;
    [ObservableProperty] private double _friendsLocationCardSpacing = 10;
    public double FriendsLocationCardWidth => Math.Round(198.0 * Math.Clamp(FriendsLocationCardScale / 100.0, 0.65, 1.2));
    public Thickness FriendsLocationCardMargin => new(0, 0, Math.Clamp(FriendsLocationCardSpacing, 4, 24), Math.Clamp(FriendsLocationCardSpacing, 4, 24));
    public bool IsFriendsLocationSameInstanceSegment => string.Equals(FriendsLocationSegment, "same-instance", StringComparison.OrdinalIgnoreCase);

    partial void OnFriendsLocationSegmentChanged(string value)
    {
        OnPropertyChanged(nameof(IsFriendsLocationSameInstanceSegment));
        RebuildLocationFriends();
    }
    partial void OnFriendsLocationSearchChanged(string value) => RebuildLocationFriends();
    partial void OnFriendsLocationShowSameInstanceChanged(bool value)
    {
        if (!value && FriendsLocationSegment == "same-instance") FriendsLocationSegment = "online";
        RebuildLocationFriends();
    }
    partial void OnFriendsLocationCardScaleChanged(double value) => OnPropertyChanged(nameof(FriendsLocationCardWidth));
    partial void OnFriendsLocationCardSpacingChanged(double value) => OnPropertyChanged(nameof(FriendsLocationCardMargin));

    public void RebuildLocationFriends()
    {
        string q = (FriendsLocationSearch ?? string.Empty).Trim();
        FilteredLocationFriends.Clear();
        IEnumerable<FriendItem> source = FriendsLocationSegment switch
        {
            "favorite" => AllFriends.Where(f => f.IsFavorite && f.IsOnline),
            "same-instance" => AllFriends.Where(f => f.IsOnline && !string.IsNullOrEmpty(CurrentInstanceLocation) && string.Equals(f.Location, CurrentInstanceLocation, StringComparison.OrdinalIgnoreCase)),
            "active" => AllFriends.Where(f => f.IsActiveWeb),
            "offline" => AllFriends.Where(f => !f.IsOnline && !f.IsActiveWeb),
            _ => AllFriends.Where(f => f.IsOnline)
        };
        foreach (FriendItem f in source)
        {
            if (!string.IsNullOrEmpty(q) &&
                !f.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !f.WorldName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !f.StatusDescription.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            FilteredLocationFriends.Add(f);
        }

        SameInstanceWorldGroups.Clear();
        foreach (var grp in FilteredLocationFriends.GroupBy(f => string.IsNullOrWhiteSpace(f.Location) ? "private" : f.Location, StringComparer.OrdinalIgnoreCase))
        {
            var first = grp.First();
            var w = new WorldLocationGroup
            {
                Location = grp.Key,
                WorldId = first.WorldId,
                WorldName = first.LocationDisplay,
                InstanceLabel = grp.Key.Contains(':') ? "#" + grp.Key.Split(':')[1].Split('~')[0] : ""
            };
            foreach (var f in grp) w.Friends.Add(f);
            SameInstanceWorldGroups.Add(w);
        }
    }

    // --- 2. Feed (1:1 Web Feed.vue + useFeedStore: PageSize=20, limit=pageSize+1, Cursor LoadMore, In-Row Expand) ---
    public ObservableCollection<FeedEntryItem> FilteredFeedEntries { get; } = new();
    public ObservableCollection<FeedEntryItem> PagedFeedEntries { get; } = new();
    public int[] FeedPageSizeOptions => Services.Batch1ImageProcessor.AllowedFeedPageSizes;
    private readonly HashSet<string> _selectedFeedTypes = new(StringComparer.OrdinalIgnoreCase);
    private int _feedLookupEpoch;
    private bool _feedLoadedFromCloud;
    private bool _feedHistoryExpanded;
    private bool _feedLastLookupWasServerSearch;
    private bool _suppressFeedPageSliceRebuild;
    private bool _suppressFeedTypeFilterRebuild;
    private CancellationTokenSource? _feedSearchDebounceCts;

    [ObservableProperty] private bool _feedVipOnly;
    [ObservableProperty] private int _feedPageSize = 20;
    [ObservableProperty] private int _feedPageIndex;
    [ObservableProperty] private bool _feedHasMore;
    [ObservableProperty] private bool _feedLoading;
    [ObservableProperty] private bool _feedLoadingMore;
    [ObservableProperty] private bool _feedSortAscending;
    [ObservableProperty] private string _feedDateFromText = string.Empty;
    [ObservableProperty] private string _feedDateToText = string.Empty;
    [ObservableProperty] private string _feedDateFromApplied = string.Empty;
    [ObservableProperty] private string _feedDateToApplied = string.Empty;
    [ObservableProperty] private string _feedDateValidationError = string.Empty;

    public bool HasFeedDateFilter => !string.IsNullOrWhiteSpace(FeedDateFromApplied) || !string.IsNullOrWhiteSpace(FeedDateToApplied);
    public int FeedDateFilterCount => (string.IsNullOrWhiteSpace(FeedDateFromApplied) ? 0 : 1) + (string.IsNullOrWhiteSpace(FeedDateToApplied) ? 0 : 1);
    public bool HasFeedDateValidationError => !string.IsNullOrWhiteSpace(FeedDateValidationError);
    public string FeedSortGlyph => FeedSortAscending ? "↑" : "↓";
    public string FeedEmptyStateText => FeedLoading ? "正在加载好友动态…" : "暂无好友动态记录";
    public bool IsFeedTypeAll => _selectedFeedTypes.Count == 0;
    public bool IsFeedTypeGps => _selectedFeedTypes.Contains("GPS");
    public bool IsFeedTypeOnline => _selectedFeedTypes.Contains("Online");
    public bool IsFeedTypeOffline => _selectedFeedTypes.Contains("Offline");
    public bool IsFeedTypeStatus => _selectedFeedTypes.Contains("Status");
    public bool IsFeedTypeAvatar => _selectedFeedTypes.Contains("Avatar");
    public bool IsFeedTypeBio => _selectedFeedTypes.Contains("Bio");

    public int FeedCurrentPageDisplay => FeedPageIndex + 1;
    public int FeedTotalPagesDisplay => Math.Max(1, (int)Math.Ceiling(FilteredFeedEntries.Count / (double)Math.Max(1, FeedPageSize)));
    public string FeedPageSummaryText => $"第 {FeedCurrentPageDisplay} / {FeedTotalPagesDisplay} 页";
    public string FeedTotalCountText => FeedHasMore ? $"共 {FilteredFeedEntries.Count}+ 条" : $"共 {FilteredFeedEntries.Count} 条";
    public string FeedLoadMoreButtonText => FeedLoadingMore ? "加载中…" : "加载更多";
    public bool HasFeedEntries => PagedFeedEntries.Count > 0;
    public bool CanFeedPrevPage => FeedPageIndex > 0;
    public bool CanFeedNextPage =>
        (FeedPageIndex + 1 < FeedTotalPagesDisplay) ||
        (FeedHasMore && !FeedLoading && !FeedLoadingMore && string.IsNullOrWhiteSpace(FeedSearchQuery));
    public bool ShowFeedLoadMoreButton => FeedHasMore && string.IsNullOrWhiteSpace(FeedSearchQuery);

    partial void OnFeedPageSizeChanged(int value)
    {
        int normalized = Services.Batch1ImageProcessor.NormalizeFeedPageSize(value);
        if (normalized != value)
        {
            FeedPageSize = normalized;
            return;
        }
        FeedPageIndex = 0;
        RebuildPagedFeedSlice();
        if (_isHydratingConfig) return;
        SaveUiPreferencesQuietly();
        if (_config.IsConfigured && IsMainWorkspaceReady)
        {
            _ = LookupFeedTableAsync();
        }
    }

    partial void OnFeedPageIndexChanged(int value)
    {
        if (_suppressFeedPageSliceRebuild) return;
        RebuildPagedFeedSlice();
    }

    partial void OnFeedHasMoreChanged(bool value) => NotifyFeedPaginationFlags();
    partial void OnFeedLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(FeedEmptyStateText));
        NotifyFeedPaginationFlags();
    }
    partial void OnFeedLoadingMoreChanged(bool value) => NotifyFeedPaginationFlags();
    partial void OnFeedDateValidationErrorChanged(string value) => OnPropertyChanged(nameof(HasFeedDateValidationError));
    partial void OnFeedSortAscendingChanged(bool value)
    {
        OnPropertyChanged(nameof(FeedSortGlyph));
        RebuildFilteredFeed();
    }

    private void NotifyFeedPaginationFlags()
    {
        OnPropertyChanged(nameof(FeedCurrentPageDisplay));
        OnPropertyChanged(nameof(FeedTotalPagesDisplay));
        OnPropertyChanged(nameof(FeedPageSummaryText));
        OnPropertyChanged(nameof(FeedTotalCountText));
        OnPropertyChanged(nameof(FeedLoadMoreButtonText));
        OnPropertyChanged(nameof(HasFeedEntries));
        OnPropertyChanged(nameof(CanFeedPrevPage));
        OnPropertyChanged(nameof(CanFeedNextPage));
        OnPropertyChanged(nameof(ShowFeedLoadMoreButton));
        OnPropertyChanged(nameof(FeedEmptyStateText));
    }

    private void CancelPendingFeedSearchDebounce()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _feedSearchDebounceCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { /* ignore */ }
            try { prev.Dispose(); } catch { /* ignore */ }
        }
    }

    [RelayCommand]
    public void ToggleFeedType(string? type)
    {
        CancelPendingFeedSearchDebounce();
        if (string.IsNullOrWhiteSpace(type) || string.Equals(type, "All", StringComparison.OrdinalIgnoreCase))
        {
            _selectedFeedTypes.Clear();
        }
        else
        {
            if (!_selectedFeedTypes.Add(type)) _selectedFeedTypes.Remove(type);
            if (_selectedFeedTypes.Count >= 6) _selectedFeedTypes.Clear();
        }
        _suppressFeedTypeFilterRebuild = true;
        try
        {
            FeedTypeFilter = _selectedFeedTypes.Count == 1 ? _selectedFeedTypes.First() : "All";
        }
        finally
        {
            _suppressFeedTypeFilterRebuild = false;
        }
        _suppressFeedPageSliceRebuild = true;
        try { FeedPageIndex = 0; }
        finally { _suppressFeedPageSliceRebuild = false; }
        NotifyFeedTypeFlags();
        RebuildFilteredFeed();
        if (!_isHydratingConfig && _config.IsConfigured && IsMainWorkspaceReady)
        {
            _ = LookupFeedTableAsync();
        }
    }

    [RelayCommand]
    public void ToggleFeedSortOrder()
    {
        FeedSortAscending = !FeedSortAscending;
    }

    [RelayCommand]
    public void ToggleFeedRowExpand(FeedEntryItem? entry)
    {
        if (entry == null) return;
        entry.IsExpanded = !entry.IsExpanded;
        if (entry.IsExpanded && entry.IsAvatarType)
        {
            if (entry.CurrentAvatarBitmap == null && !string.IsNullOrWhiteSpace(entry.CurrentAvatarThumbnailImageUrl))
            {
                FeedEntryItem cap = entry;
                _imageCache.LoadInto(cap.CurrentAvatarThumbnailImageUrl, _config, bmp => cap.CurrentAvatarBitmap = bmp);
            }
            if (entry.PreviousAvatarBitmap == null && !string.IsNullOrWhiteSpace(entry.PreviousCurrentAvatarThumbnailImageUrl))
            {
                FeedEntryItem cap = entry;
                _imageCache.LoadInto(cap.PreviousCurrentAvatarThumbnailImageUrl, _config, bmp => cap.PreviousAvatarBitmap = bmp);
            }
        }
    }

    [RelayCommand]
    public void FeedPrevPage()
    {
        if (FeedPageIndex > 0)
        {
            FeedPageIndex--;
        }
    }

    [RelayCommand]
    public async Task FeedNextPageAsync()
    {
        if (FeedPageIndex + 1 < FeedTotalPagesDisplay)
        {
            FeedPageIndex++;
            return;
        }
        if (FeedHasMore && !FeedLoadingMore && string.IsNullOrWhiteSpace(FeedSearchQuery))
        {
            int added = await LoadMoreFeedHistoryAsync();
            if (added > 0 && FeedPageIndex + 1 < FeedTotalPagesDisplay)
            {
                FeedPageIndex++;
            }
        }
    }

    private void NotifyFeedTypeFlags()
    {
        OnPropertyChanged(nameof(IsFeedTypeAll));
        OnPropertyChanged(nameof(IsFeedTypeGps));
        OnPropertyChanged(nameof(IsFeedTypeOnline));
        OnPropertyChanged(nameof(IsFeedTypeOffline));
        OnPropertyChanged(nameof(IsFeedTypeStatus));
        OnPropertyChanged(nameof(IsFeedTypeAvatar));
        OnPropertyChanged(nameof(IsFeedTypeBio));
    }

    private static string BuildFeedDateIsoBound(string? raw, bool isEndOfDay) =>
        Services.Batch1ImageProcessor.BuildFeedDateIsoBound(raw, isEndOfDay);

    private List<string> CollectFeedVipUserIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in _friendFavoriteIds.Keys)
        {
            if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
        }
        foreach (string id in CollectLocalFavoriteFriendIds())
        {
            if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
        }
        foreach (FriendItem f in AllFriends)
        {
            if (f.IsFavorite && !string.IsNullOrWhiteSpace(f.UserId)) ids.Add(f.UserId.Trim());
        }
        return ids.Take(80).ToList();
    }

    /// <summary>
    /// 1:1 Web `useFeedStore.feedTableLookup`: fetches `pageSize + 1` (default 21) via `/api/feed/query`
    /// or `/api/feed/search`, truncates to `pageSize` (default 20), and updates `FeedHasMore`.
    /// </summary>
    public async Task LookupFeedTableAsync()
    {
        CancelPendingFeedSearchDebounce();
        if (!_config.IsConfigured)
        {
            _feedLastLookupWasServerSearch = false;
            RebuildFilteredFeed();
            return;
        }
        int epoch = Interlocked.Increment(ref _feedLookupEpoch);
        // Always release any stale in-flight LoadMore spinner immediately when a fresh lookup supersedes it.
        FeedLoadingMore = false;
        _feedHistoryExpanded = false;

        int pageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(FeedPageSize);
        string search = (FeedSearchQuery ?? string.Empty).Trim();
        string dateFrom = BuildFeedDateIsoBound(FeedDateFromApplied, isEndOfDay: false);
        string dateTo = BuildFeedDateIsoBound(FeedDateToApplied, isEndOfDay: true);
        List<string> vipList = FeedVipOnly ? CollectFeedVipUserIds() : new List<string>();

        if (FeedVipOnly && vipList.Count == 0)
        {
            FeedEntries.Clear();
            FeedHasMore = false;
            FeedLoading = false;
            IsLoading = false;
            _feedLastLookupWasServerSearch = false;
            _feedLoadedFromCloud = true;
            _suppressFeedPageSliceRebuild = true;
            try { FeedPageIndex = 0; }
            finally { _suppressFeedPageSliceRebuild = false; }
            RebuildFilteredFeed();
            return;
        }

        FeedLoading = true;
        IsLoading = true;
        try
        {
            bool isSearch = !string.IsNullOrEmpty(search);
            int requestLimit = isSearch ? 100 : Math.Min(200, pageSize + 1);
            var req = new FeedQueryRequest
            {
                Types = _selectedFeedTypes.ToArray(),
                VipList = vipList,
                Search = search,
                Limit = requestLimit,
                DateFrom = dateFrom,
                DateTo = dateTo
            };

            List<FeedEntryItem> raw = await _cloud.FetchCloudFeedPageAsync(_config, req, _lifeCts.Token);
            if (epoch != Volatile.Read(ref _feedLookupEpoch)) return;

            bool hasMore = !isSearch && (raw.Count > pageSize || (pageSize >= 200 && raw.Count >= requestLimit));
            IEnumerable<FeedEntryItem> finalRows = (!isSearch && raw.Count > pageSize) ? raw.Take(pageSize) : raw;

            FeedEntries.Clear();
            foreach (FeedEntryItem row in finalRows) FeedEntries.Add(row);
            _feedLoadedFromCloud = true;
            _feedLastLookupWasServerSearch = isSearch;
            _suppressFeedPageSliceRebuild = true;
            try { FeedPageIndex = 0; }
            finally { _suppressFeedPageSliceRebuild = false; }
            FeedHasMore = hasMore;
            RebuildFilteredFeed();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally
        {
            if (epoch == Volatile.Read(ref _feedLookupEpoch))
            {
                FeedLoading = false;
                IsLoading = false;
            }
        }
    }

    /// <summary>
    /// 1:1 Web `useFeedStore.mergeRecentFeeds`: never dumps 80 RSS rows onto the paginated feed table.
    /// Empty-table hydration and unexpanded initial page always stay capped at `FeedPageSize` (20);
    /// incremental RSS ticks only prepend strictly newer matching rows.
    /// </summary>
    public void MergeRecentFeedSnapshot(IReadOnlyList<FeedEntryItem> incoming)
    {
        if (incoming == null || incoming.Count == 0) return;
        int pageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(FeedPageSize);
        var favSet = FeedVipOnly
            ? new HashSet<string>(CollectFeedVipUserIds(), StringComparer.OrdinalIgnoreCase)
            : null;
        string q = (FeedSearchQuery ?? string.Empty).Trim();
        string dateFromIso = BuildFeedDateIsoBound(FeedDateFromApplied, isEndOfDay: false);
        string dateToIso = BuildFeedDateIsoBound(FeedDateToApplied, isEndOfDay: true);

        bool MatchesCurrentFilter(FeedEntryItem item)
        {
            if (favSet != null && !favSet.Contains(item.UserId)) return false;
            if (_selectedFeedTypes.Count > 0 && !_selectedFeedTypes.Contains(item.Type)) return false;
            if (!string.IsNullOrEmpty(dateFromIso) && string.CompareOrdinal(item.CreatedAt, dateFromIso) < 0) return false;
            if (!string.IsNullOrEmpty(dateToIso) && string.CompareOrdinal(item.CreatedAt, dateToIso) > 0) return false;
            if (!string.IsNullOrEmpty(q) && !Services.Batch1ImageProcessor.MatchesFeedSearchLocal(item, q)) return false;
            return true;
        }

        bool wasEmpty = FeedEntries.Count == 0;
        var (mergedRows, hasMoreHint, changed) = Services.Batch1ImageProcessor.MergeRecentFeedRows(
            FeedEntries,
            incoming,
            pageSize,
            _feedLoadedFromCloud,
            MatchesCurrentFilter,
            historyExpanded: _feedHistoryExpanded);
        if (!changed) return;

        FeedEntries.Clear();
        foreach (FeedEntryItem item in mergedRows) FeedEntries.Add(item);
        if (wasEmpty)
        {
            FeedHasMore = hasMoreHint;
            _suppressFeedPageSliceRebuild = true;
            try { FeedPageIndex = 0; }
            finally { _suppressFeedPageSliceRebuild = false; }
        }
        else if (hasMoreHint)
        {
            FeedHasMore = true;
        }
        RebuildFilteredFeed();
    }

    public bool HasCurrentInstanceWorld =>
        !string.IsNullOrWhiteSpace(CurrentInstanceLocation) &&
        !string.Equals(CurrentInstanceLocation, "offline", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(CurrentInstanceWorldName, "—", StringComparison.Ordinal) &&
        !string.Equals(CurrentInstanceWorldName, "未进入房间", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(CurrentInstanceWorldName, "未检测到进行中的世界实例", StringComparison.OrdinalIgnoreCase);

    // --- 3. GameLog (Web GameLog.vue + GameLogSessions.vue 1:1 Multi-Select + Session Date Filter + Real Delete) ---
    public ObservableCollection<GameLogRowItem> FilteredGameLogEntries { get; } = new();
    public ObservableCollection<GameLogSessionGroup> GameLogSessions { get; } = new();
    private readonly HashSet<string> _selectedGameLogTypes = new(StringComparer.OrdinalIgnoreCase);
    [ObservableProperty] private string _gameLogViewMode = "sessions"; // sessions | table
    [ObservableProperty] private bool _gameLogVipOnly;
    [ObservableProperty] private int _gameLogLimit = 100;
    [ObservableProperty] private string _gameLogDateFromText = string.Empty;
    [ObservableProperty] private string _gameLogDateToText = string.Empty;
    public bool IsGameLogSessionsMode => string.Equals(GameLogViewMode, "sessions", StringComparison.OrdinalIgnoreCase);
    public bool IsGameLogTableMode => !IsGameLogSessionsMode;
    public bool HasGameLogDateFilter => !string.IsNullOrWhiteSpace(GameLogDateFromText) || !string.IsNullOrWhiteSpace(GameLogDateToText);
    public string GameLogTypeFilterSummary => _selectedGameLogTypes.Count == 0
        ? "全部类型"
        : $"已选 {_selectedGameLogTypes.Count} 项类型";
    public bool IsGlTypeLocation => _selectedGameLogTypes.Contains("Location");
    public bool IsGlTypeAll => _selectedGameLogTypes.Count == 0;
    public bool IsGlTypeJoined => _selectedGameLogTypes.Contains("OnPlayerJoined");
    public bool IsGlTypeLeft => _selectedGameLogTypes.Contains("OnPlayerLeft");
    public bool IsGlTypeVideo => _selectedGameLogTypes.Contains("VideoPlay");
    public bool IsGlTypeEvent => _selectedGameLogTypes.Contains("Event");
    public bool IsGlTypeExternal => _selectedGameLogTypes.Contains("External");
    public bool IsGlTypeStringLoad => _selectedGameLogTypes.Contains("StringLoad");
    public bool IsGlTypeImageLoad => _selectedGameLogTypes.Contains("ImageLoad");

    [RelayCommand]
    public void ToggleGameLogType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type) || string.Equals(type, "All", StringComparison.OrdinalIgnoreCase))
        {
            _selectedGameLogTypes.Clear();
            GameLogTypeFilter = "All";
        }
        else
        {
            if (!_selectedGameLogTypes.Add(type)) _selectedGameLogTypes.Remove(type);
            GameLogTypeFilter = _selectedGameLogTypes.Count == 1 ? _selectedGameLogTypes.First() : "All";
        }
        NotifyGameLogTypeFlags();
        RebuildFilteredGameLog();
    }

    [RelayCommand]
    public void ClearGameLogDateFilter()
    {
        GameLogDateFromText = string.Empty;
        GameLogDateToText = string.Empty;
        OnPropertyChanged(nameof(HasGameLogDateFilter));
        RebuildFilteredGameLog();
    }

    [RelayCommand]
    public void ApplyGameLogDateFilter()
    {
        OnPropertyChanged(nameof(HasGameLogDateFilter));
        RebuildFilteredGameLog();
    }

    private void NotifyGameLogTypeFlags()
    {
        OnPropertyChanged(nameof(GameLogTypeFilterSummary));
        OnPropertyChanged(nameof(IsGlTypeAll));
        OnPropertyChanged(nameof(IsGlTypeLocation));
        OnPropertyChanged(nameof(IsGlTypeJoined));
        OnPropertyChanged(nameof(IsGlTypeLeft));
        OnPropertyChanged(nameof(IsGlTypeVideo));
        OnPropertyChanged(nameof(IsGlTypeEvent));
        OnPropertyChanged(nameof(IsGlTypeExternal));
        OnPropertyChanged(nameof(IsGlTypeStringLoad));
        OnPropertyChanged(nameof(IsGlTypeImageLoad));
    }

    // --- 4. PlayerList (Web PlayerList.vue 1:1) ---
    public int CurrentInstancePlayerCount => InstancePlayers.Count;
    public int CurrentInstanceFriendCount => InstancePlayers.Count(p => p.IsFriend);

    // --- 5. FriendList (Web FriendList.vue 1:1 Field Filter + Mutual Graph Button + Bulk Mode) ---
    [ObservableProperty] private bool _friendListVipOnly;
    [ObservableProperty] private bool _friendListBulkMode;
    [ObservableProperty] private string _friendSearchField = "all"; // all | name | memo | userid
    partial void OnFriendSearchFieldChanged(string value) => RebuildFilteredFriendTable();

    [RelayCommand]
    public void OpenMutualGraphFromFriends()
    {
        ActiveChartsTab = "mutual";
        ActiveNavKey = "charts";
        SyncNavActiveStates();
    }

    // --- 6. Search (Web Search.vue 1:1 Exact 5 Tabs: 玩家 | 世界 | 模型 | 群组 | 市场) ---
    [ObservableProperty] private bool _searchUserSortByLastLogin;
    [ObservableProperty] private bool _searchWorldLabs;
    [ObservableProperty] private string _searchWorldCategory = "all"; // all | avatar | game | hangout | music | photostudio
    [ObservableProperty] private string _searchAvatarProvider = "avtrdb";
    [ObservableProperty] private int _searchPageIndex;
    public bool IsSearchUserTab => string.Equals(SearchKind, "user", StringComparison.OrdinalIgnoreCase);
    public bool IsSearchWorldTab => string.Equals(SearchKind, "world", StringComparison.OrdinalIgnoreCase);
    public bool IsSearchAvatarTab => string.Equals(SearchKind, "avatar", StringComparison.OrdinalIgnoreCase);
    public bool IsSearchGroupTab => string.Equals(SearchKind, "group", StringComparison.OrdinalIgnoreCase);
    public bool IsSearchListingTab => string.Equals(SearchKind, "listing", StringComparison.OrdinalIgnoreCase);
    public bool HasSearchResults => SearchResults.Count > 0;
    public bool CanSearchPrevPage => SearchPageIndex > 0;
    public bool CanSearchNextPage => SearchResults.Count >= 24;

    // --- 7. Favorites (Web FavoritesFriend/World/Avatar.vue 1:1 Online + Local Groups + Real Edit Mode + Scale/Spacing) ---
    public ObservableCollection<FavoriteGroupSummary> OnlineFavoriteGroups { get; } = new();
    public ObservableCollection<FavoriteGroupSummary> LocalFavoriteGroups { get; } = new();
    public ObservableCollection<FavoriteCardItem> ActiveGroupFavorites { get; } = new();
    private readonly List<FavoriteGroupSummary> _onlineFavoriteGroupsCatalog = new();
    private readonly Dictionary<string, List<FavoriteCardItem>> _localFavoriteBuckets = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppressFavoriteGroupSelectionChange;
    [ObservableProperty] private bool _favoriteEditMode;
    [ObservableProperty] private string _favoriteSortBy = "date"; // date | name | occupants
    [ObservableProperty] private string _favoriteSearchQuery = string.Empty;
    [ObservableProperty] private string _selectedFavoriteGroupKey = string.Empty;
    [ObservableProperty] private string _newLocalFavoriteGroupName = string.Empty;
    [ObservableProperty] private double _favoriteCardScale = 100;
    [ObservableProperty] private double _favoriteCardSpacing = 8;
    public double FavoriteCardWidth => Math.Round(218.0 * Math.Clamp(FavoriteCardScale / 100.0, 0.7, 1.2));
    public Thickness FavoriteCardMargin => new(0, 0, Math.Clamp(FavoriteCardSpacing, 4, 20), Math.Clamp(FavoriteCardSpacing, 4, 20));
    public bool IsFavoriteWorldCategory => string.Equals(FavoriteCategoryFilter, "world", StringComparison.OrdinalIgnoreCase);
    public string ActiveFavoriteGroupTitle =>
        OnlineFavoriteGroups.FirstOrDefault(g => g.IsSelected)?.DisplayName
        ?? LocalFavoriteGroups.FirstOrDefault(g => g.IsSelected)?.DisplayName
        ?? "默认收藏夹";

    partial void OnFavoriteCardScaleChanged(double value) => OnPropertyChanged(nameof(FavoriteCardWidth));
    partial void OnFavoriteCardSpacingChanged(double value) => OnPropertyChanged(nameof(FavoriteCardMargin));

    private void HydrateLocalFavoritesFromConfig(DesktopConfig cfg)
    {
        _localFavoriteBuckets.Clear();
        if (!string.IsNullOrWhiteSpace(cfg.LocalFavoriteGroupsJson))
        {
            try
            {
                var parsed = JsonConvert.DeserializeObject<Dictionary<string, List<FavoriteCardItem>>>(cfg.LocalFavoriteGroupsJson);
                if (parsed != null)
                {
                    foreach (var kv in parsed) _localFavoriteBuckets[kv.Key] = kv.Value ?? new List<FavoriteCardItem>();
                }
            }
            catch { /* ignore malformed legacy json */ }
        }
    }

    private string SerializeLocalFavoritesJson()
    {
        try
        {
            return _localFavoriteBuckets.Count == 0 ? string.Empty : JsonConvert.SerializeObject(_localFavoriteBuckets);
        }
        catch { return string.Empty; }
    }

    [RelayCommand]
    public void CreateLocalFavoriteGroup()
    {
        string name = (NewLocalFavoriteGroupName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name)) return;
        string cat = (FavoriteCategoryFilter ?? "friend").ToLowerInvariant();
        string bucketKey = Services.Batch1ImageProcessor.BuildLocalFavoriteBucketKey(cat, name);
        if (!_localFavoriteBuckets.ContainsKey(bucketKey))
        {
            _localFavoriteBuckets[bucketKey] = new List<FavoriteCardItem>();
        }
        NewLocalFavoriteGroupName = string.Empty;
        SelectedFavoriteGroupKey = bucketKey;
        SaveUiPreferencesQuietly();
        RebuildFavoritesSplitView();
        GlobalStatusMessage = $"已创建本地收藏夹：{name}";
    }

    [RelayCommand]
    public void DeleteLocalFavoriteGroup(FavoriteGroupSummary? grp)
    {
        if (grp == null || !grp.IsLocal) return;
        RequestConfirmAction($"确认删除本地收藏夹「{grp.DisplayName}」及其中的所有项目？", async () =>
        {
            if (_config.IsConfigured)
            {
                var (ok, msg) = await _cloud.DeleteCloudLocalFavoriteGroupAsync(_config, grp.Category, grp.GroupName, _lifeCts.Token);
                if (!ok)
                {
                    GlobalErrorMessage = string.IsNullOrWhiteSpace(msg) ? "删除云端本地收藏夹失败，请稍后重试。" : msg;
                    return;
                }
            }
            _localFavoriteBuckets.Remove(grp.Key);
            if (SelectedFavoriteGroupKey == grp.Key)
            {
                _suppressFavoriteGroupSelectionChange = true;
                try { SelectedFavoriteGroupKey = string.Empty; }
                finally { _suppressFavoriteGroupSelectionChange = false; }
            }
            SaveUiPreferencesQuietly();
            ApplyLocalAndRemoteFavoriteFlags(AllFriends);
            RebuildFriendSidebarGroups();
            RebuildFavoritesSplitView();
            GlobalStatusMessage = $"已删除本地收藏夹：{grp.DisplayName}";
        });
    }

    [RelayCommand]
    public void SelectAllActiveFavorites()
    {
        foreach (var item in ActiveGroupFavorites) item.IsSelectedForEdit = true;
    }

    [RelayCommand]
    public void ClearFavoriteEditSelection()
    {
        foreach (var item in ActiveGroupFavorites) item.IsSelectedForEdit = false;
    }

    [RelayCommand]
    public void BatchRemoveSelectedFavorites()
    {
        var selected = ActiveGroupFavorites.Where(x => x.IsSelectedForEdit).ToList();
        if (selected.Count == 0)
        {
            GlobalStatusMessage = "请先勾选要取消收藏的项目";
            return;
        }
        RequestConfirmAction($"确认取消收藏选中的 {selected.Count} 个项目？", async () =>
        {
            int removed = 0;
            int failed = 0;
            foreach (var item in selected)
            {
                if (item.IsLocal)
                {
                    string bucketKey = Services.Batch1ImageProcessor.BuildLocalFavoriteBucketKey(item.Category, item.GroupName);
                    if (_config.IsConfigured)
                    {
                        var (ok, _) = await _cloud.ToggleLocalFavoriteAsync(_config, item.Category, item.TargetId, item.GroupName, add: false, _lifeCts.Token);
                        if (!ok)
                        {
                            failed++;
                            continue;
                        }
                    }
                    if (_localFavoriteBuckets.TryGetValue(bucketKey, out var bucket))
                    {
                        bucket.RemoveAll(x => string.Equals(x.TargetId, item.TargetId, StringComparison.OrdinalIgnoreCase));
                    }
                    removed++;
                }
                else
                {
                    bool ok = await _cloud.DeleteFavoriteAsync(_config, item.Id, _lifeCts.Token);
                    if (ok || !_config.IsConfigured)
                    {
                        FavoriteItems.Remove(item);
                        if (item.IsFriend && !string.IsNullOrWhiteSpace(item.TargetId))
                        {
                            _friendFavoriteIds.TryRemove(item.TargetId, out _);
                        }
                        removed++;
                    }
                    else
                    {
                        failed++;
                    }
                }
            }
            SaveUiPreferencesQuietly();
            ApplyLocalAndRemoteFavoriteFlags(AllFriends);
            RebuildFriendSidebarGroups();
            RebuildFavoritesSplitView();
            GlobalStatusMessage = failed > 0
                ? $"已取消收藏 {removed} 个项目，{failed} 个同步失败"
                : $"已取消收藏 {removed} 个项目";
        });
    }

    [RelayCommand]
    public void RemoveSingleFavorite(FavoriteCardItem? item)
    {
        if (item == null) return;
        RequestConfirmAction($"确认取消收藏「{item.Name}」？", async () =>
        {
            if (item.IsLocal)
            {
                string bucketKey = Services.Batch1ImageProcessor.BuildLocalFavoriteBucketKey(item.Category, item.GroupName);
                if (_config.IsConfigured)
                {
                    var (ok, msg) = await _cloud.ToggleLocalFavoriteAsync(_config, item.Category, item.TargetId, item.GroupName, add: false, _lifeCts.Token);
                    if (!ok)
                    {
                        GlobalErrorMessage = string.IsNullOrWhiteSpace(msg) ? "同步取消本地收藏失败，请稍后重试。" : msg;
                        return;
                    }
                }
                if (_localFavoriteBuckets.TryGetValue(bucketKey, out var bucket))
                {
                    bucket.RemoveAll(x => string.Equals(x.TargetId, item.TargetId, StringComparison.OrdinalIgnoreCase));
                }
                SaveUiPreferencesQuietly();
            }
            else
            {
                bool ok = await _cloud.DeleteFavoriteAsync(_config, item.Id, _lifeCts.Token);
                if (!ok && _config.IsConfigured)
                {
                    GlobalErrorMessage = "取消收藏失败，请确认已登录 VRChat。";
                    return;
                }
                FavoriteItems.Remove(item);
                if (item.IsFriend && !string.IsNullOrWhiteSpace(item.TargetId))
                {
                    _friendFavoriteIds.TryRemove(item.TargetId, out _);
                }
            }
            ApplyLocalAndRemoteFavoriteFlags(AllFriends);
            RebuildFriendSidebarGroups();
            RebuildFavoritesSplitView();
            GlobalStatusMessage = $"已取消收藏：{item.Name}";
        });
    }

    [RelayCommand]
    public void ExportFavoritesJson()
    {
        try
        {
            string outPath = Path.Combine(_configStore.DataDirectory, $"vrcx-favorites-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            string json = JsonConvert.SerializeObject(new { online = FavoriteItems, local = _localFavoriteBuckets }, Formatting.Indented);
            File.WriteAllText(outPath, json, Encoding.UTF8);
            GlobalStatusMessage = $"收藏分组已导出至：{outPath}";
        }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    // --- 8. MyAvatars (Web MyAvatars.vue 1:1 Dot Indicators + Full Table Columns + Spacing + Tag Filter) ---
    public ObservableCollection<AvatarCardItem> FilteredMyAvatars { get; } = new();
    [ObservableProperty] private string _myAvatarsViewMode = "grid"; // grid | table
    [ObservableProperty] private string _avatarVisibilityFilter = "all"; // all | public | private
    [ObservableProperty] private string _avatarPlatformFilter = "all"; // all | pc | android | ios
    [ObservableProperty] private string _avatarTagFilter = string.Empty;
    [ObservableProperty] private double _myAvatarsCardScale = 100;
    [ObservableProperty] private double _myAvatarsCardSpacing = 10;
    public double MyAvatarCardWidth => Math.Round(198.0 * Math.Clamp(MyAvatarsCardScale / 100.0, 0.65, 1.2));
    public Thickness MyAvatarCardMargin => new(0, 0, Math.Clamp(MyAvatarsCardSpacing, 4, 22), Math.Clamp(MyAvatarsCardSpacing, 4, 22));
    public bool IsMyAvatarsGridMode => string.Equals(MyAvatarsViewMode, "grid", StringComparison.OrdinalIgnoreCase);
    public bool IsMyAvatarsTableMode => !IsMyAvatarsGridMode;
    public int ActiveMyAvatarsFilterCount =>
        (AvatarVisibilityFilter != "all" ? 1 : 0) +
        (AvatarPlatformFilter != "all" ? 1 : 0) +
        (!string.IsNullOrWhiteSpace(AvatarTagFilter) ? 1 : 0);
    public bool HasActiveMyAvatarsFilters => ActiveMyAvatarsFilterCount > 0;

    partial void OnMyAvatarsCardScaleChanged(double value) => OnPropertyChanged(nameof(MyAvatarCardWidth));
    partial void OnMyAvatarsCardSpacingChanged(double value) => OnPropertyChanged(nameof(MyAvatarCardMargin));
    partial void OnAvatarTagFilterChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveMyAvatarsFilterCount));
        OnPropertyChanged(nameof(HasActiveMyAvatarsFilters));
        RebuildFilteredMyAvatars();
    }

    public void RequestSelectAvatarWithConfirm(AvatarCardItem? avatar)
    {
        if (avatar == null) return;
        RequestConfirmAction($"确认切换穿戴模型「{avatar.Name}」？", () => SelectAvatarAsync(avatar));
    }

    // --- 9. FriendLog (Web FriendLog.vue 1:1 Multi-Select Dropdown + Real Delete) ---
    public ObservableCollection<FriendLogRowItem> FilteredFriendLogEntries { get; } = new();
    private readonly HashSet<string> _selectedFriendLogTypes = new(StringComparer.OrdinalIgnoreCase);
    [ObservableProperty] private string _friendLogTypeFilter = "All";
    [ObservableProperty] private bool _friendLogHideUnfriends;
    [ObservableProperty] private string _friendLogSearchQuery = string.Empty;
    public string FriendLogTypeFilterSummary => _selectedFriendLogTypes.Count == 0
        ? "全部类型"
        : $"已选 {_selectedFriendLogTypes.Count} 项类型";
    public bool IsFlTypeFriend => _selectedFriendLogTypes.Contains("Friend");
    public bool IsFlTypeUnfriend => _selectedFriendLogTypes.Contains("Unfriend");
    public bool IsFlTypeFriendRequest => _selectedFriendLogTypes.Contains("FriendRequest");
    public bool IsFlTypeCancelRequest => _selectedFriendLogTypes.Contains("CancelFriendRequest");
    public bool IsFlTypeDisplayName => _selectedFriendLogTypes.Contains("DisplayName");
    public bool IsFlTypeTrustLevel => _selectedFriendLogTypes.Contains("TrustLevel");

    [RelayCommand]
    public void ToggleFriendLogType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type) || string.Equals(type, "All", StringComparison.OrdinalIgnoreCase))
        {
            _selectedFriendLogTypes.Clear();
            FriendLogTypeFilter = "All";
        }
        else
        {
            if (!_selectedFriendLogTypes.Add(type)) _selectedFriendLogTypes.Remove(type);
            FriendLogTypeFilter = _selectedFriendLogTypes.Count == 1 ? _selectedFriendLogTypes.First() : "All";
        }
        OnPropertyChanged(nameof(FriendLogTypeFilterSummary));
        OnPropertyChanged(nameof(IsFlTypeFriend));
        OnPropertyChanged(nameof(IsFlTypeUnfriend));
        OnPropertyChanged(nameof(IsFlTypeFriendRequest));
        OnPropertyChanged(nameof(IsFlTypeCancelRequest));
        OnPropertyChanged(nameof(IsFlTypeDisplayName));
        OnPropertyChanged(nameof(IsFlTypeTrustLevel));
        RebuildFilteredFriendLog();
    }

    // --- 10. Moderation & Blacklist (1:1 Multi-Select 8 Types + Clear By Type + Real Block API) ---
    public ObservableCollection<ModerationRowItem> FilteredModerationEntries { get; } = new();
    private readonly HashSet<string> _selectedModerationTypes = new(StringComparer.OrdinalIgnoreCase);
    [ObservableProperty] private string _moderationSubTab = "moderation"; // moderation | blacklist
    [ObservableProperty] private string _moderationTypeFilter = "All";
    [ObservableProperty] private string _moderationSearchQuery = string.Empty;
    [ObservableProperty] private string _blacklistAddUserId = string.Empty;
    public bool IsModerationView => string.Equals(ModerationSubTab, "moderation", StringComparison.OrdinalIgnoreCase);
    public bool IsBlacklistView => string.Equals(ModerationSubTab, "blacklist", StringComparison.OrdinalIgnoreCase);
    public string ModerationTypeFilterSummary => _selectedModerationTypes.Count == 0
        ? "全部类型"
        : $"已选 {_selectedModerationTypes.Count} 项类型";
    public bool IsModTypeBlock => _selectedModerationTypes.Contains("block");
    public bool IsModTypeUnblock => _selectedModerationTypes.Contains("unblock");
    public bool IsModTypeMute => _selectedModerationTypes.Contains("mute");
    public bool IsModTypeUnmute => _selectedModerationTypes.Contains("unmute");
    public bool IsModTypeMuteChat => _selectedModerationTypes.Contains("muteChat");
    public bool IsModTypeUnmuteChat => _selectedModerationTypes.Contains("unmuteChat");
    public bool IsModTypeInteractOff => _selectedModerationTypes.Contains("interactOff");
    public bool IsModTypeInteractOn => _selectedModerationTypes.Contains("interactOn");

    [RelayCommand]
    public void ToggleModerationType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type) || string.Equals(type, "All", StringComparison.OrdinalIgnoreCase))
        {
            _selectedModerationTypes.Clear();
            ModerationTypeFilter = "All";
        }
        else
        {
            if (!_selectedModerationTypes.Add(type)) _selectedModerationTypes.Remove(type);
            ModerationTypeFilter = _selectedModerationTypes.Count == 1 ? _selectedModerationTypes.First() : "All";
        }
        OnPropertyChanged(nameof(ModerationTypeFilterSummary));
        OnPropertyChanged(nameof(IsModTypeBlock));
        OnPropertyChanged(nameof(IsModTypeUnblock));
        OnPropertyChanged(nameof(IsModTypeMute));
        OnPropertyChanged(nameof(IsModTypeUnmute));
        OnPropertyChanged(nameof(IsModTypeMuteChat));
        OnPropertyChanged(nameof(IsModTypeUnmuteChat));
        OnPropertyChanged(nameof(IsModTypeInteractOff));
        OnPropertyChanged(nameof(IsModTypeInteractOn));
        RebuildFilteredModeration();
    }

    // --- 11. Notifications (1:1 Multi-Select Filter Dropdown + 7 Columns incl. Cover) ---
    public ObservableCollection<NotificationRowItem> FilteredNotifications { get; } = new();
    private readonly HashSet<string> _selectedNotificationTypes = new(StringComparer.OrdinalIgnoreCase);
    [ObservableProperty] private string _notificationTypeFilter = "All";
    [ObservableProperty] private string _notificationSearchQuery = string.Empty;
    public string NotificationTypeFilterSummary => _selectedNotificationTypes.Count == 0
        ? "全部类型"
        : $"已选 {_selectedNotificationTypes.Count} 项类型";
    public bool IsNotifTypeFriendReq => _selectedNotificationTypes.Contains("friendRequest");
    public bool IsNotifTypeInvite => _selectedNotificationTypes.Contains("invite");
    public bool IsNotifTypeReqInvite => _selectedNotificationTypes.Contains("requestInvite");
    public bool IsNotifTypeInviteResp => _selectedNotificationTypes.Contains("inviteResponse");
    public bool IsNotifTypeGroup => _selectedNotificationTypes.Contains("group");
    public bool IsNotifTypeAnnouncement => _selectedNotificationTypes.Contains("announcement");
    public bool IsNotifTypeBoop => _selectedNotificationTypes.Contains("boop");

    [RelayCommand]
    public void ToggleNotificationType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type) || string.Equals(type, "All", StringComparison.OrdinalIgnoreCase))
        {
            _selectedNotificationTypes.Clear();
            NotificationTypeFilter = "All";
        }
        else
        {
            if (!_selectedNotificationTypes.Add(type)) _selectedNotificationTypes.Remove(type);
            NotificationTypeFilter = _selectedNotificationTypes.Count == 1 ? _selectedNotificationTypes.First() : "All";
        }
        OnPropertyChanged(nameof(NotificationTypeFilterSummary));
        OnPropertyChanged(nameof(IsNotifTypeFriendReq));
        OnPropertyChanged(nameof(IsNotifTypeInvite));
        OnPropertyChanged(nameof(IsNotifTypeReqInvite));
        OnPropertyChanged(nameof(IsNotifTypeInviteResp));
        OnPropertyChanged(nameof(IsNotifTypeGroup));
        OnPropertyChanged(nameof(IsNotifTypeAnnouncement));
        OnPropertyChanged(nameof(IsNotifTypeBoop));
        RebuildFilteredNotifications();
    }

    // --- 12. Charts (InstanceActivity + HotWorlds + Real MutualFriends Graph Edges) ---
    [ObservableProperty] private string _activeChartsTab = "instance"; // instance | hot_worlds | mutual
    [ObservableProperty] private DateTimeOffset _selectedActivityDate = DateTimeOffset.Now;
    public ObservableCollection<HotWorldStatItem> HotWorldsLeftCol { get; } = new();
    public ObservableCollection<HotWorldStatItem> HotWorldsRightCol { get; } = new();
    public ObservableCollection<HotWorldVisitorItem> SelectedHotWorldVisitors { get; } = new();
    public ObservableCollection<MutualFriendStatItem> MutualFriendStats { get; } = new();
    public ObservableCollection<MutualFriendEdge> MutualFriendEdges { get; } = new();
    [ObservableProperty] private HotWorldStatItem? _selectedHotWorld;
    [ObservableProperty] private string _mutualSearchQuery = string.Empty;
    [ObservableProperty] private string _mutualGraphStatusText = "点击「开始获取」从 VRChat 拉取真实共同好友关系网";

    public bool IsChartsInstanceTab => string.Equals(ActiveChartsTab, "instance", StringComparison.OrdinalIgnoreCase);
    public bool IsChartsHotWorldsTab => string.Equals(ActiveChartsTab, "hot_worlds", StringComparison.OrdinalIgnoreCase);
    public bool IsChartsMutualTab => string.Equals(ActiveChartsTab, "mutual", StringComparison.OrdinalIgnoreCase);
    public string SelectedActivityDateText => SelectedActivityDate.ToLocalTime().ToString("yyyy-MM-dd");
    public string TotalActivityOnlineText
    {
        get
        {
            int mins = TodayActivitySlices.Sum(s => s.DurationMinutes);
            int h = mins / 60;
            int m = mins % 60;
            return h > 0 ? $"{h} 小时 {m} 分钟" : $"{m} 分钟";
        }
    }
    public int HotWorldsTotalVisits => HotWorlds.Sum(w => w.VisitCount);
    public int HotWorldsRisingCount => HotWorlds.Count(w => string.Equals(w.Trend, "rising", StringComparison.OrdinalIgnoreCase));
    public int HotWorldsCoolingCount => HotWorlds.Count(w => string.Equals(w.Trend, "cooling", StringComparison.OrdinalIgnoreCase));
    public bool HasHotWorldsRising => HotWorldsRisingCount > 0;
    public bool HasHotWorldsCooling => HotWorldsCoolingCount > 0;
    public bool HasSelectedHotWorld => SelectedHotWorld != null;

    [RelayCommand]
    public async Task LoadMutualFriendsGraphAsync()
    {
        if (!_config.IsConfigured)
        {
            MutualGraphStatusText = "请先连接云端或登录 VRChat 后再拉取共同好友";
            return;
        }
        IsLoading = true;
        MutualGraphStatusText = "正在从 VRChat 拉取真实共同好友关系…";
        try
        {
            var edges = await _cloud.FetchMutualFriendEdgesAsync(_config, AllFriends.ToList(), _lifeCts.Token);
            MutualFriendEdges.Clear();
            foreach (var e in edges) MutualFriendEdges.Add(e);
            RebuildMutualFriendStats();
            MutualGraphStatusText = edges.Count > 0
                ? $"已加载 {MutualFriendStats.Count} 位好友 · {edges.Count} 条真实共同好友连线"
                : "未检测到好友间的共同好友关系（或尚未登录 VRChat）";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            MutualGraphStatusText = FormatFriendlyError(ex);
            HandleCloudOrGeneralError(ex);
        }
        finally { IsLoading = false; }
    }

    // --- 13. Tools & Gallery (All 7 Sub-Tabs Wired to Real Cloud/VRChat Files API) ---
    [ObservableProperty] private string _activeToolsTab = "hub";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGalleryCloudSubTab))]
    [NotifyPropertyChangedFor(nameof(IsGalleryOtherSubTab))]
    private string _activeGallerySubTab = "cloud"; // cloud | gallery | icons | emojis | stickers | prints | inventory
    public bool IsGalleryCloudSubTab => string.Equals(ActiveGallerySubTab, "cloud", StringComparison.OrdinalIgnoreCase);
    public bool IsGalleryOtherSubTab => !IsGalleryCloudSubTab;
    public ObservableCollection<GalleryDateGroup> GalleryDateGroups { get; } = new();
    public ObservableCollection<VrchatGalleryFileItem> CurrentGalleryFiles { get; } = new();
    [ObservableProperty] private string _inspectedScreenshotPath = "尚未读取截图";
    [ObservableProperty] private string _inspectedScreenshotMetaJson = "点击上方「读取最新 VRChat 截图元数据」或浏览本地 PNG 截图即可查看世界、时间与同房玩家信息。";
    [ObservableProperty] private Bitmap? _inspectedScreenshotBitmap;
    public bool IsToolsHubTab => string.Equals(ActiveToolsTab, "hub", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsGalleryTab => string.Equals(ActiveToolsTab, "gallery", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsMetaTab => string.Equals(ActiveToolsTab, "screenshot_meta", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsOscChatTab => string.Equals(ActiveToolsTab, "osc_chat", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    public async Task SetGallerySubTabAsync(string tab)
    {
        ActiveGallerySubTab = string.IsNullOrWhiteSpace(tab) ? "cloud" : tab;
        if (IsGalleryCloudSubTab)
        {
            if (CloudScreenshots.Count == 0 && _config.IsConfigured) await LoadGalleryAsync();
        }
        else
        {
            await LoadGallerySubTabAsync();
        }
    }

    [RelayCommand]
    public async Task LoadGallerySubTabAsync()
    {
        if (IsGalleryCloudSubTab)
        {
            await LoadGalleryAsync();
            return;
        }
        IsLoading = true;
        try
        {
            var files = await _cloud.FetchVrchatGalleryFilesAsync(_config, ActiveGallerySubTab, _lifeCts.Token);
            CurrentGalleryFiles.Clear();
            foreach (var f in files)
            {
                CurrentGalleryFiles.Add(f);
                if (!string.IsNullOrWhiteSpace(f.ImageUrl))
                {
                    VrchatGalleryFileItem cap = f;
                    _imageCache.LoadInto(cap.ImageUrl, _config, bmp => cap.ImageBitmap = bmp);
                }
            }
            GlobalStatusMessage = $"已加载 {files.Count} 项 {ActiveGallerySubTab} 资源";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task DeleteGalleryFileAsync(VrchatGalleryFileItem? file)
    {
        if (file == null || !file.CanDelete) return;
        try
        {
            bool ok = await _cloud.DeleteVrchatFileAsync(_config, file.Id, _lifeCts.Token);
            if (ok)
            {
                CurrentGalleryFiles.Remove(file);
                GlobalStatusMessage = $"已删除文件：{file.Name}";
            }
            else
            {
                GlobalErrorMessage = "删除文件失败，请确认已登录 VRChat。";
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    // --- 14. OSC Chat Translator (1:1 Web ChatTranslator.vue 13 Languages + Preview + Resend + Delete) ---
    [ObservableProperty] private string _oscSourceLang = "auto";
    [ObservableProperty] private string _oscPreviewText = string.Empty;
    public string OscStatusBadgeText => VrcRunning ? "VRChat 运行中" : "OSC 就绪";
    public string OscCounterText => $"{(OscInputText ?? string.Empty).Length} / 144 字符";

    [RelayCommand]
    public void SwapOscLanguages()
    {
        if (string.Equals(OscSourceLang, "auto", StringComparison.OrdinalIgnoreCase))
        {
            OscSourceLang = OscTargetLang;
            OscTargetLang = "zh-CN";
        }
        else
        {
            (OscSourceLang, OscTargetLang) = (OscTargetLang, OscSourceLang);
        }
    }

    [RelayCommand]
    public async Task PreviewOscTranslationAsync()
    {
        string text = (OscInputText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return;
        if (string.Equals(OscTranslationProvider, "none", StringComparison.OrdinalIgnoreCase))
        {
            OscPreviewText = text;
            return;
        }
        try
        {
            OscPreviewText = await _cloud.TranslateTextViaWorkersAiAsync(_config, text, OscTargetLang, OscSourceLang, _lifeCts.Token);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public async Task ResendOscMessageAsync(OscChatMessageItem? msg)
    {
        if (msg == null) return;
        OscInputText = msg.SourceText;
        await SendOscChatAsync();
    }

    [RelayCommand]
    public void DeleteOscMessage(OscChatMessageItem? msg)
    {
        if (msg != null) OscMessages.Remove(msg);
    }

    // --- 15. Settings (1:1 Web Settings.vue Official 8 Tabs) ---
    [ObservableProperty] private string _activeSettingsTab = "system";
    public bool IsSettingsSystemTab => string.Equals(ActiveSettingsTab, "system", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsInterfaceTab => string.Equals(ActiveSettingsTab, "interface", StringComparison.OrdinalIgnoreCase) || string.Equals(ActiveSettingsTab, "appearance", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsStorageTab => string.Equals(ActiveSettingsTab, "storage", StringComparison.OrdinalIgnoreCase) || string.Equals(ActiveSettingsTab, "cloud", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsSocialTab => string.Equals(ActiveSettingsTab, "social", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsNotificationsTab => string.Equals(ActiveSettingsTab, "notifications", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsIntegrationsTab => string.Equals(ActiveSettingsTab, "integrations", StringComparison.OrdinalIgnoreCase) || string.Equals(ActiveSettingsTab, "native", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsMediaTab => string.Equals(ActiveSettingsTab, "media", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsAdvancedTab => string.Equals(ActiveSettingsTab, "advanced", StringComparison.OrdinalIgnoreCase);

    // --- Property Change Hooks ---
    partial void OnFeedVipOnlyChanged(bool value)
    {
        CancelPendingFeedSearchDebounce();
        _suppressFeedPageSliceRebuild = true;
        try { FeedPageIndex = 0; }
        finally { _suppressFeedPageSliceRebuild = false; }
        RebuildFilteredFeed();
        if (!_isHydratingConfig && _config.IsConfigured && IsMainWorkspaceReady)
        {
            _ = LookupFeedTableAsync();
        }
    }
    partial void OnFeedTypeFilterChanged(string value)
    {
        if (_suppressFeedTypeFilterRebuild) return;
        RebuildFilteredFeed();
    }
    partial void OnFeedSearchQueryChanged(string value)
    {
        _feedLastLookupWasServerSearch = false;
        _suppressFeedPageSliceRebuild = true;
        try { FeedPageIndex = 0; }
        finally { _suppressFeedPageSliceRebuild = false; }
        RebuildFilteredFeed();
        if (_isHydratingConfig || !_config.IsConfigured || !IsMainWorkspaceReady) return;
        ScheduleDebouncedFeedLookup(string.IsNullOrWhiteSpace(value) ? 0 : 320);
    }

    public void TriggerImmediateFeedSearch()
    {
        CancelPendingFeedSearchDebounce();
        _suppressFeedPageSliceRebuild = true;
        try { FeedPageIndex = 0; }
        finally { _suppressFeedPageSliceRebuild = false; }
        if (_config.IsConfigured && IsMainWorkspaceReady)
        {
            _ = LookupFeedTableAsync();
        }
        else
        {
            _feedLastLookupWasServerSearch = false;
            RebuildFilteredFeed();
        }
    }

    private void ScheduleDebouncedFeedLookup(int delayMs)
    {
        CancellationTokenSource? next = delayMs > 0 ? new CancellationTokenSource() : null;
        CancellationToken token = next?.Token ?? default;
        CancellationTokenSource? prev = Interlocked.Exchange(ref _feedSearchDebounceCts, next);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { /* ignore */ }
            try { prev.Dispose(); } catch { /* ignore */ }
        }
        if (next == null)
        {
            _ = LookupFeedTableAsync();
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                        {
                            _ = LookupFeedTableAsync();
                        }
                    });
                }
            }
            catch { /* ignore cancellation */ }
        });
    }

    partial void OnGameLogViewModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsGameLogSessionsMode));
        OnPropertyChanged(nameof(IsGameLogTableMode));
    }
    partial void OnGameLogVipOnlyChanged(bool value) => RebuildFilteredGameLog();
    partial void OnGameLogTypeFilterChanged(string value) => RebuildFilteredGameLog();
    partial void OnGameLogSearchQueryChanged(string value) => RebuildFilteredGameLog();

    partial void OnFriendListVipOnlyChanged(bool value) => RebuildFilteredFriendTable();

    partial void OnSearchKindChanged(string value)
    {
        SearchPageIndex = 0;
        // Clear previous tab results immediately so cards from another entity type never render in the wrong template.
        SearchResults.Clear();
        OnPropertyChanged(nameof(IsSearchUserTab));
        OnPropertyChanged(nameof(IsSearchWorldTab));
        OnPropertyChanged(nameof(IsSearchAvatarTab));
        OnPropertyChanged(nameof(IsSearchGroupTab));
        OnPropertyChanged(nameof(IsSearchListingTab));
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(CanSearchPrevPage));
        OnPropertyChanged(nameof(CanSearchNextPage));
        if (!_isHydratingConfig && !string.IsNullOrWhiteSpace(SearchQuery) && _config.IsConfigured)
        {
            _ = ExecuteSearchPageAsync();
        }
    }

    partial void OnSearchAvatarProviderChanged(string value)
    {
        if (!_isHydratingConfig && IsSearchAvatarTab && !string.IsNullOrWhiteSpace(SearchQuery) && _config.IsConfigured)
        {
            SearchPageIndex = 0;
            _ = ExecuteSearchPageAsync();
        }
    }

    partial void OnFavoriteCategoryFilterChanged(string value)
    {
        _suppressFavoriteGroupSelectionChange = true;
        try { SelectedFavoriteGroupKey = string.Empty; }
        finally { _suppressFavoriteGroupSelectionChange = false; }
        OnPropertyChanged(nameof(IsFavoriteWorldCategory));
        RebuildFavoritesSplitView();
        EnsureActiveFavoriteThumbnailsLoaded();
        SyncNavActiveStates();
    }
    partial void OnFavoriteSortByChanged(string value) => RebuildFavoritesSplitView();
    partial void OnFavoriteSearchQueryChanged(string value) => RebuildFavoritesSplitView();
    partial void OnSelectedFavoriteGroupKeyChanged(string value)
    {
        if (_suppressFavoriteGroupSelectionChange) return;
        RebuildFavoritesSplitView();
        EnsureActiveFavoriteThumbnailsLoaded();
    }

    partial void OnMyAvatarsViewModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsMyAvatarsGridMode));
        OnPropertyChanged(nameof(IsMyAvatarsTableMode));
    }
    partial void OnAvatarVisibilityFilterChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveMyAvatarsFilterCount));
        OnPropertyChanged(nameof(HasActiveMyAvatarsFilters));
        RebuildFilteredMyAvatars();
    }
    partial void OnAvatarPlatformFilterChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveMyAvatarsFilterCount));
        OnPropertyChanged(nameof(HasActiveMyAvatarsFilters));
        RebuildFilteredMyAvatars();
    }
    partial void OnAvatarSearchFilterChanged(string value) => RebuildFilteredMyAvatars();

    partial void OnFriendLogTypeFilterChanged(string value) => RebuildFilteredFriendLog();
    partial void OnFriendLogHideUnfriendsChanged(bool value)
    {
        RebuildFilteredFriendLog();
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
    }
    partial void OnFriendLogSearchQueryChanged(string value) => RebuildFilteredFriendLog();

    partial void OnModerationSubTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsModerationView));
        OnPropertyChanged(nameof(IsBlacklistView));
        RebuildFilteredModeration();
        SyncNavActiveStates();
    }
    partial void OnModerationTypeFilterChanged(string value) => RebuildFilteredModeration();
    partial void OnModerationSearchQueryChanged(string value) => RebuildFilteredModeration();

    partial void OnNotificationTypeFilterChanged(string value) => RebuildFilteredNotifications();
    partial void OnNotificationSearchQueryChanged(string value) => RebuildFilteredNotifications();

    partial void OnActiveChartsTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsChartsInstanceTab));
        OnPropertyChanged(nameof(IsChartsHotWorldsTab));
        OnPropertyChanged(nameof(IsChartsMutualTab));
        SyncNavActiveStates();
    }
    partial void OnSelectedActivityDateChanged(DateTimeOffset value) => OnPropertyChanged(nameof(SelectedActivityDateText));
    partial void OnSelectedHotWorldChanged(HotWorldStatItem? value) => OnPropertyChanged(nameof(HasSelectedHotWorld));
    partial void OnMutualSearchQueryChanged(string value) => RebuildMutualFriendStats();

    partial void OnActiveToolsTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsToolsHubTab));
        OnPropertyChanged(nameof(IsToolsGalleryTab));
        OnPropertyChanged(nameof(IsToolsMetaTab));
        OnPropertyChanged(nameof(IsToolsOscChatTab));
        NotifyAllToolsTabProperties();
        SyncNavActiveStates();
    }

    partial void OnActiveSettingsTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsSettingsSystemTab));
        OnPropertyChanged(nameof(IsSettingsInterfaceTab));
        OnPropertyChanged(nameof(IsSettingsStorageTab));
        OnPropertyChanged(nameof(IsSettingsSocialTab));
        OnPropertyChanged(nameof(IsSettingsNotificationsTab));
        OnPropertyChanged(nameof(IsSettingsIntegrationsTab));
        OnPropertyChanged(nameof(IsSettingsMediaTab));
        OnPropertyChanged(nameof(IsSettingsAdvancedTab));
    }

    // --- Derived View Builders ---
    public void RebuildAllSubPageViews()
    {
        RebuildLocationFriends();
        RebuildFilteredFeed();
        RebuildFilteredGameLog();
        RebuildFilteredFriendTable();
        RebuildFavoritesSplitView();
        RebuildFilteredMyAvatars();
        RebuildFilteredFriendLog();
        RebuildFilteredModeration();
        RebuildFilteredNotifications();
        RebuildChartsDerivedViews();
        RebuildGalleryDateGroups();
        RebuildMutualFriendStats();
        RebuildFilteredStoreListings();
        OnPropertyChanged(nameof(HasCurrentInstanceWorld));
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(CurrentInstancePlayerCount));
        OnPropertyChanged(nameof(CurrentInstanceFriendCount));
        OnPropertyChanged(nameof(OscStatusBadgeText));
        OnPropertyChanged(nameof(OscCounterText));
    }

    public void RebuildFilteredFeed()
    {
        var favSet = new HashSet<string>(CollectFeedVipUserIds(), StringComparer.OrdinalIgnoreCase);
        string q = (FeedSearchQuery ?? string.Empty).Trim();
        string dateFromIso = BuildFeedDateIsoBound(FeedDateFromApplied, isEndOfDay: false);
        string dateToIso = BuildFeedDateIsoBound(FeedDateToApplied, isEndOfDay: true);

        var list = new List<FeedEntryItem>(FeedEntries.Count);
        foreach (FeedEntryItem item in FeedEntries)
        {
            if (FeedVipOnly && !favSet.Contains(item.UserId)) continue;
            if (_selectedFeedTypes.Count > 0 && !_selectedFeedTypes.Contains(item.Type)) continue;
            if (!string.IsNullOrEmpty(dateFromIso) && !string.IsNullOrEmpty(item.CreatedAt) &&
                string.CompareOrdinal(item.CreatedAt, dateFromIso) < 0) continue;
            if (!string.IsNullOrEmpty(dateToIso) && !string.IsNullOrEmpty(item.CreatedAt) &&
                string.CompareOrdinal(item.CreatedAt, dateToIso) > 0) continue;
            // Preserve all server-matched rows from `/api/feed/search` (which searches aliases, bio, userId, worldId, etc.)
            if (!_feedLastLookupWasServerSearch && !string.IsNullOrEmpty(q) &&
                !Services.Batch1ImageProcessor.MatchesFeedSearchLocal(item, q)) continue;
            list.Add(item);
        }

        if (FeedSortAscending)
        {
            list.Sort((a, b) => string.CompareOrdinal(a.CreatedAt ?? string.Empty, b.CreatedAt ?? string.Empty));
        }
        else
        {
            list.Sort((a, b) => string.CompareOrdinal(b.CreatedAt ?? string.Empty, a.CreatedAt ?? string.Empty));
        }

        FilteredFeedEntries.Clear();
        foreach (FeedEntryItem item in list) FilteredFeedEntries.Add(item);

        int maxPageIndex = Math.Max(0, FeedTotalPagesDisplay - 1);
        if (FeedPageIndex > maxPageIndex)
        {
            _suppressFeedPageSliceRebuild = true;
            try { FeedPageIndex = maxPageIndex; }
            finally { _suppressFeedPageSliceRebuild = false; }
        }

        RebuildPagedFeedSlice();
        OnPropertyChanged(nameof(HasFeedDateFilter));
        OnPropertyChanged(nameof(FeedDateFilterCount));
    }

    private void RebuildPagedFeedSlice()
    {
        int pageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(FeedPageSize);
        int maxPageIndex = Math.Max(0, FeedTotalPagesDisplay - 1);
        int idx = Math.Clamp(FeedPageIndex, 0, maxPageIndex);
        if (idx != FeedPageIndex)
        {
            _suppressFeedPageSliceRebuild = true;
            try { FeedPageIndex = idx; }
            finally { _suppressFeedPageSliceRebuild = false; }
        }

        PagedFeedEntries.Clear();
        int start = idx * pageSize;
        int end = Math.Min(FilteredFeedEntries.Count, start + pageSize);
        for (int i = start; i < end; i++)
        {
            PagedFeedEntries.Add(FilteredFeedEntries[i]);
        }
        NotifyFeedPaginationFlags();
    }

    public void RebuildFilteredGameLog()
    {
        var favSet = new HashSet<string>(AllFriends.Where(f => f.IsFavorite).Select(f => f.UserId), StringComparer.OrdinalIgnoreCase);
        string q = (GameLogSearchQuery ?? string.Empty).Trim();
        bool hasFrom = DateTimeOffset.TryParse(GameLogDateFromText, out DateTimeOffset fromDate);
        bool hasTo = DateTimeOffset.TryParse(GameLogDateToText, out DateTimeOffset toDate);

        FilteredGameLogEntries.Clear();
        foreach (GameLogRowItem row in GameLogEntries)
        {
            if (GameLogVipOnly && !string.IsNullOrEmpty(row.UserId) && !favSet.Contains(row.UserId) && row.Type != "Location") continue;
            if (_selectedGameLogTypes.Count > 0 && !_selectedGameLogTypes.Contains(row.Type)) continue;
            if ((hasFrom || hasTo) && DateTimeOffset.TryParse(row.CreatedAt, out DateTimeOffset rowTime))
            {
                DateTime localDate = rowTime.ToLocalTime().Date;
                if (hasFrom && localDate < fromDate.ToLocalTime().Date) continue;
                if (hasTo && localDate > toDate.ToLocalTime().Date) continue;
            }
            if (!string.IsNullOrEmpty(q) &&
                !row.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !row.WorldName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !row.Detail.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            FilteredGameLogEntries.Add(row);
        }

        // Build Web GameLogSessions.vue style grouped session timeline (strictly join/leave/video events inside sessions)
        GameLogSessions.Clear();
        GameLogSessionGroup? current = null;
        foreach (GameLogRowItem row in FilteredGameLogEntries)
        {
            if (string.Equals(row.Type, "Location", StringComparison.OrdinalIgnoreCase) || current == null)
            {
                current = new GameLogSessionGroup
                {
                    WorldName = !string.IsNullOrWhiteSpace(row.WorldName) ? row.WorldName : (!string.IsNullOrWhiteSpace(row.Detail) ? row.Detail : "VRChat 世界实例"),
                    Location = row.Location,
                    StartTimeText = row.LocalTimeText,
                    DurationText = string.IsNullOrWhiteSpace(row.DurationText) ? "进行中" : row.DurationText
                };
                GameLogSessions.Add(current);
            }
            if (row.Type is "OnPlayerJoined" or "OnPlayerLeft" or "VideoPlay")
            {
                current.Events.Add(row);
                if (row.Type == "OnPlayerJoined") { current.PlayerEventCount++; current.JoinCount++; }
                else if (row.Type == "OnPlayerLeft") { current.PlayerEventCount++; current.LeaveCount++; }
                else if (row.Type == "VideoPlay") { current.VideoCount++; }
            }
        }
    }

    public void EnsureActiveFavoriteThumbnailsLoaded()
    {
        foreach (FavoriteCardItem item in ActiveGroupFavorites)
        {
            if (item.ThumbnailBitmap == null && !string.IsNullOrWhiteSpace(item.ThumbnailUrl))
            {
                FavoriteCardItem cap = item;
                _imageCache.LoadInto(cap.ThumbnailUrl, _config, bmp => cap.ThumbnailBitmap = bmp);
            }
        }
    }

    public void RebuildFavoritesSplitView()
    {
        string cat = (FavoriteCategoryFilter ?? "friend").ToLowerInvariant();
        if (cat == "all") cat = "friend";
        string q = (FavoriteSearchQuery ?? string.Empty).Trim();

        var catItems = FavoriteItems
            .Where(x => string.Equals(x.Category, cat, StringComparison.OrdinalIgnoreCase))
            .ToList();

        OnlineFavoriteGroups.Clear();
        LocalFavoriteGroups.Clear();
        int cap = cat switch { "world" => 100, "avatar" => 50, _ => 150 };

        string DefaultGroupKeyForCategory(string c) => c switch
        {
            "world" => "worlds1",
            "avatar" => "avatars1",
            _ => "group_0"
        };

        var countsByGroup = catItems
            .GroupBy(x => string.IsNullOrWhiteSpace(x.GroupName) ? DefaultGroupKeyForCategory(cat) : x.GroupName.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var addedOnlineKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var catalogGroups = _onlineFavoriteGroupsCatalog
            .Where(g => string.Equals(g.Category, cat, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (FavoriteGroupSummary meta in catalogGroups)
        {
            string grpName = string.IsNullOrWhiteSpace(meta.GroupName) ? DefaultGroupKeyForCategory(cat) : meta.GroupName.Trim();
            if (!addedOnlineKeys.Add(grpName)) continue;
            OnlineFavoriteGroups.Add(new FavoriteGroupSummary
            {
                Key = $"online:{grpName}",
                GroupName = grpName,
                DisplayName = string.IsNullOrWhiteSpace(meta.DisplayName) ? grpName : meta.DisplayName,
                Category = cat,
                RawType = meta.RawType,
                IsLocal = false,
                VisibilityLabel = string.IsNullOrWhiteSpace(meta.VisibilityLabel) ? "仅自己可见" : meta.VisibilityLabel,
                Count = countsByGroup.GetValueOrDefault(grpName, 0),
                Capacity = meta.Capacity > 0 ? meta.Capacity : cap
            });
        }

        // Append any group referenced by items that wasn't in the catalog
        foreach (var kv in countsByGroup.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!addedOnlineKeys.Add(kv.Key)) continue;
            OnlineFavoriteGroups.Add(new FavoriteGroupSummary
            {
                Key = $"online:{kv.Key}",
                GroupName = kv.Key,
                DisplayName = kv.Key,
                Category = cat,
                IsLocal = false,
                VisibilityLabel = "仅自己可见",
                Count = kv.Value,
                Capacity = cap
            });
        }

        if (OnlineFavoriteGroups.Count == 0)
        {
            string defKey = DefaultGroupKeyForCategory(cat);
            OnlineFavoriteGroups.Add(new FavoriteGroupSummary
            {
                Key = $"online:{defKey}",
                GroupName = defKey,
                DisplayName = cat switch { "world" => "世界分组 1", "avatar" => "模型分组 1", _ => "好友分组 1" },
                Category = cat,
                IsLocal = false,
                VisibilityLabel = "仅自己可见",
                Count = 0,
                Capacity = cap
            });
        }

        string localPrefix = Services.Batch1ImageProcessor.GetLocalFavoriteBucketPrefix(cat);
        foreach (var kv in _localFavoriteBuckets.Where(k => k.Key.StartsWith(localPrefix, StringComparison.OrdinalIgnoreCase)).OrderBy(k => k.Key))
        {
            LocalFavoriteGroups.Add(new FavoriteGroupSummary
            {
                Key = kv.Key,
                GroupName = kv.Key[localPrefix.Length..],
                DisplayName = kv.Key[localPrefix.Length..],
                Category = cat,
                IsLocal = true,
                VisibilityLabel = "本地分组",
                Count = kv.Value.Count,
                Capacity = 999
            });
        }

        if (string.IsNullOrWhiteSpace(SelectedFavoriteGroupKey) ||
            (!OnlineFavoriteGroups.Any(g => g.Key == SelectedFavoriteGroupKey) && !LocalFavoriteGroups.Any(g => g.Key == SelectedFavoriteGroupKey)))
        {
            _suppressFavoriteGroupSelectionChange = true;
            try
            {
                SelectedFavoriteGroupKey = OnlineFavoriteGroups.FirstOrDefault(g => g.Count > 0)?.Key
                    ?? OnlineFavoriteGroups.FirstOrDefault()?.Key
                    ?? LocalFavoriteGroups.FirstOrDefault()?.Key
                    ?? string.Empty;
            }
            finally
            {
                _suppressFavoriteGroupSelectionChange = false;
            }
        }

        foreach (var g in OnlineFavoriteGroups) g.IsSelected = g.Key == SelectedFavoriteGroupKey;
        foreach (var g in LocalFavoriteGroups) g.IsSelected = g.Key == SelectedFavoriteGroupKey;

        IEnumerable<FavoriteCardItem> filtered;
        if (SelectedFavoriteGroupKey.StartsWith("local:", StringComparison.OrdinalIgnoreCase))
        {
            filtered = _localFavoriteBuckets.TryGetValue(SelectedFavoriteGroupKey, out var list) ? list : Enumerable.Empty<FavoriteCardItem>();
        }
        else
        {
            string grpName = SelectedFavoriteGroupKey.StartsWith("online:", StringComparison.OrdinalIgnoreCase)
                ? SelectedFavoriteGroupKey["online:".Length..]
                : string.Empty;
            string defKey = DefaultGroupKeyForCategory(cat);
            filtered = string.IsNullOrWhiteSpace(grpName)
                ? catItems
                : catItems.Where(x => string.Equals(
                    string.IsNullOrWhiteSpace(x.GroupName) ? defKey : x.GroupName.Trim(),
                    grpName,
                    StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(q))
        {
            filtered = filtered.Where(x =>
                x.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.TargetId.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        filtered = FavoriteSortBy switch
        {
            "name" => filtered.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            "occupants" => filtered.OrderByDescending(x => x.OnlineCount).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            _ => filtered
        };

        ActiveGroupFavorites.Clear();
        foreach (var item in filtered) ActiveGroupFavorites.Add(item);
        OnPropertyChanged(nameof(ActiveFavoriteGroupTitle));
    }

    public void RebuildFilteredMyAvatars()
    {
        string q = (AvatarSearchFilter ?? string.Empty).Trim();
        string tagQ = (AvatarTagFilter ?? string.Empty).Trim();
        string vis = (AvatarVisibilityFilter ?? "all").ToLowerInvariant();
        string plat = (AvatarPlatformFilter ?? "all").ToLowerInvariant();

        FilteredMyAvatars.Clear();
        foreach (AvatarCardItem a in MyAvatars)
        {
            if (vis == "public" && !a.IsPublic) continue;
            if (vis == "private" && a.IsPublic) continue;
            if (plat == "pc" && !a.SupportsPc) continue;
            if ((plat == "android" || plat == "quest") && !a.SupportsAndroid) continue;
            if (plat == "ios" && !a.SupportsIos) continue;
            if (!string.IsNullOrEmpty(tagQ) && !a.TagsLabel.Contains(tagQ, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(q) &&
                !a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !a.Description.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            FilteredMyAvatars.Add(a);
        }
    }

    public void RebuildFilteredFriendLog()
    {
        string q = (FriendLogSearchQuery ?? string.Empty).Trim();
        FilteredFriendLogEntries.Clear();
        foreach (FriendLogRowItem r in FriendLogEntries)
        {
            if (FriendLogHideUnfriends && string.Equals(r.Type, "Unfriend", StringComparison.OrdinalIgnoreCase)) continue;
            if (_selectedFriendLogTypes.Count > 0 && !_selectedFriendLogTypes.Contains(r.Type)) continue;
            if (!string.IsNullOrEmpty(q) &&
                !r.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !r.Detail.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            FilteredFriendLogEntries.Add(r);
        }
    }

    public void RebuildFilteredModeration()
    {
        string q = (ModerationSearchQuery ?? string.Empty).Trim();
        bool isBlacklist = string.Equals(ModerationSubTab, "blacklist", StringComparison.OrdinalIgnoreCase);

        FilteredModerationEntries.Clear();
        foreach (ModerationRowItem r in ModerationEntries)
        {
            if (isBlacklist && !string.Equals(r.Type, "block", StringComparison.OrdinalIgnoreCase)) continue;
            if (!isBlacklist && _selectedModerationTypes.Count > 0 && !_selectedModerationTypes.Contains(r.Type)) continue;
            if (!string.IsNullOrEmpty(q) &&
                !r.TargetDisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !r.SourceDisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !r.TargetUserId.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            FilteredModerationEntries.Add(r);
        }
    }

    public void RebuildFilteredNotifications()
    {
        string q = (NotificationSearchQuery ?? string.Empty).Trim();
        FilteredNotifications.Clear();
        foreach (NotificationRowItem n in Notifications)
        {
            if (_selectedNotificationTypes.Count > 0 &&
                !_selectedNotificationTypes.Any(t => n.Type.Contains(t, StringComparison.OrdinalIgnoreCase))) continue;
            if (!string.IsNullOrEmpty(q) &&
                !n.SenderUsername.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !n.Message.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !n.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !n.Type.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            FilteredNotifications.Add(n);
        }
    }

    public void RebuildChartsDerivedViews()
    {
        int maxFriends = Math.Max(1, HotWorlds.Select(w => w.UniqueFriends).DefaultIfEmpty(1).Max());
        HotWorldsLeftCol.Clear();
        HotWorldsRightCol.Clear();
        int half = (HotWorlds.Count + 1) / 2;
        for (int i = 0; i < HotWorlds.Count; i++)
        {
            if (HotWorlds[i].Rank <= 0) HotWorlds[i].Rank = i + 1;
            // 1:1 Web HotWorlds.vue: bar percentage scaled by uniqueFriends / maxFriends
            HotWorlds[i].Ratio = Math.Clamp((double)HotWorlds[i].UniqueFriends / maxFriends, 0.04, 1.0);
            if (i < half) HotWorldsLeftCol.Add(HotWorlds[i]);
            else HotWorldsRightCol.Add(HotWorlds[i]);
        }
        OnPropertyChanged(nameof(TotalActivityOnlineText));
        OnPropertyChanged(nameof(HotWorldsTotalVisits));
        OnPropertyChanged(nameof(HotWorldsRisingCount));
        OnPropertyChanged(nameof(HotWorldsCoolingCount));
        OnPropertyChanged(nameof(HasHotWorldsRising));
        OnPropertyChanged(nameof(HasHotWorldsCooling));
        OnPropertyChanged(nameof(SelectedActivityDateText));
    }

    public void RebuildGalleryDateGroups()
    {
        GalleryDateGroups.Clear();
        foreach (var grp in CloudScreenshots.GroupBy(s => s.DateGroup).OrderByDescending(g => g.Key))
        {
            var g = new GalleryDateGroup { DateHeading = grp.Key };
            foreach (var item in grp) g.Items.Add(item);
            GalleryDateGroups.Add(g);
        }
    }

    public void RebuildMutualFriendStats()
    {
        string q = (MutualSearchQuery ?? string.Empty).Trim();
        var degreeMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in MutualFriendEdges)
        {
            degreeMap[e.SourceUserId] = degreeMap.GetValueOrDefault(e.SourceUserId) + 1;
            degreeMap[e.TargetUserId] = degreeMap.GetValueOrDefault(e.TargetUserId) + 1;
        }
        MutualFriendStats.Clear();
        foreach (FriendItem f in AllFriends.OrderByDescending(x => degreeMap.GetValueOrDefault(x.UserId)).ThenByDescending(x => x.IsFavorite).ThenBy(x => x.DisplayName))
        {
            if (!string.IsNullOrEmpty(q) && !f.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            int realDegree = degreeMap.GetValueOrDefault(f.UserId, f.SharedFriendsCount);
            MutualFriendStats.Add(new MutualFriendStatItem
            {
                UserId = f.UserId,
                DisplayName = f.DisplayName,
                TrustRank = f.TrustRankZh,
                TrustColorHex = f.TrustColorHex,
                WorldName = f.LocationDisplay,
                Status = f.Status,
                StatusColorHex = f.StatusColorHex,
                SharedRoomScore = Math.Max(1, realDegree)
            });
        }
    }

    // --- Interactive Commands ---
    [RelayCommand]
    public async Task LoadMoreFeedAsync()
    {
        bool wasOnLastPage = FeedPageIndex + 1 >= FeedTotalPagesDisplay;
        int prevTotalPages = FeedTotalPagesDisplay;
        int added = await LoadMoreFeedHistoryAsync();
        if (added > 0 && wasOnLastPage && FeedTotalPagesDisplay > prevTotalPages)
        {
            FeedPageIndex = Math.Min(FeedPageIndex + 1, FeedTotalPagesDisplay - 1);
        }
    }

    public async Task<int> LoadMoreFeedHistoryAsync()
    {
        if (!_config.IsConfigured || FeedLoading || FeedLoadingMore || !FeedHasMore || !string.IsNullOrWhiteSpace(FeedSearchQuery))
        {
            return 0;
        }
        var (oldest, sameTsCount) = Services.Batch1ImageProcessor.GetOldestFeedCreatedAtCursor(FeedEntries);
        if (string.IsNullOrEmpty(oldest))
        {
            FeedHasMore = false;
            return 0;
        }

        int epoch = Volatile.Read(ref _feedLookupEpoch);
        int pageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(FeedPageSize);
        string dateFrom = BuildFeedDateIsoBound(FeedDateFromApplied, isEndOfDay: false);
        string dateTo = BuildFeedDateIsoBound(FeedDateToApplied, isEndOfDay: true);
        List<string> vipList = FeedVipOnly ? CollectFeedVipUserIds() : new List<string>();
        if (FeedVipOnly && vipList.Count == 0)
        {
            FeedHasMore = false;
            return 0;
        }

        FeedLoadingMore = true;
        try
        {
            var existingKeys = new HashSet<string>(
                FeedEntries.Select(Services.Batch1ImageProcessor.BuildFeedRowDedupKey),
                StringComparer.Ordinal);
            int requestLimit = Math.Min(200, pageSize + Math.Min(sameTsCount, 80) + 1);
            List<FeedEntryItem> fetched = await _cloud.FetchCloudFeedPageAsync(_config, new FeedQueryRequest
            {
                Types = _selectedFeedTypes.ToArray(),
                VipList = vipList,
                Limit = requestLimit,
                DateFrom = dateFrom,
                DateTo = dateTo,
                BeforeCreatedAt = oldest,
                BeforeInclusive = true
            }, _lifeCts.Token);
            if (epoch != Volatile.Read(ref _feedLookupEpoch)) return 0;

            var newRows = new List<FeedEntryItem>();
            foreach (FeedEntryItem row in fetched)
            {
                string key = Services.Batch1ImageProcessor.BuildFeedRowDedupKey(row);
                if (existingKeys.Add(key)) newRows.Add(row);
            }

            if (newRows.Count == 0 && fetched.Count >= requestLimit)
            {
                requestLimit = Math.Min(200, pageSize + 1);
                fetched = await _cloud.FetchCloudFeedPageAsync(_config, new FeedQueryRequest
                {
                    Types = _selectedFeedTypes.ToArray(),
                    VipList = vipList,
                    Limit = requestLimit,
                    DateFrom = dateFrom,
                    DateTo = dateTo,
                    BeforeCreatedAt = oldest,
                    BeforeInclusive = false
                }, _lifeCts.Token);
                if (epoch != Volatile.Read(ref _feedLookupEpoch)) return 0;
                foreach (FeedEntryItem row in fetched)
                {
                    string key = Services.Batch1ImageProcessor.BuildFeedRowDedupKey(row);
                    if (existingKeys.Add(key)) newRows.Add(row);
                }
            }

            if (newRows.Count > 0)
            {
                bool hasExtraInBatch = newRows.Count > pageSize;
                List<FeedEntryItem> pageRows = hasExtraInBatch ? newRows.Take(pageSize).ToList() : newRows;
                foreach (FeedEntryItem r in pageRows) FeedEntries.Add(r);
                _feedHistoryExpanded = true;
                FeedHasMore = hasExtraInBatch || fetched.Count >= requestLimit;
                RebuildFilteredFeed();
                return pageRows.Count;
            }

            FeedHasMore = false;
            return 0;
        }
        catch (OperationCanceledException) { /* ignore */ return 0; }
        catch (Exception ex)
        {
            // Preserve FeedHasMore on transient errors so user can retry cleanly
            HandleCloudOrGeneralError(ex);
            return 0;
        }
        finally
        {
            if (epoch == Volatile.Read(ref _feedLookupEpoch))
            {
                FeedLoadingMore = false;
            }
        }
    }

    [RelayCommand]
    public async Task LoadMoreGameLogAsync()
    {
        GameLogLimit = Math.Min(500, GameLogLimit + 100);
        if (!_config.IsConfigured) return;
        IsLoading = true;
        try
        {
            var rows = await _cloud.FetchCloudGameLogAsync(_config, GameLogSearchQuery, GameLogTypeFilter, GameLogLimit, _lifeCts.Token);
            GameLogEntries.Clear();
            foreach (var r in rows) GameLogEntries.Add(r);
            RebuildFilteredGameLog();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task PrevSearchPageAsync()
    {
        if (SearchPageIndex <= 0) return;
        SearchPageIndex--;
        await ExecuteSearchPageAsync();
    }

    [RelayCommand]
    public async Task NextSearchPageAsync()
    {
        SearchPageIndex++;
        await ExecuteSearchPageAsync();
    }

    [RelayCommand]
    public async Task ExecuteSearchPageAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchQuery)) return;
        IsLoading = true;
        GlobalErrorMessage = string.Empty;
        try
        {
            var rows = await _cloud.SearchVrchatAsync(
                _config,
                SearchKind,
                SearchQuery,
                _lifeCts.Token,
                offset: SearchPageIndex * 24,
                sortByLastLogin: SearchUserSortByLastLogin,
                includeLabs: SearchWorldLabs,
                worldTag: SearchWorldCategory,
                avatarProvider: SearchAvatarProvider);
            SearchResults.Clear();
            foreach (var r in rows)
            {
                SearchResults.Add(r);
                if (!string.IsNullOrWhiteSpace(r.ThumbnailUrl))
                {
                    SearchResultCard cap = r;
                    _imageCache.LoadInto(cap.ThumbnailUrl, _config, bmp => cap.ThumbnailBitmap = bmp);
                }
            }
            OnPropertyChanged(nameof(HasSearchResults));
            OnPropertyChanged(nameof(CanSearchPrevPage));
            OnPropertyChanged(nameof(CanSearchNextPage));
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public void ClearSearch()
    {
        SearchQuery = string.Empty;
        SearchPageIndex = 0;
        SearchResults.Clear();
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(CanSearchPrevPage));
        OnPropertyChanged(nameof(CanSearchNextPage));
    }

    [RelayCommand]
    public void BulkUnfriendSelected()
    {
        var targets = FilteredFriendTable.Where(f => f.IsSelectedForBulk).ToList();
        if (targets.Count == 0)
        {
            GlobalStatusMessage = "请先勾选要解除好友关系的玩家";
            return;
        }
        RequestConfirmAction($"确认批量解除与 {targets.Count} 位玩家的好友关系？此操作不可撤销。", async () =>
        {
            int removed = 0;
            foreach (var f in targets)
            {
                if (await _cloud.UnfriendUserAsync(_config, f.UserId, _lifeCts.Token))
                {
                    AllFriends.Remove(f);
                    removed++;
                }
            }
            RebuildFriendSidebarGroups();
            RebuildFilteredFriendTable();
            GlobalStatusMessage = $"已完成批量处理：成功移出 {removed}/{targets.Count} 位好友";
        });
    }

    [RelayCommand]
    public async Task HideNotificationAsync(NotificationRowItem? notif)
    {
        if (notif == null) return;
        try
        {
            await _cloud.HideNotificationAsync(_config, notif.Id, _lifeCts.Token);
            Notifications.Remove(notif);
            RebuildFilteredNotifications();
            GlobalStatusMessage = "通知已隐藏";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public async Task DeleteModerationAsync(ModerationRowItem? row)
    {
        if (row == null) return;
        try
        {
            bool ok = await _cloud.DeleteModerationAsync(_config, row.TargetUserId, row.Type, _lifeCts.Token);
            if (ok)
            {
                ModerationEntries.Remove(row);
                RebuildFilteredModeration();
                GlobalStatusMessage = $"已撤销对 {row.TargetDisplayName} 的 {row.TypeLabelZh}";
            }
            else
            {
                GlobalErrorMessage = "撤销失败，请确认已登录 VRChat。";
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public void ClearModerationByType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return;
        var targets = ModerationEntries
            .Where(m => m.IsOwnedByMe && string.Equals(m.Type, type, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (targets.Count == 0)
        {
            GlobalStatusMessage = "当前类型下没有可撤销的记录";
            return;
        }
        RequestConfirmAction($"确认撤销全部 {targets.Count} 条「{targets[0].TypeLabelZh}」记录？", async () =>
        {
            int done = 0;
            foreach (var row in targets)
            {
                if (await _cloud.DeleteModerationAsync(_config, row.TargetUserId, row.Type, _lifeCts.Token))
                {
                    ModerationEntries.Remove(row);
                    done++;
                }
            }
            RebuildFilteredModeration();
            GlobalStatusMessage = $"已批量撤销 {done}/{targets.Count} 条记录";
        });
    }

    [RelayCommand]
    public async Task PrevActivityDateAsync()
    {
        SelectedActivityDate = SelectedActivityDate.AddDays(-1);
        await LoadActivityForSelectedDateAsync();
    }

    [RelayCommand]
    public async Task NextActivityDateAsync()
    {
        if (SelectedActivityDate.Date >= DateTimeOffset.Now.Date) return;
        SelectedActivityDate = SelectedActivityDate.AddDays(1);
        await LoadActivityForSelectedDateAsync();
    }

    [RelayCommand]
    public async Task LoadActivityForSelectedDateAsync()
    {
        if (!_config.IsConfigured) return;
        IsLoading = true;
        try
        {
            var slices = await _cloud.FetchTodayInstanceActivityAsync(_config, SelectedActivityDate, _lifeCts.Token);
            TodayActivitySlices.Clear();
            foreach (var s in slices) TodayActivitySlices.Add(s);
            RebuildChartsDerivedViews();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task SelectHotWorldAsync(HotWorldStatItem? world)
    {
        SelectedHotWorld = world;
        SelectedHotWorldVisitors.Clear();
        if (world == null || !_config.IsConfigured) return;
        try
        {
            var visitors = await _cloud.FetchHotWorldDetailAsync(_config, world.WorldId, HotWorldsDays, _lifeCts.Token);
            foreach (var v in visitors) SelectedHotWorldVisitors.Add(v);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public void CloseHotWorldDetail()
    {
        SelectedHotWorld = null;
        SelectedHotWorldVisitors.Clear();
    }

    [RelayCommand]
    public void InspectLatestScreenshotMetadata()
    {
        try
        {
            string photosDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "VRChat");
            if (!Directory.Exists(photosDir))
            {
                InspectedScreenshotPath = photosDir;
                InspectedScreenshotBitmap = null;
                InspectedScreenshotMetaJson = "未在本机检测到 VRChat 照片目录，请先在 VRChat 内截图后再重试。";
                return;
            }
            string? latest = Directory.EnumerateFiles(photosDir, "*.png", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (latest == null)
            {
                InspectedScreenshotPath = photosDir;
                InspectedScreenshotBitmap = null;
                InspectedScreenshotMetaJson = "照片目录内尚未找到 PNG 截图文件。";
                return;
            }
            InspectScreenshotFilePath(latest);
        }
        catch (Exception ex)
        {
            InspectedScreenshotMetaJson = $"读取失败：{ex.Message}";
        }
    }

    public void InspectScreenshotFilePath(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            InspectedScreenshotPath = path;
            byte[] bytes = File.ReadAllBytes(path);
            using (var ms = new MemoryStream(bytes))
            {
                InspectedScreenshotBitmap = new Bitmap(ms);
            }
            string? json = LightweightPngMetadataWriter.TryReadItxtDescription(bytes);
            InspectedScreenshotMetaJson = string.IsNullOrWhiteSpace(json)
                ? "该 PNG 尚未包含 VRCX v2 Description iTXt 元数据块。"
                : json;
        }
        catch (Exception ex)
        {
            InspectedScreenshotBitmap = null;
            InspectedScreenshotMetaJson = $"读取失败：{ex.Message}";
        }
    }

    [RelayCommand]
    public void ClearOscHistory()
    {
        OscMessages.Clear();
        OscPreviewText = string.Empty;
        GlobalStatusMessage = "已清空聊天记录";
    }

    [RelayCommand]
    public void ClearFeedDateFilter()
    {
        CancelPendingFeedSearchDebounce();
        FeedDateFromText = string.Empty;
        FeedDateToText = string.Empty;
        FeedDateFromApplied = string.Empty;
        FeedDateToApplied = string.Empty;
        FeedDateValidationError = string.Empty;
        _suppressFeedPageSliceRebuild = true;
        try { FeedPageIndex = 0; }
        finally { _suppressFeedPageSliceRebuild = false; }
        OnPropertyChanged(nameof(HasFeedDateFilter));
        OnPropertyChanged(nameof(FeedDateFilterCount));
        RebuildFilteredFeed();
        if (_config.IsConfigured && IsMainWorkspaceReady)
        {
            _ = LookupFeedTableAsync();
        }
    }

    public bool TryApplyFeedDateFilter()
    {
        string rawFrom = (FeedDateFromText ?? string.Empty).Trim();
        string rawTo = (FeedDateToText ?? string.Empty).Trim();
        string isoFrom = BuildFeedDateIsoBound(rawFrom, isEndOfDay: false);
        string isoTo = BuildFeedDateIsoBound(rawTo, isEndOfDay: true);

        if (!string.IsNullOrEmpty(rawFrom) && string.IsNullOrEmpty(isoFrom))
        {
            FeedDateValidationError = "起始日期格式无效，请使用 YYYY-MM-DD";
            return false;
        }
        if (!string.IsNullOrEmpty(rawTo) && string.IsNullOrEmpty(isoTo))
        {
            FeedDateValidationError = "结束日期格式无效，请使用 YYYY-MM-DD";
            return false;
        }
        if (!string.IsNullOrEmpty(isoFrom) && !string.IsNullOrEmpty(isoTo) &&
            string.CompareOrdinal(isoFrom, isoTo) > 0)
        {
            FeedDateValidationError = "起始日期不能晚于结束日期";
            return false;
        }

        CancelPendingFeedSearchDebounce();
        FeedDateValidationError = string.Empty;
        FeedDateFromApplied = rawFrom;
        FeedDateToApplied = rawTo;
        _suppressFeedPageSliceRebuild = true;
        try { FeedPageIndex = 0; }
        finally { _suppressFeedPageSliceRebuild = false; }
        OnPropertyChanged(nameof(HasFeedDateFilter));
        OnPropertyChanged(nameof(FeedDateFilterCount));
        RebuildFilteredFeed();
        if (_config.IsConfigured && IsMainWorkspaceReady)
        {
            _ = LookupFeedTableAsync();
        }
        return true;
    }

    [RelayCommand]
    public void ApplyFeedDateFilter() => _ = TryApplyFeedDateFilter();

    [RelayCommand]
    public void ResetMyAvatarsFilters()
    {
        AvatarVisibilityFilter = "all";
        AvatarPlatformFilter = "all";
        AvatarTagFilter = string.Empty;
        OnPropertyChanged(nameof(ActiveMyAvatarsFilterCount));
        OnPropertyChanged(nameof(HasActiveMyAvatarsFilters));
        RebuildFilteredMyAvatars();
    }

    [RelayCommand]
    public void DeleteGameLogRow(GameLogRowItem? row)
    {
        if (row == null || !row.CanDeleteRow) return;
        RequestConfirmAction($"确认从云端永久删除该条游戏日志（{row.TypeLabelZh}）？", async () =>
        {
            var (ok, err) = await _cloud.DeleteCloudGameLogRowAsync(_config, row, _lifeCts.Token);
            if (!ok)
            {
                GlobalErrorMessage = $"删除游戏日志失败：{(string.IsNullOrWhiteSpace(err) ? "云端未确认删除" : err)}";
                return;
            }
            GameLogEntries.Remove(row);
            RebuildFilteredGameLog();
            GlobalStatusMessage = "已从云端删除该条游戏日志";
        });
    }

    [RelayCommand]
    public void DeleteFriendLogRow(FriendLogRowItem? row)
    {
        if (row == null) return;
        RequestConfirmAction($"确认从云端永久删除「{row.DisplayName}」的该条好友日志？", async () =>
        {
            var (ok, err) = await _cloud.DeleteCloudFriendLogRowAsync(_config, row, _lifeCts.Token);
            if (!ok)
            {
                GlobalErrorMessage = $"删除好友日志失败：{(string.IsNullOrWhiteSpace(err) ? "云端未确认删除" : err)}";
                return;
            }
            FriendLogEntries.Remove(row);
            RebuildFilteredFriendLog();
            GlobalStatusMessage = "已从云端删除该条好友日志";
        });
    }

    [RelayCommand]
    public void UnfriendSingle(FriendItem? friend)
    {
        if (friend == null) return;
        RequestConfirmAction($"确认解除与「{friend.DisplayName}」的好友关系？", async () =>
        {
            bool ok = await _cloud.UnfriendUserAsync(_config, friend.UserId, _lifeCts.Token);
            if (ok)
            {
                AllFriends.Remove(friend);
                RebuildFriendSidebarGroups();
                RebuildFilteredFriendTable();
                GlobalStatusMessage = $"已解除好友：{friend.DisplayName}";
            }
            else
            {
                GlobalErrorMessage = "解除好友失败，请确认已登录 VRChat。";
            }
        });
    }

    [RelayCommand]
    public async Task AddBlacklistUserAsync()
    {
        string id = (BlacklistAddUserId ?? string.Empty).Trim();
        try
        {
            var (ok, message, created) = await _cloud.AddPlayerModerationAsync(_config, id, "block", CurrentUser?.UserId, _lifeCts.Token);
            if (!ok || created == null)
            {
                GlobalErrorMessage = message;
                return;
            }
            ModerationEntries.Insert(0, created);
            BlacklistAddUserId = string.Empty;
            RebuildFilteredModeration();
            GlobalStatusMessage = $"已屏蔽用户：{created.TargetDisplayName}";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public void ClearAllBlacklist()
    {
        var blocks = ModerationEntries.Where(m => m.IsOwnedByMe && string.Equals(m.Type, "block", StringComparison.OrdinalIgnoreCase)).ToList();
        if (blocks.Count == 0)
        {
            GlobalStatusMessage = "黑名单当前为空";
            return;
        }
        RequestConfirmAction($"确认清空黑名单中全部 {blocks.Count} 位已屏蔽用户？", async () =>
        {
            int cleared = 0;
            foreach (var b in blocks)
            {
                if (await _cloud.DeleteModerationAsync(_config, b.TargetUserId, "block", _lifeCts.Token))
                {
                    ModerationEntries.Remove(b);
                    cleared++;
                }
            }
            RebuildFilteredModeration();
            GlobalStatusMessage = $"已解除 {cleared}/{blocks.Count} 位用户的屏蔽";
        });
    }

    [RelayCommand]
    public void OpenProjectRepository()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://github.com/vrcx-team/VRCX",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            HandleCloudOrGeneralError(ex);
        }
    }

    [RelayCommand]
    public void OpenToolFromSettings(string? toolKey)
    {
        if (string.IsNullOrWhiteSpace(toolKey)) return;
        ActiveNavKey = "gallery_tools";
        _ = OpenToolByKeyAsync(toolKey);
    }

    public List<FavoriteGroupChoiceItem> GetLocalFavoriteGroupsForTarget(string kind, string targetId)
    {
        string cat = kind is "world" or "avatar" ? kind : "friend";
        string localPrefix = Services.Batch1ImageProcessor.GetLocalFavoriteBucketPrefix(cat);
        var result = new List<FavoriteGroupChoiceItem>();
        foreach (var kv in _localFavoriteBuckets
            .Where(k => k.Key.StartsWith(localPrefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k.Key))
        {
            string grpName = kv.Key[localPrefix.Length..];
            bool hasTarget = !string.IsNullOrWhiteSpace(targetId) &&
                             kv.Value.Any(x => string.Equals(x.TargetId, targetId, StringComparison.OrdinalIgnoreCase) ||
                                               string.Equals(x.Id, targetId, StringComparison.OrdinalIgnoreCase));
            result.Add(new FavoriteGroupChoiceItem
            {
                GroupKey = grpName,
                DisplayName = grpName,
                IsLocal = true,
                MaxCount = 999,
                CurrentCount = kv.Value.Count,
                IsChecked = hasTarget
            });
        }

        if (result.Count == 0)
        {
            string defaultName = cat switch
            {
                "world" => "常用世界",
                "avatar" => "常用模型",
                _ => "常用好友"
            };
            result.Add(new FavoriteGroupChoiceItem
            {
                GroupKey = defaultName,
                DisplayName = defaultName,
                IsLocal = true,
                MaxCount = 999,
                CurrentCount = 0,
                IsChecked = false
            });
        }
        return result;
    }

    public void UpdateLocalFavoriteBucketItem(string kind, string targetId, string displayName, string groupName, bool add)
    {
        string cat = Services.Batch1ImageProcessor.NormalizeLocalFavoriteCategory(kind);
        string cleanGroup = string.IsNullOrWhiteSpace(groupName) ? "默认分组" : groupName.Trim();
        string bucketKey = Services.Batch1ImageProcessor.BuildLocalFavoriteBucketKey(cat, cleanGroup);
        if (!_localFavoriteBuckets.TryGetValue(bucketKey, out var list))
        {
            if (!add) return;
            list = new List<FavoriteCardItem>();
            _localFavoriteBuckets[bucketKey] = list;
        }
        if (add)
        {
            if (!list.Any(x => string.Equals(x.TargetId, targetId, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(x.Id, targetId, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(new FavoriteCardItem
                {
                    Id = targetId,
                    TargetId = targetId,
                    Category = cat,
                    GroupName = cleanGroup,
                    IsLocal = true,
                    Name = string.IsNullOrWhiteSpace(displayName) ? targetId : displayName
                });
            }
        }
        else
        {
            list.RemoveAll(x => string.Equals(x.TargetId, targetId, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(x.Id, targetId, StringComparison.OrdinalIgnoreCase));
        }
        SaveUiPreferencesQuietly();
        ApplyLocalAndRemoteFavoriteFlags(AllFriends);
        RebuildFriendSidebarGroups();
        RebuildFavoritesSplitView();
    }
}
