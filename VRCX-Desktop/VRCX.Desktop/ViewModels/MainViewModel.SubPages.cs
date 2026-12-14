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
using VRCX.Desktop.Services;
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

    // --- 1. Friends Locations (1:1 Web FriendsLocations.vue + FriendsLocationsCard.vue: 4-Col Full-Width Grid + World BG + Grouping) ---
    public ObservableCollection<FriendItem> FilteredLocationFriends { get; } = new();
    public ObservableCollection<WorldLocationGroup> SameInstanceWorldGroups { get; } = new();
    public ObservableCollection<FriendsLocationFavoriteGroup> FavoriteLocationGroups { get; } = new();
    private readonly HashSet<string> _collapsedFavLocationGroups = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasMeasuredFriendsLocationViewport;
    private int _favoriteGroupCatalogFetchInFlight;

    [ObservableProperty] private string _friendsLocationSegment = "online"; // online | favorite | same-instance | active | offline
    [ObservableProperty] private string _friendsLocationSearch = string.Empty;
    [ObservableProperty] private bool _friendsLocationShowSameInstance;
    [ObservableProperty] private bool _friendsLocationShowCosmetics = true;
    [ObservableProperty] private double _friendsLocationCardScale = 100;   // 60..100 (%)
    [ObservableProperty] private double _friendsLocationCardSpacing = 100; // 25..100 (%)
    [ObservableProperty] private double _friendsLocationViewportWidth = 920;

    private Services.Batch1ImageProcessor.FriendsLocationCardLayoutMetrics CurrentFriendCardLayout =>
        Services.Batch1ImageProcessor.ComputeFriendsLocationCardLayoutMetrics(FriendsLocationCardScale, ShowLocationRowOnFriendCard);

    public int FriendsLocationColumns => Services.Batch1ImageProcessor.ComputeFriendsLocationGridMetrics(
        FriendsLocationViewportWidth, FriendsLocationCardScale, FriendsLocationCardSpacing).Columns;
    public double FriendsLocationCardGap => Services.Batch1ImageProcessor.ComputeFriendsLocationGridMetrics(
        FriendsLocationViewportWidth, FriendsLocationCardScale, FriendsLocationCardSpacing).Gap;
    public double FriendsLocationCardWidth => Services.Batch1ImageProcessor.ComputeFriendsLocationGridMetrics(
        FriendsLocationViewportWidth, FriendsLocationCardScale, FriendsLocationCardSpacing).CardWidth;
    public double FriendsLocationCardMinHeight => CurrentFriendCardLayout.CardMinHeight;
    public Thickness FriendsLocationCardContentMargin
    {
        get
        {
            var m = CurrentFriendCardLayout;
            return new Thickness(m.PaddingH, m.PaddingV, m.PaddingH, m.PaddingV);
        }
    }
    public Thickness FriendsLocationHeaderMargin
    {
        get
        {
            var m = CurrentFriendCardLayout;
            return new Thickness(0, 0, m.HeaderRightClearance, m.HeaderBottomGap);
        }
    }
    public Thickness FriendsLocationDotMargin
    {
        get
        {
            double d = CurrentFriendCardLayout.DotMargin;
            return new Thickness(0, d, d, 0);
        }
    }
    public double FriendsLocationBodySpacing => CurrentFriendCardLayout.BodySpacing;
    public double FriendsLocationRowMinHeight => CurrentFriendCardLayout.RowMinHeight;
    public Thickness FriendsLocationCardMargin
    {
        get
        {
            double g = FriendsLocationCardGap;
            return new Thickness(0, 0, g, g);
        }
    }
    public Thickness FriendsLocationGridNegativeMargin
    {
        get
        {
            double g = FriendsLocationCardGap;
            return new Thickness(0, 0, -g, 0);
        }
    }
    public double FriendsLocationScaleRatio => CurrentFriendCardLayout.ScaleRatio;
    public double FriendsLocationAvatarSize => CurrentFriendCardLayout.AvatarSize;
    public double FriendsLocationDotSize => CurrentFriendCardLayout.DotSize;
    public double FriendsLocationNameFontSize => CurrentFriendCardLayout.NameFontSize;
    public double FriendsLocationMetaFontSize => CurrentFriendCardLayout.MetaFontSize;

    public bool IsFriendsLocationSameInstanceSegment =>
        string.IsNullOrWhiteSpace(FriendsLocationSearch) &&
        string.Equals(FriendsLocationSegment, "same-instance", StringComparison.OrdinalIgnoreCase);
    public bool IsFriendsLocationFavoriteGroupedView =>
        string.IsNullOrWhiteSpace(FriendsLocationSearch) &&
        string.Equals(FriendsLocationSegment, "favorite", StringComparison.OrdinalIgnoreCase) &&
        FavoriteLocationGroups.Count > 0;
    public bool IsFriendsLocationFlatGridView =>
        !IsFriendsLocationSameInstanceSegment && !IsFriendsLocationFavoriteGroupedView;
    public bool ShowLocationRowOnFriendCard =>
        !string.Equals(FriendsLocationSegment, "active", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(FriendsLocationSegment, "offline", StringComparison.OrdinalIgnoreCase);
    public bool HasAnyLocationFriendsResult =>
        IsFriendsLocationSameInstanceSegment
            ? SameInstanceWorldGroups.Count > 0
            : (IsFriendsLocationFavoriteGroupedView ? FavoriteLocationGroups.Count > 0 : FilteredLocationFriends.Count > 0);

    public void UpdateFriendsLocationViewportWidth(double width)
    {
        if (width < 120) return;
        if (_hasMeasuredFriendsLocationViewport && Math.Abs(width - FriendsLocationViewportWidth) < 0.5) return;
        _hasMeasuredFriendsLocationViewport = true;
        FriendsLocationViewportWidth = width;
    }

    private void NotifyFriendsLocationGridMetrics()
    {
        OnPropertyChanged(nameof(FriendsLocationColumns));
        OnPropertyChanged(nameof(FriendsLocationCardGap));
        OnPropertyChanged(nameof(FriendsLocationCardWidth));
        OnPropertyChanged(nameof(FriendsLocationCardMinHeight));
        OnPropertyChanged(nameof(FriendsLocationCardContentMargin));
        OnPropertyChanged(nameof(FriendsLocationHeaderMargin));
        OnPropertyChanged(nameof(FriendsLocationDotMargin));
        OnPropertyChanged(nameof(FriendsLocationBodySpacing));
        OnPropertyChanged(nameof(FriendsLocationRowMinHeight));
        OnPropertyChanged(nameof(FriendsLocationCardMargin));
        OnPropertyChanged(nameof(FriendsLocationGridNegativeMargin));
        OnPropertyChanged(nameof(FriendsLocationScaleRatio));
        OnPropertyChanged(nameof(FriendsLocationAvatarSize));
        OnPropertyChanged(nameof(FriendsLocationDotSize));
        OnPropertyChanged(nameof(FriendsLocationNameFontSize));
        OnPropertyChanged(nameof(FriendsLocationMetaFontSize));
    }

    private void NotifyFriendsLocationViewModes()
    {
        OnPropertyChanged(nameof(IsFriendsLocationSameInstanceSegment));
        OnPropertyChanged(nameof(IsFriendsLocationFavoriteGroupedView));
        OnPropertyChanged(nameof(IsFriendsLocationFlatGridView));
        OnPropertyChanged(nameof(ShowLocationRowOnFriendCard));
        OnPropertyChanged(nameof(FriendsLocationCardMinHeight));
        OnPropertyChanged(nameof(HasAnyLocationFriendsResult));
    }

    partial void OnFriendsLocationSegmentChanged(string value)
    {
        RebuildLocationFriends();
        if (string.Equals(value, "favorite", StringComparison.OrdinalIgnoreCase) &&
            _onlineFavoriteGroupsCatalog.Count == 0 &&
            _config.IsConfigured &&
            IsMainWorkspaceReady)
        {
            _ = EnsureFavoriteGroupCatalogHydratedAsync();
        }
    }
    partial void OnFriendsLocationSearchChanged(string value) => RebuildLocationFriends();
    partial void OnFriendsLocationShowSameInstanceChanged(bool value)
    {
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
        if (!value && string.Equals(FriendsLocationSegment, "same-instance", StringComparison.OrdinalIgnoreCase))
        {
            FriendsLocationSegment = "online";
            return;
        }
        RebuildLocationFriends();
    }
    partial void OnFriendsLocationShowCosmeticsChanged(bool value)
    {
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
    }
    partial void OnFriendsLocationCardScaleChanged(double value)
    {
        NotifyFriendsLocationGridMetrics();
        if (!_isHydratingConfig) ScheduleDebouncedUiSave();
    }
    partial void OnFriendsLocationCardSpacingChanged(double value)
    {
        NotifyFriendsLocationGridMetrics();
        if (!_isHydratingConfig) ScheduleDebouncedUiSave();
    }
    partial void OnFriendsLocationViewportWidthChanged(double value) => NotifyFriendsLocationGridMetrics();

    private async Task EnsureFavoriteGroupCatalogHydratedAsync()
    {
        if (Interlocked.CompareExchange(ref _favoriteGroupCatalogFetchInFlight, 1, 0) != 0) return;
        try
        {
            var online = await _cloud.FetchOnlineFavoritesBundleAsync(_config, _lifeCts.Token).ConfigureAwait(false);
            if (!online.OnlineLoadSucceeded) return;
            Dispatcher.UIThread.Post(() =>
            {
                _onlineFavoriteGroupsCatalog.Clear();
                _onlineFavoriteGroupsCatalog.AddRange(online.Groups);
                foreach (FavoriteCardItem item in online.Items)
                {
                    if (item.IsFriend && !string.IsNullOrWhiteSpace(item.TargetId))
                    {
                        _friendFavoriteIds[item.TargetId] = item.Id;
                        if (!string.IsNullOrWhiteSpace(item.GroupName))
                        {
                            _friendFavoriteGroups[item.TargetId] = item.GroupName.Trim();
                        }
                    }
                }
                _hasLoadedRemoteFavorites = true;
                ApplyLocalAndRemoteFavoriteFlags(AllFriends);
                RebuildLocationFriends();
            });
        }
        catch { /* non-fatal */ }
        finally
        {
            Interlocked.Exchange(ref _favoriteGroupCatalogFetchInFlight, 0);
        }
    }

    public void ToggleFavoriteLocationGroupCollapse(FriendsLocationFavoriteGroup? group)
    {
        if (group == null) return;
        group.IsCollapsed = !group.IsCollapsed;
        if (group.IsCollapsed) _collapsedFavLocationGroups.Add(group.GroupKey);
        else _collapsedFavLocationGroups.Remove(group.GroupKey);
    }

    private void EnsureLocationCardWorldBackgroundsLoaded(IEnumerable<FriendItem> friends)
    {
        foreach (FriendItem f in friends)
        {
            if (!f.IsOnline) continue;
            string bgWid = f.EffectiveBackgroundWorldId;
            if (string.IsNullOrWhiteSpace(bgWid)) continue;
            if (string.IsNullOrWhiteSpace(f.WorldThumbnailUrl) &&
                _cloud.TryGetCachedWorldThumbnailUrl(bgWid, out string cachedThumb))
            {
                f.WorldThumbnailUrl = cachedThumb;
            }
            if (f.WorldBackgroundBitmap == null && !string.IsNullOrWhiteSpace(f.WorldThumbnailUrl))
            {
                FriendItem cap = f;
                _imageCache.LoadInto(cap.WorldThumbnailUrl, _config, bmp => cap.WorldBackgroundBitmap = bmp);
            }
        }
    }

    public void RebuildLocationFriends()
    {
        string q = (FriendsLocationSearch ?? string.Empty).Trim();
        FilteredLocationFriends.Clear();
        SameInstanceWorldGroups.Clear();
        FavoriteLocationGroups.Clear();

        static bool MatchesLocationQuery(FriendItem f, string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            return (f.DisplayName ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   (f.WorldName ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   (f.LocationDisplay ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   (f.StatusDescription ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   (f.Location ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        // Compute multi-friend same-instance groups (1:1 Web `friendsInSameInstance` — instances with >=2 friends or matching current user instance)
        var onlineFriends = AllFriends.Where(f => f.IsOnline).ToList();
        var instanceBuckets = new Dictionary<string, List<FriendItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (FriendItem f in onlineFriends)
        {
            if (!f.IsRealWorldLocation) continue;
            if (!instanceBuckets.TryGetValue(f.Location, out List<FriendItem>? bucket))
            {
                bucket = new List<FriendItem>();
                instanceBuckets[f.Location] = bucket;
            }
            bucket.Add(f);
        }
        var sameInstanceFriendIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var orderedSameInstances = instanceBuckets
            .Where(kv => kv.Value.Count >= 2 ||
                         (!string.IsNullOrWhiteSpace(CurrentInstanceLocation) &&
                          string.Equals(kv.Key, CurrentInstanceLocation, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(kv => kv.Value.Count)
            .ThenBy(kv => kv.Value[0].WorldName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var kv in orderedSameInstances)
        {
            foreach (FriendItem f in kv.Value) sameInstanceFriendIds.Add(f.UserId);
        }

        if (!string.IsNullOrEmpty(q))
        {
            // 1:1 Web FriendsLocations.vue: search spans ALL categories (favorites + online + active + offline), deduplicated
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FriendItem f in AllFriends)
            {
                if (!seen.Add(f.UserId)) continue;
                if (MatchesLocationQuery(f, q)) FilteredLocationFriends.Add(f);
            }
            EnsureLocationCardWorldBackgroundsLoaded(FilteredLocationFriends);
            NotifyFriendsLocationViewModes();
            return;
        }

        if (string.Equals(FriendsLocationSegment, "same-instance", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var kv in orderedSameInstances)
            {
                FriendItem first = kv.Value[0];
                var grp = new WorldLocationGroup
                {
                    Location = kv.Key,
                    WorldId = first.ParsedLocation.WorldId ?? first.WorldId,
                    WorldName = !string.IsNullOrWhiteSpace(first.WorldName) ? first.WorldName : first.LocationDisplay,
                    WorldDisplayTitle = first.LocationDisplay,
                    InstanceLabel = string.IsNullOrWhiteSpace(first.ParsedLocation.InstanceName) ? "" : "#" + first.ParsedLocation.InstanceName,
                    RegionCode = first.RegionCode,
                    RegionColorHex = first.RegionColorHex
                };
                foreach (FriendItem f in kv.Value)
                {
                    grp.Friends.Add(f);
                    FilteredLocationFriends.Add(f);
                }
                SameInstanceWorldGroups.Add(grp);
            }
            EnsureLocationCardWorldBackgroundsLoaded(FilteredLocationFriends);
            NotifyFriendsLocationViewModes();
            return;
        }

        if (string.Equals(FriendsLocationSegment, "favorite", StringComparison.OrdinalIgnoreCase))
        {
            // 1:1 Web FriendsLocations.vue (L420-460): merge remote VRChat friend favorite groups AND local friend favorite groups;
            // a friend belonging to both a remote group and a local group appears under each respective collapsible section.
            var onlineById = onlineFriends.ToDictionary(f => f.UserId, StringComparer.OrdinalIgnoreCase);
            var favOnline = onlineFriends.Where(f => f.IsFavorite).ToList();
            foreach (FriendItem f in favOnline) FilteredLocationFriends.Add(f);

            var groupedBuckets = new Dictionary<string, (string Label, int SortOrder, List<FriendItem> Members)>(StringComparer.OrdinalIgnoreCase);

            void AddToSection(string key, string label, int sortOrder, FriendItem member)
            {
                if (!groupedBuckets.TryGetValue(key, out var entry))
                {
                    entry = (label, sortOrder, new List<FriendItem>());
                    groupedBuckets[key] = entry;
                }
                if (!entry.Members.Any(x => string.Equals(x.UserId, member.UserId, StringComparison.OrdinalIgnoreCase)))
                {
                    entry.Members.Add(member);
                }
            }

            // 1) Remote VRChat favorite groups (`group_0`, `group_1`, `group_2`, ...)
            var assignedToAnyGroup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FriendItem f in favOnline)
            {
                string rawKey = !string.IsNullOrWhiteSpace(f.FavoriteGroup)
                    ? f.FavoriteGroup.Trim()
                    : (_friendFavoriteGroups.TryGetValue(f.UserId, out string? mapped) ? mapped : string.Empty);
                if (!string.IsNullOrWhiteSpace(rawKey))
                {
                    AddToSection("remote:" + rawKey, ResolveFavoriteGroupDisplayName(rawKey), 0, f);
                    assignedToAnyGroup.Add(f.UserId);
                }
            }

            // 2) Local friend favorite buckets (`local:friend:<groupName>`)
            const string localFriendPrefix = "local:friend:";
            foreach (var kv in _localFavoriteBuckets.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!kv.Key.StartsWith(localFriendPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                string localGroupName = kv.Key[localFriendPrefix.Length..].Trim();
                if (string.IsNullOrEmpty(localGroupName)) localGroupName = "默认分组";
                foreach (FavoriteCardItem card in kv.Value)
                {
                    if (string.IsNullOrWhiteSpace(card.TargetId)) continue;
                    if (onlineById.TryGetValue(card.TargetId, out FriendItem? onlineFriend))
                    {
                        AddToSection("local:" + localGroupName, $"{localGroupName}（本地）", 1, onlineFriend);
                        assignedToAnyGroup.Add(onlineFriend.UserId);
                    }
                }
            }

            // 3) Fallback bucket for any favorite online friend lacking explicit group tag
            foreach (FriendItem f in favOnline)
            {
                if (!assignedToAnyGroup.Contains(f.UserId))
                {
                    AddToSection("default:fav", "常用收藏", 2, f);
                }
            }

            foreach (var kv in groupedBuckets
                         .OrderBy(x => x.Value.SortOrder)
                         .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                var section = new FriendsLocationFavoriteGroup
                {
                    GroupKey = kv.Key,
                    Label = kv.Value.Label,
                    IsCollapsed = _collapsedFavLocationGroups.Contains(kv.Key)
                };
                foreach (FriendItem f in kv.Value.Members) section.Friends.Add(f);
                FavoriteLocationGroups.Add(section);
            }

            EnsureLocationCardWorldBackgroundsLoaded(FilteredLocationFriends);
            NotifyFriendsLocationViewModes();
            return;
        }

        if (string.Equals(FriendsLocationSegment, "active", StringComparison.OrdinalIgnoreCase))
        {
            foreach (FriendItem f in AllFriends.Where(f => f.IsActiveWeb)) FilteredLocationFriends.Add(f);
            NotifyFriendsLocationViewModes();
            return;
        }

        if (string.Equals(FriendsLocationSegment, "offline", StringComparison.OrdinalIgnoreCase))
        {
            foreach (FriendItem f in AllFriends.Where(f => !f.IsOnline && !f.IsActiveWeb)) FilteredLocationFriends.Add(f);
            NotifyFriendsLocationViewModes();
            return;
        }

        // Default "online" segment (1:1 Web FriendsLocations.vue:491-512):
        // when `showSameInstance == false`, place same-instance friends first followed by remaining online friends;
        // when `showSameInstance == true`, exclude same-instance friends from "online" since they have their own tab.
        var addedOnline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!FriendsLocationShowSameInstance)
        {
            foreach (var kv in orderedSameInstances)
            {
                foreach (FriendItem f in kv.Value)
                {
                    if (addedOnline.Add(f.UserId)) FilteredLocationFriends.Add(f);
                }
            }
        }
        foreach (FriendItem f in onlineFriends)
        {
            if (FriendsLocationShowSameInstance && sameInstanceFriendIds.Contains(f.UserId)) continue;
            if (addedOnline.Add(f.UserId)) FilteredLocationFriends.Add(f);
        }
        EnsureLocationCardWorldBackgroundsLoaded(FilteredLocationFriends);
        NotifyFriendsLocationViewModes();
    }

    private string ResolveFavoriteGroupDisplayName(string rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return "收藏好友";
        FavoriteGroupSummary? match = _onlineFavoriteGroupsCatalog.FirstOrDefault(
            g => string.Equals(g.Category, "friend", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(g.GroupName, rawKey, StringComparison.OrdinalIgnoreCase));
        if (match != null && !string.IsNullOrWhiteSpace(match.DisplayName)) return match.DisplayName;
        return rawKey switch
        {
            "group_0" => "好友分组 1",
            "group_1" => "好友分组 2",
            "group_2" => "好友分组 3",
            _ => rawKey
        };
    }

    // --- Shared 1:1 Pagination Controllers & Auto-Fill Viewport Row Height Metrics ---
    public HistoryTablePaginationController FeedPagination { get; private set; } = null!;
    public HistoryTablePaginationController GameLogPagination { get; private set; } = null!;

    private bool _hasMeasuredFeedTableViewport;
    private bool _hasMeasuredGameLogTableViewport;
    [ObservableProperty] private double _feedTableViewportHeight = 708;
    [ObservableProperty] private double _gameLogTableViewportHeight = 708;

    public double FeedAutoFillHeaderHeight => Services.Batch1ImageProcessor.ComputeAutoFillTableMetrics(
        FeedTableViewportHeight, FeedPageSize, TableDensity).HeaderHeight;
    public double FeedAutoFillRowHeight => Services.Batch1ImageProcessor.ComputeAutoFillTableMetrics(
        FeedTableViewportHeight, FeedPageSize, TableDensity).RowHeight;
    public double FeedAutoFillFontSize => Services.Batch1ImageProcessor.ComputeAutoFillTableMetrics(
        FeedTableViewportHeight, FeedPageSize, TableDensity).CellFontSize;

    public double GameLogAutoFillHeaderHeight => Services.Batch1ImageProcessor.ComputeAutoFillTableMetrics(
        GameLogTableViewportHeight, GameLogPageSize, TableDensity).HeaderHeight;
    public double GameLogAutoFillRowHeight => Services.Batch1ImageProcessor.ComputeAutoFillTableMetrics(
        GameLogTableViewportHeight, GameLogPageSize, TableDensity).RowHeight;
    public double GameLogAutoFillFontSize => Services.Batch1ImageProcessor.ComputeAutoFillTableMetrics(
        GameLogTableViewportHeight, GameLogPageSize, TableDensity).CellFontSize;

    public void UpdateFeedTableViewportHeight(double height)
    {
        if (height < 120) return;
        if (_hasMeasuredFeedTableViewport && Math.Abs(height - FeedTableViewportHeight) < 0.5) return;
        _hasMeasuredFeedTableViewport = true;
        FeedTableViewportHeight = height;
    }

    public void UpdateGameLogTableViewportHeight(double height)
    {
        if (height < 120) return;
        if (_hasMeasuredGameLogTableViewport && Math.Abs(height - GameLogTableViewportHeight) < 0.5) return;
        _hasMeasuredGameLogTableViewport = true;
        GameLogTableViewportHeight = height;
    }

    partial void OnFeedTableViewportHeightChanged(double value) => NotifyAutoFillTableMetrics();
    partial void OnGameLogTableViewportHeightChanged(double value) => NotifyAutoFillTableMetrics();

    private void NotifyAutoFillTableMetrics()
    {
        OnPropertyChanged(nameof(FeedAutoFillHeaderHeight));
        OnPropertyChanged(nameof(FeedAutoFillRowHeight));
        OnPropertyChanged(nameof(FeedAutoFillFontSize));
        OnPropertyChanged(nameof(GameLogAutoFillHeaderHeight));
        OnPropertyChanged(nameof(GameLogAutoFillRowHeight));
        OnPropertyChanged(nameof(GameLogAutoFillFontSize));
    }

    private void InitializePaginationControllers()
    {
        FeedPagination = new HistoryTablePaginationController(
            scope: "feed",
            fetchDatesAsync: (scope, tz, month, ct) => _cloud.FetchHistoryDatesAsync(_config, scope, tz, month, ct),
            onPageSizeChangedAsync: size =>
            {
                if (FeedPageSize != size) FeedPageSize = size;
                return Task.CompletedTask;
            },
            onPageIndexChangedAsync: idx =>
            {
                if (FeedPageIndex != idx) FeedPageIndex = idx;
                return Task.CompletedTask;
            },
            onLoadMoreForNextPageAsync: async () =>
            {
                int added = await LoadMoreFeedHistoryAsync();
                return added > 0;
            },
            onDateSelectionChangedAsync: async (_, _, _, _) =>
            {
                if (_config.IsConfigured && IsMainWorkspaceReady)
                {
                    await LookupFeedTableAsync();
                }
            },
            allowAllMode: true,
            defaultMode: "day",
            getLifetimeToken: SnapshotLifeToken);
        FeedPagination.SetPageSizeSilently(FeedPageSize);

        GameLogPagination = new HistoryTablePaginationController(
            scope: "gamelog",
            fetchDatesAsync: (scope, tz, month, ct) => _cloud.FetchHistoryDatesAsync(_config, scope, tz, month, ct),
            onPageSizeChangedAsync: size =>
            {
                if (GameLogPageSize != size) GameLogPageSize = size;
                return Task.CompletedTask;
            },
            onPageIndexChangedAsync: idx =>
            {
                if (GameLogPageIndex != idx) GameLogPageIndex = idx;
                return Task.CompletedTask;
            },
            onLoadMoreForNextPageAsync: async () =>
            {
                int added = await LoadMoreGameLogHistoryAsync();
                return added > 0;
            },
            onDateSelectionChangedAsync: async (_, _, _, _) =>
            {
                if (_config.IsConfigured && IsMainWorkspaceReady && IsGameLogTableMode)
                {
                    await LookupGameLogTableAsync();
                }
            },
            allowAllMode: true,
            defaultMode: "day",
            getLifetimeToken: SnapshotLifeToken);
        GameLogPagination.SetPageSizeSilently(GameLogPageSize);
    }

    // --- 2. Feed (1:1 Web Feed.vue + useFeedStore: PageSize=20, limit=pageSize+1, HistoryDateNavigator, Auto-Fill Row Height, In-Row Expand) ---
    public ObservableCollection<FeedEntryItem> FilteredFeedEntries { get; } = new();
    public ObservableCollection<FeedEntryItem> PagedFeedEntries { get; } = new();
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
    public int FeedDateFilterCount => HasFeedDateFilter ? 1 : 0;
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
    public bool HasFeedEntries => PagedFeedEntries.Count > 0;

    partial void OnFeedPageSizeChanged(int value)
    {
        int normalized = Services.Batch1ImageProcessor.NormalizeFeedPageSize(value);
        if (normalized != value)
        {
            FeedPageSize = normalized;
            return;
        }
        FeedPagination?.SetPageSizeSilently(normalized);
        FeedPageIndex = 0;
        NotifyAutoFillTableMetrics();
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
        OnPropertyChanged(nameof(HasFeedEntries));
        OnPropertyChanged(nameof(FeedEmptyStateText));
        FeedPagination?.SyncPaginationSnapshot(
            FilteredFeedEntries.Count,
            FeedPageIndex,
            FeedHasMore,
            FeedLoading,
            FeedLoadingMore,
            isSearchActive: !string.IsNullOrWhiteSpace(FeedSearchQuery),
            useCustomDateRange: HasFeedDateFilter);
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
        bool isSearch = !string.IsNullOrEmpty(search);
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

        long sessionEpoch = CurrentSwrSessionEpoch;
        string swrScope = CurrentSwrScopeKey;
        bool canUseDefaultFeedCache = !isSearch && !FeedVipOnly && _selectedFeedTypes.Count == 0 &&
                                      !HasFeedDateFilter && string.IsNullOrEmpty(FeedPagination?.ActiveDateFromIso) &&
                                      string.IsNullOrEmpty(FeedPagination?.ActiveDateToIso);
        string feedCacheKey = $"feed_default_{pageSize}";
        string? hydratedFeedHash = null;
        if (canUseDefaultFeedCache && !string.IsNullOrEmpty(swrScope) && FeedEntries.Count == 0 &&
            _swrCache.TryRead<SwrFeedPageSnapshot>(swrScope, feedCacheKey, out var cachedFeed, out string cHash) &&
            cachedFeed != null && cachedFeed.Rows.Count > 0)
        {
            hydratedFeedHash = cHash;
            foreach (FeedEntryItem row in cachedFeed.Rows) FeedEntries.Add(row);
            _feedLoadedFromCloud = true;
            _feedLastLookupWasServerSearch = false;
            _suppressFeedPageSliceRebuild = true;
            try { FeedPageIndex = 0; }
            finally { _suppressFeedPageSliceRebuild = false; }
            FeedHasMore = cachedFeed.HasMore;
            RebuildFilteredFeed();
        }

        FeedLoading = hydratedFeedHash == null;
        IsLoading = hydratedFeedHash == null;
        try
        {
            if (!isSearch && !HasFeedDateFilter && FeedPagination != null && FeedPagination.DateNavEnabled)
            {
                await FeedPagination.EnsureInitializedAsync(_lifeCts.Token);
                if (epoch != Volatile.Read(ref _feedLookupEpoch)) return;
            }

            string dateFrom = HasFeedDateFilter
                ? BuildFeedDateIsoBound(FeedDateFromApplied, isEndOfDay: false)
                : (isSearch ? string.Empty : (FeedPagination?.ActiveDateFromIso ?? string.Empty));
            string dateTo = HasFeedDateFilter
                ? BuildFeedDateIsoBound(FeedDateToApplied, isEndOfDay: true)
                : (isSearch ? string.Empty : (FeedPagination?.ActiveDateToIso ?? string.Empty));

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
            if (epoch != Volatile.Read(ref _feedLookupEpoch) || CurrentSwrSessionEpoch != sessionEpoch || !IsCloudAuthenticated) return;

            bool hasMore = !isSearch && (raw.Count > pageSize || (pageSize >= 200 && raw.Count >= requestLimit));
            List<FeedEntryItem> finalRows = (!isSearch && raw.Count > pageSize) ? raw.Take(pageSize).ToList() : raw;

            bool isDefaultUnfilteredResult = !isSearch && !FeedVipOnly && _selectedFeedTypes.Count == 0 &&
                                             string.IsNullOrEmpty(dateFrom) && string.IsNullOrEmpty(dateTo);
            bool needReplaceUi = true;
            if (isDefaultUnfilteredResult && !string.IsNullOrEmpty(swrScope) && IsSwrContextValid(swrScope, sessionEpoch))
            {
                var snap = new SwrFeedPageSnapshot { HasMore = hasMore, Rows = finalRows };
                bool changed = _swrCache.WriteIfChanged(swrScope, feedCacheKey, snap, out string newHash);
                MarkSwrCacheStatsDirty();
                if (!changed && hydratedFeedHash != null &&
                    string.Equals(hydratedFeedHash, newHash, StringComparison.Ordinal) &&
                    FeedEntries.Count == finalRows.Count)
                {
                    needReplaceUi = false;
                }
            }

            if (needReplaceUi)
            {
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
    /// incremental RSS ticks only prepend strictly newer matching rows and never truncate >20 search results.
    /// </summary>
    public void MergeRecentFeedSnapshot(IReadOnlyList<FeedEntryItem> incoming)
    {
        if (incoming == null || incoming.Count == 0) return;
        foreach (FeedEntryItem item in incoming)
        {
            if (item != null && !string.IsNullOrWhiteSpace(item.CreatedAt))
            {
                FeedPagination?.RegisterRecordedTimestamp(item.CreatedAt);
            }
        }

        int pageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(FeedPageSize);
        var favSet = FeedVipOnly
            ? new HashSet<string>(CollectFeedVipUserIds(), StringComparer.OrdinalIgnoreCase)
            : null;
        string q = (FeedSearchQuery ?? string.Empty).Trim();
        string dateFromIso = HasFeedDateFilter
            ? BuildFeedDateIsoBound(FeedDateFromApplied, isEndOfDay: false)
            : (string.IsNullOrEmpty(q) ? (FeedPagination?.ActiveDateFromIso ?? string.Empty) : string.Empty);
        string dateToIso = HasFeedDateFilter
            ? BuildFeedDateIsoBound(FeedDateToApplied, isEndOfDay: true)
            : (string.IsNullOrEmpty(q) ? (FeedPagination?.ActiveDateToIso ?? string.Empty) : string.Empty);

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
        bool isSearchMode = _feedLastLookupWasServerSearch || !string.IsNullOrEmpty(q);
        var (mergedRows, hasMoreHint, changed) = Services.Batch1ImageProcessor.MergeRecentFeedRows(
            FeedEntries,
            incoming,
            pageSize,
            _feedLoadedFromCloud,
            MatchesCurrentFilter,
            historyExpanded: _feedHistoryExpanded,
            preserveExistingAbovePageSize: isSearchMode);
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

    // --- 3. GameLog (1:1 Web GameLog.vue + GameLogSessions.vue + GameLogSessionsSegment.vue + DataTableLayout + HistoryDateNavigator) ---
    public ObservableCollection<GameLogRowItem> FilteredGameLogEntries { get; } = new();
    public ObservableCollection<GameLogRowItem> PagedGameLogEntries { get; } = new();
    public ObservableCollection<GameLogSessionGroup> GameLogSessions { get; } = new();

    private readonly HashSet<string> _selectedGameLogTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedSessionsEventTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Services.Batch1ImageProcessor.GameLogLocationSegmentRaw> _sessionsRawLocations = new();
    private readonly List<Services.Batch1ImageProcessor.GameLogSessionRawEvent> _sessionsRawEvents = new();
    private long _sessionsOldestLocationId;
    private int _gameLogLookupEpoch;
    private int _gameLogSessionsEpoch;
    private bool _gameLogLastLookupWasServerSearch;
    private bool _suppressGameLogPageSliceRebuild;
    private bool _suppressGameLogTypeFilterRebuild;
    private CancellationTokenSource? _gameLogSearchDebounceCts;

    [ObservableProperty] private string _gameLogViewMode = "table"; // table (1:1 Web default) | sessions
    [ObservableProperty] private bool _gameLogVipOnly;
    [ObservableProperty] private int _gameLogPageSize = 20;
    [ObservableProperty] private int _gameLogPageIndex;
    [ObservableProperty] private bool _gameLogHasMore;
    [ObservableProperty] private bool _gameLogLoading;
    [ObservableProperty] private bool _gameLogLoadingMore;
    [ObservableProperty] private bool _gameLogSortAscending;
    [ObservableProperty] private bool _gameLogSessionsLoading;
    [ObservableProperty] private bool _gameLogSessionsHasMore;
    [ObservableProperty] private int _gameLogLimit = 100;
    [ObservableProperty] private string _gameLogDateFromText = string.Empty;
    [ObservableProperty] private string _gameLogDateToText = string.Empty;
    [ObservableProperty] private string _gameLogDateFromApplied = string.Empty;
    [ObservableProperty] private string _gameLogDateToApplied = string.Empty;
    [ObservableProperty] private string _gameLogDateValidationError = string.Empty;

    public bool IsGameLogSessionsMode => string.Equals(GameLogViewMode, "sessions", StringComparison.OrdinalIgnoreCase);
    public bool IsGameLogTableMode => !IsGameLogSessionsMode;
    public bool HasGameLogDateFilter => !string.IsNullOrWhiteSpace(GameLogDateFromApplied) || !string.IsNullOrWhiteSpace(GameLogDateToApplied);
    public bool HasGameLogDateValidationError => !string.IsNullOrWhiteSpace(GameLogDateValidationError);
    public string GameLogSortGlyph => GameLogSortAscending ? "↑" : "↓";
    public bool HasGameLogTableEntries => PagedGameLogEntries.Count > 0;
    public bool HasGameLogSessions => GameLogSessions.Count > 0;
    public string GameLogEmptyStateText => GameLogLoading ? "正在加载游戏日志…" : "暂无游戏日志记录";
    public string GameLogSessionsEmptyText => GameLogSessionsLoading ? "正在加载游戏会话…" : "暂无游戏会话记录";
    public string GameLogSessionsLoadMoreText => GameLogSessionsLoading ? "加载中…" : "加载更多会话";
    public bool ShowGameLogSessionsFooter => HasGameLogSessions || GameLogSessionsHasMore;
    public int GameLogTotalPagesDisplay => Math.Max(1, (int)Math.Ceiling(FilteredGameLogEntries.Count / (double)Math.Max(1, GameLogPageSize)));

    public string GameLogTypeFilterSummary => _selectedGameLogTypes.Count == 0
        ? "全部类型"
        : $"已选 {_selectedGameLogTypes.Count} 项类型";

    // Table mode multi-select flags (exact 8 Web types)
    public bool IsGlTypeAll => _selectedGameLogTypes.Count == 0;
    public bool IsGlTypeLocation => _selectedGameLogTypes.Contains("Location");
    public bool IsGlTypeJoined => _selectedGameLogTypes.Contains("OnPlayerJoined");
    public bool IsGlTypeLeft => _selectedGameLogTypes.Contains("OnPlayerLeft");
    public bool IsGlTypeVideo => _selectedGameLogTypes.Contains("VideoPlay");
    public bool IsGlTypeEvent => _selectedGameLogTypes.Contains("Event");
    public bool IsGlTypeExternal => _selectedGameLogTypes.Contains("External");
    public bool IsGlTypeStringLoad => _selectedGameLogTypes.Contains("StringLoad");
    public bool IsGlTypeImageLoad => _selectedGameLogTypes.Contains("ImageLoad");

    // Sessions mode multi-select flags (exact 3 Web session types: OnPlayerJoined / OnPlayerLeft / VideoPlay)
    public bool IsSessTypeAll => _selectedSessionsEventTypes.Count == 0;
    public bool IsSessTypeJoined => _selectedSessionsEventTypes.Contains("OnPlayerJoined");
    public bool IsSessTypeLeft => _selectedSessionsEventTypes.Contains("OnPlayerLeft");
    public bool IsSessTypeVideo => _selectedSessionsEventTypes.Contains("VideoPlay");

    partial void OnGameLogPageSizeChanged(int value)
    {
        int normalized = Services.Batch1ImageProcessor.NormalizeFeedPageSize(value);
        if (normalized != value)
        {
            GameLogPageSize = normalized;
            return;
        }
        GameLogPagination?.SetPageSizeSilently(normalized);
        GameLogPageIndex = 0;
        NotifyAutoFillTableMetrics();
        RebuildPagedGameLogSlice();
        if (_isHydratingConfig) return;
        SaveUiPreferencesQuietly();
        if (_config.IsConfigured && IsMainWorkspaceReady && IsGameLogTableMode)
        {
            _ = LookupGameLogTableAsync();
        }
    }

    partial void OnGameLogPageIndexChanged(int value)
    {
        if (_suppressGameLogPageSliceRebuild) return;
        RebuildPagedGameLogSlice();
    }

    partial void OnGameLogHasMoreChanged(bool value) => NotifyGameLogPaginationFlags();
    partial void OnGameLogLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(GameLogEmptyStateText));
        NotifyGameLogPaginationFlags();
    }
    partial void OnGameLogLoadingMoreChanged(bool value) => NotifyGameLogPaginationFlags();
    partial void OnGameLogSessionsHasMoreChanged(bool value) => OnPropertyChanged(nameof(ShowGameLogSessionsFooter));
    partial void OnGameLogSessionsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(GameLogSessionsEmptyText));
        OnPropertyChanged(nameof(GameLogSessionsLoadMoreText));
        OnPropertyChanged(nameof(ShowGameLogSessionsFooter));
    }
    partial void OnGameLogDateValidationErrorChanged(string value) => OnPropertyChanged(nameof(HasGameLogDateValidationError));
    partial void OnGameLogSortAscendingChanged(bool value)
    {
        OnPropertyChanged(nameof(GameLogSortGlyph));
        RebuildFilteredGameLogTable();
    }

    private void NotifyGameLogPaginationFlags()
    {
        OnPropertyChanged(nameof(HasGameLogTableEntries));
        OnPropertyChanged(nameof(GameLogTotalPagesDisplay));
        OnPropertyChanged(nameof(GameLogEmptyStateText));
        GameLogPagination?.SyncPaginationSnapshot(
            FilteredGameLogEntries.Count,
            GameLogPageIndex,
            GameLogHasMore,
            GameLogLoading,
            GameLogLoadingMore,
            isSearchActive: !string.IsNullOrWhiteSpace(GameLogSearchQuery),
            useCustomDateRange: false);
    }

    private void CancelPendingGameLogSearchDebounce()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _gameLogSearchDebounceCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { /* ignore */ }
            try { prev.Dispose(); } catch { /* ignore */ }
        }
    }

    [RelayCommand]
    public void ToggleGameLogSortOrder() => GameLogSortAscending = !GameLogSortAscending;

    [RelayCommand]
    public void ToggleGameLogType(string? type)
    {
        CancelPendingGameLogSearchDebounce();
        if (string.IsNullOrWhiteSpace(type) || string.Equals(type, "All", StringComparison.OrdinalIgnoreCase))
        {
            _selectedGameLogTypes.Clear();
        }
        else
        {
            if (!_selectedGameLogTypes.Add(type)) _selectedGameLogTypes.Remove(type);
            if (_selectedGameLogTypes.Count >= 8) _selectedGameLogTypes.Clear();
        }
        _suppressGameLogTypeFilterRebuild = true;
        try { GameLogTypeFilter = _selectedGameLogTypes.Count == 1 ? _selectedGameLogTypes.First() : "All"; }
        finally { _suppressGameLogTypeFilterRebuild = false; }
        _suppressGameLogPageSliceRebuild = true;
        try { GameLogPageIndex = 0; }
        finally { _suppressGameLogPageSliceRebuild = false; }
        NotifyGameLogTypeFlags();
        RebuildFilteredGameLogTable();
        if (!_isHydratingConfig && _config.IsConfigured && IsMainWorkspaceReady && IsGameLogTableMode)
        {
            _ = LookupGameLogTableAsync();
        }
    }

    [RelayCommand]
    public void ToggleGameLogSessionsType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type) || string.Equals(type, "All", StringComparison.OrdinalIgnoreCase))
        {
            _selectedSessionsEventTypes.Clear();
        }
        else
        {
            if (!_selectedSessionsEventTypes.Add(type)) _selectedSessionsEventTypes.Remove(type);
            if (_selectedSessionsEventTypes.Count >= 3) _selectedSessionsEventTypes.Clear();
        }
        NotifyGameLogTypeFlags();
        RebuildGameLogSessionsFromRaw();
    }

    [RelayCommand]
    public void ClearGameLogDateFilter()
    {
        GameLogDateFromText = string.Empty;
        GameLogDateToText = string.Empty;
        GameLogDateFromApplied = string.Empty;
        GameLogDateToApplied = string.Empty;
        GameLogDateValidationError = string.Empty;
        OnPropertyChanged(nameof(HasGameLogDateFilter));
        if (_config.IsConfigured && IsMainWorkspaceReady && IsGameLogSessionsMode)
        {
            _ = LoadGameLogSessionsAsync();
        }
        else
        {
            RebuildGameLogSessionsFromRaw();
        }
    }

    public bool TryApplyGameLogDateFilter()
    {
        var (ok, normFrom, normTo, err) = Services.Batch1ImageProcessor.ValidateSessionsDateRange(GameLogDateFromText, GameLogDateToText);
        if (!ok)
        {
            GameLogDateValidationError = err;
            return false;
        }

        GameLogDateValidationError = string.Empty;
        GameLogDateFromText = normFrom;
        GameLogDateToText = normTo;
        GameLogDateFromApplied = normFrom;
        GameLogDateToApplied = normTo;
        OnPropertyChanged(nameof(HasGameLogDateFilter));
        if (_config.IsConfigured && IsMainWorkspaceReady && IsGameLogSessionsMode)
        {
            _ = LoadGameLogSessionsAsync();
        }
        else
        {
            RebuildGameLogSessionsFromRaw();
        }
        return true;
    }

    [RelayCommand]
    public void ApplyGameLogDateFilter() => _ = TryApplyGameLogDateFilter();

    [RelayCommand]
    public async Task JumpGameLogSessionsAnchorAsync(string? hoursText)
    {
        if (!int.TryParse(hoursText, out int hours) || hours <= 0) return;
        DateTime localEnd = DateTime.Now;
        DateTime localStart = localEnd.AddHours(-hours);
        GameLogDateFromText = localStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        GameLogDateToText = localEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        GameLogDateFromApplied = GameLogDateFromText;
        GameLogDateToApplied = GameLogDateToText;
        GameLogDateValidationError = string.Empty;
        OnPropertyChanged(nameof(HasGameLogDateFilter));
        if (_config.IsConfigured && IsMainWorkspaceReady)
        {
            await LoadGameLogSessionsAsync();
        }
        else
        {
            RebuildGameLogSessionsFromRaw();
        }
    }

    public void HydrateGameLogSessionsForView(
        IReadOnlyList<Services.Batch1ImageProcessor.GameLogLocationSegmentRaw> locations,
        IReadOnlyList<Services.Batch1ImageProcessor.GameLogSessionRawEvent> events,
        bool hasMore = false)
    {
        _sessionsRawLocations.Clear();
        _sessionsRawLocations.AddRange(locations);
        _sessionsRawEvents.Clear();
        _sessionsRawEvents.AddRange(events);
        EnrichSessionsEventsRelationFlags(_sessionsRawEvents);
        _sessionsOldestLocationId = locations.Count > 0 ? locations[^1].Id : 0;
        GameLogSessionsHasMore = hasMore;
        RebuildGameLogSessionsFromRaw();
    }

    private void EnrichGameLogRowRelationFlags(IEnumerable<GameLogRowItem> rows)
    {
        var friendIds = new HashSet<string>(AllFriends.Select(f => f.UserId), StringComparer.OrdinalIgnoreCase);
        var favIds = new HashSet<string>(CollectFeedVipUserIds(), StringComparer.OrdinalIgnoreCase);
        foreach (GameLogRowItem r in rows)
        {
            if (string.IsNullOrWhiteSpace(r.UserId)) continue;
            r.IsFriend = friendIds.Contains(r.UserId);
            r.IsFavorite = favIds.Contains(r.UserId);
        }
    }

    private void EnrichSessionsEventsRelationFlags(IEnumerable<Services.Batch1ImageProcessor.GameLogSessionRawEvent> events)
    {
        var friendIds = new HashSet<string>(AllFriends.Select(f => f.UserId), StringComparer.OrdinalIgnoreCase);
        var favIds = new HashSet<string>(CollectFeedVipUserIds(), StringComparer.OrdinalIgnoreCase);
        foreach (var ev in events)
        {
            if (string.IsNullOrWhiteSpace(ev.UserId)) continue;
            ev.IsFriend = friendIds.Contains(ev.UserId);
            ev.IsFavorite = favIds.Contains(ev.UserId);
        }
    }

    public async Task LoadGameLogSessionsAsync(bool silent = false)
    {
        if (!_config.IsConfigured)
        {
            RebuildGameLogSessionsFromRaw();
            return;
        }
        // Never bump _gameLogSessionsEpoch or interrupt an active non-silent sessions load.
        if (silent && GameLogSessionsLoading) return;
        CancellationToken ct = SnapshotLifeToken();
        if (ct.IsCancellationRequested) return;

        int epoch = Interlocked.Increment(ref _gameLogSessionsEpoch);
        long sessionEpoch = CurrentSwrSessionEpoch;
        string swrScope = CurrentSwrScopeKey;
        string searchQInit = (GameLogSearchQuery ?? string.Empty).Trim();
        bool isDefaultSessionQuery = string.IsNullOrEmpty(searchQInit) &&
                                     string.IsNullOrWhiteSpace(GameLogDateFromApplied) &&
                                     string.IsNullOrWhiteSpace(GameLogDateToApplied);
        string? hydratedSessHash = null;
        if (!silent && isDefaultSessionQuery && !string.IsNullOrEmpty(swrScope) && _sessionsRawLocations.Count == 0 &&
            _swrCache.TryRead<SwrGameLogSessionsSnapshot>(swrScope, "gamelog_sessions_default", out var cachedSess, out string cHash) &&
            cachedSess != null && cachedSess.Locations.Count > 0)
        {
            hydratedSessHash = cHash;
            _sessionsRawLocations.AddRange(cachedSess.Locations);
            _sessionsRawEvents.AddRange(cachedSess.Events);
            _sessionsOldestLocationId = cachedSess.OldestLocationId;
            EnrichSessionsEventsRelationFlags(_sessionsRawEvents);
            GameLogSessionsHasMore = cachedSess.HasMore;
            RebuildGameLogSessionsFromRaw();
        }
        bool showLoading = !silent && hydratedSessHash == null;
        if (showLoading)
        {
            GameLogSessionsLoading = true;
            IsLoading = true;
        }
        try
        {
            string searchQ = searchQInit;
            bool hasSearch = !string.IsNullOrEmpty(searchQ);
            string fromIso = BuildFeedDateIsoBound(GameLogDateFromApplied, isEndOfDay: false);
            string toIso = BuildFeedDateIsoBound(GameLogDateToApplied, isEndOfDay: true);
            bool hasDateRange = !string.IsNullOrEmpty(fromIso) || !string.IsNullOrEmpty(toIso);

            // 1:1 Web `src/stores/gameLog/index.js`:
            // - Global search expands batch budget to 50 and scans up to 3 batches until matching segments appear.
            // - Historical date range walks backward via `beforeId` (up to 12 batches) until hitting the window or passing `fromIso`.
            int batchBudget = hasSearch ? 50 : 20;
            int maxBatches = hasDateRange ? 12 : (hasSearch ? 3 : 1);
            int fetchCount = batchBudget + 1;

            var fetchedLocations = new List<Services.Batch1ImageProcessor.GameLogLocationSegmentRaw>();
            var fetchedEvents = new List<Services.Batch1ImageProcessor.GameLogSessionRawEvent>();
            long oldestLocationId = 0;

            long cursorBeforeId = 0;
            bool hasMore = false;

            for (int batch = 0; batch < maxBatches; batch++)
            {
                var locations = await _cloud.FetchGameLogSessionsLocationsAsync(
                    _config,
                    beforeId: cursorBeforeId,
                    limit: fetchCount,
                    sinceDate: (cursorBeforeId == 0 && !string.IsNullOrEmpty(fromIso)) ? fromIso : null,
                    ct: ct);
                if (epoch != Volatile.Read(ref _gameLogSessionsEpoch)) return;

                if (locations.Count == 0)
                {
                    hasMore = false;
                    break;
                }

                bool hasExtraTail = locations.Count >= fetchCount;
                if (hasExtraTail) locations.RemoveAt(locations.Count - 1);

                long lastId = locations[^1].Id;
                string oldestTs = locations[^1].CreatedAt ?? string.Empty;
                bool passedDateFrom = !string.IsNullOrEmpty(fromIso) &&
                                      !string.IsNullOrEmpty(oldestTs) &&
                                      string.CompareOrdinal(oldestTs, fromIso) < 0;

                // Only fetch events for segments that could overlap the requested date range (skip newer-than-toIso segments quickly).
                var relevantLocations = string.IsNullOrEmpty(toIso)
                    ? locations
                    : locations.Where(l => string.IsNullOrEmpty(l.CreatedAt) || string.CompareOrdinal(l.CreatedAt, toIso) <= 0).ToList();

                if (relevantLocations.Count > 0)
                {
                    var events = await FetchEventsForSessionLocationsAsync(relevantLocations, ct);
                    if (epoch != Volatile.Read(ref _gameLogSessionsEpoch)) return;
                    fetchedLocations.AddRange(relevantLocations);
                    fetchedEvents.AddRange(events);
                }

                oldestLocationId = lastId;
                hasMore = hasExtraTail && !passedDateFrom && lastId > 0;

                bool matchedAlready = !hasSearch && fetchedLocations.Count > 0;
                if (matchedAlready || !hasMore || lastId <= 0 || lastId == cursorBeforeId)
                {
                    break;
                }
                if (hasSearch && fetchedLocations.Count > 0)
                {
                    _sessionsRawLocations.Clear();
                    _sessionsRawLocations.AddRange(fetchedLocations);
                    _sessionsRawEvents.Clear();
                    _sessionsRawEvents.AddRange(fetchedEvents);
                    _sessionsOldestLocationId = oldestLocationId;
                    EnrichSessionsEventsRelationFlags(_sessionsRawEvents);
                    GameLogSessionsHasMore = hasMore;
                    RebuildGameLogSessionsFromRaw();
                    if (GameLogSessions.Count > 0) break;
                }
                cursorBeforeId = lastId;
            }

            bool needReplaceSessionsUi = true;
            if (CurrentSwrSessionEpoch != sessionEpoch || !IsCloudAuthenticated) return;
            if (silent &&
                (!IsGameLogSessionsMode ||
                 GameLogSessionsLoading ||
                 HasGameLogDateFilter ||
                 _sessionsRawLocations.Count > 20 ||
                 !string.IsNullOrWhiteSpace(GameLogSearchQuery)))
            {
                return;
            }
            if (isDefaultSessionQuery && !string.IsNullOrEmpty(swrScope) && IsSwrContextValid(swrScope, sessionEpoch))
            {
                var sessSnap = new SwrGameLogSessionsSnapshot
                {
                    HasMore = hasMore,
                    OldestLocationId = oldestLocationId,
                    Locations = fetchedLocations,
                    Events = fetchedEvents
                };
                bool changed = _swrCache.WriteIfChanged(swrScope, "gamelog_sessions_default", sessSnap, out string newHash);
                MarkSwrCacheStatsDirty();
                if (!changed && hydratedSessHash != null &&
                    string.Equals(hydratedSessHash, newHash, StringComparison.Ordinal) &&
                    _sessionsRawLocations.Count == fetchedLocations.Count)
                {
                    needReplaceSessionsUi = false;
                }
            }

            if (silent && needReplaceSessionsUi &&
                AreSessionsPayloadsEqual(_sessionsRawLocations, _sessionsRawEvents, _sessionsOldestLocationId, GameLogSessionsHasMore, fetchedLocations, fetchedEvents, oldestLocationId, hasMore))
            {
                needReplaceSessionsUi = false;
            }

            if (needReplaceSessionsUi)
            {
                _sessionsRawLocations.Clear();
                _sessionsRawLocations.AddRange(fetchedLocations);
                _sessionsRawEvents.Clear();
                _sessionsRawEvents.AddRange(fetchedEvents);
                _sessionsOldestLocationId = oldestLocationId;
                EnrichSessionsEventsRelationFlags(_sessionsRawEvents);
                GameLogSessionsHasMore = hasMore;
                RebuildGameLogSessionsFromRaw();
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally
        {
            if (showLoading && epoch == Volatile.Read(ref _gameLogSessionsEpoch))
            {
                GameLogSessionsLoading = false;
                IsLoading = false;
            }
        }
    }

    private static bool AreSessionsPayloadsEqual(
        IReadOnlyList<Services.Batch1ImageProcessor.GameLogLocationSegmentRaw> curLocs,
        IReadOnlyList<Services.Batch1ImageProcessor.GameLogSessionRawEvent> curEvents,
        long curOldestId,
        bool curHasMore,
        IReadOnlyList<Services.Batch1ImageProcessor.GameLogLocationSegmentRaw> nextLocs,
        IReadOnlyList<Services.Batch1ImageProcessor.GameLogSessionRawEvent> nextEvents,
        long nextOldestId,
        bool nextHasMore)
    {
        if (curHasMore != nextHasMore || curOldestId != nextOldestId ||
            curLocs.Count != nextLocs.Count || curEvents.Count != nextEvents.Count)
        {
            return false;
        }
        for (int i = 0; i < curLocs.Count; i++)
        {
            var a = curLocs[i];
            var b = nextLocs[i];
            if (a.Id != b.Id || a.TimeMs != b.TimeMs ||
                !string.Equals(a.CreatedAt, b.CreatedAt, StringComparison.Ordinal) ||
                !string.Equals(a.Location, b.Location, StringComparison.Ordinal) ||
                !string.Equals(a.WorldName, b.WorldName, StringComparison.Ordinal) ||
                !string.Equals(a.GroupName, b.GroupName, StringComparison.Ordinal))
            {
                return false;
            }
        }
        for (int i = 0; i < curEvents.Count; i++)
        {
            var a = curEvents[i];
            var b = nextEvents[i];
            if (!string.Equals(a.Type, b.Type, StringComparison.Ordinal) ||
                !string.Equals(a.CreatedAt, b.CreatedAt, StringComparison.Ordinal) ||
                !string.Equals(a.UserId, b.UserId, StringComparison.Ordinal) ||
                !string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal) ||
                !string.Equals(a.Location, b.Location, StringComparison.Ordinal) ||
                !string.Equals(a.VideoUrl, b.VideoUrl, StringComparison.Ordinal) ||
                !string.Equals(a.VideoName, b.VideoName, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    [RelayCommand]
    public async Task LoadMoreGameLogSessionsAsync()
    {
        if (!_config.IsConfigured || GameLogSessionsLoading || !GameLogSessionsHasMore || _sessionsOldestLocationId <= 0)
        {
            return;
        }
        int epoch = Volatile.Read(ref _gameLogSessionsEpoch);
        GameLogSessionsLoading = true;
        try
        {
            const int batchBudget = 12;
            int fetchCount = batchBudget + 1;
            var moreLocations = await _cloud.FetchGameLogSessionsLocationsAsync(
                _config,
                beforeId: _sessionsOldestLocationId,
                limit: fetchCount,
                sinceDate: null,
                ct: _lifeCts.Token);
            if (epoch != Volatile.Read(ref _gameLogSessionsEpoch)) return;

            if (moreLocations.Count == 0)
            {
                GameLogSessionsHasMore = false;
                return;
            }

            bool hasExtraTail = moreLocations.Count >= fetchCount;
            if (hasExtraTail) moreLocations.RemoveAt(moreLocations.Count - 1);

            string fromIso = BuildFeedDateIsoBound(GameLogDateFromApplied, isEndOfDay: false);
            string oldestTs = moreLocations[^1].CreatedAt ?? string.Empty;
            bool passedDateFrom = !string.IsNullOrEmpty(fromIso) &&
                                  !string.IsNullOrEmpty(oldestTs) &&
                                  string.CompareOrdinal(oldestTs, fromIso) < 0;

            var moreEvents = await FetchEventsForSessionLocationsAsync(moreLocations, _lifeCts.Token);
            if (epoch != Volatile.Read(ref _gameLogSessionsEpoch)) return;

            _sessionsRawLocations.AddRange(moreLocations);
            _sessionsRawEvents.AddRange(moreEvents);
            EnrichSessionsEventsRelationFlags(_sessionsRawEvents);
            _sessionsOldestLocationId = moreLocations[^1].Id;
            GameLogSessionsHasMore = hasExtraTail && !passedDateFrom;
            RebuildGameLogSessionsFromRaw();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally
        {
            if (epoch == Volatile.Read(ref _gameLogSessionsEpoch))
            {
                GameLogSessionsLoading = false;
            }
        }
    }

    private async Task<List<Services.Batch1ImageProcessor.GameLogSessionRawEvent>> FetchEventsForSessionLocationsAsync(
        IReadOnlyList<Services.Batch1ImageProcessor.GameLogLocationSegmentRaw> locations,
        CancellationToken ct)
    {
        var tags = locations
            .Select(l => l.Location)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (tags.Count == 0) return new List<Services.Batch1ImageProcessor.GameLogSessionRawEvent>();

        DateTimeOffset minDt = DateTimeOffset.MaxValue;
        DateTimeOffset maxDt = DateTimeOffset.MinValue;
        foreach (var l in locations)
        {
            if (DateTimeOffset.TryParse(l.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dt))
            {
                if (dt < minDt) minDt = dt;
                if (dt > maxDt) maxDt = dt;
            }
        }
        string afterDate = minDt < DateTimeOffset.MaxValue
            ? minDt.AddDays(-1).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
            : string.Empty;
        string beforeDate = maxDt > DateTimeOffset.MinValue
            ? maxDt.AddDays(1).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
            : string.Empty;

        return await _cloud.FetchGameLogSessionsEventsAsync(
            _config,
            tags,
            afterDate,
            beforeDate,
            CurrentUser?.UserId ?? string.Empty,
            ct);
    }

    public async Task LookupGameLogTableAsync(bool silent = false)
    {
        if (!silent)
        {
            CancelPendingGameLogSearchDebounce();
        }
        if (!_config.IsConfigured)
        {
            _gameLogLastLookupWasServerSearch = false;
            RebuildFilteredGameLogTable();
            return;
        }
        // Never bump _gameLogLookupEpoch or reset GameLogLoadingMore while a non-silent lookup/loadMore is active,
        // otherwise the in-flight non-silent request would discard its results and leave GameLogLoading/IsLoading stuck true.
        if (silent && (GameLogLoading || GameLogLoadingMore)) return;
        CancellationToken ct = SnapshotLifeToken();
        if (ct.IsCancellationRequested) return;

        int epoch = Interlocked.Increment(ref _gameLogLookupEpoch);
        if (!silent)
        {
            GameLogLoadingMore = false;
        }

        int pageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(GameLogPageSize);
        string search = (GameLogSearchQuery ?? string.Empty).Trim();
        bool isSearch = !string.IsNullOrEmpty(search);
        List<string> vipList = GameLogVipOnly ? CollectFeedVipUserIds() : new List<string>();

        if (GameLogVipOnly && vipList.Count == 0)
        {
            GameLogEntries.Clear();
            GameLogHasMore = false;
            GameLogLoading = false;
            IsLoading = false;
            _gameLogLastLookupWasServerSearch = false;
            _suppressGameLogPageSliceRebuild = true;
            try { GameLogPageIndex = 0; }
            finally { _suppressGameLogPageSliceRebuild = false; }
            RebuildFilteredGameLogTable();
            return;
        }

        long sessionEpoch = CurrentSwrSessionEpoch;
        string swrScope = CurrentSwrScopeKey;
        bool canUseDefaultGlCache = !silent && !isSearch && !GameLogVipOnly && _selectedGameLogTypes.Count == 0 &&
                                    string.IsNullOrEmpty(GameLogPagination?.ActiveDateFromIso) &&
                                    string.IsNullOrEmpty(GameLogPagination?.ActiveDateToIso);
        string glCacheKey = $"gamelog_default_{pageSize}";
        string? hydratedGlHash = null;
        if (canUseDefaultGlCache && !string.IsNullOrEmpty(swrScope) && GameLogEntries.Count == 0 &&
            _swrCache.TryRead<SwrGameLogTableSnapshot>(swrScope, glCacheKey, out var cachedGl, out string cHash) &&
            cachedGl != null && cachedGl.Rows.Count > 0)
        {
            hydratedGlHash = cHash;
            EnrichGameLogRowRelationFlags(cachedGl.Rows);
            foreach (GameLogRowItem row in cachedGl.Rows) GameLogEntries.Add(row);
            _gameLogLastLookupWasServerSearch = false;
            _suppressGameLogPageSliceRebuild = true;
            try { GameLogPageIndex = 0; }
            finally { _suppressGameLogPageSliceRebuild = false; }
            GameLogHasMore = cachedGl.HasMore;
            RebuildFilteredGameLogTable();
        }

        bool showLoading = !silent && hydratedGlHash == null;
        if (showLoading)
        {
            GameLogLoading = true;
            IsLoading = true;
        }
        try
        {
            if (!isSearch && GameLogPagination != null && GameLogPagination.DateNavEnabled)
            {
                await GameLogPagination.EnsureInitializedAsync(ct);
                if (epoch != Volatile.Read(ref _gameLogLookupEpoch)) return;
            }

            string dateFrom = isSearch ? string.Empty : (GameLogPagination?.ActiveDateFromIso ?? string.Empty);
            string dateTo = isSearch ? string.Empty : (GameLogPagination?.ActiveDateToIso ?? string.Empty);
            int requestLimit = isSearch ? 100 : Math.Min(200, pageSize + 1);

            List<GameLogRowItem> raw = await _cloud.FetchCloudGameLogPageAsync(_config, new GameLogQueryRequest
            {
                Types = _selectedGameLogTypes.ToArray(),
                VipList = vipList,
                Search = search,
                ExcludeUserId = CurrentUser?.UserId ?? string.Empty,
                Limit = requestLimit,
                DateFrom = dateFrom,
                DateTo = dateTo
            }, ct);
            if (epoch != Volatile.Read(ref _gameLogLookupEpoch) || CurrentSwrSessionEpoch != sessionEpoch || !IsCloudAuthenticated) return;
            if (silent &&
                (!IsGameLogTableMode ||
                 GameLogLoading ||
                 GameLogLoadingMore ||
                 GameLogPageIndex > 0 ||
                 GameLogEntries.Count > pageSize ||
                 !string.IsNullOrWhiteSpace(GameLogSearchQuery) ||
                 (GameLogPagination is { DateNavEnabled: true, DateNavInitialized: true, IsAllMode: false, IsViewingLatestDate: false })))
            {
                return;
            }

            bool hasMore = !isSearch && (raw.Count > pageSize || (pageSize >= 200 && raw.Count >= requestLimit));
            List<GameLogRowItem> finalRows = (!isSearch && raw.Count > pageSize) ? raw.Take(pageSize).ToList() : raw;
            EnrichGameLogRowRelationFlags(finalRows);

            bool isDefaultUnfilteredGl = !isSearch && !GameLogVipOnly && _selectedGameLogTypes.Count == 0 &&
                                         string.IsNullOrEmpty(dateFrom) && string.IsNullOrEmpty(dateTo);
            bool needReplaceGlUi = true;
            if (isDefaultUnfilteredGl && !string.IsNullOrEmpty(swrScope) && IsSwrContextValid(swrScope, sessionEpoch))
            {
                var glSnap = new SwrGameLogTableSnapshot { HasMore = hasMore, Rows = finalRows };
                bool changed = _swrCache.WriteIfChanged(swrScope, glCacheKey, glSnap, out string newHash);
                MarkSwrCacheStatsDirty();
                if (!changed && hydratedGlHash != null &&
                    string.Equals(hydratedGlHash, newHash, StringComparison.Ordinal) &&
                    GameLogEntries.Count == finalRows.Count)
                {
                    needReplaceGlUi = false;
                }
            }

            if (silent && needReplaceGlUi &&
                AreGameLogTableRowsEqual(GameLogEntries, GameLogHasMore, finalRows, hasMore))
            {
                needReplaceGlUi = false;
            }

            if (needReplaceGlUi)
            {
                GameLogEntries.Clear();
                foreach (GameLogRowItem row in finalRows) GameLogEntries.Add(row);
                _gameLogLastLookupWasServerSearch = isSearch;
                _suppressGameLogPageSliceRebuild = true;
                try { GameLogPageIndex = 0; }
                finally { _suppressGameLogPageSliceRebuild = false; }
                GameLogHasMore = hasMore;
                RebuildFilteredGameLogTable();
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally
        {
            if (showLoading && epoch == Volatile.Read(ref _gameLogLookupEpoch))
            {
                GameLogLoading = false;
                IsLoading = false;
            }
        }
    }

    private static bool AreGameLogTableRowsEqual(
        IReadOnlyList<GameLogRowItem> currentRows,
        bool currentHasMore,
        IReadOnlyList<GameLogRowItem> nextRows,
        bool nextHasMore)
    {
        if (currentHasMore != nextHasMore || currentRows.Count != nextRows.Count)
        {
            return false;
        }
        for (int i = 0; i < currentRows.Count; i++)
        {
            GameLogRowItem a = currentRows[i];
            GameLogRowItem b = nextRows[i];
            if (!string.Equals(
                    Services.Batch1ImageProcessor.BuildGameLogRowDedupKey(a),
                    Services.Batch1ImageProcessor.BuildGameLogRowDedupKey(b),
                    StringComparison.Ordinal) ||
                a.DurationMs != b.DurationMs ||
                a.IsFriend != b.IsFriend ||
                a.IsFavorite != b.IsFavorite ||
                !string.Equals(a.WorldName, b.WorldName, StringComparison.Ordinal) ||
                !string.Equals(a.GroupName, b.GroupName, StringComparison.Ordinal) ||
                !string.Equals(a.UserId, b.UserId, StringComparison.Ordinal) ||
                !string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal) ||
                !string.Equals(a.VideoName, b.VideoName, StringComparison.Ordinal) ||
                !string.Equals(a.Detail, b.Detail, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    public async Task<int> LoadMoreGameLogHistoryAsync()
    {
        if (!_config.IsConfigured || GameLogLoading || GameLogLoadingMore || !GameLogHasMore || !string.IsNullOrWhiteSpace(GameLogSearchQuery))
        {
            return 0;
        }
        var (oldest, sameTsCount) = Services.Batch1ImageProcessor.GetOldestGameLogCreatedAtCursor(GameLogEntries);
        if (string.IsNullOrEmpty(oldest))
        {
            GameLogHasMore = false;
            return 0;
        }

        int epoch = Volatile.Read(ref _gameLogLookupEpoch);
        int pageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(GameLogPageSize);
        string dateFrom = GameLogPagination?.ActiveDateFromIso ?? string.Empty;
        string dateTo = GameLogPagination?.ActiveDateToIso ?? string.Empty;
        List<string> vipList = GameLogVipOnly ? CollectFeedVipUserIds() : new List<string>();
        if (GameLogVipOnly && vipList.Count == 0)
        {
            GameLogHasMore = false;
            return 0;
        }

        GameLogLoadingMore = true;
        try
        {
            var existingKeys = new HashSet<string>(
                GameLogEntries.Select(Services.Batch1ImageProcessor.BuildGameLogRowDedupKey),
                StringComparer.Ordinal);
            int requestLimit = Math.Min(200, pageSize + Math.Min(sameTsCount, 80) + 1);
            List<GameLogRowItem> fetched = await _cloud.FetchCloudGameLogPageAsync(_config, new GameLogQueryRequest
            {
                Types = _selectedGameLogTypes.ToArray(),
                VipList = vipList,
                Limit = requestLimit,
                DateFrom = dateFrom,
                DateTo = dateTo,
                BeforeCreatedAt = oldest,
                BeforeInclusive = true
            }, _lifeCts.Token);
            if (epoch != Volatile.Read(ref _gameLogLookupEpoch)) return 0;

            var newRows = new List<GameLogRowItem>();
            foreach (GameLogRowItem row in fetched)
            {
                if (existingKeys.Add(Services.Batch1ImageProcessor.BuildGameLogRowDedupKey(row))) newRows.Add(row);
            }

            if (newRows.Count == 0 && fetched.Count >= requestLimit)
            {
                requestLimit = Math.Min(200, pageSize + 1);
                fetched = await _cloud.FetchCloudGameLogPageAsync(_config, new GameLogQueryRequest
                {
                    Types = _selectedGameLogTypes.ToArray(),
                    VipList = vipList,
                    Limit = requestLimit,
                    DateFrom = dateFrom,
                    DateTo = dateTo,
                    BeforeCreatedAt = oldest,
                    BeforeInclusive = false
                }, _lifeCts.Token);
                if (epoch != Volatile.Read(ref _gameLogLookupEpoch)) return 0;
                foreach (GameLogRowItem row in fetched)
                {
                    if (existingKeys.Add(Services.Batch1ImageProcessor.BuildGameLogRowDedupKey(row))) newRows.Add(row);
                }
            }

            if (newRows.Count > 0)
            {
                bool hasExtraInBatch = newRows.Count > pageSize;
                List<GameLogRowItem> pageRows = hasExtraInBatch ? newRows.Take(pageSize).ToList() : newRows;
                EnrichGameLogRowRelationFlags(pageRows);
                foreach (GameLogRowItem r in pageRows) GameLogEntries.Add(r);
                GameLogHasMore = hasExtraInBatch || fetched.Count >= requestLimit;
                RebuildFilteredGameLogTable();
                return pageRows.Count;
            }

            GameLogHasMore = false;
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception ex)
        {
            HandleCloudOrGeneralError(ex);
            return 0;
        }
        finally
        {
            if (epoch == Volatile.Read(ref _gameLogLookupEpoch))
            {
                GameLogLoadingMore = false;
            }
        }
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
        OnPropertyChanged(nameof(IsSessTypeAll));
        OnPropertyChanged(nameof(IsSessTypeJoined));
        OnPropertyChanged(nameof(IsSessTypeLeft));
        OnPropertyChanged(nameof(IsSessTypeVideo));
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
    // Per-tab search projections prevent all 5 hidden ItemsControls from simultaneously materializing duplicate cards.
    public IEnumerable<SearchResultCard> SearchUserResults => IsSearchUserTab ? SearchResults : Array.Empty<SearchResultCard>();
    public IEnumerable<SearchResultCard> SearchGroupResults => IsSearchGroupTab ? SearchResults : Array.Empty<SearchResultCard>();
    public IEnumerable<SearchResultCard> SearchWorldResults => IsSearchWorldTab ? SearchResults : Array.Empty<SearchResultCard>();
    public IEnumerable<SearchResultCard> SearchAvatarResults => IsSearchAvatarTab ? SearchResults : Array.Empty<SearchResultCard>();
    public IEnumerable<SearchResultCard> SearchListingResults => IsSearchListingTab ? SearchResults : Array.Empty<SearchResultCard>();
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
                            _friendFavoriteGroups.TryRemove(item.TargetId, out _);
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
            RebuildLocationFriends();
            RebuildFavoritesSplitView();
            if (removed > 0)
            {
                InvalidateSwrCacheKey("favorites_online");
                InvalidateSwrCacheKey("friends_full");
            }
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
                    _friendFavoriteGroups.TryRemove(item.TargetId, out _);
                }
                InvalidateSwrCacheKey("favorites_online");
                if (item.IsFriend) InvalidateSwrCacheKey("friends_full");
            }
            ApplyLocalAndRemoteFavoriteFlags(AllFriends);
            RebuildFriendSidebarGroups();
            RebuildLocationFriends();
            RebuildFavoritesSplitView();
            GlobalStatusMessage = $"已取消收藏：{item.Name}";
        });
    }

    [RelayCommand]
    public void ExportFavoritesJson()
    {
        try
        {
            string outPath = Path.Combine(_configStore.DataDirectory, $"vrcxd-favorites-{DateTime.Now:yyyyMMdd-HHmmss}.json");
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

    // --- 12. Charts (1:1 Web InstanceActivity + InstanceActivityDetail + HotWorlds + Real MutualFriends) ---
    [ObservableProperty] private string _activeChartsTab = "instance"; // instance | hot_worlds | mutual
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedActivityDateText))]
    [NotifyPropertyChangedFor(nameof(TotalActivityOnlineText))]
    [NotifyPropertyChangedFor(nameof(IsPrevActivityDateDisabled))]
    [NotifyPropertyChangedFor(nameof(IsNextActivityDateDisabled))]
    private DateTimeOffset _selectedActivityDate = DateTimeOffset.Now;

    [ObservableProperty] private int _instanceActivityBarWidth = 25;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInstanceActivityDetails))]
    private bool _isInstanceActivityDetailVisible = true;
    [ObservableProperty] private bool _isInstanceActivitySoloVisible = true;
    [ObservableProperty] private bool _isInstanceActivityNoFriendVisible = true;
    [ObservableProperty] private bool _isInstanceActivityLoading;
    [ObservableProperty] private int _instanceActivityChartVersion;

    private readonly HashSet<string> _recordedActivityDateKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _activityWorldNameCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _activityWorldNameCacheOrder = new();
    private const int MaxActivityWorldNameCacheEntries = 512;
    private bool _hasLoadedInitialActivityDate;
    private bool _hasConfirmedEmptyActivityDates;
    private int _activityCalendarYear = DateTime.Now.Year;
    private int _activityCalendarMonth = DateTime.Now.Month;
    private int _activityLoadSeq;

    public ObservableCollection<InstanceActivityDetailGroup> InstanceActivityDetailGroups { get; } = new();
    public ObservableCollection<InstanceActivityDetailGroup> FilteredInstanceActivityDetailGroups { get; } = new();
    public ObservableCollection<CalendarDayCellItem> ActivityCalendarCells { get; } = new();
    public string ActivityCalendarMonthLabel => $"{_activityCalendarYear}年{_activityCalendarMonth:00}月";
    public bool CanGoNextActivityCalendarMonth =>
        new DateTime(_activityCalendarYear, _activityCalendarMonth, 1) < new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);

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
    public bool HasInstanceActivityData => TodayActivitySlices.Count > 0;
    public bool ShowInstanceActivityEmptyState => !IsInstanceActivityLoading && TodayActivitySlices.Count == 0;
    public bool ShowInstanceActivityDetails => IsInstanceActivityDetailVisible && !IsInstanceActivityLoading && TodayActivitySlices.Count > 0;
    public bool IsPrevActivityDateDisabled =>
        Batch1ImageProcessor.ComputeActivityDateNavButtonStates(_recordedActivityDateKeys, SelectedActivityDate, _hasConfirmedEmptyActivityDates).PrevDisabled;
    public bool IsNextActivityDateDisabled =>
        Batch1ImageProcessor.ComputeActivityDateNavButtonStates(_recordedActivityDateKeys, SelectedActivityDate, _hasConfirmedEmptyActivityDates).NextDisabled;
    public string TotalActivityOnlineText =>
        Batch1ImageProcessor.FormatInstanceActivityDurationZh(
            Batch1ImageProcessor.ComputeInstanceActivityTotalOnlineMs(TodayActivitySlices, SelectedActivityDate));
    public int HotWorldsTotalVisits => HotWorlds.Sum(w => w.VisitCount);
    public int HotWorldsRisingCount => HotWorlds.Count(w => string.Equals(w.Trend, "rising", StringComparison.OrdinalIgnoreCase));
    public int HotWorldsCoolingCount => HotWorlds.Count(w => string.Equals(w.Trend, "cooling", StringComparison.OrdinalIgnoreCase));
    public bool HasHotWorldsRising => HotWorldsRisingCount > 0;
    public bool HasHotWorldsCooling => HotWorldsCoolingCount > 0;
    public bool HasSelectedHotWorld => SelectedHotWorld != null;

    partial void OnInstanceActivityBarWidthChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, 50);
        if (clamped != value)
        {
            InstanceActivityBarWidth = clamped;
            return;
        }
        if (!_isHydratingConfig) ScheduleDebouncedUiSave();
    }

    partial void OnIsInstanceActivityDetailVisibleChanged(bool value)
    {
        RebuildInstanceActivityFilterState();
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
    }

    partial void OnIsInstanceActivitySoloVisibleChanged(bool value)
    {
        RebuildInstanceActivityFilterState();
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
    }

    partial void OnIsInstanceActivityNoFriendVisibleChanged(bool value)
    {
        RebuildInstanceActivityFilterState();
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
    }

    partial void OnIsInstanceActivityLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInstanceActivityEmptyState));
        OnPropertyChanged(nameof(ShowInstanceActivityDetails));
    }

    partial void OnSelectedActivityDateChanged(DateTimeOffset value)
    {
        SyncActivityCalendarToSelectedDate();
    }

    public void SyncActivityCalendarToSelectedDate()
    {
        DateTimeOffset local = SelectedActivityDate.ToLocalTime();
        _activityCalendarYear = local.Year;
        _activityCalendarMonth = local.Month;
        RebuildActivityCalendarCells();
    }

    internal void ResetInstanceActivitySessionState()
    {
        // Invalidate all in-flight activity & world-name requests immediately across account switch / logout / 401
        Interlocked.Increment(ref _activityLoadSeq);
        IsInstanceActivityLoading = false;
        TodayActivitySlices.Clear();
        InstanceActivityDetailGroups.Clear();
        FilteredInstanceActivityDetailGroups.Clear();
        _recordedActivityDateKeys.Clear();
        _activityWorldNameCache.Clear();
        _activityWorldNameCacheOrder.Clear();
        _hasLoadedInitialActivityDate = false;
        _hasConfirmedEmptyActivityDates = false;
        SelectedActivityDate = DateTimeOffset.Now;
        SyncActivityCalendarToSelectedDate();
        InstanceActivityChartVersion++;
        NotifyInstanceActivityDerivedProperties();
    }

    private void CacheActivityWorldName(string worldId, string worldName)
    {
        if (string.IsNullOrWhiteSpace(worldId) || string.IsNullOrWhiteSpace(worldName)) return;
        if (!_activityWorldNameCache.ContainsKey(worldId))
        {
            while (_activityWorldNameCache.Count >= MaxActivityWorldNameCacheEntries && _activityWorldNameCacheOrder.Count > 0)
            {
                string oldest = _activityWorldNameCacheOrder.Dequeue();
                _activityWorldNameCache.Remove(oldest);
            }
            _activityWorldNameCacheOrder.Enqueue(worldId);
        }
        _activityWorldNameCache[worldId] = worldName.Trim();
    }

    private void NotifyInstanceActivityDerivedProperties()
    {
        OnPropertyChanged(nameof(TotalActivityOnlineText));
        OnPropertyChanged(nameof(SelectedActivityDateText));
        OnPropertyChanged(nameof(HasInstanceActivityData));
        OnPropertyChanged(nameof(ShowInstanceActivityEmptyState));
        OnPropertyChanged(nameof(ShowInstanceActivityDetails));
        OnPropertyChanged(nameof(IsPrevActivityDateDisabled));
        OnPropertyChanged(nameof(IsNextActivityDateDisabled));
        OnPropertyChanged(nameof(ActivityCalendarMonthLabel));
        OnPropertyChanged(nameof(CanGoNextActivityCalendarMonth));
    }

    public void RebuildInstanceActivityFilterState()
    {
        FilteredInstanceActivityDetailGroups.Clear();
        var filteredSessionKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (InstanceActivityDetailGroup grp in InstanceActivityDetailGroups)
        {
            bool filtered = Batch1ImageProcessor.IsInstanceActivityDetailFiltered(
                grp,
                IsInstanceActivitySoloVisible,
                IsInstanceActivityNoFriendVisible);
            if (filtered)
            {
                filteredSessionKeys.Add(grp.SessionKey);
            }
            else if (IsInstanceActivityDetailVisible)
            {
                FilteredInstanceActivityDetailGroups.Add(grp);
            }
        }
        foreach (ActivitySliceItem slice in TodayActivitySlices)
        {
            slice.IsFilteredOut = IsInstanceActivityDetailVisible && filteredSessionKeys.Contains(slice.SessionKey);
        }
        InstanceActivityChartVersion++;
        NotifyInstanceActivityDerivedProperties();
    }

    public void RebuildActivityCalendarCells()
    {
        ActivityCalendarCells.Clear();
        string selectedKey = SelectedActivityDate.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        foreach (CalendarDayCellItem cell in Batch1ImageProcessor.BuildActivityCalendarCells(
                     _activityCalendarYear,
                     _activityCalendarMonth,
                     _recordedActivityDateKeys,
                     selectedKey,
                     _hasConfirmedEmptyActivityDates))
        {
            ActivityCalendarCells.Add(cell);
        }
        OnPropertyChanged(nameof(ActivityCalendarMonthLabel));
        OnPropertyChanged(nameof(CanGoNextActivityCalendarMonth));
    }

    [RelayCommand]
    public void PrevActivityCalendarMonth()
    {
        DateTime prev = new DateTime(_activityCalendarYear, _activityCalendarMonth, 1).AddMonths(-1);
        _activityCalendarYear = prev.Year;
        _activityCalendarMonth = prev.Month;
        RebuildActivityCalendarCells();
    }

    [RelayCommand]
    public void NextActivityCalendarMonth()
    {
        if (!CanGoNextActivityCalendarMonth) return;
        DateTime next = new DateTime(_activityCalendarYear, _activityCalendarMonth, 1).AddMonths(1);
        _activityCalendarYear = next.Year;
        _activityCalendarMonth = next.Month;
        RebuildActivityCalendarCells();
    }

    public async Task SelectActivityCalendarDayAsync(string? dateKey)
    {
        if (string.IsNullOrWhiteSpace(dateKey)) return;
        if (!DateTime.TryParseExact(dateKey.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime dt))
        {
            return;
        }
        SelectedActivityDate = Batch1ImageProcessor.CreateLocalDateNoon(dt.Year, dt.Month, dt.Day);
        await LoadActivityForSelectedDateAsync();
    }

    public Task OpenInstanceActivityDetailHistoryAsync(InstanceActivityDetailGroup? group)
    {
        if (group == null || string.IsNullOrWhiteSpace(group.Location)) return Task.CompletedTask;
        if (DialogHost != null)
        {
            return DispatchDialogTaskAsync(() => DialogHost.OpenPreviousInstanceInfoAsync(group.Location, group.WorldName));
        }
        if (!string.IsNullOrWhiteSpace(group.WorldId))
        {
            OpenWorldDetail(group.WorldId, group.WorldName, group.Location);
        }
        return Task.CompletedTask;
    }

    public void OpenActivityPlayerProfile(InstanceActivityPlayerRow? row)
    {
        if (row == null) return;
        string uid = (row.UserId ?? string.Empty).Trim();
        string dname = (row.DisplayName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(uid) && string.IsNullOrEmpty(dname)) return;

        // Only fall back to displayName match for current user when userId is absent (prevents colliding with same-named strangers)
        if (CurrentUser != null &&
            ((!string.IsNullOrEmpty(uid) && string.Equals(uid, CurrentUser.UserId, StringComparison.OrdinalIgnoreCase)) ||
             (string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(dname) && string.Equals(dname, CurrentUser.DisplayName, StringComparison.OrdinalIgnoreCase))))
        {
            OpenCurrentUserDetail();
            return;
        }

        FriendItem? match = !string.IsNullOrEmpty(uid)
            ? AllFriends.FirstOrDefault(f => string.Equals(f.UserId, uid, StringComparison.OrdinalIgnoreCase))
            : AllFriends.FirstOrDefault(f => string.Equals(f.DisplayName, dname, StringComparison.OrdinalIgnoreCase));
        if (match != null)
        {
            OpenUserDetail(match);
            return;
        }

        // Resolve missing userId from active room or recent game logs before giving up
        if (string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(dname))
        {
            uid = InstancePlayers.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.UserId) && string.Equals(p.DisplayName, dname, StringComparison.OrdinalIgnoreCase))?.UserId
                  ?? GameLogEntries.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g.UserId) && string.Equals(g.DisplayName, dname, StringComparison.OrdinalIgnoreCase))?.UserId
                  ?? string.Empty;
        }

        if (!string.IsNullOrEmpty(uid))
        {
            OpenUserDetail(new FriendItem
            {
                UserId = uid,
                DisplayName = string.IsNullOrEmpty(dname) ? uid : dname,
                Location = row.Location
            });
            return;
        }

        // Graceful fallback when historical log lacks userId: navigate to Search pre-filled with displayName
        SearchKind = "user";
        SearchQuery = dname;
        ActiveNavKey = "search";
        GlobalStatusMessage = $"历史记录缺少「{dname}」的用户编号，已为您填入搜索框查询";
    }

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
            if (_config.IsConfigured) await LoadGalleryAsync();
            else ClearCloudGallery();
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

    // --- 14. OSC Chat Translator implemented in MainViewModel.ChatTranslator.cs ---

    // --- 15. Settings (1:1 Web Settings.vue Official 9 Cloud Tabs: system/security/desktop_migration/storage/interface/social/notifications/integrations/advanced) ---
    [ObservableProperty] private string _activeSettingsTab = "system";
    public bool IsSettingsSystemTab => string.Equals(ActiveSettingsTab, "system", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsSecurityTab => string.Equals(ActiveSettingsTab, "security", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsDesktopMigrationTab => string.Equals(ActiveSettingsTab, "desktop_migration", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsStorageTab => string.Equals(ActiveSettingsTab, "storage", StringComparison.OrdinalIgnoreCase) || string.Equals(ActiveSettingsTab, "cloud", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsInterfaceTab => string.Equals(ActiveSettingsTab, "interface", StringComparison.OrdinalIgnoreCase) || string.Equals(ActiveSettingsTab, "appearance", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsSocialTab => string.Equals(ActiveSettingsTab, "social", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsNotificationsTab => string.Equals(ActiveSettingsTab, "notifications", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsIntegrationsTab => string.Equals(ActiveSettingsTab, "integrations", StringComparison.OrdinalIgnoreCase) || string.Equals(ActiveSettingsTab, "native", StringComparison.OrdinalIgnoreCase);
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
        string normalized = string.Equals(value, "sessions", StringComparison.OrdinalIgnoreCase) ? "sessions" : "table";
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            GameLogViewMode = normalized;
            return;
        }
        OnPropertyChanged(nameof(IsGameLogSessionsMode));
        OnPropertyChanged(nameof(IsGameLogTableMode));
        if (_isHydratingConfig) return;
        SaveUiPreferencesQuietly();
        if (!_config.IsConfigured || !IsMainWorkspaceReady) return;
        if (IsGameLogSessionsMode)
        {
            if (_sessionsRawLocations.Count == 0) _ = LoadGameLogSessionsAsync();
            else RebuildGameLogSessionsFromRaw();
        }
        else
        {
            _ = LookupGameLogTableAsync();
        }
    }
    partial void OnGameLogVipOnlyChanged(bool value)
    {
        if (IsGameLogSessionsMode)
        {
            RebuildGameLogSessionsFromRaw();
            return;
        }
        _suppressGameLogPageSliceRebuild = true;
        try { GameLogPageIndex = 0; }
        finally { _suppressGameLogPageSliceRebuild = false; }
        RebuildFilteredGameLogTable();
        if (!_isHydratingConfig && _config.IsConfigured && IsMainWorkspaceReady)
        {
            _ = LookupGameLogTableAsync();
        }
    }
    partial void OnGameLogTypeFilterChanged(string value)
    {
        if (_suppressGameLogTypeFilterRebuild) return;
        RebuildFilteredGameLogTable();
    }
    partial void OnGameLogSearchQueryChanged(string value)
    {
        if (IsGameLogSessionsMode)
        {
            RebuildGameLogSessionsFromRaw();
            if (_isHydratingConfig || !_config.IsConfigured || !IsMainWorkspaceReady) return;
            // 1:1 Web `src/stores/gameLog/index.js`: when global search finds 0 matches in the loaded window (or query cleared), fetch batches from cloud.
            if (string.IsNullOrWhiteSpace(value) || (GameLogSessions.Count == 0 && GameLogSessionsHasMore))
            {
                ScheduleDebouncedGameLogLookup(string.IsNullOrWhiteSpace(value) ? 0 : 320);
            }
            return;
        }
        _gameLogLastLookupWasServerSearch = false;
        _suppressGameLogPageSliceRebuild = true;
        try { GameLogPageIndex = 0; }
        finally { _suppressGameLogPageSliceRebuild = false; }
        RebuildFilteredGameLogTable();
        if (_isHydratingConfig || !_config.IsConfigured || !IsMainWorkspaceReady) return;
        ScheduleDebouncedGameLogLookup(string.IsNullOrWhiteSpace(value) ? 0 : 320);
    }

    public void TriggerImmediateGameLogSearch()
    {
        CancelPendingGameLogSearchDebounce();
        if (IsGameLogSessionsMode)
        {
            RebuildGameLogSessionsFromRaw();
            if (_config.IsConfigured && IsMainWorkspaceReady)
            {
                _ = LoadGameLogSessionsAsync();
            }
            return;
        }
        _suppressGameLogPageSliceRebuild = true;
        try { GameLogPageIndex = 0; }
        finally { _suppressGameLogPageSliceRebuild = false; }
        if (_config.IsConfigured && IsMainWorkspaceReady)
        {
            _ = LookupGameLogTableAsync();
        }
        else
        {
            _gameLogLastLookupWasServerSearch = false;
            RebuildFilteredGameLogTable();
        }
    }

    private void ScheduleDebouncedGameLogLookup(int delayMs)
    {
        CancellationTokenSource? next = delayMs > 0 ? new CancellationTokenSource() : null;
        CancellationToken token = next?.Token ?? default;
        CancellationTokenSource? prev = Interlocked.Exchange(ref _gameLogSearchDebounceCts, next);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { /* ignore */ }
            try { prev.Dispose(); } catch { /* ignore */ }
        }
        if (next == null)
        {
            _ = IsGameLogSessionsMode ? LoadGameLogSessionsAsync() : LookupGameLogTableAsync();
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
                            _ = IsGameLogSessionsMode ? LoadGameLogSessionsAsync() : LookupGameLogTableAsync();
                        }
                    });
                }
            }
            catch { /* ignore cancellation */ }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _gameLogSearchDebounceCts, null, next), next))
                {
                    try { next.Dispose(); } catch { /* ignore */ }
                }
            }
        });
    }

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
        OnPropertyChanged(nameof(SearchUserResults));
        OnPropertyChanged(nameof(SearchGroupResults));
        OnPropertyChanged(nameof(SearchWorldResults));
        OnPropertyChanged(nameof(SearchAvatarResults));
        OnPropertyChanged(nameof(SearchListingResults));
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
    partial void OnSelectedHotWorldChanged(HotWorldStatItem? value) => OnPropertyChanged(nameof(HasSelectedHotWorld));
    partial void OnMutualSearchQueryChanged(string value) => RebuildMutualFriendStats();

    partial void OnActiveToolsTabChanged(string value)
    {
        if (!string.Equals(value, "auto_status", StringComparison.OrdinalIgnoreCase))
        {
            SyncAutoStatusPlayerThresholdText();
        }
        OnPropertyChanged(nameof(IsToolsHubTab));
        OnPropertyChanged(nameof(IsToolsGalleryTab));
        OnPropertyChanged(nameof(IsToolsMetaTab));
        OnPropertyChanged(nameof(IsToolsOscChatTab));
        NotifyAllToolsTabProperties();
        SyncNavActiveStates();
    }

    partial void OnActiveSettingsTabChanged(string value)
    {
        if (string.Equals(value, "media", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "vr", StringComparison.OrdinalIgnoreCase))
        {
            ActiveSettingsTab = "system";
            return;
        }
        CommitPendingNumericSettings();
        OnPropertyChanged(nameof(IsSettingsSystemTab));
        OnPropertyChanged(nameof(IsSettingsSecurityTab));
        OnPropertyChanged(nameof(IsSettingsDesktopMigrationTab));
        OnPropertyChanged(nameof(IsSettingsStorageTab));
        OnPropertyChanged(nameof(IsSettingsInterfaceTab));
        OnPropertyChanged(nameof(IsSettingsSocialTab));
        OnPropertyChanged(nameof(IsSettingsNotificationsTab));
        OnPropertyChanged(nameof(IsSettingsIntegrationsTab));
        OnPropertyChanged(nameof(IsSettingsAdvancedTab));
        OnCloudSettingsTabActivated(value);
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
        NotifyChatDeviceDerivedProperties();
        OnPropertyChanged(nameof(OscCounterText));
    }

    public void RebuildFilteredFeed()
    {
        var favSet = new HashSet<string>(CollectFeedVipUserIds(), StringComparer.OrdinalIgnoreCase);
        string q = (FeedSearchQuery ?? string.Empty).Trim();
        string dateFromIso = HasFeedDateFilter
            ? BuildFeedDateIsoBound(FeedDateFromApplied, isEndOfDay: false)
            : (string.IsNullOrEmpty(q) ? (FeedPagination?.ActiveDateFromIso ?? string.Empty) : string.Empty);
        string dateToIso = HasFeedDateFilter
            ? BuildFeedDateIsoBound(FeedDateToApplied, isEndOfDay: true)
            : (string.IsNullOrEmpty(q) ? (FeedPagination?.ActiveDateToIso ?? string.Empty) : string.Empty);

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
        RebuildFilteredGameLogTable();
        RebuildGameLogSessionsFromRaw();
    }

    public void RebuildFilteredGameLogTable()
    {
        var favSet = new HashSet<string>(CollectFeedVipUserIds(), StringComparer.OrdinalIgnoreCase);
        string q = (GameLogSearchQuery ?? string.Empty).Trim();
        string dateFromIso = string.IsNullOrEmpty(q) ? (GameLogPagination?.ActiveDateFromIso ?? string.Empty) : string.Empty;
        string dateToIso = string.IsNullOrEmpty(q) ? (GameLogPagination?.ActiveDateToIso ?? string.Empty) : string.Empty;

        var list = new List<GameLogRowItem>(GameLogEntries.Count);
        foreach (GameLogRowItem row in GameLogEntries)
        {
            if (GameLogVipOnly &&
                !string.Equals(row.Type, "Location", StringComparison.OrdinalIgnoreCase) &&
                !favSet.Contains(row.UserId))
            {
                continue;
            }
            if (_selectedGameLogTypes.Count > 0 && !_selectedGameLogTypes.Contains(row.Type)) continue;
            if (!string.IsNullOrEmpty(dateFromIso) && !string.IsNullOrEmpty(row.CreatedAt) &&
                string.CompareOrdinal(row.CreatedAt, dateFromIso) < 0) continue;
            if (!string.IsNullOrEmpty(dateToIso) && !string.IsNullOrEmpty(row.CreatedAt) &&
                string.CompareOrdinal(row.CreatedAt, dateToIso) > 0) continue;
            if (!_gameLogLastLookupWasServerSearch && !string.IsNullOrEmpty(q) &&
                !(row.DisplayName ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(row.WorldName ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(row.LocationDisplayText ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(row.TableDetailText ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(row.Location ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            list.Add(row);
        }

        if (GameLogSortAscending)
        {
            list.Sort((a, b) => string.CompareOrdinal(a.CreatedAt ?? string.Empty, b.CreatedAt ?? string.Empty));
        }
        else
        {
            list.Sort((a, b) => string.CompareOrdinal(b.CreatedAt ?? string.Empty, a.CreatedAt ?? string.Empty));
        }

        FilteredGameLogEntries.Clear();
        foreach (GameLogRowItem item in list) FilteredGameLogEntries.Add(item);

        int maxPageIndex = Math.Max(0, GameLogTotalPagesDisplay - 1);
        if (GameLogPageIndex > maxPageIndex)
        {
            _suppressGameLogPageSliceRebuild = true;
            try { GameLogPageIndex = maxPageIndex; }
            finally { _suppressGameLogPageSliceRebuild = false; }
        }
        RebuildPagedGameLogSlice();
    }

    private void RebuildPagedGameLogSlice()
    {
        int pageSize = Services.Batch1ImageProcessor.NormalizeFeedPageSize(GameLogPageSize);
        int maxPageIndex = Math.Max(0, GameLogTotalPagesDisplay - 1);
        int idx = Math.Clamp(GameLogPageIndex, 0, maxPageIndex);
        if (idx != GameLogPageIndex)
        {
            _suppressGameLogPageSliceRebuild = true;
            try { GameLogPageIndex = idx; }
            finally { _suppressGameLogPageSliceRebuild = false; }
        }

        PagedGameLogEntries.Clear();
        int start = idx * pageSize;
        int end = Math.Min(FilteredGameLogEntries.Count, start + pageSize);
        for (int i = start; i < end; i++)
        {
            PagedGameLogEntries.Add(FilteredGameLogEntries[i]);
        }
        NotifyGameLogPaginationFlags();
    }

    /// <summary>
    /// 1:1 Web `useGameLogStore.rebuildSessions`: builds session segments exclusively from true `Location` segments
    /// (falling back to `Location` rows in `GameLogEntries` only when raw session segments are not yet fetched),
    /// applies VIP / event-type / date-range / search filters without EVER turning a player's displayName into a world header.
    /// </summary>
    public void RebuildGameLogSessionsFromRaw()
    {
        IReadOnlyList<Services.Batch1ImageProcessor.GameLogLocationSegmentRaw> rawLocs = _sessionsRawLocations;
        IReadOnlyList<Services.Batch1ImageProcessor.GameLogSessionRawEvent> rawEvs = _sessionsRawEvents;

        if (rawLocs.Count == 0 && GameLogEntries.Count > 0)
        {
            var derivedLocs = new List<Services.Batch1ImageProcessor.GameLogLocationSegmentRaw>();
            var derivedEvs = new List<Services.Batch1ImageProcessor.GameLogSessionRawEvent>();
            foreach (GameLogRowItem row in GameLogEntries)
            {
                if (string.Equals(row.Type, "Location", StringComparison.OrdinalIgnoreCase))
                {
                    derivedLocs.Add(new Services.Batch1ImageProcessor.GameLogLocationSegmentRaw
                    {
                        Id = row.Id,
                        CreatedAt = row.CreatedAt,
                        Location = row.Location,
                        WorldId = row.WorldId,
                        WorldName = row.WorldName,
                        GroupName = row.GroupName,
                        TimeMs = row.DurationMs
                    });
                }
                else if (row.Type is "OnPlayerJoined" or "OnPlayerLeft" or "VideoPlay")
                {
                    derivedEvs.Add(new Services.Batch1ImageProcessor.GameLogSessionRawEvent
                    {
                        Type = row.Type,
                        CreatedAt = row.CreatedAt,
                        DisplayName = row.DisplayName,
                        UserId = row.UserId,
                        Location = row.Location,
                        VideoUrl = row.VideoUrl,
                        VideoName = row.VideoName,
                        VideoId = row.VideoId,
                        IsFriend = row.IsFriend,
                        IsFavorite = row.IsFavorite
                    });
                }
            }
            rawLocs = derivedLocs;
            rawEvs = derivedEvs;
        }

        // Filter events (1:1 Web `filterSessionsEventsByFilters`)
        IEnumerable<Services.Batch1ImageProcessor.GameLogSessionRawEvent> filteredEvents = rawEvs;
        if (GameLogVipOnly)
        {
            filteredEvents = filteredEvents.Where(e => e.Type == "VideoPlay" || e.IsFavorite);
        }
        if (_selectedSessionsEventTypes.Count > 0)
        {
            filteredEvents = filteredEvents.Where(e => _selectedSessionsEventTypes.Contains(e.Type));
        }

        List<GameLogSessionGroup> built = Services.Batch1ImageProcessor.BuildGameLogSessions(
            rawLocs,
            filteredEvents.ToList(),
            isGameRunning: VrcRunning);

        // Date range filter on location segments (1:1 Web `filterSessionsSegmentsByDateRange`)
        string fromIso = BuildFeedDateIsoBound(GameLogDateFromApplied, isEndOfDay: false);
        string toIso = BuildFeedDateIsoBound(GameLogDateToApplied, isEndOfDay: true);
        if (!string.IsNullOrEmpty(fromIso) || !string.IsNullOrEmpty(toIso))
        {
            built = built.Where(seg =>
            {
                if (!string.IsNullOrEmpty(fromIso) && string.CompareOrdinal(seg.CreatedAt, fromIso) < 0) return false;
                if (!string.IsNullOrEmpty(toIso) && string.CompareOrdinal(seg.CreatedAt, toIso) > 0) return false;
                return true;
            }).ToList();
        }

        // Search filter (1:1 Web `applySessionsSearchFilter`)
        string q = (GameLogSearchQuery ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(q))
        {
            var matchedSegments = new List<GameLogSessionGroup>();
            foreach (GameLogSessionGroup seg in built)
            {
                bool headerMatch =
                    seg.WorldName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    seg.LocationDisplayText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    seg.Location.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (headerMatch)
                {
                    matchedSegments.Add(seg);
                    continue;
                }

                var matchedEvents = new List<GameLogSessionEventItem>();
                foreach (GameLogSessionEventItem ev in seg.Events)
                {
                    if (ev.IsAggregatedGroup)
                    {
                        foreach (GameLogSessionMemberItem member in ev.Members)
                        {
                            if (member.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
                            {
                                matchedEvents.Add(new GameLogSessionEventItem
                                {
                                    Type = ev.IsJoinGroup ? "OnPlayerJoined" : "OnPlayerLeft",
                                    CreatedAt = member.CreatedAt,
                                    DisplayName = member.DisplayName,
                                    UserId = member.UserId,
                                    Location = seg.Location,
                                    IsFriend = member.IsFriend,
                                    IsFavorite = member.IsFavorite
                                });
                            }
                        }
                    }
                    else if (ev.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                             ev.VideoName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                             ev.VideoUrl.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedEvents.Add(ev);
                    }
                }

                if (matchedEvents.Count > 0)
                {
                    var clone = new GameLogSessionGroup
                    {
                        Id = seg.Id,
                        CreatedAt = seg.CreatedAt,
                        Location = seg.Location,
                        WorldId = seg.WorldId,
                        WorldName = seg.WorldName,
                        GroupName = seg.GroupName,
                        DurationMs = seg.DurationMs,
                        IsLatest = seg.IsLatest,
                        IsGameRunning = seg.IsGameRunning
                    };
                    int j = 0, l = 0, v = 0;
                    foreach (var mev in matchedEvents)
                    {
                        clone.Events.Add(mev);
                        if (mev.IsSingleJoin) j++;
                        else if (mev.IsSingleLeft) l++;
                        else if (mev.IsVideoPlay) v++;
                    }
                    clone.JoinCount = j;
                    clone.LeaveCount = l;
                    clone.VideoCount = v;
                    matchedSegments.Add(clone);
                }
            }
            built = matchedSegments;
        }

        GameLogSessions.Clear();
        foreach (GameLogSessionGroup seg in built) GameLogSessions.Add(seg);
        OnPropertyChanged(nameof(HasGameLogSessions));
        OnPropertyChanged(nameof(ShowGameLogSessionsFooter));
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
        NotifyInstanceActivityDerivedProperties();
        OnPropertyChanged(nameof(HotWorldsTotalVisits));
        OnPropertyChanged(nameof(HotWorldsRisingCount));
        OnPropertyChanged(nameof(HotWorldsCoolingCount));
        OnPropertyChanged(nameof(HasHotWorldsRising));
        OnPropertyChanged(nameof(HasHotWorldsCooling));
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
        string dateFrom = HasFeedDateFilter
            ? BuildFeedDateIsoBound(FeedDateFromApplied, isEndOfDay: false)
            : (FeedPagination?.ActiveDateFromIso ?? string.Empty);
        string dateTo = HasFeedDateFilter
            ? BuildFeedDateIsoBound(FeedDateToApplied, isEndOfDay: true)
            : (FeedPagination?.ActiveDateToIso ?? string.Empty);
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
        if (IsGameLogSessionsMode)
        {
            await LoadMoreGameLogSessionsAsync();
            return;
        }
        bool wasOnLastPage = GameLogPageIndex + 1 >= GameLogTotalPagesDisplay;
        int prevTotalPages = GameLogTotalPagesDisplay;
        int added = await LoadMoreGameLogHistoryAsync();
        if (added > 0 && wasOnLastPage && GameLogTotalPagesDisplay > prevTotalPages)
        {
            GameLogPageIndex = Math.Min(GameLogPageIndex + 1, GameLogTotalPagesDisplay - 1);
        }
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
            if (removed > 0) InvalidateSwrCacheKey("friends_full");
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
            InvalidateSwrCacheKey("notifications");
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
                InvalidateSwrCacheKey("moderation");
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
            if (done > 0) InvalidateSwrCacheKey("moderation");
            GlobalStatusMessage = $"已批量撤销 {done}/{targets.Count} 条记录";
        });
    }

    [RelayCommand]
    public async Task PrevActivityDateAsync()
    {
        DateTimeOffset? target = Batch1ImageProcessor.NavigateActivityRecordedDate(
            _recordedActivityDateKeys, SelectedActivityDate, isNext: false, _hasConfirmedEmptyActivityDates);
        if (target == null) return;
        SelectedActivityDate = target.Value;
        await LoadActivityForSelectedDateAsync();
    }

    [RelayCommand]
    public async Task NextActivityDateAsync()
    {
        DateTimeOffset? target = Batch1ImageProcessor.NavigateActivityRecordedDate(
            _recordedActivityDateKeys, SelectedActivityDate, isNext: true, _hasConfirmedEmptyActivityDates);
        if (target == null) return;
        SelectedActivityDate = target.Value;
        await LoadActivityForSelectedDateAsync();
    }

    [RelayCommand]
    public async Task LoadActivityForSelectedDateAsync()
    {
        if (!_config.IsConfigured) return;
        IsLoading = true;
        try
        {
            await LoadActivityCoreAsync(allowAutoJumpToLatest: false);
            RebuildChartsDerivedViews();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    private string ResolveKnownActivityWorldName(string worldId)
    {
        if (string.IsNullOrWhiteSpace(worldId)) return string.Empty;
        if (_activityWorldNameCache.TryGetValue(worldId, out string? cached) && !string.IsNullOrWhiteSpace(cached))
            return cached;
        FriendItem? friendMatch = AllFriends.FirstOrDefault(f => string.Equals(f.WorldId, worldId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(f.WorldName));
        if (friendMatch != null)
        {
            CacheActivityWorldName(worldId, friendMatch.WorldName);
            return friendMatch.WorldName;
        }
        HotWorldStatItem? hotMatch = HotWorlds.FirstOrDefault(h => string.Equals(h.WorldId, worldId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(h.WorldName));
        if (hotMatch != null)
        {
            CacheActivityWorldName(worldId, hotMatch.WorldName);
            return hotMatch.WorldName;
        }
        GameLogRowItem? logMatch = GameLogEntries.FirstOrDefault(g => string.Equals(g.WorldId, worldId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(g.WorldName));
        if (logMatch != null)
        {
            CacheActivityWorldName(worldId, logMatch.WorldName);
            return logMatch.WorldName;
        }
        if (!string.IsNullOrWhiteSpace(CurrentInstanceLocation) &&
            string.Equals(VrchatLocationParser.ParseLocation(CurrentInstanceLocation).WorldId, worldId, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(CurrentInstanceWorldName) &&
            CurrentInstanceWorldName != "—")
        {
            CacheActivityWorldName(worldId, CurrentInstanceWorldName);
            return CurrentInstanceWorldName;
        }
        return string.Empty;
    }

    internal async Task LoadActivityCoreAsync(bool allowAutoJumpToLatest)
    {
        if (!_config.IsConfigured || Volatile.Read(ref _disposed) != 0) return;
        CancellationToken ct = SnapshotLifeToken();
        if (ct.IsCancellationRequested) return;

        int mySeq = Interlocked.Increment(ref _activityLoadSeq);
        IsInstanceActivityLoading = true;
        try
        {
            string uid = CurrentUser?.UserId ?? string.Empty;
            string dname = CurrentUser?.DisplayName ?? string.Empty;

            // Isolate `/dates` transient errors so a slow/failing dates index never discards primary activity data
            Task<(bool Ok, HashSet<string> Dates)> datesTask = FetchActivityDatesSafeAsync(uid, ct);
            Task<InstanceActivityFetchResult> actTask = _cloud.FetchInstanceActivityAsync(_config, SelectedActivityDate, uid, dname, ct);
            await Task.WhenAll(datesTask, actTask);
            if (mySeq != Volatile.Read(ref _activityLoadSeq) || ct.IsCancellationRequested) return;

            var (datesOk, datesSet) = datesTask.Result;
            if (datesOk)
            {
                _recordedActivityDateKeys.Clear();
                foreach (string dk in datesSet) _recordedActivityDateKeys.Add(dk);
                _hasConfirmedEmptyActivityDates = _recordedActivityDateKeys.Count == 0;
                _hasLoadedInitialActivityDate = true;
            }

            InstanceActivityFetchResult fetched = actTask.Result;
            if (allowAutoJumpToLatest &&
                fetched.CurrentUserRows.Count == 0 &&
                fetched.DetailByLocation.Count == 0 &&
                _recordedActivityDateKeys.Count > 0)
            {
                DateTimeOffset? latestDate = Batch1ImageProcessor.ResolveLatestRecordedDateBeforeOrOn(_recordedActivityDateKeys, DateTimeOffset.Now);
                if (latestDate.HasValue &&
                    !string.Equals(latestDate.Value.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                                   SelectedActivityDate.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                                   StringComparison.Ordinal))
                {
                    SelectedActivityDate = latestDate.Value;
                    fetched = await _cloud.FetchInstanceActivityAsync(_config, SelectedActivityDate, uid, dname, ct);
                    if (mySeq != Volatile.Read(ref _activityLoadSeq) || ct.IsCancellationRequested) return;
                }
            }

            ApplyInstanceActivityFetchResult(fetched);
            RebuildActivityCalendarCells();

            var missingWorldIds = TodayActivitySlices
                .Select(s => s.WorldId)
                .Concat(InstanceActivityDetailGroups.Select(g => g.WorldId))
                .Where(id => !string.IsNullOrWhiteSpace(id) && id.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(ResolveKnownActivityWorldName(id)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(16)
                .ToList();
            if (missingWorldIds.Count > 0)
            {
                _ = HydrateActivityWorldNamesAsync(missingWorldIds, mySeq, ct);
            }
        }
        finally
        {
            if (mySeq == Volatile.Read(ref _activityLoadSeq))
            {
                IsInstanceActivityLoading = false;
                NotifyInstanceActivityDerivedProperties();
            }
        }
    }

    private async Task<(bool Ok, HashSet<string> Dates)> FetchActivityDatesSafeAsync(string uid, CancellationToken ct)
    {
        try
        {
            HashSet<string> dates = await _cloud.FetchInstanceActivityDatesAsync(_config, uid, ct);
            return (true, dates);
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return (false, new HashSet<string>(StringComparer.Ordinal));
        }
    }

    public void ApplyInstanceActivityFetchResult(InstanceActivityFetchResult fetched)
    {
        var friendIds = new HashSet<string>(
            AllFriends.Select(f => f.UserId).Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
        var favIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in _friendFavoriteIds.Keys)
        {
            if (!string.IsNullOrWhiteSpace(id)) favIds.Add(id.Trim());
        }
        foreach (string id in CollectLocalFavoriteFriendIds())
        {
            if (!string.IsNullOrWhiteSpace(id)) favIds.Add(id.Trim());
        }
        foreach (FriendItem f in AllFriends)
        {
            if (f.IsFavorite && !string.IsNullOrWhiteSpace(f.UserId)) favIds.Add(f.UserId.Trim());
        }

        var (slices, details) = Batch1ImageProcessor.BuildInstanceActivityViewData(
            fetched,
            CurrentUser?.UserId,
            CurrentUser?.DisplayName,
            friendIds,
            favIds,
            ResolveKnownActivityWorldName);

        TodayActivitySlices.Clear();
        foreach (ActivitySliceItem s in slices) TodayActivitySlices.Add(s);

        InstanceActivityDetailGroups.Clear();
        foreach (InstanceActivityDetailGroup g in details) InstanceActivityDetailGroups.Add(g);

        RebuildInstanceActivityFilterState();
    }

    private async Task HydrateActivityWorldNamesAsync(List<string> worldIds, int expectedSeq, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested) return;
        try
        {
            DesktopConfig cfgSnapshot = _config.Clone();
            using var gate = new SemaphoreSlim(4, 4);
            var tasks = worldIds.Select(async wid =>
            {
                bool acquired = false;
                try
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    acquired = true;
                    if (expectedSeq != Volatile.Read(ref _activityLoadSeq) || ct.IsCancellationRequested)
                        return (wid, string.Empty);
                    var (ok, _, world) = await _cloud.FetchWorldFullAsync(cfgSnapshot, wid, ct: ct).ConfigureAwait(false);
                    if (ok && world != null && !string.IsNullOrWhiteSpace(world.Name))
                    {
                        return (wid, world.Name.Trim());
                    }
                }
                catch (OperationCanceledException) { /* expected on cancel/dispose */ }
                catch (ObjectDisposedException) { /* expected on shutdown */ }
                catch { /* non-fatal world name lookup */ }
                finally
                {
                    if (acquired) gate.Release();
                }
                return (wid, string.Empty);
            });
            var resolved = await Task.WhenAll(tasks).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested || expectedSeq != Volatile.Read(ref _activityLoadSeq))
                return;

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested || expectedSeq != Volatile.Read(ref _activityLoadSeq))
                    return;
                bool changed = false;
                foreach (var (wid, name) in resolved)
                {
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    CacheActivityWorldName(wid, name);
                    foreach (ActivitySliceItem s in TodayActivitySlices)
                    {
                        if (string.Equals(s.WorldId, wid, StringComparison.OrdinalIgnoreCase))
                        {
                            s.WorldName = name;
                            changed = true;
                        }
                    }
                    foreach (InstanceActivityDetailGroup g in InstanceActivityDetailGroups)
                    {
                        if (string.Equals(g.WorldId, wid, StringComparison.OrdinalIgnoreCase))
                        {
                            g.WorldName = name;
                            changed = true;
                        }
                    }
                }
                if (changed)
                {
                    InstanceActivityChartVersion++;
                    NotifyInstanceActivityDerivedProperties();
                }
            });
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (ObjectDisposedException) { /* ignore */ }
        catch { /* non-fatal background enrichment */ }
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
                ReplaceInspectedScreenshotBitmap(null);
                InspectedScreenshotMetaJson = "未在本机检测到 VRChat 照片目录，请先在 VRChat 内截图后再重试。";
                return;
            }
            string? latest = Directory.EnumerateFiles(photosDir, "*.png", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (latest == null)
            {
                InspectedScreenshotPath = photosDir;
                ReplaceInspectedScreenshotBitmap(null);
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

    private void ReplaceInspectedScreenshotBitmap(Bitmap? next)
    {
        Bitmap? oldBmp = InspectedScreenshotBitmap;
        InspectedScreenshotBitmap = next;
        if (oldBmp != null && !ReferenceEquals(oldBmp, next))
        {
            try { oldBmp.Dispose(); } catch { /* ignore */ }
        }
    }

    private static bool TryReadPngWidth(byte[] bytes, out int width)
    {
        width = 0;
        if (bytes.Length < 24) return false;
        // PNG signature (8B) + IHDR length (4B) + "IHDR" (4B) + big-endian uint32 width (4B)
        if (bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47 ||
            bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
        {
            return false;
        }
        uint w = ((uint)bytes[16] << 24) | ((uint)bytes[17] << 16) | ((uint)bytes[18] << 8) | bytes[19];
        if (w == 0 || w > int.MaxValue) return false;
        width = (int)w;
        return true;
    }

    public void InspectScreenshotFilePath(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            InspectedScreenshotPath = path;
            byte[] bytes = File.ReadAllBytes(path);
            Bitmap decoded;
            using (var ms = new MemoryStream(bytes, writable: false))
            {
                // Cap screenshot preview decode width to 1280px only when wider than 1280px so small PNGs are never upscaled.
                decoded = TryReadPngWidth(bytes, out int pngWidth) && pngWidth > 1280
                    ? Bitmap.DecodeToWidth(ms, 1280)
                    : new Bitmap(ms);
            }
            ReplaceInspectedScreenshotBitmap(decoded);
            string? json = LightweightPngMetadataWriter.TryReadItxtDescription(bytes);
            InspectedScreenshotMetaJson = string.IsNullOrWhiteSpace(json)
                ? "该 PNG 尚未包含 VRCXD v2 Description iTXt 元数据块。"
                : json;
        }
        catch (Exception ex)
        {
            ReplaceInspectedScreenshotBitmap(null);
            InspectedScreenshotMetaJson = $"读取失败：{ex.Message}";
        }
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
        FeedPagination?.ResetDateNavigator();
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
            if (_sessionsRawEvents.Count > 0)
            {
                _sessionsRawEvents.RemoveAll(ev =>
                    string.Equals(ev.Type, row.Type, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(ev.CreatedAt, row.CreatedAt, StringComparison.Ordinal) &&
                    (string.IsNullOrEmpty(row.VideoUrl) || string.Equals(ev.VideoUrl, row.VideoUrl, StringComparison.Ordinal)) &&
                    (string.IsNullOrEmpty(row.DisplayName) || string.Equals(ev.DisplayName, row.DisplayName, StringComparison.Ordinal)));
                RebuildGameLogSessionsFromRaw();
            }
            RebuildFilteredGameLog();
            Interlocked.Increment(ref _gameLogLookupEpoch);
            Interlocked.Increment(ref _gameLogSessionsEpoch);
            InvalidateSwrCachePrefix("gamelog_");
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
            InvalidateSwrCacheKey("friend_log");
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
                InvalidateSwrCacheKey("friends_full");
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
            InvalidateSwrCacheKey("moderation");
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
            InvalidateSwrCacheKey("moderation");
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
                FileName = "https://github.com/nuomew/VRCX-Worker",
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
