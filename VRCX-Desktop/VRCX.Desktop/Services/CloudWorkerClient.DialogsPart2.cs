using System;
using System.Collections.Generic;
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
    // ─────────────────────────────────────────────────────────────────────────
    // Avatar Detail & Style / Tags / Impostor / Cloud Avatar-Tags API
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string Message, AvatarDetailPayload? Avatar)> FetchAvatarFullAsync(
        DesktopConfig cfg,
        string avatarId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(avatarId))
        {
            return (false, "模型编号无效", null);
        }
        var (ok, msg, tok, _) = await ExecuteVrcJsonAsync(cfg, $"avatars/{Uri.EscapeDataString(avatarId.Trim())}", "GET", ct: ct).ConfigureAwait(false);
        if (!ok || tok is not JObject o)
        {
            return (false, string.IsNullOrWhiteSpace(msg) ? "加载模型详情失败" : msg, null);
        }

        var styles = o["styles"] as JObject;
        var payload = new AvatarDetailPayload
        {
            AvatarId = o.Value<string>("id") ?? avatarId.Trim(),
            Name = o.Value<string>("name") ?? avatarId,
            Description = o.Value<string>("description") ?? string.Empty,
            AuthorId = o.Value<string>("authorId") ?? string.Empty,
            AuthorName = o.Value<string>("authorName") ?? string.Empty,
            ImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("imageUrl"), 512),
            ThumbnailImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("thumbnailImageUrl") ?? o.Value<string>("imageUrl"), 256),
            ReleaseStatus = o.Value<string>("releaseStatus") ?? "private",
            Version = o.Value<int?>("version") ?? 1,
            PrimaryStyle = styles?.Value<string>("primary") ?? o.Value<string>("primaryStyle") ?? string.Empty,
            SecondaryStyle = styles?.Value<string>("secondary") ?? o.Value<string>("secondaryStyle") ?? string.Empty,
            PrimaryStyleId = styles?.Value<string>("primaryId") ?? string.Empty,
            SecondaryStyleId = styles?.Value<string>("secondaryId") ?? string.Empty,
            CreatedAt = o.Value<string>("created_at") ?? string.Empty,
            UpdatedAt = o.Value<string>("updated_at") ?? string.Empty,
            Tags = o["tags"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>(),
            RawJson = o.ToString(Formatting.Indented)
        };
        payload.AuthorTags = payload.Tags
            .Where(t => t.StartsWith("author_tag_", StringComparison.OrdinalIgnoreCase))
            .Select(t => t["author_tag_".Length..])
            .ToList();

        if (o["unityPackages"] is JArray pkgs)
        {
            var seen = new Dictionary<string, WorldPlatformPackageItem>(StringComparer.OrdinalIgnoreCase);
            foreach (JToken p in pkgs)
            {
                string plat = p.Value<string>("platform") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(plat)) continue;
                string variant = p.Value<string>("variant") ?? string.Empty;
                if (string.Equals(variant, "impostor", StringComparison.OrdinalIgnoreCase))
                {
                    payload.HasImpostor = true;
                    payload.ImpostorVersionText = (p.Value<string>("impostorizerVersion") ?? string.Empty).Trim();
                    continue;
                }
                string perf = (p.Value<string>("performanceRating") ?? "Medium") switch
                {
                    "Excellent" => "极佳",
                    "Good" => "良好",
                    "Medium" => "中等",
                    "Poor" => "较差",
                    "VeryPoor" => "极差",
                    var other => other
                };
                if (plat.Equals("standalonewindows", StringComparison.OrdinalIgnoreCase)) payload.PerformancePc = perf;
                if (plat.Equals("android", StringComparison.OrdinalIgnoreCase)) payload.PerformanceAndroid = perf;
                seen[plat] = new WorldPlatformPackageItem
                {
                    Platform = plat,
                    PlatformDisplay = plat switch { "standalonewindows" => "PC", "android" => "Quest / 安卓", "ios" => "iOS", _ => plat },
                    SdkVersion = p.Value<string>("unityVersion") ?? "2022.3",
                    AssetUrl = p.Value<string>("assetUrl") ?? string.Empty
                };
            }
            payload.PlatformPackages.AddRange(seen.Values);
        }

        return (true, string.Empty, payload);
    }

    public async Task<List<AvatarStyleOption>> FetchAvatarStylesAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var list = new List<AvatarStyleOption>();
        var (ok, _, tok, _) = await ExecuteVrcJsonAsync(cfg, "avatarStyles", "GET", ct: ct).ConfigureAwait(false);
        if (ok && tok is JArray arr)
        {
            foreach (JToken item in arr)
            {
                string id = item["id"]?.Value<string>() ?? string.Empty;
                string? name = item["styleName"]?.Value<string>() ?? item["name"]?.Value<string>() ?? item.Value<string>();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    string resolvedId = string.IsNullOrWhiteSpace(id) ? name!.Trim() : id.Trim();
                    list.Add(new AvatarStyleOption(resolvedId, name!.Trim()));
                }
            }
        }
        return list;
    }

    public async Task<(bool Ok, string Message)> SaveAvatarDetailsAsync(
        DesktopConfig cfg,
        string avatarId,
        object body,
        CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"avatars/{Uri.EscapeDataString(avatarId)}", "PUT", body, ct).ConfigureAwait(false);
        return (ok, ok ? "模型属性与标签已保存" : msg);
    }

    public async Task<(bool Ok, string Message)> SelectFallbackAvatarAsync(DesktopConfig cfg, string avatarId, CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"avatars/{Uri.EscapeDataString(avatarId)}/selectfallback", "PUT", new { }, ct).ConfigureAwait(false);
        return (ok, ok ? "已设置为备选模型" : msg);
    }

    public async Task<(bool Ok, string Message)> ToggleAvatarImpostorAsync(DesktopConfig cfg, string avatarId, bool enqueue, CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(
            cfg,
            enqueue ? $"avatars/{Uri.EscapeDataString(avatarId)}/impostor/enqueue" : $"avatars/{Uri.EscapeDataString(avatarId)}/impostor",
            enqueue ? "POST" : "DELETE",
            enqueue ? new { } : null,
            ct).ConfigureAwait(false);
        return (ok, ok ? (enqueue ? "已加入替身生成队列" : "已删除模型替身") : msg);
    }

    public async Task<(bool Ok, string Message)> DeleteAvatarAsync(DesktopConfig cfg, string avatarId, CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"avatars/{Uri.EscapeDataString(avatarId)}", "DELETE", null, ct).ConfigureAwait(false);
        return (ok, ok ? "模型已删除" : msg);
    }

    public async Task<(bool Ok, string Message)> SetCloudAvatarTagAsync(
        DesktopConfig cfg,
        string avatarId,
        string tag,
        bool add,
        CancellationToken ct = default)
    {
        try
        {
            if (add)
            {
                await CloudRequestAsync(cfg, HttpMethod.Post, "/api/avatar-tags", new { avatarId, tag }, ct).ConfigureAwait(false);
            }
            else
            {
                await CloudRequestAsync(
                    cfg,
                    HttpMethod.Delete,
                    $"/api/avatar-tags?avatarId={Uri.EscapeDataString(avatarId)}&tag={Uri.EscapeDataString(tag)}",
                    ct: ct).ConfigureAwait(false);
            }
            return (true, string.Empty);
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return (false, "更新云端模型标签失败，请检查网络连接或云端服务"); }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Group Detail / Posts / Events / Roles / Moderation / Gallery / Transfer
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string Message, GroupDetailPayload? Group)> FetchGroupFullAsync(
        DesktopConfig cfg,
        string groupId,
        string? currentUserId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return (false, "群组编号无效", null);
        }
        var (ok, msg, tok, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"groups/{Uri.EscapeDataString(groupId.Trim())}?includeRoles=true",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (!ok || tok is not JObject o)
        {
            return (false, string.IsNullOrWhiteSpace(msg) ? "加载群组详情失败" : msg, null);
        }

        var payload = new GroupDetailPayload
        {
            GroupId = o.Value<string>("id") ?? groupId.Trim(),
            Name = o.Value<string>("name") ?? groupId,
            ShortCode = o.Value<string>("shortCode") ?? string.Empty,
            Discriminator = o.Value<string>("discriminator") ?? string.Empty,
            Description = o.Value<string>("description") ?? string.Empty,
            Rules = o.Value<string>("rules") ?? string.Empty,
            OwnerId = o.Value<string>("ownerId") ?? string.Empty,
            IconUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("iconUrl"), 256),
            BannerUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("bannerUrl"), 512),
            Privacy = o.Value<string>("privacy") ?? "default",
            JoinState = o.Value<string>("joinState") ?? "open",
            MembershipStatus = o.Value<string>("membershipStatus") ?? "inactive",
            MemberCount = o.Value<int?>("memberCount") ?? 0,
            OnlineMemberCount = o.Value<int?>("onlineMemberCount") ?? 0,
            IsVerified = o.Value<bool?>("isVerified") == true,
            CreatedAt = o.Value<string>("createdAt") ?? string.Empty,
            Languages = o["languages"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>(),
            Links = o["links"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>(),
            RawJson = o.ToString(Formatting.Indented)
        };

        if (o["myMember"] is JObject myMem)
        {
            payload.MembershipStatus = myMem.Value<string>("membershipStatus") ?? payload.MembershipStatus;
            payload.IsRepresenting = myMem.Value<bool?>("isRepresenting") == true;
            payload.IsSubscribedToAnnouncements = myMem.Value<bool?>("isSubscribedToAnnouncements") != false;
            payload.MyMemberVisibility = myMem.Value<string>("visibility") ?? "visible";
            payload.MyPermissions = myMem["permissions"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>();
            payload.MyRoleIds = myMem["roleIds"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>();
        }

        if (o["roles"] is JArray rolesArr)
        {
            foreach (JToken r in rolesArr)
            {
                var role = new GroupRoleEntry
                {
                    RoleId = r.Value<string>("id") ?? string.Empty,
                    GroupId = payload.GroupId,
                    Name = r.Value<string>("name") ?? string.Empty,
                    Description = r.Value<string>("description") ?? string.Empty,
                    IsSelfAssignable = r.Value<bool?>("isSelfAssignable") == true,
                    RequiresTwoFactor = r.Value<bool?>("requiresTwoFactor") == true,
                    RequiresPurchase = r.Value<bool?>("requiresPurchase") == true,
                    IsManagementRole = r.Value<bool?>("isManagementRole") == true,
                    IsDefaultRole = r.Value<bool?>("defaultRole") == true || r.Value<bool?>("isDefault") == true,
                    Order = r.Value<int?>("order") ?? 0
                };
                role.HasRole = payload.MyRoleIds.Contains(role.RoleId, StringComparer.OrdinalIgnoreCase);
                if (r["permissions"] is JArray perms)
                {
                    foreach (JToken p in perms)
                    {
                        string? pv = p.Value<string>();
                        if (!string.IsNullOrWhiteSpace(pv)) role.Permissions.Add(pv!);
                    }
                }
                payload.Roles.Add(role);
            }
            payload.Roles.Sort((a, b) => a.Order.CompareTo(b.Order));
        }

        if (o["galleries"] is JArray galArr)
        {
            foreach (JToken g in galArr)
            {
                payload.Galleries.Add(new GroupGalleryEntry
                {
                    GalleryId = g.Value<string>("id") ?? string.Empty,
                    Name = g.Value<string>("name") ?? string.Empty,
                    Description = g.Value<string>("description") ?? string.Empty,
                    MembersOnly = g.Value<bool?>("membersOnly") == true
                });
            }
        }

        // Parallel hydrate posts, calendar events & active group instances (best-effort)
        Task postsTask = HydrateGroupPostsAsync(cfg, payload, ct);
        Task eventsTask = HydrateGroupEventsAsync(cfg, payload, ct);
        Task instTask = !string.IsNullOrWhiteSpace(currentUserId)
            ? HydrateGroupInstancesAsync(cfg, payload, currentUserId!, ct)
            : Task.CompletedTask;
        await Task.WhenAll(postsTask, eventsTask, instTask).ConfigureAwait(false);
        return (true, string.Empty, payload);
    }

    private async Task HydrateGroupPostsAsync(DesktopConfig cfg, GroupDetailPayload group, CancellationToken ct)
    {
        var (ok, _, tok, _) = await ExecuteVrcJsonAsync(cfg, $"groups/{Uri.EscapeDataString(group.GroupId)}/posts?n=40", "GET", ct: ct).ConfigureAwait(false);
        JArray? arr = tok?["posts"] as JArray ?? tok as JArray;
        if (!ok || arr == null) return;
        foreach (JToken p in arr)
        {
            var entry = new GroupPostEntry
            {
                PostId = p.Value<string>("id") ?? string.Empty,
                GroupId = group.GroupId,
                AuthorId = p.Value<string>("authorId") ?? string.Empty,
                Title = p.Value<string>("title") ?? string.Empty,
                Text = p.Value<string>("text") ?? string.Empty,
                Visibility = p.Value<string>("visibility") ?? "public",
                ImageId = p.Value<string>("imageId") ?? string.Empty,
                ImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(p.Value<string>("imageUrl"), 256),
                CreatedAt = FormatLocalTime(p.Value<string>("createdAt")),
                RoleIds = p["roleIds"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>()
            };
            group.Posts.Add(entry);
        }
        group.Announcement = group.Posts.FirstOrDefault();
    }

    private async Task HydrateGroupEventsAsync(DesktopConfig cfg, GroupDetailPayload group, CancellationToken ct)
    {
        var (ok, _, tok, _) = await ExecuteVrcJsonAsync(cfg, $"calendar/{Uri.EscapeDataString(group.GroupId)}?n=40", "GET", ct: ct).ConfigureAwait(false);
        JArray? arr = tok?["results"] as JArray ?? tok as JArray;
        if (!ok || arr == null) return;
        foreach (JToken e in arr)
        {
            string rawStarts = e.Value<string>("startsAt") ?? string.Empty;
            group.Events.Add(new GroupCalendarEventEntry
            {
                EventId = e.Value<string>("id") ?? string.Empty,
                GroupId = group.GroupId,
                Title = e.Value<string>("title") ?? string.Empty,
                Description = e.Value<string>("description") ?? string.Empty,
                Category = e.Value<string>("category") ?? "hangout",
                CategoryLabel = ResolveEventCategoryZh(e.Value<string>("category")),
                StartsAt = rawStarts,
                StartsAtDisplay = FormatLocalTime(rawStarts),
                EndsAt = e.Value<string>("endsAt") ?? string.Empty,
                AccessType = e.Value<string>("accessType") ?? "group",
                InterestedUserCount = e.Value<int?>("interestedUserCount") ?? 0,
                IsFollowing = e["userInterest"]?["isFollowing"]?.Value<bool?>() == true,
                ImageId = e.Value<string>("imageId") ?? string.Empty,
                ImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(e.Value<string>("imageUrl"), 256),
                Languages = e["languages"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>(),
                Platforms = e["platforms"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>(),
                RoleIds = e["roleIds"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>()
            });
        }
    }

    private async Task HydrateGroupInstancesAsync(DesktopConfig cfg, GroupDetailPayload group, string currentUserId, CancellationToken ct)
    {
        var (ok, _, tok, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"users/{Uri.EscapeDataString(currentUserId)}/instances/groups/{Uri.EscapeDataString(group.GroupId)}",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (!ok || tok is not JArray arr) return;
        foreach (JToken item in arr)
        {
            string loc = item.Value<string>("location") ?? string.Empty;
            var p = VrchatLocationParser.ParseLocation(loc);
            group.Instances.Add(new WorldInstanceItem
            {
                Location = loc,
                WorldId = item["world"]?["id"]?.Value<string>() ?? p.WorldId,
                InstanceId = p.InstanceId,
                DisplayName = item["world"]?["name"]?.Value<string>() ?? loc,
                AccessTypeLabel = "群组",
                RegionCode = p.Region,
                RegionLabel = ResolveRegionLabel(p.Region),
                RegionColorHex = ResolveRegionColor(p.Region),
                UserCount = item.Value<int?>("memberCount") ?? 0,
                Capacity = item["world"]?["capacity"]?.Value<int?>() ?? 32,
                GroupId = group.GroupId
            });
        }
    }

    public async Task<List<GroupGalleryImageEntry>> FetchGroupGalleryImagesAsync(
        DesktopConfig cfg,
        string groupId,
        string galleryId,
        CancellationToken ct = default)
    {
        var list = new List<GroupGalleryImageEntry>();
        var (ok, _, tok, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"groups/{Uri.EscapeDataString(groupId)}/galleries/{Uri.EscapeDataString(galleryId)}",
            "GET",
            ct: ct).ConfigureAwait(false);
        JArray? arr = tok as JArray ?? tok?["results"] as JArray;
        if (!ok || arr == null) return list;
        foreach (JToken item in arr)
        {
            string fid = item["fileId"]?.Value<string>() ?? item["id"]?.Value<string>() ?? string.Empty;
            string url = item["imageUrl"]?.Value<string>() ?? (string.IsNullOrEmpty(fid) ? string.Empty : $"https://api.vrchat.cloud/api/1/image/{Uri.EscapeDataString(fid)}/1/256");
            list.Add(new GroupGalleryImageEntry
            {
                FileId = fid,
                ImageId = item["id"]?.Value<string>() ?? fid,
                ImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(url, 256),
                GalleryId = galleryId
            });
        }
        return list;
    }

    public async Task<(bool Ok, string Message)> SetGroupRepresentationAsync(DesktopConfig cfg, string groupId, bool represent, CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"groups/{Uri.EscapeDataString(groupId)}/representation",
            "PUT",
            new { isRepresenting = represent },
            ct).ConfigureAwait(false);
        return (ok, ok ? (represent ? "已设为展示群组" : "已取消展示群组") : msg);
    }

    public async Task<(bool Ok, string Message)> LeaveGroupAsync(DesktopConfig cfg, string groupId, CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"groups/{Uri.EscapeDataString(groupId)}/leave", "POST", new { }, ct).ConfigureAwait(false);
        return (ok, ok ? "已退出该群组" : msg);
    }

    public async Task<(bool Ok, string Message)> SaveGroupMetadataAsync(
        DesktopConfig cfg,
        string? existingGroupId,
        object body,
        CancellationToken ct = default)
    {
        bool isCreate = string.IsNullOrWhiteSpace(existingGroupId);
        string path = isCreate ? "groups" : $"groups/{Uri.EscapeDataString(existingGroupId!)}";
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, path, isCreate ? "POST" : "PUT", body, ct).ConfigureAwait(false);
        return (ok, ok ? (isCreate ? "群组创建成功" : "群组信息已保存") : msg);
    }

    public async Task<(bool Ok, string Message)> SaveGroupPostAsync(
        DesktopConfig cfg,
        string groupId,
        string? postId,
        object body,
        CancellationToken ct = default)
    {
        bool isCreate = string.IsNullOrWhiteSpace(postId);
        string path = isCreate
            ? $"groups/{Uri.EscapeDataString(groupId)}/posts"
            : $"groups/{Uri.EscapeDataString(groupId)}/posts/{Uri.EscapeDataString(postId!)}";
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, path, isCreate ? "POST" : "PUT", body, ct).ConfigureAwait(false);
        return (ok, ok ? (isCreate ? "帖子已发布" : "帖子已更新") : msg);
    }

    public async Task<(bool Ok, string Message)> SaveGroupEventAsync(
        DesktopConfig cfg,
        string groupId,
        string? eventId,
        object body,
        CancellationToken ct = default)
    {
        bool isCreate = string.IsNullOrWhiteSpace(eventId);
        string path = isCreate
            ? $"calendar/{Uri.EscapeDataString(groupId)}/event"
            : $"calendar/{Uri.EscapeDataString(groupId)}/{Uri.EscapeDataString(eventId!)}/event";
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, path, isCreate ? "POST" : "PUT", body, ct).ConfigureAwait(false);
        return (ok, ok ? (isCreate ? "群组活动已创建" : "群组活动已更新") : msg);
    }

    public async Task<(bool Ok, string Message)> DeleteGroupEventAsync(DesktopConfig cfg, string groupId, string eventId, CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"calendar/{Uri.EscapeDataString(groupId)}/{Uri.EscapeDataString(eventId)}", "DELETE", null, ct).ConfigureAwait(false);
        return (ok, ok ? "群组活动已删除" : msg);
    }

    public async Task<(bool Ok, string Message)> SaveGroupRoleAsync(
        DesktopConfig cfg,
        string groupId,
        string? roleId,
        object body,
        CancellationToken ct = default)
    {
        bool isCreate = string.IsNullOrWhiteSpace(roleId);
        string path = isCreate
            ? $"groups/{Uri.EscapeDataString(groupId)}/roles"
            : $"groups/{Uri.EscapeDataString(groupId)}/roles/{Uri.EscapeDataString(roleId!)}";
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, path, isCreate ? "POST" : "PUT", body, ct).ConfigureAwait(false);
        return (ok, ok ? "身份组设置已保存" : msg);
    }

    public async Task<(bool Ok, string Message)> ToggleSelfGroupRoleAsync(
        DesktopConfig cfg,
        string groupId,
        string userId,
        string roleId,
        bool assign,
        CancellationToken ct = default)
    {
        string path = $"groups/{Uri.EscapeDataString(groupId)}/members/{Uri.EscapeDataString(userId)}/roles/{Uri.EscapeDataString(roleId)}";
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, path, assign ? "PUT" : "DELETE", assign ? new { } : null, ct).ConfigureAwait(false);
        return (ok, ok ? (assign ? "已获取身份组" : "已移除身份组") : msg);
    }

    public async Task<List<GroupMemberEntry>> FetchGroupModerationListAsync(
        DesktopConfig cfg,
        string groupId,
        string tabKind,
        string? query = null,
        CancellationToken ct = default)
    {
        string endpoint = tabKind switch
        {
            "bans" => $"groups/{Uri.EscapeDataString(groupId)}/bans?n=100",
            "invites" => $"groups/{Uri.EscapeDataString(groupId)}/invites?n=100",
            "requests" => $"groups/{Uri.EscapeDataString(groupId)}/requests?n=100",
            "logs" => $"groups/{Uri.EscapeDataString(groupId)}/auditLogs?n=100",
            _ => string.IsNullOrWhiteSpace(query)
                ? $"groups/{Uri.EscapeDataString(groupId)}/members?n=100"
                : $"groups/{Uri.EscapeDataString(groupId)}/members/search?query={Uri.EscapeDataString(query.Trim())}&n=100"
        };
        var (ok, _, tok, _) = await ExecuteVrcJsonAsync(cfg, endpoint, "GET", ct: ct).ConfigureAwait(false);
        JArray? arr = tok as JArray ?? tok?["results"] as JArray;
        var list = new List<GroupMemberEntry>();
        if (!ok || arr == null) return list;

        foreach (JToken item in arr)
        {
            JObject? user = item["user"] as JObject;
            string uid = item.Value<string>("userId") ?? user?.Value<string>("id") ?? item.Value<string>("actorId") ?? string.Empty;
            string name = user?.Value<string>("displayName") ?? item.Value<string>("actorDisplayName") ?? uid;
            list.Add(new GroupMemberEntry
            {
                MemberId = item.Value<string>("id") ?? uid,
                UserId = uid,
                DisplayName = name,
                ThumbnailUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(user?.Value<string>("thumbnailUrl") ?? user?.Value<string>("currentAvatarThumbnailImageUrl"), 128),
                ManagerNotes = item.Value<string>("managerNotes") ?? string.Empty,
                JoinedAt = FormatLocalTime(item.Value<string>("joinedAt") ?? item.Value<string>("createdAt") ?? item.Value<string>("created_at")),
                BannedAt = FormatLocalTime(item.Value<string>("bannedAt")),
                ExpiresAt = FormatLocalTime(item.Value<string>("expiresAt")),
                CreatedAt = FormatLocalTime(item.Value<string>("createdAt") ?? item.Value<string>("created_at")),
                ActionType = item.Value<string>("eventType") ?? string.Empty,
                ActorDisplayName = item.Value<string>("actorDisplayName") ?? string.Empty,
                Description = item.Value<string>("description") ?? string.Empty,
                RoleIds = item["roleIds"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>()
            });
        }
        if (!string.Equals(tabKind, "members", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            list = list.Where(m =>
                m.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.UserId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.ActorDisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.ActionType.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.DisplayDetailNote.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.ManagerNotes.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return list;
    }

    public async Task<(bool Ok, string Message)> GroupModerationActionAsync(
        DesktopConfig cfg,
        string groupId,
        string action,
        string userId,
        string? noteOrReason = null,
        CancellationToken ct = default)
    {
        (string path, string method, object? body, string okMsg) = action switch
        {
            "saveNote" => ($"groups/{Uri.EscapeDataString(groupId)}/members/{Uri.EscapeDataString(userId)}", "PUT", (object)new { managerNotes = noteOrReason ?? string.Empty }, "成员备注已保存"),
            "kick" => ($"groups/{Uri.EscapeDataString(groupId)}/members/{Uri.EscapeDataString(userId)}", "DELETE", null, "已踢出成员"),
            "ban" => ($"groups/{Uri.EscapeDataString(groupId)}/bans", "POST", (object)new { userId }, "已封禁该玩家"),
            "unban" => ($"groups/{Uri.EscapeDataString(groupId)}/bans/{Uri.EscapeDataString(userId)}", "DELETE", null, "已解除封禁"),
            "invite" => ($"groups/{Uri.EscapeDataString(groupId)}/invites", "POST", (object)new { userId }, "已发送群邀请"),
            "cancelInvite" => ($"groups/{Uri.EscapeDataString(groupId)}/invites/{Uri.EscapeDataString(userId)}", "DELETE", null, "已撤回邀请"),
            "acceptRequest" => ($"groups/{Uri.EscapeDataString(groupId)}/requests/{Uri.EscapeDataString(userId)}", "PUT", (object)new { action = "accept" }, "已通过入群申请"),
            "rejectRequest" => ($"groups/{Uri.EscapeDataString(groupId)}/requests/{Uri.EscapeDataString(userId)}", "PUT", (object)new { action = "reject" }, "已拒绝入群申请"),
            _ => (string.Empty, "GET", null, string.Empty)
        };
        if (string.IsNullOrEmpty(path)) return (false, "不支持的群管理动作");
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, path, method, body, ct).ConfigureAwait(false);
        return (ok, ok ? okMsg : msg);
    }

    public async Task<(bool Ok, string Message, List<string> Warnings)> CheckGroupTransferEligibilityAsync(
        DesktopConfig cfg,
        string groupId,
        string targetUserId,
        CancellationToken ct = default)
    {
        var (ok, msg, tok, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"groups/{Uri.EscapeDataString(groupId)}/transfer?transferTargetId={Uri.EscapeDataString(targetUserId)}",
            "GET",
            ct: ct).ConfigureAwait(false);
        var warnings = new List<string>();
        if (!ok || tok == null)
        {
            return (false, msg, warnings);
        }
        bool allowed;
        if (tok["requirements"] is JObject req)
        {
            bool groupNotMonetized = req.Value<bool?>("groupNotMonetized") == true;
            bool hasVrcPlus = req.Value<bool?>("hasVRCPlus") == true;
            bool hasVerifiedEmail = req.Value<bool?>("hasVerifiedEmail") == true;
            bool targetCanOwnMoreGroups = req.Value<bool?>("targetCanOwnMoreGroups") == true;
            bool targetIsGroupMember = req.Value<bool?>("targetIsGroupMember") == true;

            if (!groupNotMonetized) warnings.Add("当前群组已开启或关联内购变现，不可转让所有权");
            if (!hasVrcPlus) warnings.Add("接收方账号未订阅有效的 VRChat+ 会员");
            if (!hasVerifiedEmail) warnings.Add("接收方账号尚未完成邮箱验证");
            if (!targetCanOwnMoreGroups) warnings.Add("接收方已达到可拥有的群组数量上限");
            if (!targetIsGroupMember) warnings.Add("接收方当前还不是该群组成员");

            allowed = groupNotMonetized && hasVrcPlus && hasVerifiedEmail && targetCanOwnMoreGroups && targetIsGroupMember;
        }
        else
        {
            allowed = tok["allowed"]?.Value<bool?>() == true;
            if (tok["reasons"] is JArray rs)
            {
                foreach (JToken r in rs)
                {
                    string? s = r.Value<string>();
                    if (!string.IsNullOrWhiteSpace(s)) warnings.Add(s!);
                }
            }
        }
        return (allowed, allowed ? "该成员满足全部 5 项转让资格" : "暂不满足所有权转让条件", warnings);
    }

    public async Task<(bool Ok, string Message, List<FavoriteGroupChoiceItem> Groups)> FetchOnlineFavoriteGroupsAsync(
        DesktopConfig cfg,
        string kind,
        string? targetId = null,
        CancellationToken ct = default)
    {
        string safeKind = (kind ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "world" or "vrcplusworld" => "world",
            "avatar" => "avatar",
            _ => "friend"
        };

        int maxFriendGroups = 3;
        int maxWorldGroups = 4;
        int maxVrcPlusWorldGroups = 0;
        int maxAvatarGroups = 1;
        int capFriend = 150;
        int capWorld = 100;
        int capVrcPlusWorld = 100;
        int capAvatar = 50;
        bool hasExplicitLimits = false;

        try
        {
            var (limOk, _, limTok, _) = await ExecuteVrcJsonAsync(cfg, "auth/user/favoritelimits", "GET", ct: ct).ConfigureAwait(false);
            if (limOk && limTok is JObject limObj)
            {
                if (limObj["maxFavoriteGroups"] is JObject mg)
                {
                    hasExplicitLimits = true;
                    maxFriendGroups = Math.Clamp(mg.Value<int?>("friend") ?? maxFriendGroups, 1, 12);
                    maxWorldGroups = Math.Clamp(mg.Value<int?>("world") ?? maxWorldGroups, 1, 12);
                    maxVrcPlusWorldGroups = Math.Clamp(mg.Value<int?>("vrcPlusWorld") ?? maxVrcPlusWorldGroups, 0, 12);
                    maxAvatarGroups = Math.Clamp(mg.Value<int?>("avatar") ?? maxAvatarGroups, 1, 12);
                }
                if (limObj["maxFavoritesPerGroup"] is JObject mp)
                {
                    capFriend = Math.Clamp(mp.Value<int?>("friend") ?? capFriend, 1, 500);
                    capWorld = Math.Clamp(mp.Value<int?>("world") ?? capWorld, 1, 500);
                    capVrcPlusWorld = Math.Clamp(mp.Value<int?>("vrcPlusWorld") ?? capVrcPlusWorld, 1, 500);
                    capAvatar = Math.Clamp(mp.Value<int?>("avatar") ?? capAvatar, 1, 500);
                }
            }
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch { /* fallback to official defaults */ }

        // Fetch all groups without `type` filter when kind == world so `vrcPlusWorld` groups are included 1:1 with Web.
        string groupQuery = safeKind == "world"
            ? "favorite/groups?n=100&offset=0"
            : $"favorite/groups?type={Uri.EscapeDataString(safeKind)}&n=100&offset=0";
        var (okGroups, msgGroups, groupsTok, _) = await ExecuteVrcJsonAsync(
            cfg,
            groupQuery,
            "GET",
            ct: ct).ConfigureAwait(false);
        var result = new List<FavoriteGroupChoiceItem>();
        if (!okGroups || groupsTok is not JArray groupArr)
        {
            return (false, string.IsNullOrWhiteSpace(msgGroups) ? "拉取在线收藏分组失败" : msgGroups, result);
        }

        // Pull all pages of user's favorites for this kind (including vrcPlusWorld when kind == world)
        var countByTag = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var matchedFavIdByTag = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rawTypeByTag = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seenFavTagPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] favQueryTypes = safeKind == "world" ? new[] { "world", "vrcPlusWorld" } : new[] { safeKind };

        foreach (string queryType in favQueryTypes)
        {
            for (int offset = 0; offset < 1000; offset += 100)
            {
                var (okFavs, _, favTok, _) = await ExecuteVrcJsonAsync(
                    cfg,
                    $"favorites?type={Uri.EscapeDataString(queryType)}&n=100&offset={offset}",
                    "GET",
                    ct: ct).ConfigureAwait(false);
                if (!okFavs || favTok is not JArray favArr || favArr.Count == 0) break;
                foreach (JToken fav in favArr)
                {
                    string favRecordId = fav.Value<string>("id") ?? string.Empty;
                    string favTargetId = fav.Value<string>("favoriteId") ?? string.Empty;
                    bool isTarget = !string.IsNullOrWhiteSpace(targetId) &&
                                    string.Equals(favTargetId, targetId.Trim(), StringComparison.OrdinalIgnoreCase);
                    if (fav["tags"] is JArray tags)
                    {
                        foreach (JToken t in tags)
                        {
                            string? tag = t.Value<string>();
                            if (string.IsNullOrWhiteSpace(tag)) continue;
                            string dedupKey = $"{favRecordId}|{favTargetId}|{tag}";
                            if (!seenFavTagPairs.Add(dedupKey)) continue;
                            countByTag[tag] = countByTag.GetValueOrDefault(tag) + 1;
                            rawTypeByTag.TryAdd(tag, queryType);
                            if (isTarget && !string.IsNullOrWhiteSpace(favRecordId))
                            {
                                matchedFavIdByTag[tag] = favRecordId;
                            }
                        }
                    }
                }
                if (favArr.Count < 100) break;
            }
        }

        var choiceMap = new Dictionary<string, FavoriteGroupChoiceItem>(StringComparer.OrdinalIgnoreCase);
        void UpsertChoice(string key, string display, string rawType, int maxCount, int fallbackCount)
        {
            int currentCount = countByTag.TryGetValue(key, out int exactCount) ? exactCount : fallbackCount;
            bool hasTarget = matchedFavIdByTag.TryGetValue(key, out string? recId);
            if (!choiceMap.TryGetValue(key, out FavoriteGroupChoiceItem? existing))
            {
                existing = new FavoriteGroupChoiceItem
                {
                    GroupKey = key,
                    DisplayName = display,
                    RawType = rawType,
                    IsLocal = false,
                    MaxCount = maxCount,
                    CurrentCount = currentCount,
                    FavoriteRecordId = recId ?? string.Empty,
                    IsChecked = hasTarget
                };
                choiceMap[key] = existing;
                result.Add(existing);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(display)) existing.DisplayName = display;
                if (!string.IsNullOrWhiteSpace(rawType)) existing.RawType = rawType;
                existing.MaxCount = maxCount;
                existing.CurrentCount = currentCount;
                existing.FavoriteRecordId = recId ?? existing.FavoriteRecordId;
                existing.IsChecked = hasTarget || existing.IsChecked;
            }
        }

        // Seed official default group slots when VRChat `favoritelimits` explicitly provides quotas so un-renamed slots stay selectable
        if (hasExplicitLimits)
        {
            if (safeKind == "friend")
            {
                for (int i = 0; i < maxFriendGroups; i++) UpsertChoice($"group_{i}", $"好友分组 {i + 1}", "friend", capFriend, 0);
            }
            else if (safeKind == "world")
            {
                for (int i = 1; i <= maxWorldGroups; i++) UpsertChoice($"worlds{i}", $"世界分组 {i}", "world", capWorld, 0);
                for (int i = 1; i <= maxVrcPlusWorldGroups; i++) UpsertChoice($"vrcPlusWorlds{i}", $"VRC+ 世界分组 {i}", "vrcPlusWorld", capVrcPlusWorld, 0);
            }
            else
            {
                for (int i = 1; i <= maxAvatarGroups; i++) UpsertChoice($"avatars{i}", $"模型分组 {i}", "avatar", capAvatar, 0);
            }
        }

        foreach (JToken g in groupArr)
        {
            string rawType = (g.Value<string>("type") ?? safeKind).Trim();
            string rawLower = rawType.ToLowerInvariant();
            bool matchesKind = safeKind switch
            {
                "world" => rawLower == "world" || rawLower == "vrcplusworld",
                "avatar" => rawLower == "avatar",
                _ => rawLower == "friend"
            };
            if (!matchesKind) continue;
            string name = (g.Value<string>("name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name)) continue;
            string normRawType = rawLower == "vrcplusworld" ? "vrcPlusWorld" : rawLower;
            string disp = string.IsNullOrWhiteSpace(g.Value<string>("displayName")) ? name : g.Value<string>("displayName")!.Trim();
            int cap = normRawType switch
            {
                "vrcPlusWorld" => capVrcPlusWorld,
                "world" => capWorld,
                "avatar" => capAvatar,
                _ => capFriend
            };
            UpsertChoice(name, disp, normRawType, cap, g.Value<int?>("numFavorites") ?? 0);
        }

        // Ensure any tag seen in `favorites` is present
        foreach (var kv in rawTypeByTag)
        {
            if (choiceMap.ContainsKey(kv.Key)) continue;
            int cap = kv.Value == "vrcPlusWorld" ? capVrcPlusWorld : safeKind switch { "world" => capWorld, "avatar" => capAvatar, _ => capFriend };
            UpsertChoice(kv.Key, kv.Key, kv.Value, cap, countByTag.GetValueOrDefault(kv.Key));
        }

        return (true, string.Empty, result);
    }

    public async Task<(bool Ok, string Message, string FavoriteId)> AddOnlineFavoriteAsync(
        DesktopConfig cfg,
        string kind,
        string favoriteId,
        string groupTag = "group_0",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(favoriteId))
        {
            return (false, "目标编号无效", string.Empty);
        }
        string cleanTag = (groupTag ?? string.Empty).Trim();
        string safeKind = (kind ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "vrcplusworld" => "vrcPlusWorld",
            "world" => cleanTag.StartsWith("vrcPlus", StringComparison.OrdinalIgnoreCase) ? "vrcPlusWorld" : "world",
            "avatar" => "avatar",
            _ => "friend"
        };
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            "https://api.vrchat.cloud/api/1/favorites",
            "POST",
            new { type = safeKind, favoriteId = favoriteId.Trim(), tags = new[] { cleanTag } },
            ct: ct).ConfigureAwait(false);
        if (code >= 200 && code < 300)
        {
            JObject? created = TryParseJsonNoDateMutation(data);
            string favId = created?.Value<string>("id") ?? string.Empty;
            return (true, "已加入 VRChat 在线收藏分组", favId);
        }
        return (false, ExtractVrcErrorMessage(data, code), string.Empty);
    }

    public async Task<(bool Ok, string Message)> ExecuteGroupTransferAsync(
        DesktopConfig cfg,
        string groupId,
        string targetUserId,
        CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"groups/{Uri.EscapeDataString(groupId)}/transfer",
            "POST",
            new { transferTargetId = targetUserId },
            ct).ConfigureAwait(false);
        return (ok, ok ? "群组所有权已完成转让" : msg);
    }

    private static string ResolveEventCategoryZh(string? cat) => (cat ?? string.Empty).ToLowerInvariant() switch
    {
        "music" => "音乐",
        "gaming" => "游戏",
        "arts" => "艺术创作",
        "education" => "讲座交流",
        "wellness" => "放松聚会",
        _ => "社交聚会"
    };
}
