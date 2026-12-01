using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCX.Desktop.Models;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.Services;

public sealed partial class CloudWorkerClient
{
    private readonly ConcurrentDictionary<string, WorldSummaryInfo> _worldSummaryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<WorldSummaryInfo?>> _worldInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, GroupSummaryInfo> _groupSummaryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<GroupSummaryInfo?>> _groupInFlight = new(StringComparer.OrdinalIgnoreCase);
    private (DateTimeOffset FetchedAt, HashSet<string> BlockedIds, HashSet<string> MutedIds) _moderationCache;

    /// <summary>
    /// Fetches raw image bytes directly via Cloudflare Worker `/api/vrc/execute`
    /// with `preferCloudDirect = true` so larger assets stay off Agent WebSocket frame limits.
    /// </summary>
    public async Task<byte[]?> FetchImageBytesViaRelayAsync(
        DesktopConfig cfg,
        string imageUrl,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imageUrl) || !cfg.IsConfigured)
        {
            return null;
        }
        try
        {
            var opts = new JObject
            {
                ["url"] = imageUrl.Trim(),
                ["method"] = "GET",
                ["preferCloudDirect"] = true
            };
            var (status, data, _) = await ExecuteViaCloudRelayAsync(
                cfg,
                opts,
                forceCloudDirect: true,
                ct).ConfigureAwait(false);
            if (status >= 200 && status < 300 && VrchatImageUrlHelper.TryDecodeDataUrl(data, out byte[] bytes))
            {
                return bytes;
            }
            return null;
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return null;
        }
    }

    public bool TryGetCachedWorldName(string? worldId, out string worldName)
    {
        worldName = string.Empty;
        if (string.IsNullOrWhiteSpace(worldId)) return false;
        if (_worldSummaryCache.TryGetValue(worldId.Trim(), out WorldSummaryInfo? info) &&
            !string.IsNullOrWhiteSpace(info.Name))
        {
            worldName = info.Name;
            return true;
        }
        return false;
    }

    public bool TryGetCachedWorldThumbnailUrl(string? worldId, out string thumbnailUrl)
    {
        thumbnailUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(worldId)) return false;
        if (_worldSummaryCache.TryGetValue(worldId.Trim(), out WorldSummaryInfo? info))
        {
            string raw = !string.IsNullOrWhiteSpace(info.ThumbnailImageUrl) ? info.ThumbnailImageUrl : info.ImageUrl;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                thumbnailUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(raw, 512);
                return !string.IsNullOrWhiteSpace(thumbnailUrl);
            }
        }
        return false;
    }

    public async Task<WorldSummaryInfo?> FetchWorldSummaryAsync(
        DesktopConfig cfg,
        string worldId,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        string id = (worldId ?? string.Empty).Trim();
        if (!id.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (!forceRefresh &&
            _worldSummaryCache.TryGetValue(id, out WorldSummaryInfo? cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAtUtc < TimeSpan.FromMinutes(30))
        {
            return cached;
        }

        Task<WorldSummaryInfo?> task = _worldInFlight.GetOrAdd(id, _ => FetchWorldCoreAsync(cfg, id));
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _worldInFlight.TryRemove(new KeyValuePair<string, Task<WorldSummaryInfo?>>(id, task));
        }
    }

    private async Task<WorldSummaryInfo?> FetchWorldCoreAsync(DesktopConfig cfg, string worldId)
    {
        using var opCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/worlds/{Uri.EscapeDataString(worldId)}",
            "GET",
            ct: opCts.Token).ConfigureAwait(false);
        if (status != 200) return null;
        JObject? o = TryParseJsonNoDateMutation(data);
        if (o == null) return null;
        var info = ParseWorldSummary(o, worldId);
        if (!string.IsNullOrWhiteSpace(info.Name))
        {
            _worldSummaryCache[worldId] = info;
        }
        return info;
    }

    public async Task<GroupSummaryInfo?> FetchGroupSummaryAsync(
        DesktopConfig cfg,
        string groupId,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        string id = (groupId ?? string.Empty).Trim();
        if (!id.StartsWith("grp_", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (!forceRefresh &&
            _groupSummaryCache.TryGetValue(id, out GroupSummaryInfo? cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAtUtc < TimeSpan.FromMinutes(30))
        {
            return cached;
        }

        Task<GroupSummaryInfo?> task = _groupInFlight.GetOrAdd(id, _ => FetchGroupCoreAsync(cfg, id));
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _groupInFlight.TryRemove(new KeyValuePair<string, Task<GroupSummaryInfo?>>(id, task));
        }
    }

    private async Task<GroupSummaryInfo?> FetchGroupCoreAsync(DesktopConfig cfg, string groupId)
    {
        using var opCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/groups/{Uri.EscapeDataString(groupId)}?includeRoles=false",
            "GET",
            ct: opCts.Token).ConfigureAwait(false);
        if (status != 200) return null;
        JObject? o = TryParseJsonNoDateMutation(data);
        if (o == null) return null;
        var info = new GroupSummaryInfo
        {
            GroupId = o.Value<string>("id") ?? groupId,
            Name = o.Value<string>("name") ?? groupId,
            ShortCode = o.Value<string>("shortCode") ?? string.Empty,
            Discriminator = o.Value<string>("discriminator") ?? string.Empty,
            OwnerId = o.Value<string>("ownerId") ?? string.Empty,
            MemberCount = o.Value<int?>("memberCount") ?? 0,
            IconUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("iconUrl"), 128),
            BannerUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("bannerUrl"), 512),
            FetchedAtUtc = DateTimeOffset.UtcNow
        };
        if (!string.IsNullOrWhiteSpace(info.Name))
        {
            _groupSummaryCache[groupId] = info;
        }
        return info;
    }

    public async Task<InstanceSummaryInfo?> FetchInstanceSummaryAsync(
        DesktopConfig cfg,
        string locationTag,
        CancellationToken ct = default)
    {
        ParsedLocationInfo parsed = VrchatLocationParser.ParseLocation(locationTag);
        if (!parsed.IsRealInstance || string.IsNullOrWhiteSpace(parsed.WorldId) || string.IsNullOrWhiteSpace(parsed.InstanceId))
        {
            return null;
        }
        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/instances/{Uri.EscapeDataString(parsed.WorldId)}:{Uri.EscapeDataString(parsed.InstanceId)}",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (status != 200) return null;
        JObject? o = TryParseJsonNoDateMutation(data);
        if (o == null) return null;

        WorldSummaryInfo? worldInfo = o["world"] is JObject wo ? ParseWorldSummary(wo, parsed.WorldId) : null;
        if (worldInfo != null && !string.IsNullOrWhiteSpace(worldInfo.Name))
        {
            _worldSummaryCache[parsed.WorldId] = worldInfo;
        }

        var summary = new InstanceSummaryInfo
        {
            Location = locationTag,
            WorldId = o.Value<string>("worldId") ?? parsed.WorldId,
            InstanceId = o.Value<string>("instanceId") ?? parsed.InstanceId,
            Name = o.Value<string>("name") ?? string.Empty,
            ShortName = o.Value<string>("shortName") ?? string.Empty,
            OwnerId = o.Value<string>("ownerId") ?? string.Empty,
            UserCount = o.Value<int?>("n_users") ?? o.Value<int?>("userCount") ?? 0,
            Capacity = o.Value<int?>("capacity") ?? worldInfo?.Capacity ?? 0,
            QueueSize = o.Value<int?>("queueSize") ?? 0,
            DisplayName = o.Value<string>("displayName") ?? string.Empty,
            ClosedAt = o.Value<string>("closedAt") ?? string.Empty,
            World = worldInfo
        };

        if (o["users"] is JArray usersArr)
        {
            foreach (JToken t in usersArr)
            {
                if (t is not JObject uo) continue;
                FriendItem f = ParseFriendObject(uo);
                summary.Users.Add(new UserInstancePlayerItem
                {
                    UserId = f.UserId,
                    DisplayName = f.DisplayName,
                    TrustColorHex = f.TrustColorHex,
                    Status = f.Status,
                    StatusColorHex = f.StatusColorHex,
                    AvatarThumbnailUrl = f.AvatarThumbnailUrl,
                    IsCreator = string.Equals(f.UserId, summary.OwnerId, StringComparison.OrdinalIgnoreCase)
                });
            }
        }
        return summary;
    }

    public async Task<Dictionary<string, (string FavoriteId, string GroupTag)>> FetchFriendFavoriteMapAsync(
        DesktopConfig cfg,
        CancellationToken ct = default)
    {
        var map = new Dictionary<string, (string FavoriteId, string GroupTag)>(StringComparer.OrdinalIgnoreCase);
        for (int offset = 0; offset <= 2000; offset += 100)
        {
            var (status, data, _) = await ExecuteVrchatApiAsync(
                cfg,
                $"https://api.vrchat.cloud/api/1/favorites?type=friend&n=100&offset={offset}",
                "GET",
                ct: ct).ConfigureAwait(false);
            if (status != 200) break;
            JArray? arr = TryParseArrayNoDateMutation(data);
            if (arr == null || arr.Count == 0) break;
            foreach (JToken t in arr)
            {
                if (t is not JObject o) continue;
                string target = o.Value<string>("favoriteId") ?? string.Empty;
                string favId = o.Value<string>("id") ?? string.Empty;
                string groupTag = o["tags"]?.FirstOrDefault()?.Value<string>() ?? "group_0";
                if (!string.IsNullOrWhiteSpace(target))
                {
                    map[target] = (favId, groupTag);
                }
            }
            if (arr.Count < 100) break;
        }
        return map;
    }

    // --- 1:1 Web UserDialog Full API Suite ---

    public void InvalidateModerationCache()
    {
        _moderationCache = default;
    }

    public async Task<(bool IsBlocked, bool IsMuted)> FetchUserModerationStateAsync(
        DesktopConfig cfg,
        string targetUserId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetUserId)) return (false, false);
        var cache = _moderationCache;
        if (cache.BlockedIds != null &&
            cache.MutedIds != null &&
            DateTimeOffset.UtcNow - cache.FetchedAt < TimeSpan.FromSeconds(45))
        {
            return (cache.BlockedIds.Contains(targetUserId), cache.MutedIds.Contains(targetUserId));
        }

        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            "https://api.vrchat.cloud/api/1/auth/user/playermoderations",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (status != 200) return (false, false);

        JArray? arr = TryParseArrayNoDateMutation(data);
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var muted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (arr != null)
        {
            foreach (JToken t in arr)
            {
                if (t is not JObject o) continue;
                string uid = o.Value<string>("targetUserId") ?? string.Empty;
                string type = (o.Value<string>("type") ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(uid)) continue;
                if (type == "block") blocked.Add(uid);
                else if (type == "mute") muted.Add(uid);
            }
        }
        _moderationCache = (DateTimeOffset.UtcNow, blocked, muted);
        return (blocked.Contains(targetUserId), muted.Contains(targetUserId));
    }

    public async Task<(string Name, string AuthorName)?> FetchAvatarMetaSummaryAsync(
        DesktopConfig cfg,
        string avatarId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(avatarId) || !avatarId.StartsWith("avtr_", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/avatars/{Uri.EscapeDataString(avatarId.Trim())}",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (status != 200) return null;
        JObject? o = TryParseJsonNoDateMutation(data);
        if (o == null) return null;
        return (o.Value<string>("name") ?? string.Empty, o.Value<string>("authorName") ?? string.Empty);
    }

    public async Task<UserDetailFullPayload?> FetchUserDetailFullAsync(
        DesktopConfig cfg,
        string userId,
        bool isSelf = false,
        CancellationToken ct = default)
    {
        string id = (userId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(id)) return null;

        string userUrl = isSelf
            ? "https://api.vrchat.cloud/api/1/auth/user"
            : $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(id)}";
        string profileUrl = isSelf
            ? $"https://api.vrchat.cloud/api/1/profile/{Uri.EscapeDataString(id)}?asSelf=true"
            : $"https://api.vrchat.cloud/api/1/profile/{Uri.EscapeDataString(id)}";

        Task<(int Status, string Data, string Route)> userTask = ExecuteVrchatApiAsync(cfg, userUrl, "GET", ct: ct);
        Task<(int Status, string Data, string Route)> profileTask = ExecuteVrchatApiAsync(cfg, profileUrl, "GET", ct: ct);
        Task<(bool IsBlocked, bool IsMuted)> modTask = isSelf
            ? Task.FromResult((false, false))
            : FetchUserModerationStateAsync(cfg, id, ct);

        await Task.WhenAll(userTask, profileTask, modTask).ConfigureAwait(false);

        JObject? uo = userTask.Result.Status == 200 ? TryParseJsonNoDateMutation(userTask.Result.Data) : null;
        if (uo == null && isSelf)
        {
            // Fallback to /users/{id}
            var (s2, d2, _) = await ExecuteVrchatApiAsync(cfg, $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(id)}", "GET", ct: ct).ConfigureAwait(false);
            if (s2 == 200) uo = TryParseJsonNoDateMutation(d2);
        }
        if (uo == null) return null;

        JObject? po = profileTask.Result.Status == 200 ? TryParseJsonNoDateMutation(profileTask.Result.Data) : null;
        UserDetailFullPayload payload = ParseUserDetailPayload(uo, po);
        payload.IsBlocked = modTask.Result.IsBlocked;
        payload.IsMuted = modTask.Result.IsMuted;
        return payload;
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c)) return c;
        }
        return string.Empty;
    }

    public static UserDetailFullPayload ParseUserDetailPayload(JObject uo, JObject? po = null)
    {
        FriendItem baseFriend = ParseFriendObject(uo);
        string[] tags = baseFriend.Tags.ToArray();

        string bio = FirstNonEmpty(po?.Value<string>("bio"), uo.Value<string>("bio"));
        var bioLinks = (po?["bioLinks"] as JArray ?? uo["bioLinks"] as JArray)?
            .Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>();
        string pronouns = FirstNonEmpty(po?.Value<string>("pronouns"), uo.Value<string>("pronouns"));
        string bannerUrl = FirstNonEmpty(po?.Value<string>("bannerUrl"), uo.Value<string>("bannerUrl"));
        string bannerColor = FirstNonEmpty(po?.Value<string>("bannerColor"), uo.Value<string>("bannerColor"));
        string iconUrl = FirstNonEmpty(po?.Value<string>("iconUrl"), uo.Value<string>("iconUrl"));
        string userIcon = FirstNonEmpty(po?.Value<string>("userIcon"), uo.Value<string>("userIcon"));
        string resolvedUserIcon = !string.IsNullOrWhiteSpace(iconUrl) ? iconUrl : userIcon;
        string ppo = uo.Value<string>("profilePicOverride") ?? string.Empty;
        string ppoThumb = uo.Value<string>("profilePicOverrideThumbnail") ?? string.Empty;
        string avatarImg = uo.Value<string>("currentAvatarImageUrl") ?? string.Empty;
        string avatarThumb = uo.Value<string>("currentAvatarThumbnailImageUrl") ?? string.Empty;

        var badges = new List<UserBadgeItem>();
        if ((po?["badges"] ?? uo["badges"]) is JArray badgeArr)
        {
            foreach (JToken t in badgeArr)
            {
                if (t is not JObject bo) continue;
                badges.Add(new UserBadgeItem
                {
                    BadgeId = bo.Value<string>("badgeId") ?? string.Empty,
                    BadgeName = bo.Value<string>("badgeName") ?? string.Empty,
                    BadgeDescription = bo.Value<string>("badgeDescription") ?? string.Empty,
                    BadgeImageUrl = bo.Value<string>("badgeImageUrl") ?? string.Empty,
                    AssignedAt = bo.Value<string>("assignedAt") ?? string.Empty,
                    Hidden = bo.Value<bool?>("hidden") ?? false,
                    Showcased = bo.Value<bool?>("showcased") ?? false
                });
            }
        }

        var langs = new List<UserLanguageItem>();
        foreach (string t in tags)
        {
            if (t.StartsWith("language_", StringComparison.OrdinalIgnoreCase))
            {
                string code = t["language_".Length..].ToLowerInvariant();
                langs.Add(new UserLanguageItem(code, ResolveLanguageNameZh(code)));
            }
        }

        var combinedJson = (JObject)uo.DeepClone();
        if (po != null)
        {
            combinedJson["$publicProfile"] = po;
        }

        string loc = uo.Value<string>("location") ?? "offline";
        if (string.Equals(loc, "offline", StringComparison.OrdinalIgnoreCase) &&
            uo["presence"] is JObject pres &&
            !string.IsNullOrWhiteSpace(pres.Value<string>("world")) &&
            !string.Equals(pres.Value<string>("world"), "offline", StringComparison.OrdinalIgnoreCase))
        {
            string pw = pres.Value<string>("world") ?? string.Empty;
            string pi = pres.Value<string>("instance") ?? string.Empty;
            loc = !string.IsNullOrWhiteSpace(pi) ? $"{pw}:{pi}" : pw;
        }

        return new UserDetailFullPayload
        {
            UserId = uo.Value<string>("id") ?? baseFriend.UserId,
            DisplayName = uo.Value<string>("displayName") ?? baseFriend.DisplayName,
            Username = uo.Value<string>("username") ?? string.Empty,
            State = uo.Value<string>("state") ?? baseFriend.State,
            Status = uo.Value<string>("status") ?? baseFriend.Status,
            StatusDescription = uo.Value<string>("statusDescription") ?? baseFriend.StatusDescription,
            Bio = bio,
            BioLinks = bioLinks,
            Note = uo.Value<string>("note") ?? string.Empty,
            Pronouns = pronouns,
            Location = loc,
            TravelingToLocation = uo.Value<string>("travelingToLocation") ?? string.Empty,
            Platform = uo.Value<string>("platform") ?? string.Empty,
            LastPlatform = uo.Value<string>("last_platform") ?? string.Empty,
            LastActivity = uo.Value<string>("last_activity") ?? string.Empty,
            LastLogin = uo.Value<string>("last_login") ?? string.Empty,
            DateJoined = uo.Value<string>("date_joined") ?? string.Empty,
            IsFriend = uo.Value<bool?>("isFriend") ?? false,
            FriendKey = uo.Value<string>("friendKey") ?? string.Empty,
            FriendRequestStatus = uo.Value<string>("friendRequestStatus") ?? string.Empty,
            AllowAvatarCopying = uo.Value<bool?>("allowAvatarCopying") ?? false,
            IsBoopingEnabled = uo.Value<bool?>("isBoopingEnabled") ?? false,
            HasSharedConnectionsOptOut = uo.Value<bool?>("hasSharedConnectionsOptOut") ?? false,
            HasDiscordFriendsOptOut = uo.Value<bool?>("hasDiscordFriendsOptOut") ?? false,
            HasReducedProfileAnimations = uo.Value<bool?>("hasReducedProfileAnimations") ?? false,
            AgeVerified = uo.Value<bool?>("ageVerified") ?? false,
            AgeVerificationStatus = uo.Value<string>("ageVerificationStatus") ?? string.Empty,
            IsEconomyCreator = po?.Value<bool?>("isEconomyCreator") ?? uo.Value<bool?>("isEconomyCreator") ?? false,
            DiscordId = uo.Value<string>("discordId") ?? string.Empty,
            DiscordHandle = uo["discordDetails"]?["global_name"]?.Value<string>() ?? uo["discordDetails"]?["username"]?.Value<string>() ?? string.Empty,
            TrustRank = baseFriend.TrustRank,
            TrustColorHex = baseFriend.TrustColorHex,
            IsVrcPlus = tags.Any(t => string.Equals(t, "system_supporter", StringComparison.OrdinalIgnoreCase)),
            IsModerator = tags.Any(t => string.Equals(t, "admin_moderator", StringComparison.OrdinalIgnoreCase)),
            UserIconUrl = resolvedUserIcon,
            ProfilePicOverrideUrl = ppo,
            ProfilePicOverrideThumbnailUrl = ppoThumb,
            CurrentAvatarImageUrl = avatarImg,
            CurrentAvatarThumbnailUrl = avatarThumb,
            CurrentAvatarTags = uo["currentAvatarTags"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>(),
            CurrentAvatarId = uo.Value<string>("currentAvatar") ?? uo.Value<string>("currentAvatarId") ?? string.Empty,
            CurrentAvatarName = uo.Value<string>("currentAvatarName") ?? string.Empty,
            FallbackAvatar = uo.Value<string>("fallbackAvatar") ?? string.Empty,
            HomeLocation = uo.Value<string>("homeLocation") ?? string.Empty,
            BannerUrl = bannerUrl,
            BannerColor = bannerColor,
            Languages = langs,
            Badges = badges,
            Tags = tags.ToList(),
            RawJsonPretty = combinedJson.ToString(Formatting.Indented)
        };
    }

    public async Task<GroupSummaryInfo?> FetchUserRepresentedGroupAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId)}/groups/represented",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (status != 200) return null;
        JObject? o = TryParseJsonNoDateMutation(data);
        if (o == null || !(o.Value<bool?>("isRepresenting") ?? false)) return null;
        return new GroupSummaryInfo
        {
            GroupId = o.Value<string>("groupId") ?? o.Value<string>("id") ?? string.Empty,
            Name = o.Value<string>("name") ?? string.Empty,
            ShortCode = o.Value<string>("shortCode") ?? string.Empty,
            Discriminator = o.Value<string>("discriminator") ?? string.Empty,
            OwnerId = o.Value<string>("ownerId") ?? string.Empty,
            MemberCount = o.Value<int?>("memberCount") ?? 0,
            IconUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("iconUrl"), 128),
            BannerUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("bannerUrl"), 512),
            IsRepresenting = true,
            FetchedAtUtc = DateTimeOffset.UtcNow
        };
    }

    public async Task<(int MutualFriends, int MutualGroups)> FetchUserMutualCountsAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return (0, 0);
        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId)}/mutuals",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (status != 200) return (0, 0);
        JObject? o = TryParseJsonNoDateMutation(data);
        return (o?.Value<int?>("friends") ?? 0, o?.Value<int?>("groups") ?? 0);
    }

    public async Task<List<UserMutualFriendItem>> FetchUserMutualFriendsAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        var list = new List<UserMutualFriendItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int offset = 0; offset <= 4900; offset += 100)
        {
            var (status, data, _) = await ExecuteVrchatApiAsync(
                cfg,
                $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId)}/mutuals/friends?n=100&offset={offset}",
                "GET",
                ct: ct).ConfigureAwait(false);
            if (status != 200) break;
            JArray? arr = TryParseArrayNoDateMutation(data);
            if (arr == null || arr.Count == 0) break;
            foreach (JToken t in arr)
            {
                if (t is not JObject o) continue;
                FriendItem f = ParseFriendObject(o);
                if (string.IsNullOrWhiteSpace(f.UserId) || !seen.Add(f.UserId)) continue;
                list.Add(new UserMutualFriendItem
                {
                    UserId = f.UserId,
                    DisplayName = f.DisplayName,
                    TrustColorHex = f.TrustColorHex,
                    AvatarThumbnailUrl = f.AvatarThumbnailUrl,
                    LastActivity = f.LastActivity,
                    SortOrderIndex = list.Count
                });
            }
            if (arr.Count < 100) break;
        }
        return list;
    }

    public async Task<List<UserGroupCardItem>> FetchUserGroupsAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        var list = new List<UserGroupCardItem>();
        if (string.IsNullOrWhiteSpace(userId)) return list;
        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId)}/groups",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (status != 200) return list;
        JArray? arr = TryParseArrayNoDateMutation(data);
        if (arr == null) return list;
        foreach (JToken t in arr)
        {
            if (t is not JObject o) continue;
            string gid = o.Value<string>("groupId") ?? o.Value<string>("id") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(gid)) continue;
            list.Add(new UserGroupCardItem
            {
                GroupId = gid,
                Name = o.Value<string>("name") ?? gid,
                ShortCode = o.Value<string>("shortCode") ?? string.Empty,
                MemberCount = o.Value<int?>("memberCount") ?? 0,
                IconUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("iconUrl"), 128),
                BannerUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("bannerUrl"), 512),
                OwnerId = o.Value<string>("ownerId") ?? string.Empty,
                IsRepresenting = o.Value<bool?>("isRepresenting") ?? false,
                IsMutual = o.Value<bool?>("mutualGroup") ?? false,
                MemberVisibility = o.Value<string>("memberVisibility") ?? o["myMember"]?["visibility"]?.Value<string>() ?? "visible"
            });
        }
        return list;
    }

    public async Task<List<UserWorldCardItem>> FetchUserWorldsAsync(
        DesktopConfig cfg,
        string userId,
        bool isSelf,
        string sort = "popularity",
        string order = "descending",
        CancellationToken ct = default)
    {
        var list = new List<UserWorldCardItem>();
        if (string.IsNullOrWhiteSpace(userId)) return list;
        string url = isSelf
            ? $"https://api.vrchat.cloud/api/1/worlds?n=50&offset=0&sort={Uri.EscapeDataString(sort)}&order={Uri.EscapeDataString(order)}&user=me&releaseStatus=all"
            : $"https://api.vrchat.cloud/api/1/worlds?n=50&offset=0&sort={Uri.EscapeDataString(sort)}&order={Uri.EscapeDataString(order)}&userId={Uri.EscapeDataString(userId)}&releaseStatus=public";
        var (status, data, _) = await ExecuteVrchatApiAsync(cfg, url, "GET", ct: ct).ConfigureAwait(false);
        if (status != 200) return list;
        JArray? arr = TryParseArrayNoDateMutation(data);
        if (arr == null) return list;
        foreach (JToken t in arr)
        {
            if (t is not JObject o) continue;
            string wid = o.Value<string>("id") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(wid)) continue;
            list.Add(new UserWorldCardItem
            {
                WorldId = wid,
                Name = o.Value<string>("name") ?? wid,
                AuthorId = o.Value<string>("authorId") ?? string.Empty,
                AuthorName = o.Value<string>("authorName") ?? string.Empty,
                ReleaseStatus = o.Value<string>("releaseStatus") ?? "public",
                Occupants = o.Value<int?>("occupants") ?? 0,
                Favorites = o.Value<int?>("favorites") ?? 0,
                UpdatedAt = o.Value<string>("updated_at") ?? string.Empty,
                CreatedAt = o.Value<string>("created_at") ?? string.Empty,
                ThumbnailUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("thumbnailImageUrl") ?? o.Value<string>("imageUrl"), 256)
            });
        }
        return list;
    }

    public async Task<List<UserFavoriteWorldGroupItem>> FetchUserFavoriteWorldsAsync(
        DesktopConfig cfg,
        string userId,
        CancellationToken ct = default)
    {
        var groups = new List<UserFavoriteWorldGroupItem>();
        if (string.IsNullOrWhiteSpace(userId)) return groups;
        var (gStatus, gData, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/favorite/groups?ownerId={Uri.EscapeDataString(userId)}&n=100&offset=0",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (gStatus != 200) return groups;
        JArray? gArr = TryParseArrayNoDateMutation(gData);
        if (gArr == null) return groups;

        var worldGroups = new List<(string Name, string DisplayName, string Visibility)>();
        foreach (JToken t in gArr)
        {
            if (t is not JObject o) continue;
            string type = o.Value<string>("type") ?? string.Empty;
            if (!string.Equals(type, "world", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(type, "vrcPlusWorld", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            worldGroups.Add((
                o.Value<string>("name") ?? string.Empty,
                o.Value<string>("displayName") ?? o.Value<string>("name") ?? "收藏世界",
                o.Value<string>("visibility") ?? "private"));
        }

        using var gate = new SemaphoreSlim(4, 4);
        Task<UserFavoriteWorldGroupItem?>[] tasks = worldGroups.Select(async g =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (wStatus, wData, _) = await ExecuteVrchatApiAsync(
                    cfg,
                    $"https://api.vrchat.cloud/api/1/worlds/favorites?ownerId={Uri.EscapeDataString(userId)}&userId={Uri.EscapeDataString(userId)}&tag={Uri.EscapeDataString(g.Name)}&n=100&offset=0",
                    "GET",
                    ct: ct).ConfigureAwait(false);
                if (wStatus != 200) return null;
                JArray? wArr = TryParseArrayNoDateMutation(wData);
                var item = new UserFavoriteWorldGroupItem
                {
                    GroupName = g.Name,
                    DisplayName = g.DisplayName,
                    Visibility = g.Visibility
                };
                if (wArr != null)
                {
                    foreach (JToken wt in wArr)
                    {
                        if (wt is not JObject wo) continue;
                        string wid = wo.Value<string>("id") ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(wid)) continue;
                        item.Worlds.Add(new UserWorldCardItem
                        {
                            WorldId = wid,
                            Name = wo.Value<string>("name") ?? wid,
                            AuthorName = wo.Value<string>("authorName") ?? string.Empty,
                            Occupants = wo.Value<int?>("occupants") ?? 0,
                            ThumbnailUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(wo.Value<string>("thumbnailImageUrl") ?? wo.Value<string>("imageUrl"), 256)
                        });
                    }
                }
                return item;
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        UserFavoriteWorldGroupItem?[] completed = await Task.WhenAll(tasks).ConfigureAwait(false);
        foreach (UserFavoriteWorldGroupItem? c in completed)
        {
            if (c != null) groups.Add(c);
        }
        return groups;
    }

    public async Task<List<UserAvatarCardItem>> FetchAvatarsForUserAsync(
        DesktopConfig cfg,
        string userId,
        bool isSelf,
        CancellationToken ct = default)
    {
        var list = new List<UserAvatarCardItem>();
        if (string.IsNullOrWhiteSpace(userId)) return list;

        if (isSelf)
        {
            List<AvatarCardItem> own = await FetchOwnAvatarsAsync(cfg, string.Empty, ct).ConfigureAwait(false);
            foreach (AvatarCardItem a in own)
            {
                list.Add(new UserAvatarCardItem
                {
                    AvatarId = a.Id,
                    Name = a.Name,
                    AuthorName = a.AuthorName,
                    ReleaseStatus = a.ReleaseStatus,
                    UpdatedAt = a.UpdatedAt,
                    CreatedAt = a.UpdatedAt,
                    ThumbnailUrl = a.ThumbnailUrl
                });
            }
            return list;
        }

        List<PublicAvatarSearchCard> remote = await SearchPublicAvatarsAsync(cfg, userId, "authorId", "all", 0, ct).ConfigureAwait(false);
        foreach (PublicAvatarSearchCard a in remote)
        {
            list.Add(new UserAvatarCardItem
            {
                AvatarId = a.Id,
                Name = a.Name,
                AuthorName = a.AuthorName,
                ReleaseStatus = a.ReleaseStatus,
                ThumbnailUrl = a.ThumbnailUrl
            });
        }
        return list;
    }

    /// <summary>
    /// 1:1 Web `UserDialogInfoTab.vue` VRCX Info data loader:
    /// fetches authoritative `/api/gamelog/stats?kind=user` (including self total play time)
    /// and `/api/friend-log/history?userId=...` (friended/unfriended timestamp + history tooltip),
    /// strictly never mixing Feed timestamps into `lastSeen` or `joinCount`.
    /// </summary>
    public async Task<UserVrcxInfoStats> FetchUserVrcxInfoStatsAsync(
        DesktopConfig cfg,
        string userId,
        bool isSelf,
        string? displayName = null,
        CancellationToken ct = default)
    {
        var result = new UserVrcxInfoStats();
        if (!cfg.IsConfigured || string.IsNullOrWhiteSpace(userId))
        {
            return result;
        }

        string uid = userId.Trim();
        Task statsTask = Task.Run(async () =>
        {
            try
            {
                string statsUrl = $"/api/gamelog/stats?kind=user&userId={Uri.EscapeDataString(uid)}";
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    statsUrl += $"&displayName={Uri.EscapeDataString(displayName.Trim())}";
                }
                JToken? statsData = await CloudRequestAsync(cfg, HttpMethod.Get, statsUrl, ct: ct).ConfigureAwait(false);
                if (statsData is JObject statsObj)
                {
                    result.JoinCount = Math.Max(0, statsObj.Value<int?>("joinCount") ?? 0);
                    result.TimeSpentMs = Math.Max(0, statsObj.Value<long?>("timeSpent") ?? 0);
                    result.LastSeenIso = (statsObj.Value<string>("lastSeen") ?? string.Empty).Trim();
                    result.SecondLastSeenIso = (statsObj.Value<string>("secondLastSeen") ?? string.Empty).Trim();
                    result.LastPresenceType = (statsObj.Value<string>("lastPresenceType") ?? string.Empty).Trim();
                    result.LastPresenceAtIso = (statsObj.Value<string>("lastPresenceAt") ?? string.Empty).Trim();
                }
            }
            catch (CloudUnauthorizedException) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* non-fatal */ }
        }, ct);

        Task friendLogTask = isSelf
            ? Task.CompletedTask
            : Task.Run(async () =>
            {
                try
                {
                    JToken? flData = await CloudRequestAsync(
                        cfg,
                        HttpMethod.Get,
                        $"/api/friend-log/history?userId={Uri.EscapeDataString(uid)}&limit=200",
                        ct: ct).ConfigureAwait(false);
                    JArray? rows = flData is JArray arr ? arr : flData?["entries"] as JArray;
                    if (rows == null) return;

                    var matched = new List<(string Type, string CreatedAt)>();
                    foreach (JToken t in rows)
                    {
                        if (t is not JObject o) continue;
                        string rowUid = (o.Value<string>("user_id") ?? o.Value<string>("userId") ?? string.Empty).Trim();
                        if (!string.Equals(rowUid, uid, StringComparison.OrdinalIgnoreCase)) continue;
                        string type = (o.Value<string>("type") ?? string.Empty).Trim();
                        if (!string.Equals(type, "Friend", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(type, "Unfriend", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        string createdAt = (o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty).Trim();
                        if (string.IsNullOrEmpty(createdAt)) continue;
                        matched.Add((type, createdAt));
                    }

                    if (matched.Count > 0)
                    {
                        // Rows come newest-first from `/api/friend-log/history`; sort defensively descending.
                        matched.Sort((a, b) => string.CompareOrdinal(b.CreatedAt, a.CreatedAt));
                        result.LatestFriendLogType = matched[0].Type;
                        result.LatestFriendLogAtIso = matched[0].CreatedAt;
                        foreach (var (tp, ts) in matched.Take(12))
                        {
                            string verb = string.Equals(tp, "Unfriend", StringComparison.OrdinalIgnoreCase) ? "删除好友" : "添加好友";
                            result.FriendLogHistoryLines.Add($"{verb} · {VrchatLocationParser.FormatDateTimeLong(ts)}");
                        }
                    }
                }
                catch (CloudUnauthorizedException) { throw; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* non-fatal */ }
            }, ct);

        await Task.WhenAll(statsTask, friendLogTask).ConfigureAwait(false);
        return result;
    }

    public async Task<int?> FetchUserVrchatCreditsAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/user/{Uri.EscapeDataString(userId.Trim())}/economy/balance",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (status != 200) return null;
        JObject? obj = TryParseJsonNoDateMutation(data);
        return obj?.Value<int?>("balance");
    }

    /// <summary>
    /// 1:1 Web `userRequest.getClientConfig()` -> `GET /api/1/users/{userId}/clientConfig` (`accessReduceDecorAnim`).
    /// </summary>
    public async Task<bool?> FetchUserClientConfigAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId.Trim())}/clientConfig",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (status != 200) return null;
        JObject? obj = TryParseJsonNoDateMutation(data);
        return obj?.Value<bool?>("accessReduceDecorAnim");
    }

    /// <summary>
    /// 1:1 Web `userRequest.saveClientConfig()` -> `PUT /api/1/users/{userId}/clientConfig`.
    /// </summary>
    public async Task<(bool Ok, string Message)> UpdateUserClientConfigAsync(
        DesktopConfig cfg,
        string userId,
        object patch,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return (false, "缺少用户编号");
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId.Trim())}/clientConfig",
            "PUT",
            patch,
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300
            ? (true, "个人设置已更新")
            : (false, ExtractVrcErrorMessage(data, code));
    }

    public async Task<UserActivityStatsSummary> FetchUserActivitySummaryAsync(
        DesktopConfig cfg,
        string userId,
        bool isSelf,
        int days = 30,
        CancellationToken ct = default,
        string? displayName = null)
    {
        var summary = new UserActivityStatsSummary();
        DateTimeOffset cutoff = days > 0 ? DateTimeOffset.Now.AddDays(-days) : DateTimeOffset.MinValue;
        List<FeedEntryItem> feedRows = await FetchCloudFeedAsync(cfg, search: null, typeFilter: null, limit: 200, ct).ConfigureAwait(false);

        var dayCounts = new int[7];
        var hourCounts = new int[24];
        int joinCount = 0;
        bool hasStatsJoinCount = false;
        DateTimeOffset latestSeen = DateTimeOffset.MinValue;

        if (isSelf)
        {
            List<GameLogRowItem> gameRows = await FetchCloudGameLogAsync(cfg, search: null, typeFilter: null, limit: 200, ct).ConfigureAwait(false);
            foreach (GameLogRowItem grow in gameRows)
            {
                if (!DateTimeOffset.TryParse(grow.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dt))
                {
                    continue;
                }
                DateTimeOffset local = dt.ToLocalTime();
                if (local < cutoff) continue;
                summary.TotalEvents++;
                int dow = ((int)local.DayOfWeek + 6) % 7;
                dayCounts[dow]++;
                hourCounts[local.Hour]++;
                if (local > latestSeen) latestSeen = local;
                if (string.Equals(grow.Type, "Location", StringComparison.OrdinalIgnoreCase))
                {
                    joinCount++;
                }
            }
        }
        else if (cfg.IsConfigured && !string.IsNullOrWhiteSpace(userId))
        {
            try
            {
                string statsUrl = $"/api/gamelog/stats?kind=user&userId={Uri.EscapeDataString(userId.Trim())}";
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    statsUrl += $"&displayName={Uri.EscapeDataString(displayName.Trim())}";
                }
                JToken? statsData = await CloudRequestAsync(cfg, HttpMethod.Get, statsUrl, ct: ct).ConfigureAwait(false);
                if (statsData is JObject statsObj)
                {
                    int? statsJoinNullable = statsObj.Value<int?>("joinCount");
                    long timeSpentMs = statsObj.Value<long?>("timeSpent") ?? 0;
                    string statsLastSeen = statsObj.Value<string>("lastSeen") ?? string.Empty;
                    if (statsJoinNullable.HasValue)
                    {
                        joinCount = Math.Max(0, statsJoinNullable.Value);
                        hasStatsJoinCount = true;
                    }
                    if (timeSpentMs > 0)
                    {
                        summary.TimeTogetherMinutes = (int)Math.Max(1, Math.Round(timeSpentMs / 60000.0));
                    }
                    if (!string.IsNullOrWhiteSpace(statsLastSeen) &&
                        DateTimeOffset.TryParse(statsLastSeen, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset statsDt))
                    {
                        DateTimeOffset statsLocal = statsDt.ToLocalTime();
                        if (statsLocal > latestSeen) latestSeen = statsLocal;
                    }
                }
            }
            catch (CloudUnauthorizedException) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* non-fatal fallback to feed counts */ }
        }

        foreach (FeedEntryItem row in feedRows)
        {
            if (!string.Equals(row.UserId, userId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!DateTimeOffset.TryParse(row.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dt))
            {
                continue;
            }
            DateTimeOffset local = dt.ToLocalTime();
            if (local < cutoff) continue;
            summary.TotalEvents++;
            int dow = ((int)local.DayOfWeek + 6) % 7; // Mon=0..Sun=6
            dayCounts[dow]++;
            hourCounts[local.Hour]++;
            if (local > latestSeen) latestSeen = local;
            if (!hasStatsJoinCount &&
                (string.Equals(row.Type, "GPS", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(row.Type, "Online", StringComparison.OrdinalIgnoreCase)))
            {
                joinCount++;
            }
        }

        summary.JoinCount = joinCount;
        summary.LastSeenIso = latestSeen > DateTimeOffset.MinValue ? latestSeen.ToString("O") : string.Empty;

        string[] weekNames = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };
        int maxDay = Math.Max(1, dayCounts.Max());
        int peakDayIdx = Array.IndexOf(dayCounts, dayCounts.Max());
        if (summary.TotalEvents > 0 && peakDayIdx >= 0)
        {
            summary.PeakDayLabel = weekNames[peakDayIdx];
        }
        for (int i = 0; i < 7; i++)
        {
            summary.DailyBars.Add(new ActivityBarItem(weekNames[i], dayCounts[i], dayCounts[i] / (double)maxDay));
        }

        int maxHour = Math.Max(1, hourCounts.Max());
        int peakHourIdx = Array.IndexOf(hourCounts, hourCounts.Max());
        if (summary.TotalEvents > 0 && peakHourIdx >= 0)
        {
            summary.PeakHourLabel = $"{peakHourIdx:00}:00–{peakHourIdx:00}:59";
        }
        for (int i = 0; i < 24; i += 2)
        {
            int c = hourCounts[i] + hourCounts[i + 1];
            summary.HourlyBars.Add(new ActivityBarItem($"{i:00}h", c, Math.Min(1.0, c / (double)Math.Max(1, maxHour * 2))));
        }

        return summary;
    }

    // --- Interactive VRChat User / Invite / Request / Favorite Actions ---

    public async Task<(bool Ok, string Message)> SaveVrchatUserNoteAsync(DesktopConfig cfg, string targetUserId, string note, CancellationToken ct = default)
    {
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            "https://api.vrchat.cloud/api/1/userNotes",
            "POST",
            new { targetUserId, note = note ?? string.Empty },
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300
            ? (true, "线上备注已保存")
            : (false, ExtractVrcErrorMessage(data, code));
    }

    public async Task<(bool Ok, string Message)> SendFriendRequestAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/user/{Uri.EscapeDataString(userId)}/friendRequest",
            "POST",
            new { },
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300
            ? (true, "已发送好友申请")
            : (false, ExtractVrcErrorMessage(data, code));
    }

    public async Task<(bool Ok, string Message)> CancelFriendRequestAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/user/{Uri.EscapeDataString(userId)}/friendRequest",
            "DELETE",
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300
            ? (true, "已取消好友申请")
            : (false, ExtractVrcErrorMessage(data, code));
    }

    public async Task<(bool Ok, string Message)> InviteUserToInstanceAsync(
        DesktopConfig cfg,
        string userId,
        string instanceLocation,
        string? worldName = null,
        int? messageSlot = null,
        CancellationToken ct = default)
    {
        if (!VrchatLocationParser.CanInviteSelf(instanceLocation))
        {
            return (false, "当前未检测到可邀请的房间实例");
        }
        var body = new Dictionary<string, object> { ["instanceId"] = instanceLocation };
        if (!string.IsNullOrWhiteSpace(worldName)) body["worldName"] = worldName;
        if (messageSlot.HasValue) body["messageSlot"] = messageSlot.Value;
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/invite/{Uri.EscapeDataString(userId)}",
            "POST",
            body,
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300
            ? (true, "邀请已发送")
            : (false, ExtractVrcErrorMessage(data, code));
    }

    public async Task<(bool Ok, string Message)> RequestInviteFromUserAsync(
        DesktopConfig cfg,
        string userId,
        int? requestSlot = null,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>();
        if (requestSlot.HasValue) body["requestSlot"] = requestSlot.Value;
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/requestInvite/{Uri.EscapeDataString(userId)}",
            "POST",
            body,
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300
            ? (true, "已发送加入申请")
            : (false, ExtractVrcErrorMessage(data, code));
    }

    public async Task<(bool Ok, string Message)> SelfInviteToInstanceAsync(DesktopConfig cfg, string location, CancellationToken ct = default)
    {
        ParsedLocationInfo L = VrchatLocationParser.ParseLocation(location);
        if (!L.IsRealInstance || string.IsNullOrWhiteSpace(L.WorldId) || string.IsNullOrWhiteSpace(L.InstanceId))
        {
            return (false, "当前位置不支持邀请自己前往");
        }
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/invite/myself/to/{Uri.EscapeDataString(L.WorldId)}:{Uri.EscapeDataString(L.InstanceId)}",
            "POST",
            new { },
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300
            ? (true, "已发送房间邀请至自己")
            : (false, ExtractVrcErrorMessage(data, code));
    }

    public async Task<(bool Ok, string Message)> SendBoopAsync(
        DesktopConfig cfg,
        string userId,
        string? emojiId = null,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(emojiId))
        {
            body["emojiId"] = emojiId.Trim();
        }
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId)}/boop",
            "POST",
            body,
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300
            ? (true, "已发送戳一戳")
            : (false, ExtractVrcErrorMessage(data, code));
    }

    public async Task<(bool Ok, string Message, string FavoriteId)> AddFriendFavoriteAsync(
        DesktopConfig cfg,
        string userId,
        string groupTag = "group_0",
        CancellationToken ct = default)
    {
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            "https://api.vrchat.cloud/api/1/favorites",
            "POST",
            new { type = "friend", favoriteId = userId, tags = new[] { groupTag } },
            ct: ct).ConfigureAwait(false);
        if (code >= 200 && code < 300)
        {
            JObject? created = TryParseJsonNoDateMutation(data);
            string favId = created?.Value<string>("id") ?? string.Empty;
            return (true, "已将好友加入收藏分组", favId);
        }
        return (false, ExtractVrcErrorMessage(data, code), string.Empty);
    }

    public async Task<(bool Ok, string Message)> UpdateCurrentUserAsync(
        DesktopConfig cfg,
        string userId,
        object patch,
        CancellationToken ct = default)
    {
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId)}",
            "PUT",
            patch,
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300
            ? (true, "个人设置已更新")
            : (false, ExtractVrcErrorMessage(data, code));
    }

    private static WorldSummaryInfo ParseWorldSummary(JObject o, string fallbackWorldId)
    {
        return new WorldSummaryInfo
        {
            WorldId = o.Value<string>("id") ?? fallbackWorldId,
            Name = o.Value<string>("name") ?? string.Empty,
            AuthorId = o.Value<string>("authorId") ?? string.Empty,
            AuthorName = o.Value<string>("authorName") ?? string.Empty,
            ThumbnailImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("thumbnailImageUrl") ?? o.Value<string>("imageUrl"), 256),
            ImageUrl = o.Value<string>("imageUrl") ?? o.Value<string>("thumbnailImageUrl") ?? string.Empty,
            Capacity = o.Value<int?>("capacity") ?? 0,
            Occupants = o.Value<int?>("occupants") ?? 0,
            ReleaseStatus = o.Value<string>("releaseStatus") ?? "public",
            Tags = o["tags"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>(),
            FetchedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private static string ResolveLanguageNameZh(string code) => code switch
    {
        "zho" => "中文",
        "jpn" => "日本語",
        "eng" => "English",
        "kor" => "한국어",
        "deu" => "Deutsch",
        "fra" => "Français",
        "spa" => "Español",
        "rus" => "Русский",
        "por" => "Português",
        "ita" => "Italiano",
        "pol" => "Polski",
        "tha" => "ไทย",
        "vie" => "Tiếng Việt",
        _ => code.ToUpperInvariant()
    };
}
