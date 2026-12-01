using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace VRCX.Desktop.Shared;

/// <summary>
/// 1:1 port of VRCX Web `convertFileUrlToImageUrl`, `userImage`, and `userImageFull`
/// plus Data URL binary decoding for `/api/vrc/execute` image relay responses.
/// </summary>
public static partial class VrchatImageUrlHelper
{
    public const string DefaultEndpointDomain = "https://api.vrchat.cloud/api/1";

    [GeneratedRegex(@"image/file_([a-f0-9-]+)/(\d+)/(\d+)/?(?:\?.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImageUrlPattern();

    [GeneratedRegex(@"file/file_([a-f0-9-]+)(?:/(\d+))?(/file)?/?(?:\?.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileUrlPattern();

    [GeneratedRegex(@"/\d+(?=$|\?)", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingResolutionPattern();

    public static string ConvertFileUrlToImageUrl(
        string? url,
        int resolution = 128,
        string endpointDomain = DefaultEndpointDomain)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        string trimmed = url.Trim();
        Match match = ImageUrlPattern().Match(trimmed);
        if (!match.Success)
        {
            match = FileUrlPattern().Match(trimmed);
        }

        if (match.Success)
        {
            string fileId = match.Groups[1].Value;
            string version = string.IsNullOrEmpty(match.Groups[2].Value) ? "1" : match.Groups[2].Value;
            string domain = string.IsNullOrWhiteSpace(endpointDomain)
                ? DefaultEndpointDomain
                : endpointDomain.TrimEnd('/');
            return $"{domain}/image/file_{fileId}/{version}/{resolution}";
        }

        return trimmed;
    }

    /// <summary>
    /// 1:1 port of Web `userImage(user, isIcon=true, resolution='128')` priority order:
    /// iconUrl -> userIcon -> profilePicOverrideThumbnail -> profilePicOverride -> currentAvatarThumbnailImageUrl -> currentAvatarImageUrl.
    /// </summary>
    public static string ResolveUserAvatarThumbUrl(
        string? userIcon,
        string? profilePicOverrideThumbnail,
        string? profilePicOverride,
        string? currentAvatarThumbnailImageUrl,
        string? currentAvatarImageUrl,
        int resolution = 128,
        string? iconUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(iconUrl))
        {
            return ConvertFileUrlToImageUrl(iconUrl, resolution);
        }

        if (!string.IsNullOrWhiteSpace(userIcon))
        {
            return ConvertFileUrlToImageUrl(userIcon, resolution);
        }

        if (!string.IsNullOrWhiteSpace(profilePicOverrideThumbnail))
        {
            return ReplaceResolutionSegment(profilePicOverrideThumbnail.Trim(), resolution);
        }

        if (!string.IsNullOrWhiteSpace(profilePicOverride))
        {
            return ConvertFileUrlToImageUrl(profilePicOverride, resolution);
        }

        if (!string.IsNullOrWhiteSpace(currentAvatarThumbnailImageUrl))
        {
            return ReplaceResolutionSegment(currentAvatarThumbnailImageUrl.Trim(), resolution);
        }

        if (!string.IsNullOrWhiteSpace(currentAvatarImageUrl))
        {
            return ConvertFileUrlToImageUrl(currentAvatarImageUrl, resolution);
        }

        return string.Empty;
    }

    public static string ResolveUserImageFullUrl(
        string? userIcon,
        string? profilePicOverride,
        string? currentAvatarImageUrl,
        string? currentAvatarThumbnailImageUrl = null,
        string? iconUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(iconUrl))
        {
            return iconUrl.Trim();
        }
        if (!string.IsNullOrWhiteSpace(userIcon))
        {
            return userIcon.Trim();
        }
        if (!string.IsNullOrWhiteSpace(profilePicOverride))
        {
            return profilePicOverride.Trim();
        }
        if (!string.IsNullOrWhiteSpace(currentAvatarImageUrl))
        {
            return currentAvatarImageUrl.Trim();
        }
        return (currentAvatarThumbnailImageUrl ?? string.Empty).Trim();
    }

    private static string ReplaceResolutionSegment(string url, int resolution)
    {
        return TrailingResolutionPattern().Replace(url, $"/{resolution}");
    }

    public static bool IsVrchatHostedImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }
        string host = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
        return host == "vrchat.cloud" ||
               host.EndsWith(".vrchat.cloud", StringComparison.Ordinal) ||
               host == "vrchat.com" ||
               host.EndsWith(".vrchat.com", StringComparison.Ordinal) ||
               host == "vrcdn.cloud" ||
               host.EndsWith(".vrcdn.cloud", StringComparison.Ordinal) ||
               host == "assets.vrchat.com" ||
               host == "d348imysud55la.cloudfront.net";
    }

    private const int MaxDataUrlDecodedBytes = 15 * 1024 * 1024;
    private const int MaxDataUrlBase64Length = 21 * 1024 * 1024;

    public static bool TryDecodeDataUrl(string? raw, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        int commaIdx = raw.IndexOf(',');
        if (commaIdx <= 0 || commaIdx >= raw.Length - 1)
        {
            return false;
        }
        string meta = raw[..commaIdx].Trim();
        bool allowedMime = meta.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ||
                           meta.StartsWith("data:application/octet-stream", StringComparison.OrdinalIgnoreCase);
        if (!allowedMime || !meta.Contains(";base64", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string b64 = raw[(commaIdx + 1)..];
        if (b64.Length > MaxDataUrlBase64Length)
        {
            return false;
        }
        try
        {
            byte[] decoded = Convert.FromBase64String(b64);
            if (decoded.Length == 0 || decoded.Length > MaxDataUrlDecodedBytes)
            {
                return false;
            }
            bytes = decoded;
            return true;
        }
        catch
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }
}

public sealed class ParsedLocationInfo
{
    public string Tag { get; set; } = string.Empty;
    public bool IsOffline { get; set; }
    public bool IsPrivate { get; set; }
    public bool IsTraveling { get; set; }
    public bool IsRealInstance { get; set; }
    public string WorldId { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string InstanceName { get; set; } = string.Empty;
    public string AccessType { get; set; } = string.Empty;
    public string AccessTypeName { get; set; } = string.Empty;
    public string Region { get; set; } = string.Empty;
    public string ShortName { get; set; } = string.Empty;
    public string? OwnerUserId { get; set; }
    public string? GroupId { get; set; }
    public string? GroupAccessType { get; set; }
    public bool CanRequestInvite { get; set; }
    public bool Strict { get; set; }
    public bool AgeGate { get; set; }
    public string AccessTypeLabelZh => VrchatLocationParser.TranslateAccessTypeZh(AccessTypeName);
    public string RegionUpper => string.IsNullOrWhiteSpace(Region) ? string.Empty : Region.ToUpperInvariant();
    public string RegionColorHex => VrchatLocationParser.GetRegionColorHex(Region);
}

/// <summary>
/// 1:1 port of VRCX Web `src/shared/utils/locationParser.js` &amp; `location.js`.
/// </summary>
public static partial class VrchatLocationParser
{
    [GeneratedRegex(@"^wrld_[A-Za-z0-9-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeWorldIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_~().:-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeInstanceSegmentRegex();

    public static ParsedLocationInfo ParseLocation(string? tag)
    {
        string raw = (tag ?? string.Empty).Trim();
        var ctx = new ParsedLocationInfo { Tag = raw };

        if (string.Equals(raw, "offline", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "offline:offline", StringComparison.OrdinalIgnoreCase))
        {
            ctx.IsOffline = true;
            return ctx;
        }
        if (string.Equals(raw, "private", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "private:private", StringComparison.OrdinalIgnoreCase))
        {
            ctx.IsPrivate = true;
            return ctx;
        }
        if (string.Equals(raw, "traveling", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "traveling:traveling", StringComparison.OrdinalIgnoreCase))
        {
            ctx.IsTraveling = true;
            return ctx;
        }
        if (string.IsNullOrEmpty(raw) || raw.StartsWith("local", StringComparison.OrdinalIgnoreCase))
        {
            return ctx;
        }

        ctx.IsRealInstance = true;
        string working = raw;
        const string shortNameQualifier = "&shortName=";
        int shortNameIdx = working.IndexOf(shortNameQualifier, StringComparison.Ordinal);
        if (shortNameIdx >= 0)
        {
            ctx.ShortName = working[(shortNameIdx + shortNameQualifier.Length)..];
            working = working[..shortNameIdx];
        }

        int sep = working.IndexOf(':');
        if (sep < 0)
        {
            ctx.WorldId = working;
            return ctx;
        }

        ctx.WorldId = working[..sep];
        ctx.InstanceId = working[(sep + 1)..];

        string? hiddenId = null;
        string? privateId = null;
        string? friendsId = null;

        string[] segments = ctx.InstanceId.Split('~');
        for (int i = 0; i < segments.Length; i++)
        {
            string s = segments[i];
            if (i == 0)
            {
                ctx.InstanceName = s;
                continue;
            }
            int openIdx = s.IndexOf('(');
            int closeIdx = openIdx >= 0 ? s.LastIndexOf(')') : -1;
            string key = closeIdx >= 0 ? s[..openIdx] : s;
            string value = openIdx < closeIdx ? s.Substring(openIdx + 1, closeIdx - openIdx - 1) : string.Empty;

            switch (key)
            {
                case "hidden": hiddenId = value; break;
                case "private": privateId = value; break;
                case "friends": friendsId = value; break;
                case "canRequestInvite": ctx.CanRequestInvite = true; break;
                case "region": ctx.Region = value; break;
                case "group": ctx.GroupId = value; break;
                case "groupAccessType": ctx.GroupAccessType = value; break;
                case "strict": ctx.Strict = true; break;
                case "ageGate": ctx.AgeGate = true; break;
            }
        }

        string accessType = "public";
        if (privateId != null)
        {
            accessType = ctx.CanRequestInvite ? "invite+" : "invite";
            ctx.OwnerUserId = privateId;
        }
        else if (friendsId != null)
        {
            accessType = "friends";
            ctx.OwnerUserId = friendsId;
        }
        else if (hiddenId != null)
        {
            accessType = "friends+";
            ctx.OwnerUserId = hiddenId;
        }
        else if (ctx.GroupId != null)
        {
            accessType = "group";
        }

        ctx.AccessType = accessType;
        ctx.AccessTypeName = accessType;
        if (ctx.GroupAccessType != null)
        {
            if (ctx.GroupAccessType == "public")
            {
                ctx.AccessTypeName = "groupPublic";
            }
            else if (ctx.GroupAccessType == "plus")
            {
                ctx.AccessTypeName = "groupPlus";
            }
        }

        if (string.IsNullOrEmpty(ctx.Region) && !string.IsNullOrEmpty(ctx.InstanceId))
        {
            ctx.Region = "us";
        }

        return ctx;
    }

    public static string TranslateAccessTypeZh(string? accessTypeName) => (accessTypeName ?? string.Empty).Trim() switch
    {
        "public" => "公开",
        "friends+" => "好友+",
        "friends" => "好友",
        "invite+" => "邀请+",
        "invite" => "仅邀请",
        "groupPublic" => "群组 公开",
        "groupPlus" => "群组+",
        "group" => "群组",
        _ => string.IsNullOrWhiteSpace(accessTypeName) ? string.Empty : accessTypeName
    };

    public static string GetRegionColorHex(string? region) => (region ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "jp" => "#E11D48",
        "eu" => "#10B981",
        "use" or "us" => "#3B82F6",
        "usw" => "#0EA5E9",
        _ => "#64748B"
    };

    public static string FormatLocationDisplayText(string? location, string? worldName, string? groupName = null)
    {
        ParsedLocationInfo parsed = ParseLocation(location);
        if (parsed.IsOffline) return "离线";
        if (parsed.IsPrivate) return "位于私人房间";
        if (parsed.IsTraveling) return "正在传送";
        if (!string.IsNullOrWhiteSpace(parsed.WorldId))
        {
            string title = !string.IsNullOrWhiteSpace(worldName) ? worldName.Trim() : parsed.WorldId;
            string access = parsed.AccessTypeLabelZh;
            if (!string.IsNullOrWhiteSpace(parsed.InstanceId) && !string.IsNullOrWhiteSpace(access))
            {
                return !string.IsNullOrWhiteSpace(groupName)
                    ? $"{title} · {access} ({groupName})"
                    : $"{title} · {access}";
            }
            return title;
        }
        return location ?? string.Empty;
    }

    public static bool CanInviteSelf(string? location)
    {
        ParsedLocationInfo L = ParseLocation(location);
        return L.IsRealInstance &&
               SafeWorldIdRegex().IsMatch(L.WorldId) &&
               !string.IsNullOrWhiteSpace(L.InstanceId) &&
               SafeInstanceSegmentRegex().IsMatch(L.InstanceId);
    }

    public static string BuildLaunchUrl(string? location, bool attach = false, string refApp = "vrcx.app")
    {
        ParsedLocationInfo parsed = ParseLocation(location);
        if (!parsed.IsRealInstance ||
            !SafeWorldIdRegex().IsMatch(parsed.WorldId) ||
            string.IsNullOrWhiteSpace(parsed.InstanceId) ||
            !SafeInstanceSegmentRegex().IsMatch(parsed.InstanceId))
        {
            return string.Empty;
        }
        string cleanRef = string.IsNullOrWhiteSpace(refApp) ? "vrcx.app" : refApp.Trim();
        string cleanLoc = $"{parsed.WorldId}:{parsed.InstanceId}";
        return attach
            ? $"vrchat://launch?ref={Uri.EscapeDataString(cleanRef)}&id={cleanLoc}&attach=1"
            : $"vrchat://launch?ref={Uri.EscapeDataString(cleanRef)}&id={cleanLoc}";
    }

    public static string FormatElapsedSinceMs(long sinceEpochMs, DateTimeOffset? nowUtc = null)
    {
        if (sinceEpochMs <= 0) return string.Empty;
        long nowMs = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        long diffSecs = Math.Max(0, (nowMs - sinceEpochMs) / 1000);
        TimeSpan ts = TimeSpan.FromSeconds(diffSecs);
        int totalHours = (int)ts.TotalHours;
        return totalHours > 0
            ? $"{totalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    public static string FormatRelativeTimeZh(string? isoTimestamp, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(isoTimestamp)) return "—";
        if (!DateTimeOffset.TryParse(isoTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed))
        {
            return isoTimestamp;
        }
        TimeSpan diff = (nowUtc ?? DateTimeOffset.UtcNow) - parsed.ToUniversalTime();
        if (diff.TotalSeconds < 0) diff = TimeSpan.Zero;
        if (diff.TotalSeconds < 60) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} 分钟前";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours} 小时前";
        if (diff.TotalDays < 30) return $"{(int)diff.TotalDays} 天前";
        if (diff.TotalDays < 365) return $"{(int)(diff.TotalDays / 30)} 个月前";
        return $"{(int)(diff.TotalDays / 365)} 年前";
    }

    /// <summary>
    /// 1:1 port of VRCX Web `src/shared/utils/base/format.js:timeAgo` (Chinese locale):
    /// produces natural spaced duration WITHOUT "前" (e.g. "54 分钟", "2 小时, 15 分钟", "3 天, 4 小时", "15 秒").
    /// </summary>
    public static string FormatTimeAgoZh(string? isoTimestamp, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(isoTimestamp)) return "—";
        if (!DateTimeOffset.TryParse(isoTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed))
        {
            return "—";
        }
        long diffMs = (long)Math.Round(((nowUtc ?? DateTimeOffset.UtcNow) - parsed.ToUniversalTime()).TotalMilliseconds);
        if (diffMs < 0) diffMs = 0;
        return FormatDurationAgoZh(diffMs, allowZeroSeconds: true);
    }

    /// <summary>
    /// Formats a millisecond elapsed duration matching VRCX Web `timeAgo(Date.now() - ms)` (e.g. "54 分钟").
    /// </summary>
    public static string FormatDurationAgoZh(long durationMs, bool allowZeroSeconds = false)
    {
        if (durationMs <= 0)
        {
            return allowZeroSeconds ? "0 秒" : "—";
        }

        long totalSeconds = durationMs / 1000;
        if (totalSeconds < 60)
        {
            long rounded = (totalSeconds / 5) * 5;
            if (rounded == 0 && totalSeconds > 0) rounded = 5;
            return $"{rounded} 秒";
        }

        long totalMinutes = totalSeconds / 60;
        if (totalMinutes < 60)
        {
            return $"{totalMinutes} 分钟";
        }

        long totalHours = totalMinutes / 60;
        long remMinutes = totalMinutes % 60;
        if (totalHours < 24)
        {
            return remMinutes > 0 ? $"{totalHours} 小时, {remMinutes} 分钟" : $"{totalHours} 小时";
        }

        long totalDays = totalHours / 24;
        long remHours = totalHours % 24;
        if (totalDays < 30)
        {
            return remHours > 0 ? $"{totalDays} 天, {remHours} 小时" : $"{totalDays} 天";
        }

        if (totalDays < 365)
        {
            long months = totalDays / 30;
            long remDays = totalDays % 30;
            return remDays > 0 ? $"{months} 个月, {remDays} 天" : $"{months} 个月";
        }

        long years = totalDays / 365;
        long remMonths = (totalDays % 365) / 30;
        return remMonths > 0 ? $"{years} 年, {remMonths} 个月" : $"{years} 年";
    }

    /// <summary>
    /// 1:1 port of Web `timeToText(ms, true)` for exact duration tooltips (e.g. "2 小时 15 分 30 秒").
    /// </summary>
    public static string FormatDurationExactZh(long durationMs)
    {
        if (durationMs <= 0) return "0 秒";
        TimeSpan ts = TimeSpan.FromMilliseconds(durationMs);
        var parts = new List<string>(4);
        int days = (int)ts.TotalDays;
        if (days > 0) parts.Add($"{days} 天");
        if (ts.Hours > 0) parts.Add($"{ts.Hours} 小时");
        if (ts.Minutes > 0) parts.Add($"{ts.Minutes} 分");
        if (ts.Seconds > 0 || parts.Count == 0) parts.Add($"{ts.Seconds} 秒");
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Formats an ISO timestamp as local long date-time (`yyyy-MM-dd HH:mm:ss`) for hover tooltips.
    /// </summary>
    public static string FormatDateTimeLong(string? isoTimestamp)
    {
        if (string.IsNullOrWhiteSpace(isoTimestamp)) return string.Empty;
        if (!DateTimeOffset.TryParse(isoTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed))
        {
            return isoTimestamp.Trim();
        }
        return parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }
}
