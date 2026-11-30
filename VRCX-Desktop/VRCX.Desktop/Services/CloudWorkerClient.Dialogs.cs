using System;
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
    public static string FormatLocalTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "—";
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset dto)
            ? dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : iso;
    }

    private async Task<(bool Ok, string Message, JToken? Json, string Raw)> ExecuteVrcJsonAsync(
        DesktopConfig cfg,
        string relativeOrAbsoluteUrl,
        string method,
        object? body = null,
        CancellationToken ct = default)
    {
        string url = relativeOrAbsoluteUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? relativeOrAbsoluteUrl
            : $"https://api.vrchat.cloud/api/1/{relativeOrAbsoluteUrl.TrimStart('/')}";
        var (code, data, _) = await ExecuteVrchatApiAsync(cfg, url, method, body, ct: ct).ConfigureAwait(false);
        JToken? parsed = null;
        if (!string.IsNullOrWhiteSpace(data))
        {
            try
            {
                using var sr = new System.IO.StringReader(data);
                using var jr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
                parsed = JToken.ReadFrom(jr);
            }
            catch
            {
                parsed = null;
            }
        }
        bool ok = code >= 200 && code < 300;
        string msg = ok ? string.Empty : ExtractVrcErrorMessage(data, code);
        return (ok, msg, parsed, data);
    }

    public async Task<(bool Ok, string Message, string FileUrl, string FileId)> UploadVrchatImageViaRelayAsync(
        DesktopConfig cfg,
        string apiPath,
        string tag,
        string imageDataUrl,
        Dictionary<string, string>? extraPostFields = null,
        bool useLegacy = false,
        CancellationToken ct = default)
    {
        if (!cfg.IsConfigured && !cfg.LocalDirectVrcApi)
        {
            return (false, "请先配置并连接云端服务后再上传图片", string.Empty, string.Empty);
        }
        string cleanDataUrl = (imageDataUrl ?? string.Empty).Trim();
        int commaIdx = cleanDataUrl.IndexOf(",", StringComparison.Ordinal);
        string header = commaIdx > 0 ? cleanDataUrl[..commaIdx] : string.Empty;
        if (!(header.Equals("data:image/png;base64", StringComparison.OrdinalIgnoreCase) ||
              header.Equals("data:image/jpeg;base64", StringComparison.OrdinalIgnoreCase) ||
              header.Equals("data:image/jpg;base64", StringComparison.OrdinalIgnoreCase) ||
              header.Equals("data:image/webp;base64", StringComparison.OrdinalIgnoreCase)) ||
            commaIdx + 1 >= cleanDataUrl.Length)
        {
            return (false, "仅支持 PNG / JPEG / WebP 格式的 Base64 图像数据", string.Empty, string.Empty);
        }
        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(cleanDataUrl[(commaIdx + 1)..]);
        }
        catch (FormatException)
        {
            return (false, "图像 Base64 编码格式无效", string.Empty, string.Empty);
        }
        if (decoded.Length == 0 || decoded.Length > 12 * 1024 * 1024)
        {
            return (false, "图像体积不能为空或超过 12 MB 上限", string.Empty, string.Empty);
        }

        var postObj = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(tag))
        {
            postObj["tag"] = tag.Trim();
        }
        if (extraPostFields != null)
        {
            foreach (var kv in extraPostFields)
            {
                postObj[kv.Key] = kv.Value;
            }
        }
        string cleanPath = apiPath.TrimStart('/');
        var opts = new JObject
        {
            ["url"] = $"https://api.vrchat.cloud/api/1/{cleanPath}",
            ["method"] = "POST",
            [useLegacy ? "uploadImageLegacy" : "uploadImage"] = true,
            ["postData"] = JsonConvert.SerializeObject(postObj, Formatting.None),
            ["imageData"] = cleanDataUrl
        };
        int status = -1;
        string data = string.Empty;
        if (cfg.LocalDirectVrcApi && !_preferCloudRelayForSession)
        {
            JObject directRes = await _vrcDirect.ExecuteDirectAsync(cfg, opts, ct).ConfigureAwait(false);
            status = directRes.Value<int?>("status") ?? -1;
            data = directRes.Value<string>("data") ?? string.Empty;
            if (cfg.IsConfigured && status is 401 or 403)
            {
                try
                {
                    var fallback = await ExecuteViaCloudRelayAsync(cfg, opts, forceCloudDirect: false, ct).ConfigureAwait(false);
                    if (fallback.Status is >= 200 and < 300)
                    {
                        status = fallback.Status;
                        data = fallback.Data;
                    }
                }
                catch (CloudUnauthorizedException) { throw; }
                catch { /* Keep direct error */ }
            }
        }
        else
        {
            (status, data, _) = await ExecuteViaCloudRelayAsync(cfg, opts, forceCloudDirect: false, ct).ConfigureAwait(false);
        }
        if (status >= 200 && status < 300)
        {
            JObject? json = TryParseJsonNoDateMutation(data);
            string id = json?.Value<string>("id") ?? string.Empty;
            string currentUrl = json?["versions"]?.LastOrDefault()?["file"]?["url"]?.Value<string>() ??
                                (string.IsNullOrEmpty(id) ? string.Empty : $"https://api.vrchat.cloud/api/1/file/{Uri.EscapeDataString(id)}/1/file");
            return (true, "图片上传成功", currentUrl, id);
        }
        return (false, ExtractVrcErrorMessage(data, status), string.Empty, string.Empty);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Cloud Memo & Local Favorite Persistence (matched strictly to coreData.ts)
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<(Dictionary<string, string> UserMemos, Dictionary<string, string> WorldMemos, Dictionary<string, string> AvatarMemos, Dictionary<string, string> SavedNotes)>
        FetchBootstrapMemosBundleAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var users = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var worlds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var avatars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var notes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!cfg.IsConfigured) return (users, worlds, avatars, notes);

        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/bootstrap?part=memos", ct: ct).ConfigureAwait(false);
        void ReadRows(JToken? tok, string idKey, string valKey, Dictionary<string, string> dst)
        {
            if (tok is not JArray arr) return;
            foreach (JToken row in arr)
            {
                string? id = row[idKey]?.Value<string>();
                string? val = row[valKey]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(id) && val != null)
                {
                    dst[id.Trim()] = val;
                }
            }
        }
        ReadRows(data?["memos"], "user_id", "memo", users);
        ReadRows(data?["worldMemos"], "world_id", "memo", worlds);
        ReadRows(data?["avatarMemos"], "avatar_id", "memo", avatars);
        ReadRows(data?["notes"], "user_id", "note", notes);
        return (users, worlds, avatars, notes);
    }

    public async Task<(bool Ok, string Message)> SaveEntityMemoAsync(
        DesktopConfig cfg,
        string kind,
        string id,
        string memo,
        CancellationToken ct = default)
    {
        string cleanKind = kind.Trim().ToLowerInvariant();
        string cleanId = id.Trim();
        if (string.IsNullOrEmpty(cleanId)) return (false, "目标编号不能为空");
        try
        {
            if (string.IsNullOrWhiteSpace(memo))
            {
                await CloudRequestAsync(
                    cfg,
                    HttpMethod.Delete,
                    $"/api/memos?kind={Uri.EscapeDataString(cleanKind)}&id={Uri.EscapeDataString(cleanId)}",
                    ct: ct).ConfigureAwait(false);
                return (true, "本地备注已清除");
            }
            await CloudRequestAsync(cfg, HttpMethod.Put, "/api/memos", new
            {
                kind = cleanKind,
                id = cleanId,
                memo
            }, ct).ConfigureAwait(false);
            return (true, "本地备注已保存到云端");
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch { return (false, "保存备注到云端失败，请检查网络或云端服务状态"); }
    }

    public async Task<(bool Ok, string Message)> SaveCloudNoteSnapshotAsync(
        DesktopConfig cfg,
        string userId,
        string displayName,
        string note,
        CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(note))
            {
                await CloudRequestAsync(cfg, HttpMethod.Delete, $"/api/notes?userId={Uri.EscapeDataString(userId)}", ct: ct).ConfigureAwait(false);
            }
            else
            {
                await CloudRequestAsync(cfg, HttpMethod.Put, "/api/notes", new
                {
                    userId,
                    displayName = displayName ?? string.Empty,
                    note
                }, ct).ConfigureAwait(false);
            }
            return (true, string.Empty);
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch { return (false, "云端笔记快照同步失败，请稍后重试"); }
    }

    public async Task<(bool Ok, string Message)> ToggleLocalFavoriteAsync(
        DesktopConfig cfg,
        string kind,
        string targetId,
        string groupName,
        bool add,
        CancellationToken ct = default)
    {
        try
        {
            if (add)
            {
                await CloudRequestAsync(cfg, HttpMethod.Post, "/api/favorites", new
                {
                    kind,
                    targetId,
                    groupName
                }, ct).ConfigureAwait(false);
                return (true, $"已添加到本地分组「{groupName}」");
            }
            string path = $"/api/favorites?kind={Uri.EscapeDataString(kind)}&targetId={Uri.EscapeDataString(targetId)}&groupName={Uri.EscapeDataString(groupName)}";
            await CloudRequestAsync(cfg, HttpMethod.Delete, path, ct: ct).ConfigureAwait(false);
            return (true, $"已从本地分组「{groupName}」移除");
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch { return (false, "更新本地收藏分组失败，请稍后重试"); }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // World Detail & World Sub-Dialogs (WorldDialog / SetTags / Domains / Persist)
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string Message, WorldDetailPayload? World)> FetchWorldFullAsync(
        DesktopConfig cfg,
        string worldId,
        string? priorityLocation = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(worldId))
        {
            return (false, "世界编号无效", null);
        }
        var (ok, msg, token, raw) = await ExecuteVrcJsonAsync(
            cfg,
            $"worlds/{Uri.EscapeDataString(worldId.Trim())}",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (!ok || token is not JObject o)
        {
            return (false, string.IsNullOrWhiteSpace(msg) ? "加载世界详情失败" : msg, null);
        }

        var payload = new WorldDetailPayload
        {
            WorldId = o.Value<string>("id") ?? worldId.Trim(),
            Name = o.Value<string>("name") ?? worldId,
            Description = o.Value<string>("description") ?? string.Empty,
            AuthorId = o.Value<string>("authorId") ?? string.Empty,
            AuthorName = o.Value<string>("authorName") ?? string.Empty,
            ImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("imageUrl"), 512),
            ThumbnailImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("thumbnailImageUrl") ?? o.Value<string>("imageUrl"), 256),
            ReleaseStatus = o.Value<string>("releaseStatus") ?? "public",
            Capacity = o.Value<int?>("capacity") ?? 0,
            RecommendedCapacity = o.Value<int?>("recommendedCapacity") ?? 0,
            Occupants = o.Value<int?>("occupants") ?? 0,
            PublicOccupants = o.Value<int?>("publicOccupants") ?? 0,
            PrivateOccupants = o.Value<int?>("privateOccupants") ?? 0,
            Favorites = o.Value<int?>("favorites") ?? 0,
            Visits = o.Value<int?>("visits") ?? 0,
            Popularity = o.Value<int?>("popularity") ?? 0,
            Heat = o.Value<int?>("heat") ?? 0,
            Version = o.Value<int?>("version") ?? 1,
            CreatedAt = o.Value<string>("created_at") ?? string.Empty,
            UpdatedAt = o.Value<string>("updated_at") ?? string.Empty,
            PublicationDate = o.Value<string>("publicationDate") ?? string.Empty,
            LabsPublicationDate = o.Value<string>("labsPublicationDate") ?? string.Empty,
            Organization = o.Value<string>("organization") ?? string.Empty,
            Tags = o["tags"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>(),
            DisabledPropAbilities = o["disabledPropAbilities"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>(),
            UdonProducts = o["udonProducts"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>(),
            RawJson = o.ToString(Formatting.Indented)
        };

        if (o["urlList"] is JArray domains)
        {
            foreach (JToken d in domains)
            {
                string? s = d.Value<string>();
                if (!string.IsNullOrWhiteSpace(s)) payload.VideoPlayerDomains.Add(s.Trim());
            }
        }

        if (o["unityPackages"] is JArray pkgs)
        {
            var latestByPlat = new Dictionary<string, WorldPlatformPackageItem>(StringComparer.OrdinalIgnoreCase);
            foreach (JToken p in pkgs)
            {
                string plat = p.Value<string>("platform") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(plat)) continue;
                latestByPlat[plat] = new WorldPlatformPackageItem
                {
                    Platform = plat,
                    PlatformDisplay = plat switch
                    {
                        "standalonewindows" => "PC",
                        "android" => "Quest / 安卓",
                        "ios" => "iOS",
                        _ => plat
                    },
                    SdkVersion = p.Value<string>("unityVersion") ?? "2022.3",
                    AssetUrl = p.Value<string>("assetUrl") ?? string.Empty
                };
            }
            payload.PlatformPackages.AddRange(latestByPlat.Values);
        }

        if (o["instances"] is JArray instArr)
        {
            foreach (JToken instEntry in instArr)
            {
                if (instEntry is JArray pair && pair.Count >= 1)
                {
                    string iid = pair[0]?.Value<string>() ?? string.Empty;
                    int cnt = pair.Count >= 2 ? (pair[1]?.Value<int?>() ?? 0) : 0;
                    if (!string.IsNullOrWhiteSpace(iid))
                    {
                        string fullLoc = $"{payload.WorldId}:{iid}";
                        var parsed = VrchatLocationParser.ParseLocation(fullLoc);
                        payload.Instances.Add(new WorldInstanceItem
                        {
                            Location = fullLoc,
                            WorldId = payload.WorldId,
                            InstanceId = iid,
                            DisplayName = $"{payload.Name} #{iid.Split('~')[0]}",
                            AccessTypeLabel = ResolveAccessLabel(parsed.AccessType),
                            RegionCode = string.IsNullOrEmpty(parsed.Region) ? "us" : parsed.Region,
                            RegionLabel = ResolveRegionLabel(parsed.Region),
                            RegionColorHex = ResolveRegionColor(parsed.Region),
                            UserCount = cnt,
                            Capacity = payload.Capacity,
                            GroupId = parsed.GroupId ?? string.Empty,
                            OwnerId = parsed.OwnerUserId ?? string.Empty,
                            AgeGated = parsed.AgeGate
                        });
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(priorityLocation) &&
            !payload.Instances.Any(x => string.Equals(x.Location, priorityLocation, StringComparison.OrdinalIgnoreCase)))
        {
            var p = VrchatLocationParser.ParseLocation(priorityLocation);
            if (p.IsRealInstance)
            {
                payload.Instances.Insert(0, new WorldInstanceItem
                {
                    Location = priorityLocation,
                    WorldId = p.WorldId,
                    InstanceId = p.InstanceId,
                    DisplayName = $"{payload.Name} #{p.InstanceId.Split('~')[0]}",
                    AccessTypeLabel = ResolveAccessLabel(p.AccessType),
                    RegionCode = p.Region,
                    RegionLabel = ResolveRegionLabel(p.Region),
                    RegionColorHex = ResolveRegionColor(p.Region),
                    Capacity = payload.Capacity,
                    GroupId = p.GroupId ?? string.Empty,
                    OwnerId = p.OwnerUserId ?? string.Empty,
                    AgeGated = p.AgeGate
                });
            }
        }

        return (true, string.Empty, payload);
    }

    public async Task<(bool Ok, string Message)> SaveWorldSettingsAsync(
        DesktopConfig cfg,
        string worldId,
        object body,
        CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"worlds/{Uri.EscapeDataString(worldId)}", "PUT", body, ct).ConfigureAwait(false);
        return (ok, ok ? "世界设置已保存" : msg);
    }

    public async Task<(bool Ok, string Message)> PublishOrUnpublishWorldAsync(
        DesktopConfig cfg,
        string worldId,
        bool publish,
        CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"worlds/{Uri.EscapeDataString(worldId)}/publish",
            publish ? "PUT" : "DELETE",
            publish ? new { } : null,
            ct).ConfigureAwait(false);
        return (ok, ok ? (publish ? "已设为公开世界" : "已下架为私有世界") : msg);
    }

    public async Task<(bool Ok, string Message)> DeleteWorldAsync(DesktopConfig cfg, string worldId, CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"worlds/{Uri.EscapeDataString(worldId)}", "DELETE", null, ct).ConfigureAwait(false);
        return (ok, ok ? "世界已删除" : msg);
    }

    public async Task<(bool Ok, string Message)> DeleteWorldPersistDataAsync(
        DesktopConfig cfg,
        string currentUserId,
        string worldId,
        CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"users/{Uri.EscapeDataString(currentUserId)}/{Uri.EscapeDataString(worldId)}/persist",
            "DELETE",
            null,
            ct).ConfigureAwait(false);
        return (ok, ok ? "已清除该世界持久化存档" : msg);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Instances / New Instance / Launch ShortName / Announcement / Calendar Link
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string Message, WorldInstanceItem? Created)> CreateInstanceAsync(
        DesktopConfig cfg,
        object createBody,
        CancellationToken ct = default)
    {
        var (ok, msg, tok, _) = await ExecuteVrcJsonAsync(cfg, "instances", "POST", createBody, ct).ConfigureAwait(false);
        if (!ok || tok is not JObject o)
        {
            return (false, string.IsNullOrWhiteSpace(msg) ? "创建房间失败" : msg, null);
        }
        string loc = o.Value<string>("location") ?? $"{o.Value<string>("worldId")}:{o.Value<string>("instanceId")}";
        var parsed = VrchatLocationParser.ParseLocation(loc);
        var item = new WorldInstanceItem
        {
            Location = loc,
            WorldId = o.Value<string>("worldId") ?? parsed.WorldId,
            InstanceId = o.Value<string>("instanceId") ?? parsed.InstanceId,
            DisplayName = o.Value<string>("displayName") ?? o.Value<string>("name") ?? loc,
            AccessTypeLabel = ResolveAccessLabel(parsed.AccessType),
            RegionCode = o.Value<string>("region") ?? parsed.Region,
            RegionLabel = ResolveRegionLabel(o.Value<string>("region") ?? parsed.Region),
            RegionColorHex = ResolveRegionColor(o.Value<string>("region") ?? parsed.Region),
            UserCount = o.Value<int?>("n_users") ?? 0,
            Capacity = o.Value<int?>("capacity") ?? 32,
            AgeGated = o.Value<bool?>("ageGate") == true
        };
        return (true, "新房间创建成功", item);
    }

    private static string FormatInstanceLocationPath(string location)
    {
        var p = VrchatLocationParser.ParseLocation(location);
        return p.IsRealInstance && !string.IsNullOrWhiteSpace(p.WorldId) && !string.IsNullOrWhiteSpace(p.InstanceId)
            ? $"{Uri.EscapeDataString(p.WorldId)}:{Uri.EscapeDataString(p.InstanceId)}"
            : Uri.EscapeDataString((location ?? string.Empty).Trim());
    }

    public async Task<(bool Ok, string Message, string ShortUrl, string LaunchUrl)> FetchInstanceShortNameAsync(
        DesktopConfig cfg,
        string location,
        CancellationToken ct = default)
    {
        var p = VrchatLocationParser.ParseLocation(location);
        string launchUrl = $"https://vrchat.com/home/launch?worldId={Uri.EscapeDataString(p.WorldId)}&instanceId={Uri.EscapeDataString(p.InstanceId)}";
        if (!p.IsRealInstance)
        {
            return (true, string.Empty, string.Empty, launchUrl);
        }
        var (ok, msg, tok, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"instances/{FormatInstanceLocationPath(location)}/shortName",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (!ok || tok is not JObject o)
        {
            return (false, msg, string.Empty, launchUrl);
        }
        string sn = o.Value<string>("shortName") ?? o.Value<string>("secureName") ?? string.Empty;
        string shortUrl = string.IsNullOrEmpty(sn) ? string.Empty : $"https://vrch.at/{Uri.EscapeDataString(sn)}";
        return (true, string.Empty, shortUrl, launchUrl);
    }

    public async Task<(bool Ok, string Message)> CloseInstanceAsync(DesktopConfig cfg, string location, CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"instances/{FormatInstanceLocationPath(location)}", "DELETE", ct: ct).ConfigureAwait(false);
        return (ok, ok ? "房间已关闭" : msg);
    }

    public async Task<(bool Ok, string Message)> RenameInstanceDisplayNameAsync(
        DesktopConfig cfg,
        string location,
        string displayName,
        CancellationToken ct = default)
    {
        string clean = (displayName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) return (false, "房间名称不能为空");
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"instances/{FormatInstanceLocationPath(location)}",
            "PUT",
            new { displayName = clean },
            ct).ConfigureAwait(false);
        return (ok, ok ? "房间展示名称已更新" : msg);
    }

    public async Task<(bool Ok, string Message)> SendInstanceAnnouncementAsync(
        DesktopConfig cfg,
        string location,
        string title,
        string message,
        string? imageId = null,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>
        {
            ["title"] = string.IsNullOrWhiteSpace(title) ? "房间公告" : title.Trim(),
            ["message"] = message ?? string.Empty
        };
        if (!string.IsNullOrWhiteSpace(imageId)) body["imageId"] = imageId.Trim();
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"instances/{FormatInstanceLocationPath(location)}/announce", "POST", body, ct).ConfigureAwait(false);
        return (ok, ok ? "房间公告已发送" : msg);
    }

    public async Task<(bool Ok, string Message)> UpdateInstanceCalendarLinkAsync(
        DesktopConfig cfg,
        string location,
        string? calendarEntryId,
        CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(
            cfg,
            $"instances/{FormatInstanceLocationPath(location)}",
            "PUT",
            new { calendarEntryId },
            ct).ConfigureAwait(false);
        return (ok, ok ? (string.IsNullOrWhiteSpace(calendarEntryId) ? "已移除房间活动关联" : "房间活动关联已更新") : msg);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Previous Instances List & Visitor Detail (Cloud `/api/gamelog/*`)
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<(int TotalVisits, long TotalTimeSeconds, List<PreviousInstanceRowItem> Rows)> FetchPreviousInstancesAsync(
        DesktopConfig cfg,
        PreviousInstancesMode mode,
        string targetId,
        string? displayName = null,
        int limit = 60,
        CancellationToken ct = default)
    {
        if (!cfg.IsConfigured || string.IsNullOrWhiteSpace(targetId))
        {
            return (0, 0, new List<PreviousInstanceRowItem>());
        }
        string kind = mode switch
        {
            PreviousInstancesMode.World => "world",
            PreviousInstancesMode.Group => "group",
            _ => "user"
        };
        string paramKey = mode switch
        {
            PreviousInstancesMode.World => "worldId",
            PreviousInstancesMode.Group => "groupId",
            _ => "userId"
        };
        string path = $"/api/gamelog/stats?kind={kind}&{paramKey}={Uri.EscapeDataString(targetId.Trim())}&limit={limit}";
        if (mode == PreviousInstancesMode.User && !string.IsNullOrWhiteSpace(displayName))
        {
            path += $"&displayName={Uri.EscapeDataString(displayName.Trim())}";
        }
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, path, ct: ct).ConfigureAwait(false);
        int visits = data?["visitCount"]?.Value<int?>() ?? data?["joinCount"]?.Value<int?>() ?? 0;
        long totalMs = data?["timeSpent"]?.Value<long?>() ?? 0;
        long sumSec = 0;
        var list = new List<PreviousInstanceRowItem>();
        if (data?["instances"] is JArray arr)
        {
            foreach (JToken row in arr)
            {
                string loc = row["location"]?.Value<string>() ?? string.Empty;
                var parsed = VrchatLocationParser.ParseLocation(loc);
                string rawCreated = row["created_at"]?.Value<string>() ?? string.Empty;
                long durMs = row["time"]?.Value<long?>() ?? 0;
                long durSec = (long)Math.Floor(Math.Max(0, durMs) / 1000.0);
                sumSec += durSec;
                list.Add(new PreviousInstanceRowItem
                {
                    Location = loc,
                    WorldId = row["worldId"]?.Value<string>() ?? parsed.WorldId,
                    WorldName = row["worldName"]?.Value<string>() ?? loc,
                    InstanceLabel = string.IsNullOrEmpty(parsed.InstanceId) ? loc : $"#{parsed.InstanceId.Split('~')[0]}",
                    CreatorUserId = parsed.OwnerUserId ?? string.Empty,
                    CreatorName = row["ownerName"]?.Value<string>() ?? (string.IsNullOrEmpty(parsed.OwnerUserId) ? "—" : parsed.OwnerUserId),
                    GroupName = row["groupName"]?.Value<string>() ?? string.Empty,
                    CreatedAt = FormatLocalTime(rawCreated),
                    RawCreatedAt = rawCreated,
                    DurationSeconds = durSec
                });
            }
        }
        long totalSec = totalMs > 0 ? (long)Math.Floor(totalMs / 1000.0) : sumSec;
        return (visits, totalSec, list);
    }

    public async Task<List<PreviousInstancePlayerItem>> FetchPreviousInstanceVisitorsAsync(
        DesktopConfig cfg,
        string location,
        int limit = 120,
        CancellationToken ct = default)
    {
        if (!cfg.IsConfigured || string.IsNullOrWhiteSpace(location))
        {
            return new List<PreviousInstancePlayerItem>();
        }
        JToken? data = await CloudRequestAsync(
            cfg,
            HttpMethod.Get,
            $"/api/gamelog/by-location?location={Uri.EscapeDataString(location.Trim())}&limit={limit}",
            ct: ct).ConfigureAwait(false);
        var byUser = new Dictionary<string, PreviousInstancePlayerItem>(StringComparer.OrdinalIgnoreCase);
        var openJoinUtcByUser = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset minTs = DateTimeOffset.MaxValue;
        DateTimeOffset maxRawTs = DateTimeOffset.MinValue;
        if (data is JArray arr)
        {
            var orderedRows = arr
                .Select(row =>
                {
                    string type = row["type"]?.Value<string>() ?? string.Empty;
                    string tsRaw = row["created_at"]?.Value<string>() ?? string.Empty;
                    DateTimeOffset ts = default;
                    bool hasTs = !string.IsNullOrWhiteSpace(tsRaw) && DateTimeOffset.TryParse(
                        tsRaw,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out ts);
                    return (row, type, tsRaw, ts, hasTs);
                })
                .OrderBy(x => x.hasTs ? x.ts : DateTimeOffset.MaxValue)
                .ToList();

            foreach (var (row, type, tsRaw, ts, hasTs) in orderedRows)
            {
                if (hasTs && ts > maxRawTs) maxRawTs = ts;
                if (!type.Contains("Player", StringComparison.OrdinalIgnoreCase) &&
                    !type.Equals("OnPlayerJoined", StringComparison.OrdinalIgnoreCase) &&
                    !type.Equals("OnPlayerLeft", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string name = row["displayName"]?.Value<string>() ?? row["display_name"]?.Value<string>() ?? string.Empty;
                string uid = row["userId"]?.Value<string>() ?? row["user_id"]?.Value<string>() ?? name;
                if (string.IsNullOrWhiteSpace(uid)) continue;
                if (hasTs && ts < minTs) minTs = ts;

                long stayMs = row["time"]?.Value<long?>() ?? 0;
                long staySec = (long)Math.Floor(Math.Max(0, stayMs) / 1000.0);
                bool isLeft = type.Contains("Left", StringComparison.OrdinalIgnoreCase);
                bool isJoin = type.Contains("Join", StringComparison.OrdinalIgnoreCase);

                if (staySec <= 0 && isLeft && hasTs && openJoinUtcByUser.TryGetValue(uid, out DateTimeOffset lastJoin))
                {
                    long paired = (long)Math.Floor(Math.Max(0, (ts - lastJoin).TotalSeconds));
                    if (paired > 0) staySec = paired;
                    openJoinUtcByUser.Remove(uid);
                }
                else if (isJoin && hasTs)
                {
                    if (staySec == 0)
                        openJoinUtcByUser[uid] = ts;
                    else
                        openJoinUtcByUser.Remove(uid);
                }

                if (!byUser.TryGetValue(uid, out var cur))
                {
                    cur = new PreviousInstancePlayerItem
                    {
                        UserId = uid.StartsWith("usr_", StringComparison.OrdinalIgnoreCase) ? uid : string.Empty,
                        DisplayName = string.IsNullOrWhiteSpace(name) ? uid : name,
                        JoinedAt = FormatLocalTime(tsRaw),
                        FirstJoinUtc = hasTs ? ts : null,
                        JoinCount = isLeft ? 0 : 1,
                        StaySeconds = staySec
                    };
                    byUser[uid] = cur;
                }
                else
                {
                    if (isJoin) cur.JoinCount++;
                    cur.StaySeconds += staySec;
                    if (hasTs && (!cur.FirstJoinUtc.HasValue || ts < cur.FirstJoinUtc.Value))
                    {
                        cur.FirstJoinUtc = ts;
                        cur.JoinedAt = FormatLocalTime(tsRaw);
                    }
                }
            }

            if (maxRawTs > DateTimeOffset.MinValue)
            {
                foreach (var kv in openJoinUtcByUser)
                {
                    if (byUser.TryGetValue(kv.Key, out var cur) && cur.StaySeconds == 0 && maxRawTs > kv.Value)
                    {
                        cur.StaySeconds = (long)Math.Floor((maxRawTs - kv.Value).TotalSeconds);
                    }
                }
            }
        }
        var items = byUser.Values.ToList();
        DateTimeOffset maxEndTs = maxRawTs;
        foreach (var item in items)
        {
            if (item.FirstJoinUtc.HasValue)
            {
                DateTimeOffset estEnd = item.FirstJoinUtc.Value.AddSeconds(Math.Max(0, item.StaySeconds));
                if (estEnd > maxEndTs) maxEndTs = estEnd;
            }
        }
        double span = Math.Max(60.0, maxEndTs > minTs ? (maxEndTs - minTs).TotalSeconds : 3600.0);
        foreach (var item in items)
        {
            if (item.JoinCount <= 0) item.JoinCount = 1;
            double start = item.FirstJoinUtc.HasValue && minTs != DateTimeOffset.MaxValue
                ? Math.Clamp((item.FirstJoinUtc.Value - minTs).TotalSeconds / span, 0.0, 0.97)
                : 0.0;
            item.TimelineStartRatio = start;
            item.TimelineWidthRatio = Math.Clamp(item.StaySeconds / span, 0.03, 1.0 - start);
        }
        return items;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Moderation Report / Invite With Photo / OTP / Store / Bundles
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<ModerationReportConfigData?> FetchModerationReportConfigAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var (ok, _, tok, _) = await ExecuteVrcJsonAsync(cfg, "config", "GET", ct: ct).ConfigureAwait(false);
        if (!ok || tok is not JObject o) return null;
        var res = new ModerationReportConfigData();
        if (o["reportOptions"] is JObject opts)
        {
            foreach (var typeProp in opts.Properties())
            {
                if (typeProp.Value is not JObject catMap) continue;
                var d = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var cProp in catMap.Properties())
                {
                    d[cProp.Name] = cProp.Value?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>();
                }
                res.ReportOptions[typeProp.Name] = d;
            }
        }
        if (o["reportCategories"] is JObject cats)
        {
            foreach (var p in cats.Properties())
            {
                res.Categories[p.Name] = (p.Value?["text"]?.Value<string>() ?? p.Name, p.Value?["order"]?.Value<int?>() ?? 0);
            }
        }
        if (o["reportReasons"] is JObject reasons)
        {
            foreach (var p in reasons.Properties())
            {
                res.Reasons[p.Name] = p.Value?["text"]?.Value<string>() ?? p.Name;
            }
        }
        return res;
    }

    public async Task<(bool Ok, string Message)> SubmitModerationReportAsync(
        DesktopConfig cfg,
        string contentType,
        string contentId,
        string category,
        string reason,
        string? description = null,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>
        {
            ["type"] = contentType,
            ["contentId"] = contentId,
            ["category"] = category,
            ["reason"] = reason
        };
        if (!string.IsNullOrWhiteSpace(description))
        {
            body["description"] = description.Trim();
        }
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, "moderationReports", "POST", body, ct).ConfigureAwait(false);
        return (ok, ok ? "举报已提交" : msg);
    }

    public async Task<(bool Ok, string Message)> SendInviteWithOptionalPhotoAsync(
        DesktopConfig cfg,
        string targetUserId,
        string instanceLocation,
        string worldName,
        int? messageSlot,
        bool isRequestInvite,
        string? imageDataUrl,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(imageDataUrl))
        {
            string apiPath = isRequestInvite
                ? $"requestInvite/{Uri.EscapeDataString(targetUserId)}/photo"
                : $"invite/{Uri.EscapeDataString(targetUserId)}/photo";
            var fields = new Dictionary<string, string>();
            if (!isRequestInvite)
            {
                var parsed = VrchatLocationParser.ParseLocation(instanceLocation);
                fields["instanceId"] = instanceLocation;
                if (!string.IsNullOrWhiteSpace(parsed.WorldId)) fields["worldId"] = parsed.WorldId;
                fields["worldName"] = worldName;
                if (messageSlot.HasValue) fields["messageSlot"] = messageSlot.Value.ToString(CultureInfo.InvariantCulture);
            }
            else if (messageSlot.HasValue)
            {
                fields["requestSlot"] = messageSlot.Value.ToString(CultureInfo.InvariantCulture);
            }
            var (upOk, upMsg, _, _) = await UploadVrchatImageViaRelayAsync(cfg, apiPath, string.Empty, imageDataUrl, fields, useLegacy: true, ct).ConfigureAwait(false);
            return (upOk, upOk ? (isRequestInvite ? "附图加入申请已发送" : "附图邀请已发送") : upMsg);
        }

        if (isRequestInvite)
        {
            return await RequestInviteFromUserAsync(cfg, targetUserId, messageSlot, ct).ConfigureAwait(false);
        }
        return await InviteUserToInstanceAsync(cfg, targetUserId, instanceLocation, worldName, messageSlot, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string Message)> VerifyTwoFactorCodeAsync(
        DesktopConfig cfg,
        string mode,
        string code,
        CancellationToken ct = default)
    {
        string endpoint = mode switch
        {
            "emailotp" => "auth/twofactorauth/emailotp/verify",
            "otp" => "auth/twofactorauth/otp/verify",
            _ => "auth/twofactorauth/totp/verify"
        };
        var (ok, msg, tok, _) = await ExecuteVrcJsonAsync(cfg, endpoint, "POST", new { code = code.Trim() }, ct).ConfigureAwait(false);
        bool verified = ok && (tok?["verified"]?.Value<bool>() != false);
        return (verified, verified ? "双重身份验证成功" : (string.IsNullOrEmpty(msg) ? "验证码无效，请重试" : msg));
    }

    private static readonly string[] OfficialVrchatStoreIds =
    {
        "esto_00000000-0000-0000-0000-000000000000",
        "esto_00000000-0000-0000-0000-000000000001",
        "esto_00000000-0000-0000-0000-000000000002"
    };

    public async Task<List<StoreFreeItemDto>> FetchFreeStoreItemsAsync(
        DesktopConfig cfg,
        bool isVrcPlusSupporter = false,
        CancellationToken ct = default)
    {
        var ownedListingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedProductIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int offset = 0; offset < 1000; offset += 100)
        {
            var (purOk, _, purTok, _) = await ExecuteVrcJsonAsync(cfg, $"economy/purchases?n=100&offset={offset}", "GET", ct: ct).ConfigureAwait(false);
            if (!purOk || purTok is not JArray purArr || purArr.Count == 0) break;
            foreach (JToken p in purArr)
            {
                string? lid = p["listingId"]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(lid)) ownedListingIds.Add(lid!);
                if (p["productIds"] is JArray pids)
                {
                    foreach (JToken pid in pids)
                    {
                        string? pv = pid.Value<string>();
                        if (!string.IsNullOrWhiteSpace(pv)) ownedProductIds.Add(pv!);
                    }
                }
            }
            if (purArr.Count < 100) break;
        }

        var list = new Dictionary<string, StoreFreeItemDto>(StringComparer.OrdinalIgnoreCase);
        foreach (string storeId in OfficialVrchatStoreIds)
        {
            var (ok, _, tok, _) = await ExecuteVrcJsonAsync(
                cfg,
                $"economy/store/shelves?storeId={Uri.EscapeDataString(storeId)}&fetch=public&hydrateListings=true",
                "GET",
                ct: ct).ConfigureAwait(false);
            if (!ok || tok is not JArray shelves) continue;
            foreach (JToken shelf in shelves)
            {
                if (shelf["listings"] is not JArray listings) continue;
                foreach (JToken item in listings)
                {
                    if (item["active"]?.Value<bool?>() == false) continue;
                    string listingId = item["id"]?.Value<string>() ?? string.Empty;
                    if (string.IsNullOrEmpty(listingId) || ownedListingIds.Contains(listingId)) continue;

                    var listingPids = item["productIds"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>();
                    if (listingPids.Count > 0 && listingPids.All(pid => ownedProductIds.Contains(pid))) continue;

                    int? disc = item["vrcPlusDiscountPrice"]?.Value<int?>();
                    int effectivePrice = (isVrcPlusSupporter && disc.HasValue) ? disc.Value : (item["priceTokens"]?.Value<int?>() ?? -1);
                    if (effectivePrice != 0) continue;

                    string imgId = item["imageId"]?.Value<string>() ?? string.Empty;
                    string? explicitImgUrl = item["imageUrl"]?.Value<string>();
                    string rawImg = !string.IsNullOrWhiteSpace(explicitImgUrl)
                        ? explicitImgUrl
                        : (string.IsNullOrEmpty(imgId) ? string.Empty : $"https://api.vrchat.cloud/api/1/file/{Uri.EscapeDataString(imgId)}/1/");
                    list[listingId] = new StoreFreeItemDto
                    {
                        ListingId = listingId,
                        DisplayName = item["displayName"]?.Value<string>() ?? "免费商店物品",
                        Description = item["description"]?.Value<string>() ?? string.Empty,
                        ImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(rawImg, 128)
                    };
                }
            }
        }
        return list.Values.ToList();
    }

    public async Task<(bool Ok, string Message)> ClaimFreeStoreItemAsync(DesktopConfig cfg, string listingId, CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(
            cfg,
            "economy/purchase/listing",
            "POST",
            new { listingId, totalPrice = 0, quantity = 1 },
            ct).ConfigureAwait(false);
        return (ok, ok ? "已领取免费物品" : msg);
    }

    public async Task<List<InventoryBundleDto>> FetchUnopenedInventoryBundlesAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var list = new List<InventoryBundleDto>();
        var (ok, _, tok, _) = await ExecuteVrcJsonAsync(cfg, "inventory?n=100&offset=0&types=bundle&order=newest", "GET", ct: ct).ConfigureAwait(false);
        JArray? items = tok as JArray ?? tok?["data"] as JArray;
        if (!ok || items == null) return list;
        foreach (JToken item in items)
        {
            list.Add(new InventoryBundleDto
            {
                InventoryId = item["id"]?.Value<string>() ?? string.Empty,
                Name = item["name"]?.Value<string>() ?? "库存捆绑包",
                Description = item["description"]?.Value<string>() ?? string.Empty,
                ImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(item["imageUrl"]?.Value<string>(), 128)
            });
        }
        return list;
    }

    public async Task<(bool Ok, string Message)> ConsumeInventoryBundleAsync(DesktopConfig cfg, string inventoryId, CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"inventory/{Uri.EscapeDataString(inventoryId)}/consume", "PUT", new { }, ct).ConfigureAwait(false);
        return (ok, ok ? "捆绑包已开启" : msg);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Current User Self Profile Edit (PUT users/{id} & PUT profile/{id} & themes)
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<UserProfileEditDraft> FetchSelfProfileDraftAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        var draft = new UserProfileEditDraft { UserId = userId.Trim() };
        if (string.IsNullOrEmpty(draft.UserId)) return draft;

        var userTask = ExecuteVrcJsonAsync(cfg, $"users/{Uri.EscapeDataString(draft.UserId)}", "GET", ct: ct);
        var profileTask = ExecuteVrcJsonAsync(cfg, $"profile/{Uri.EscapeDataString(draft.UserId)}?asSelf=true", "GET", ct: ct);
        await Task.WhenAll(userTask, profileTask).ConfigureAwait(false);

        if (userTask.Result.Ok && userTask.Result.Json is JObject uo)
        {
            draft.Status = uo.Value<string>("status") ?? "active";
            draft.StatusDescription = uo.Value<string>("statusDescription") ?? string.Empty;
            draft.Pronouns = uo.Value<string>("pronouns") ?? string.Empty;
            draft.UserIconUrl = uo.Value<string>("userIcon") ?? string.Empty;
            if (uo["tags"] is JArray utags)
            {
                draft.LanguageTags = utags.Values<string>()
                    .Where(t => !string.IsNullOrWhiteSpace(t) && t!.StartsWith("language_", StringComparison.OrdinalIgnoreCase))
                    .Select(t => t!["language_".Length..])
                    .ToList();
            }
        }
        if (profileTask.Result.Ok && profileTask.Result.Json is JObject po)
        {
            draft.Bio = po.Value<string>("bio") ?? string.Empty;
            draft.BioLinks = po["bioLinks"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>();
            if (!string.IsNullOrWhiteSpace(po.Value<string>("userIcon"))) draft.UserIconUrl = po.Value<string>("userIcon")!;
            draft.BannerMode = po.Value<string>("bannerType") ?? "customImage";
            draft.BannerCustomUrl = po.Value<string>("bannerCustomUrl") ?? string.Empty;
            draft.BannerColor = po.Value<string>("bannerColor") ?? string.Empty;
            draft.ActiveThemeId = po.Value<string>("themeId") ?? string.Empty;
            draft.BackgroundType = po.Value<string>("backgroundType") ?? "texture";
            draft.BackgroundTextureId = po.Value<string>("backgroundTextureId") ?? string.Empty;
            draft.NameplateEffectId = po.Value<string>("nameplateEffect") ?? string.Empty;
            draft.ProfileEffectId = po.Value<string>("profileEffect") ?? string.Empty;
            draft.AvatarBorderId = po.Value<string>("iconFrame") ?? string.Empty;
            if (po["themes"] is JArray themesArr)
            {
                draft.Themes = themesArr
                    .Select(t => (t.Value<string>("id") ?? string.Empty, t.Value<string>("name") ?? "自定义主题"))
                    .Where(x => !string.IsNullOrEmpty(x.Item1))
                    .ToList();
            }
        }
        return draft;
    }

    public async Task<(bool Ok, string Message)> SaveUserProfileAsync(
        DesktopConfig cfg,
        string userId,
        object profilePatch,
        CancellationToken ct = default)
    {
        var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"profile/{Uri.EscapeDataString(userId)}", "PUT", profilePatch, ct).ConfigureAwait(false);
        return (ok, ok ? "个人资料已更新" : msg);
    }

    public async Task<(bool Ok, string Message)> UpdateUserLanguageTagsAsync(
        DesktopConfig cfg,
        string userId,
        IEnumerable<string> toAdd,
        IEnumerable<string> toRemove,
        CancellationToken ct = default)
    {
        var addTags = toAdd.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => $"language_{x.Trim()}").ToList();
        var remTags = toRemove.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => $"language_{x.Trim()}").ToList();
        if (addTags.Count > 0)
        {
            var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"users/{Uri.EscapeDataString(userId)}/addTags", "POST", new { tags = addTags }, ct).ConfigureAwait(false);
            if (!ok) return (false, msg);
        }
        if (remTags.Count > 0)
        {
            var (ok, msg, _, _) = await ExecuteVrcJsonAsync(cfg, $"users/{Uri.EscapeDataString(userId)}/removeTags", "POST", new { tags = remTags }, ct).ConfigureAwait(false);
            if (!ok) return (false, msg);
        }
        return (true, string.Empty);
    }

    public async Task<(bool Ok, string Message, string ThemeId)> CreateProfileThemeAsync(
        DesktopConfig cfg,
        string name,
        CancellationToken ct = default)
    {
        var (ok, msg, tok, _) = await ExecuteVrcJsonAsync(cfg, "profile/theme", "POST", new { name = name.Trim() }, ct).ConfigureAwait(false);
        string tid = tok?["id"]?.Value<string>() ?? string.Empty;
        return (ok, ok ? "已创建个人主页主题" : msg, tid);
    }

    private static string ResolveAccessLabel(string? type) => (type ?? string.Empty).ToLowerInvariant() switch
    {
        "group" or "group_public" or "group_plus" => "群组",
        "friends+" or "hidden" => "好友+",
        "friends" => "仅限好友",
        "invite+" => "邀请+",
        "invite" or "private" => "仅限邀请",
        _ => "公开"
    };

    private static string ResolveRegionLabel(string? region) => (region ?? string.Empty).ToLowerInvariant() switch
    {
        "use" => "美国东部",
        "eu" => "欧洲",
        "jp" => "日本",
        _ => "美国西部"
    };

    private static string ResolveRegionColor(string? region) => (region ?? string.Empty).ToLowerInvariant() switch
    {
        "jp" => "#F43F5E",
        "eu" => "#10B981",
        "use" => "#6366F1",
        _ => "#3B82F6"
    };
}
