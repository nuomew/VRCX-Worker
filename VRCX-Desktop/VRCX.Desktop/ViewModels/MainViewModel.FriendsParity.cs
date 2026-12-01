using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private readonly ConcurrentDictionary<string, string> _friendFavoriteIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _friendFavoriteGroups = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _hasLoadedRemoteFavorites;
    private int _worldEnrichInFlight;
    private int _durationTickCounter;

    [ObservableProperty] private bool _isSidebarRefreshing;
    [ObservableProperty] private bool _isSidebarMeExpanded = true;
    [ObservableProperty] private bool _isSidebarVipExpanded = true;
    [ObservableProperty] private bool _isSidebarOnlineExpanded = true;
    [ObservableProperty] private bool _isSidebarSameInstanceExpanded = true;
    [ObservableProperty] private bool _isSidebarActiveExpanded = true;
    [ObservableProperty] private bool _isSidebarOfflineExpanded = true;
    [ObservableProperty] private bool _sidebarSameInstanceAboveFavorites = true;
    [ObservableProperty] private bool _sidebarHideFriendsInSameInstance = true;

    public ObservableCollection<WorldLocationGroup> SameInstanceGroups { get; } = new();
    public ObservableCollection<FriendItem> VisibleFavoriteOnlineFriends { get; } = new();
    public ObservableCollection<FriendItem> VisibleOnlineFriends { get; } = new();

    public bool HasFavoriteOnlineFriends => SidebarSplitFavoriteFriends && VisibleFavoriteOnlineFriends.Count > 0;
    public bool HasSameInstanceGroups => SidebarGroupByInstance && SameInstanceGroups.Count > 0;
    public bool HasSameInstanceAboveFavorites => HasSameInstanceGroups && SidebarSameInstanceAboveFavorites;
    public bool HasSameInstanceBelowFavorites => HasSameInstanceGroups && !SidebarSameInstanceAboveFavorites;
    public IEnumerable<WorldLocationGroup> SameInstanceGroupsAbove =>
        HasSameInstanceAboveFavorites ? SameInstanceGroups : Array.Empty<WorldLocationGroup>();
    public IEnumerable<WorldLocationGroup> SameInstanceGroupsBelow =>
        HasSameInstanceBelowFavorites ? SameInstanceGroups : Array.Empty<WorldLocationGroup>();
    public IEnumerable<FriendItem> VisibleOfflineFriends =>
        HasOfflineFriendsVisible && IsSidebarOfflineExpanded ? OfflineFriends : Array.Empty<FriendItem>();
    public bool HasVisibleOnlineFriends => VisibleOnlineFriends.Count > 0;
    public bool HasActiveWebFriends => ActiveWebFriends.Count > 0;
    public bool HasOfflineFriendsVisible => SidebarShowOfflineFriends && OfflineFriends.Count > 0;
    public bool HasUnreadNotifications => Notifications.Count > 0;
    public string VisibleOnlineFriendsHeader => $"在线 — {VisibleOnlineFriends.Count}";

    partial void OnIsSidebarOfflineExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(VisibleOfflineFriends));
        if (value && SidebarShowOfflineFriends)
        {
            EnsureMissingFriendAvatarsLoaded();
        }
    }

    partial void OnSidebarSameInstanceAboveFavoritesChanged(bool value)
    {
        OnPropertyChanged(nameof(HasSameInstanceAboveFavorites));
        OnPropertyChanged(nameof(HasSameInstanceBelowFavorites));
        OnPropertyChanged(nameof(SameInstanceGroupsAbove));
        OnPropertyChanged(nameof(SameInstanceGroupsBelow));
        RebuildVisibleOnlineFriends();
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
    }

    partial void OnSidebarHideFriendsInSameInstanceChanged(bool value)
    {
        RebuildVisibleOnlineFriends();
        if (!_isHydratingConfig) SaveUiPreferencesQuietly();
    }

    private void RebuildVisibleOnlineFriends()
    {
        VisibleFavoriteOnlineFriends.Clear();
        VisibleOnlineFriends.Clear();
        HashSet<string>? groupedIds = null;
        if (SidebarGroupByInstance && SidebarHideFriendsInSameInstance && SameInstanceGroups.Count > 0)
        {
            groupedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (WorldLocationGroup grp in SameInstanceGroups)
            {
                foreach (FriendItem gf in grp.Friends)
                {
                    if (!string.IsNullOrWhiteSpace(gf.UserId)) groupedIds.Add(gf.UserId);
                }
            }
        }

        foreach (FriendItem f in FavoriteOnlineFriends)
        {
            if (groupedIds != null && groupedIds.Contains(f.UserId)) continue;
            VisibleFavoriteOnlineFriends.Add(f);
        }

        foreach (FriendItem f in OnlineFriends)
        {
            if (groupedIds != null && groupedIds.Contains(f.UserId)) continue;
            VisibleOnlineFriends.Add(f);
        }

        NotifySidebarGroupFlags();
    }

    private void NotifySidebarGroupFlags()
    {
        OnPropertyChanged(nameof(HasFavoriteOnlineFriends));
        OnPropertyChanged(nameof(HasSameInstanceGroups));
        OnPropertyChanged(nameof(HasSameInstanceAboveFavorites));
        OnPropertyChanged(nameof(HasSameInstanceBelowFavorites));
        OnPropertyChanged(nameof(SameInstanceGroupsAbove));
        OnPropertyChanged(nameof(SameInstanceGroupsBelow));
        OnPropertyChanged(nameof(HasVisibleOnlineFriends));
        OnPropertyChanged(nameof(VisibleOnlineFriendsHeader));
        OnPropertyChanged(nameof(HasActiveWebFriends));
        OnPropertyChanged(nameof(HasOfflineFriendsVisible));
        OnPropertyChanged(nameof(VisibleOfflineFriends));
        OnPropertyChanged(nameof(HasUnreadNotifications));
        OnPropertyChanged(nameof(TotalOnlineFriendsCount));
        OnPropertyChanged(nameof(OnlineFriendsCount));
        OnPropertyChanged(nameof(TotalFriendsCount));
        OnPropertyChanged(nameof(OnlineCompactCountText));
        OnPropertyChanged(nameof(OnlineRatioBadge));
    }

    [RelayCommand]
    public void OpenCurrentUserDetail()
    {
        if (CurrentUser == null || string.IsNullOrWhiteSpace(CurrentUser.UserId))
        {
            OpenVrcLoginDialog();
            return;
        }

        var meItem = new FriendItem
        {
            UserId = CurrentUser.UserId,
            DisplayName = CurrentUser.DisplayName,
            State = "online",
            Status = CurrentUser.Status,
            StatusDescription = CurrentUser.StatusDescription,
            Bio = CurrentUser.Bio,
            AvatarThumbnailUrl = CurrentUser.AvatarThumbnailUrl,
            FullAvatarImageUrl = !string.IsNullOrWhiteSpace(CurrentUser.FullAvatarImageUrl)
                ? CurrentUser.FullAvatarImageUrl
                : CurrentUser.AvatarThumbnailUrl,
            AvatarBitmap = CurrentUserAvatarBitmap,
            TrustRank = CurrentUser.TrustRank,
            TrustColorHex = CurrentUser.TrustColorHex,
            Location = string.IsNullOrWhiteSpace(CurrentInstanceLocation) ? "offline" : CurrentInstanceLocation,
            WorldName = string.IsNullOrWhiteSpace(CurrentInstanceWorldName) || CurrentInstanceWorldName == "—"
                ? string.Empty
                : CurrentInstanceWorldName
        };
        OpenUserDetail(meItem);
    }

    [RelayCommand]
    public async Task RefreshSidebarFriendsAsync()
    {
        if (!_config.IsConfigured || IsSidebarRefreshing) return;
        IsSidebarRefreshing = true;
        try
        {
            _imageCache.ClearFailedCache();
            await LoadDirectVrchatFriendsWithParityAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally
        {
            Dispatcher.UIThread.Post(() => IsSidebarRefreshing = false);
        }
    }

    [RelayCommand]
    public async Task OpenNotificationsCenterAsync()
    {
        await SelectNavAsync("notifications");
    }

    public async Task LoadDirectVrchatFriendsWithParityAsync()
    {
        string capturedScope = CurrentSwrScopeKey;
        long capturedSessionEpoch = CurrentSwrSessionEpoch;
        try
        {
            Task<List<FriendItem>> onlineTask = _cloud.FetchVrchatFriendsDirectAsync(_config, offline: false, _lifeCts.Token);
            Task<List<FriendItem>> offlineTask = _cloud.FetchVrchatFriendsDirectAsync(_config, offline: true, _lifeCts.Token);
            Task<Dictionary<string, (string FavoriteId, string GroupTag)>> favTask = _cloud.FetchFriendFavoriteMapAsync(_config, _lifeCts.Token);

            await Task.WhenAll(onlineTask, offlineTask, favTask).ConfigureAwait(false);
            if (CurrentSwrSessionEpoch != capturedSessionEpoch || !IsCloudAuthenticated || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _friendFavoriteIds.Clear();
            _friendFavoriteGroups.Clear();
            foreach (var kv in favTask.Result)
            {
                _friendFavoriteIds[kv.Key] = kv.Value.FavoriteId;
                if (!string.IsNullOrWhiteSpace(kv.Value.GroupTag))
                {
                    _friendFavoriteGroups[kv.Key] = kv.Value.GroupTag.Trim();
                }
            }
            _hasLoadedRemoteFavorites = true;

            CurrentUserProfile? cur = CurrentUser;
            var merged = new Dictionary<string, FriendItem>(StringComparer.OrdinalIgnoreCase);
            foreach (FriendItem f in offlineTask.Result)
            {
                if (string.IsNullOrWhiteSpace(f.State))
                {
                    if (cur?.ActiveFriendIds.Contains(f.UserId) == true) f.State = "active";
                    else if (cur?.OfflineFriendIds.Contains(f.UserId) == true) f.State = "offline";
                    else if (cur?.OnlineFriendIds.Contains(f.UserId) == true) f.State = "online";
                    else f.State = f.IsActiveWeb ? "active" : "offline";
                }
                merged[f.UserId] = f;
            }
            foreach (FriendItem f in onlineTask.Result)
            {
                if (string.IsNullOrWhiteSpace(f.State))
                {
                    if (cur?.ActiveFriendIds.Contains(f.UserId) == true) f.State = "active";
                    else if (cur?.OnlineFriendIds.Contains(f.UserId) == true) f.State = "online";
                    else f.State = string.Equals(f.Platform, "web", StringComparison.OrdinalIgnoreCase) ? "active" : "online";
                }
                merged[f.UserId] = f;
            }

            ApplyLocalAndRemoteFavoriteFlags(merged.Values);

            Dispatcher.UIThread.Post(() =>
            {
                // Guard against cross-account SWR cache poisoning if account/origin switched while request was in flight
                if (!string.IsNullOrEmpty(capturedScope) && !IsSwrContextValid(capturedScope, capturedSessionEpoch))
                {
                    return;
                }
                if (CurrentSwrSessionEpoch != capturedSessionEpoch || !IsCloudAuthenticated)
                {
                    return;
                }
                MergeFriendsList(merged.Values);
                EnsureMissingFriendAvatarsLoaded();
                if (!string.IsNullOrEmpty(capturedScope))
                {
                    if (merged.Count > 0)
                    {
                        _swrCache.WriteIfChanged(capturedScope, "friends_full", merged.Values.ToList(), out _);
                    }
                    else
                    {
                        _swrCache.Invalidate(capturedScope, "friends_full");
                    }
                    MarkSwrCacheStatsDirty();
                }
                if (string.Equals(ActiveNavKey, "player_list", StringComparison.OrdinalIgnoreCase) &&
                    Volatile.Read(ref _disposed) == 0)
                {
                    _ = LoadPlayerListAsync();
                }
            });

            await EnrichWorldAndGroupNamesAsync(merged.Values).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => GlobalStatusMessage = $"刷新好友列表失败：{FormatFriendlyError(ex)}");
        }
    }

    private HashSet<string> CollectLocalFavoriteFriendIds() =>
        Services.Batch1ImageProcessor.CollectLocalFavoriteTargetIds(_localFavoriteBuckets, "friend");

    private void RemoveFriendFromLocalFavoriteBuckets(string userId)
    {
        if (Services.Batch1ImageProcessor.RemoveTargetFromLocalFavoriteBuckets(_localFavoriteBuckets, "friend", userId))
        {
            SaveUiPreferencesQuietly();
        }
    }

    private void ApplyLocalAndRemoteFavoriteFlags(IEnumerable<FriendItem> friends)
    {
        HashSet<string> localFavIds = CollectLocalFavoriteFriendIds();
        foreach (FriendItem f in friends)
        {
            if (string.IsNullOrWhiteSpace(f.UserId)) continue;
            bool hasRemoteFav = _friendFavoriteIds.ContainsKey(f.UserId);
            bool inFav = hasRemoteFav || localFavIds.Contains(f.UserId);
            if (_hasLoadedRemoteFavorites || inFav)
            {
                f.IsFavorite = inFav;
            }
            if (_friendFavoriteGroups.TryGetValue(f.UserId, out string? groupTag) && !string.IsNullOrWhiteSpace(groupTag))
            {
                f.FavoriteGroup = groupTag;
            }
            else if (_hasLoadedRemoteFavorites && !hasRemoteFav)
            {
                f.FavoriteGroup = string.Empty;
            }
        }
    }

    private void EnsureMissingFriendAvatarsLoaded()
    {
        bool loadOfflineAvatars = ShouldLoadOfflineFriendAvatars();
        int offlineBudget = 64;
        foreach (FriendItem f in AllFriends)
        {
            if (f.AvatarBitmap == null && !string.IsNullOrWhiteSpace(f.AvatarThumbnailUrl))
            {
                bool isPrioritized = f.IsOnline || f.IsActiveWeb || f.IsFavorite;
                if (!isPrioritized)
                {
                    if (!loadOfflineAvatars || offlineBudget <= 0) continue;
                    offlineBudget--;
                }
                FriendItem cap = f;
                _imageCache.LoadInto(cap.AvatarThumbnailUrl, _config, bmp => cap.AvatarBitmap = bmp, decodeWidth: 96);
            }
        }
        if (CurrentUserAvatarBitmap == null && !string.IsNullOrWhiteSpace(CurrentUser?.AvatarThumbnailUrl))
        {
            _imageCache.LoadInto(CurrentUser!.AvatarThumbnailUrl, _config, bmp => CurrentUserAvatarBitmap = bmp, decodeWidth: 128);
        }
    }

    private async Task EnrichWorldAndGroupNamesAsync(IEnumerable<FriendItem> friendsSnapshot)
    {
        if (Interlocked.CompareExchange(ref _worldEnrichInFlight, 1, 0) != 0)
        {
            return;
        }
        try
        {
            var worldIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var groupIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cachedWorldNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (FriendItem f in friendsSnapshot)
            {
                ParsedLocationInfo parsed = VrchatLocationParser.ParseLocation(f.Location);
                string bgWorldId = f.EffectiveBackgroundWorldId;
                if (!string.IsNullOrWhiteSpace(bgWorldId))
                {
                    if (_cloud.TryGetCachedWorldName(bgWorldId, out string cachedName))
                    {
                        cachedWorldNames[bgWorldId] = cachedName;
                        if (!_cloud.TryGetCachedWorldThumbnailUrl(bgWorldId, out _))
                        {
                            worldIds.Add(bgWorldId);
                        }
                    }
                    else
                    {
                        worldIds.Add(bgWorldId);
                    }
                }
                if (!string.IsNullOrWhiteSpace(parsed.GroupId))
                {
                    groupIds.Add(parsed.GroupId!);
                }
            }

            if (worldIds.Count == 0 && groupIds.Count == 0 && cachedWorldNames.Count == 0)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    RebuildSameInstanceAndGroupCollections();
                    RebuildVisibleOnlineFriends();
                    RebuildLocationFriends();
                });
                return;
            }

            using var gate = new SemaphoreSlim(4, 4);
            var resolvedWorlds = new ConcurrentDictionary<string, WorldSummaryInfo>(StringComparer.OrdinalIgnoreCase);
            var resolvedGroups = new ConcurrentDictionary<string, GroupSummaryInfo>(StringComparer.OrdinalIgnoreCase);

            var tasks = new List<Task>();
            foreach (string wid in worldIds.Take(96))
            {
                tasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(_lifeCts.Token).ConfigureAwait(false);
                    try
                    {
                        WorldSummaryInfo? info = await _cloud.FetchWorldSummaryAsync(_config, wid, ct: _lifeCts.Token).ConfigureAwait(false);
                        if (info != null && !string.IsNullOrWhiteSpace(info.Name))
                        {
                            resolvedWorlds[wid] = info;
                        }
                    }
                    catch { /* non-fatal */ }
                    finally { gate.Release(); }
                }, _lifeCts.Token));
            }
            foreach (string gid in groupIds.Take(48))
            {
                tasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(_lifeCts.Token).ConfigureAwait(false);
                    try
                    {
                        GroupSummaryInfo? info = await _cloud.FetchGroupSummaryAsync(_config, gid, ct: _lifeCts.Token).ConfigureAwait(false);
                        if (info != null && !string.IsNullOrWhiteSpace(info.Name))
                        {
                            resolvedGroups[gid] = info;
                        }
                    }
                    catch { /* non-fatal */ }
                    finally { gate.Release(); }
                }, _lifeCts.Token));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            Dispatcher.UIThread.Post(() =>
            {
                foreach (FriendItem f in AllFriends)
                {
                    ParsedLocationInfo p = VrchatLocationParser.ParseLocation(f.Location);
                    string targetWorldId = !string.IsNullOrWhiteSpace(p.WorldId) ? p.WorldId : f.EffectiveBackgroundWorldId;
                    if (!string.IsNullOrWhiteSpace(targetWorldId))
                    {
                        if (resolvedWorlds.TryGetValue(targetWorldId, out WorldSummaryInfo? wi))
                        {
                            f.WorldId = targetWorldId;
                            if (!string.IsNullOrWhiteSpace(p.WorldId))
                            {
                                f.WorldName = wi.Name;
                            }
                            string rawThumb = !string.IsNullOrWhiteSpace(wi.ThumbnailImageUrl) ? wi.ThumbnailImageUrl : wi.ImageUrl;
                            string normThumb = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(rawThumb, 512);
                            if (!string.IsNullOrWhiteSpace(normThumb) && !string.Equals(f.WorldThumbnailUrl, normThumb, StringComparison.Ordinal))
                            {
                                f.WorldThumbnailUrl = normThumb;
                                f.WorldBackgroundBitmap = null;
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(p.WorldId) && cachedWorldNames.TryGetValue(targetWorldId, out string? preCached) && !string.IsNullOrWhiteSpace(preCached))
                        {
                            f.WorldId = targetWorldId;
                            f.WorldName = preCached;
                        }
                        else if (!string.IsNullOrWhiteSpace(p.WorldId) && _cloud.TryGetCachedWorldName(targetWorldId, out string cached))
                        {
                            f.WorldId = targetWorldId;
                            f.WorldName = cached;
                        }
                        if (string.IsNullOrWhiteSpace(f.WorldThumbnailUrl) &&
                            _cloud.TryGetCachedWorldThumbnailUrl(targetWorldId, out string cachedThumb))
                        {
                            f.WorldThumbnailUrl = cachedThumb;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(p.GroupId) &&
                        resolvedGroups.TryGetValue(p.GroupId!, out GroupSummaryInfo? gi))
                    {
                        f.GroupName = gi.Name;
                    }
                }
                RebuildFriendSidebarGroups();
                RebuildLocationFriends();
                foreach (ActiveGroupInstanceItem ag in ActiveGroupInstances)
                {
                    if (resolvedGroups.TryGetValue(ag.GroupId, out GroupSummaryInfo? gi))
                    {
                        ag.GroupName = gi.Name;
                        ag.GroupIconUrl = gi.IconUrl;
                        if (!string.IsNullOrWhiteSpace(gi.IconUrl))
                        {
                            ActiveGroupInstanceItem capAg = ag;
                            _imageCache.LoadInto(gi.IconUrl, _config, bmp => capAg.GroupIconBitmap = bmp);
                        }
                    }
                }
            });
        }
        finally
        {
            Interlocked.Exchange(ref _worldEnrichInFlight, 0);
        }
    }

    private void TickOnlineFriendDurations()
    {
        if (++_durationTickCounter % 10 != 0) return;
        foreach (FriendItem f in AllOnlineFriends)
        {
            f.RefreshDurationTick();
        }
    }

    // --- Interactive Friend Sidebar & World Instance Commands (1:1 Web FriendsSidebar.vue) ---

    [RelayCommand]
    public void JoinFriendInstance(FriendItem? friend)
    {
        if (friend == null) return;
        LaunchWorldLocation(friend.Location);
    }

    [RelayCommand]
    public void LaunchWorldLocation(string? location) => LaunchWorldLocationWithMode(location, desktopMode: false);

    public void LaunchWorldLocationWithMode(string? location, bool desktopMode)
    {
        if (!VrchatLocationParser.CanInviteSelf(location))
        {
            GlobalErrorMessage = "好友处于私有房间或离线状态，无法直接加入。";
            return;
        }
        if (desktopMode) JoinLocationDesktopMode(location);
        else JoinLocationInVrchat(location);
    }

    public void LaunchSecondClientLocation(string? location)
    {
        if (!VrchatLocationParser.CanInviteSelf(location))
        {
            GlobalErrorMessage = "当前位置不支持启动第二个客户端加入。";
            return;
        }
        string uri = VrchatLocationParser.BuildLaunchUrl(location, attach: false);
        if (string.IsNullOrEmpty(uri))
        {
            GlobalErrorMessage = "无法解析当前位置启动链接。";
            return;
        }
        var (ok, msg) = _nativeEngine.LaunchVrchat(uri, desktopMode: false, extraLaunchArgs: _config.VrchatLaunchOptions);
        GlobalStatusMessage = ok ? $"已启动第二个客户端：{msg}" : $"启动第二个客户端失败：{msg}";
    }

    [RelayCommand]
    public void MarkAllNotificationsRead()
    {
        Notifications.Clear();
        FilteredNotifications.Clear();
        OnPropertyChanged(nameof(HasUnreadNotifications));
        GlobalStatusMessage = "已清空当前未读通知提示";
    }

    [RelayCommand]
    public async Task ChangeOwnStatusAsync(string? status)
    {
        if (CurrentUser == null || string.IsNullOrWhiteSpace(CurrentUser.UserId) || string.IsNullOrWhiteSpace(status)) return;
        string normalized = status.Trim().ToLowerInvariant();
        var (ok, msg) = await _cloud.UpdateCurrentUserAsync(_config, CurrentUser.UserId, new { status = normalized }, _lifeCts.Token);
        if (ok)
        {
            CurrentUser.Status = normalized;
            OwnStatusSelection = normalized;
            OnPropertyChanged(nameof(CurrentUser));
            OnPropertyChanged(nameof(CurrentUserStatusText));
            OnPropertyChanged(nameof(CurrentUserStatusColorHex));
            OnPropertyChanged(nameof(IsCurrentUserBusyForNotifWarning));
            GlobalStatusMessage = $"已切换个人状态为：{FriendItem.ResolveStatusLabelZh(normalized)}";
        }
        else
        {
            GlobalErrorMessage = msg;
        }
    }

    [RelayCommand]
    public async Task SelfInviteToLocationAsync(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return;
        var (ok, msg) = await _cloud.SelfInviteToInstanceAsync(_config, location, _lifeCts.Token);
        if (ok) GlobalStatusMessage = msg;
        else GlobalErrorMessage = msg;
    }

    [RelayCommand]
    public async Task RequestInviteFriendAsync(FriendItem? friend)
    {
        if (friend == null || string.IsNullOrWhiteSpace(friend.UserId)) return;
        var (ok, msg) = await _cloud.RequestInviteFromUserAsync(_config, friend.UserId, ct: _lifeCts.Token);
        if (ok) GlobalStatusMessage = $"{msg}（{friend.DisplayName}）";
        else GlobalErrorMessage = msg;
    }

    [RelayCommand]
    public async Task InviteFriendToCurrentAsync(FriendItem? friend)
    {
        if (friend == null || string.IsNullOrWhiteSpace(friend.UserId)) return;
        var (ok, msg) = await _cloud.InviteUserToInstanceAsync(_config, friend.UserId, CurrentInstanceLocation, CurrentInstanceWorldName, ct: _lifeCts.Token);
        if (ok) GlobalStatusMessage = $"{msg}（{friend.DisplayName}）";
        else GlobalErrorMessage = msg;
    }

    [RelayCommand]
    public async Task SendBoopFriendAsync(FriendItem? friend)
    {
        if (friend == null || string.IsNullOrWhiteSpace(friend.UserId)) return;
        var (ok, msg) = await _cloud.SendBoopAsync(_config, friend.UserId, ct: _lifeCts.Token);
        if (ok) GlobalStatusMessage = $"{msg}（{friend.DisplayName}）";
        else GlobalErrorMessage = msg;
    }

    public string GetCachedUserMemo(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return string.Empty;
        return _userMemos.TryGetValue(userId.Trim(), out string? memo) ? memo : string.Empty;
    }

    public async Task SaveUserMemoFromDialogAsync(string userId, string newMemo)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        await _cloud.SaveUserMemoAsync(_config, userId, newMemo, _lifeCts.Token);
        _userMemos[userId] = newMemo;
        FriendItem? f = AllFriends.FirstOrDefault(x => string.Equals(x.UserId, userId, StringComparison.OrdinalIgnoreCase));
        if (f != null)
        {
            f.Memo = newMemo;
            RebuildFriendSidebarGroups();
            RebuildFilteredFriendTable();
        }
        string memoScope = CurrentSwrScopeKey;
        if (!string.IsNullOrEmpty(memoScope))
        {
            _swrCache.WriteIfChanged(memoScope, "user_memos", _userMemos, out _);
            InvalidateSwrCacheKey("friends_full");
        }
        GlobalStatusMessage = "已同步保存个人备注";
    }

    [RelayCommand]
    public async Task ToggleFavoriteFriendAsync(FriendItem? friend)
    {
        if (friend == null || string.IsNullOrWhiteSpace(friend.UserId)) return;
        if (friend.IsFavorite)
        {
            bool ok = false;
            if (_friendFavoriteIds.TryGetValue(friend.UserId, out string? favId) && !string.IsNullOrWhiteSpace(favId))
            {
                ok = await _cloud.DeleteFavoriteAsync(_config, favId, _lifeCts.Token);
            }
            if (!ok)
            {
                ok = await _cloud.DeleteFavoriteAsync(_config, friend.UserId, _lifeCts.Token);
            }
            bool hadLocalOnly = CollectLocalFavoriteFriendIds().Contains(friend.UserId);
            if (ok || (hadLocalOnly && !_friendFavoriteIds.ContainsKey(friend.UserId)))
            {
                _friendFavoriteIds.TryRemove(friend.UserId, out _);
                _friendFavoriteGroups.TryRemove(friend.UserId, out _);
                RemoveFriendFromLocalFavoriteBuckets(friend.UserId);
                friend.IsFavorite = false;
                friend.FavoriteGroup = string.Empty;
                RebuildFriendSidebarGroups();
                RebuildLocationFriends();
                InvalidateSwrCacheKey("favorites_online");
                InvalidateSwrCacheKey("friends_full");
                GlobalStatusMessage = $"已取消收藏：{friend.DisplayName}";
            }
            else
            {
                GlobalErrorMessage = "取消收藏好友失败，请确认好友收藏分组设置。";
            }
        }
        else
        {
            var (ok, msg, favId) = await _cloud.AddFriendFavoriteAsync(_config, friend.UserId, "group_0", _lifeCts.Token);
            if (ok)
            {
                if (!string.IsNullOrWhiteSpace(favId))
                {
                    _friendFavoriteIds[friend.UserId] = favId;
                }
                else
                {
                    _friendFavoriteIds.TryAdd(friend.UserId, friend.UserId);
                }
                _friendFavoriteGroups[friend.UserId] = "group_0";
                friend.IsFavorite = true;
                friend.FavoriteGroup = "group_0";
                RebuildFriendSidebarGroups();
                RebuildLocationFriends();
                InvalidateSwrCacheKey("favorites_online");
                InvalidateSwrCacheKey("friends_full");
                GlobalStatusMessage = $"{msg}：{friend.DisplayName}";
                _ = LoadDirectVrchatFriendsWithParityAsync();
            }
            else
            {
                GlobalErrorMessage = msg;
            }
        }
    }
}
