using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Newtonsoft.Json;
using VRCX.Desktop.Models;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.Services;

/// <summary>
/// Pure-managed headless-safe helpers for Batch 1 dialogs:
/// - Pure-C# pixel crop / 90-degree rotate / horizontal & vertical flip / PNG encoding (zero native GDI+ / WebView dependencies)
/// - VRCDN stream-to-preview URL resolver (`stream.vrcdn.live/live/<id>` -> `panel.vrcdn.live/preview/<id>`)
/// - Standard `.ics` calendar exporter & RFC 4180 CSV builder for Group Moderation logs/bans
/// </summary>
public static partial class Batch1ImageProcessor
{
    [GeneratedRegex(@"^https?://stream\.vrcdn\.live/live/([A-Za-z0-9_-]+)(?:\.[A-Za-z0-9._-]+)?/?(?:\?.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VrcdnStreamPattern();

    public static string? ResolveVrcdnPreviewUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        Match m = VrcdnStreamPattern().Match(url.Trim());
        if (!m.Success) return null;
        return $"https://panel.vrcdn.live/preview/{m.Groups[1].Value}";
    }

    public static string BuildEventIcsContent(GroupCalendarEventEntry evt, string? instanceLocation = null)
    {
        static string Esc(string s) => (s ?? string.Empty)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("\r\n", "\\n", StringComparison.Ordinal)
            .Replace("\r", "\\n", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

        DateTimeOffset start = DateTimeOffset.TryParse(evt.StartsAt, out DateTimeOffset parsedStart)
            ? parsedStart.ToUniversalTime()
            : DateTimeOffset.UtcNow;
        DateTimeOffset end = DateTimeOffset.TryParse(evt.EndsAt, out DateTimeOffset parsedEnd)
            ? parsedEnd.ToUniversalTime()
            : start.AddHours(2);

        var lines = new List<string>
        {
            "BEGIN:VCALENDAR",
            "VERSION:2.0",
            "PRODID:-//VRCX-Desktop//Batch1//ZH-CN",
            "BEGIN:VEVENT",
            $"UID:{Esc(string.IsNullOrWhiteSpace(evt.EventId) ? Guid.NewGuid().ToString("N") : evt.EventId)}@vrcx-desktop",
            $"DTSTAMP:{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}",
            $"DTSTART:{start:yyyyMMddTHHmmssZ}",
            $"DTEND:{end:yyyyMMddTHHmmssZ}",
            $"SUMMARY:{Esc(evt.Title)}",
            $"DESCRIPTION:{Esc(evt.Description)}"
        };
        if (!string.IsNullOrWhiteSpace(instanceLocation))
        {
            lines.Add($"LOCATION:{Esc(instanceLocation)}");
        }
        lines.Add("END:VEVENT");
        lines.Add("END:VCALENDAR");
        return string.Join("\r\n", lines) + "\r\n";
    }

    public static string SanitizeFileNameSegment(string? raw, string fallback = "export")
    {
        string input = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(input)) return fallback;
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (char ch in input)
        {
            if (char.IsControl(ch) ||
                Array.IndexOf(invalid, ch) >= 0 ||
                ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ||
                (ch == '.' && sb.Length == 0))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }
        string clean = sb.ToString().Trim('_', '.').Replace("..", "_", StringComparison.Ordinal);
        return string.IsNullOrEmpty(clean) ? fallback : (clean.Length > 64 ? clean[..64] : clean);
    }

    public static byte[] ToUtf8WithBomBytes(string text)
    {
        byte[] bom = Encoding.UTF8.GetPreamble();
        byte[] content = Encoding.UTF8.GetBytes(text ?? string.Empty);
        var result = new byte[bom.Length + content.Length];
        Buffer.BlockCopy(bom, 0, result, 0, bom.Length);
        Buffer.BlockCopy(content, 0, result, bom.Length, content.Length);
        return result;
    }

    public static string EscapeCsvCell(string? value)
    {
        string s = value ?? string.Empty;
        string lead = s.TrimStart(' ', '\t', '\r', '\n');
        // Guard against spreadsheet formula injection (CWE-1236) including leading whitespace/newlines while keeping plain negative numbers numeric.
        if (s.Length > 0 && (s[0] is '=' or '+' or '@' or '\t' or '\r' or '\n' ||
            (lead.Length > 0 && (lead[0] is '=' or '+' or '@' ||
             (lead[0] == '-' && !Regex.IsMatch(lead.Trim(), @"^-\d+(?:\.\d+)?$", RegexOptions.CultureInvariant))))))
        {
            s = "'" + s;
        }
        if (s.Contains('"', StringComparison.Ordinal) ||
            s.Contains(',', StringComparison.Ordinal) ||
            s.Contains('\n', StringComparison.Ordinal) ||
            s.Contains('\r', StringComparison.Ordinal))
        {
            return $"\"{s.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }
        return s;
    }

    public static string BuildCsv<T>(IEnumerable<T> rows, IReadOnlyList<(string Header, Func<T, string?> Selector)> columns)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", columns.Select(c => EscapeCsvCell(c.Header))));
        foreach (T row in rows)
        {
            sb.AppendLine(string.Join(",", columns.Select(c => EscapeCsvCell(c.Selector(row)))));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Transforms encoded source image bytes (PNG/JPEG/WebP via Avalonia Bitmap or raw BGRA8888 grid)
    /// applying 90-degree step rotations, horizontal/vertical flips, normalized crop rectangle [0..1],
    /// and returns crisp PNG bytes + base64 Data URL ready for `file/image` upload.
    /// </summary>
    public static byte[] TransformBitmapToPng(
        Bitmap source,
        int quarterTurnsClockwise,
        bool flipHorizontal,
        bool flipVertical,
        double cropXNorm = 0,
        double cropYNorm = 0,
        double cropWNorm = 1,
        double cropHNorm = 1,
        int maxOutputEdge = 1200) =>
        TransformBitmapToPng(
            source,
            quarterTurnsClockwise,
            flipHorizontal,
            flipVertical,
            cropXNorm,
            cropYNorm,
            cropWNorm,
            cropHNorm,
            out _,
            out _,
            maxOutputEdge);

    public static byte[] TransformBitmapToPng(
        Bitmap source,
        int quarterTurnsClockwise,
        bool flipHorizontal,
        bool flipVertical,
        double cropXNorm,
        double cropYNorm,
        double cropWNorm,
        double cropHNorm,
        out int outWidth,
        out int outHeight,
        int maxOutputEdge = 1200)
    {
        PixelSize srcSize = source.PixelSize;
        int w = Math.Max(1, srcSize.Width);
        int h = Math.Max(1, srcSize.Height);

        using var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (ILockedFramebuffer dstLock = wb.Lock())
        {
            source.CopyPixels(new PixelRect(0, 0, w, h), dstLock.Address, dstLock.RowBytes * h, dstLock.RowBytes);
            var rawPixels = new byte[dstLock.RowBytes * h];
            System.Runtime.InteropServices.Marshal.Copy(dstLock.Address, rawPixels, 0, rawPixels.Length);
            byte[] transformed = TransformRawBgra(
                rawPixels, w, h, dstLock.RowBytes,
                quarterTurnsClockwise, flipHorizontal, flipVertical,
                cropXNorm, cropYNorm, cropWNorm, cropHNorm,
                out outWidth, out outHeight, maxOutputEdge);
            return EncodeBgraToPng(transformed, outWidth, outHeight);
        }
    }

    public static byte[] TransformRawBgra(
        byte[] srcBgra,
        int width,
        int height,
        int stride,
        int quarterTurnsClockwise,
        bool flipHorizontal,
        bool flipVertical,
        double cropXNorm,
        double cropYNorm,
        double cropWNorm,
        double cropHNorm,
        out int outWidth,
        out int outHeight,
        int maxOutputEdge = 1200)
    {
        ArgumentNullException.ThrowIfNull(srcBgra);
        if (width <= 0 || width > 16384) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0 || height > 16384) throw new ArgumentOutOfRangeException(nameof(height));
        long minRowBytes = checked((long)width * 4);
        if (stride < minRowBytes) throw new ArgumentOutOfRangeException(nameof(stride));
        long requiredBytes = checked((long)(height - 1) * stride + minRowBytes);
        if (srcBgra.LongLength < requiredBytes)
        {
            throw new ArgumentException("Source BGRA pixel buffer is smaller than expected dimensions.", nameof(srcBgra));
        }
        if (!double.IsFinite(cropXNorm) || !double.IsFinite(cropYNorm) || !double.IsFinite(cropWNorm) || !double.IsFinite(cropHNorm))
        {
            throw new ArgumentOutOfRangeException(nameof(cropXNorm), "Crop coordinates must be finite numbers.");
        }

        int rot = ((quarterTurnsClockwise % 4) + 4) % 4;
        int rotW = rot % 2 == 1 ? height : width;
        int rotH = rot % 2 == 1 ? width : height;

        // Match Avalonia RenderTransform order: Scale(Flip) in source frame FIRST, then Clockwise Rotate.
        // Given destination rotated coordinate (x, y), inverse-rotate to flipped-source (rx, ry), then apply flipH/flipV in source axes.
        var oriented = new byte[checked(rotW * rotH * 4)];
        for (int y = 0; y < rotH; y++)
        {
            for (int x = 0; x < rotW; x++)
            {
                int rx;
                int ry;
                switch (rot)
                {
                    case 1: rx = y; ry = height - 1 - x; break;
                    case 2: rx = width - 1 - x; ry = height - 1 - y; break;
                    case 3: rx = width - 1 - y; ry = x; break;
                    default: rx = x; ry = y; break;
                }
                int sx = Math.Clamp(flipHorizontal ? (width - 1 - rx) : rx, 0, width - 1);
                int sy = Math.Clamp(flipVertical ? (height - 1 - ry) : ry, 0, height - 1);
                int srcOff = sy * stride + sx * 4;
                int dstOff = (y * rotW + x) * 4;
                oriented[dstOff] = srcBgra[srcOff];
                oriented[dstOff + 1] = srcBgra[srcOff + 1];
                oriented[dstOff + 2] = srcBgra[srcOff + 2];
                oriented[dstOff + 3] = srcBgra[srcOff + 3];
            }
        }

        double nx = Math.Clamp(cropXNorm, 0.0, 0.99);
        double ny = Math.Clamp(cropYNorm, 0.0, 0.99);
        double nw = Math.Clamp(cropWNorm, 0.01, 1.0 - nx);
        double nh = Math.Clamp(cropHNorm, 0.01, 1.0 - ny);

        int cx = Math.Clamp((int)Math.Round(nx * rotW), 0, Math.Max(0, rotW - 1));
        int cy = Math.Clamp((int)Math.Round(ny * rotH), 0, Math.Max(0, rotH - 1));
        int cw = Math.Clamp((int)Math.Round(nw * rotW), 1, rotW - cx);
        int ch = Math.Clamp((int)Math.Round(nh * rotH), 1, rotH - cy);

        double downscale = 1.0;
        if (maxOutputEdge > 0 && Math.Max(cw, ch) > maxOutputEdge)
        {
            downscale = (double)maxOutputEdge / Math.Max(cw, ch);
        }

        outWidth = Math.Max(1, (int)Math.Round(cw * downscale));
        outHeight = Math.Max(1, (int)Math.Round(ch * downscale));
        var cropped = new byte[checked(outWidth * outHeight * 4)];
        for (int y = 0; y < outHeight; y++)
        {
            int sy = Math.Clamp(cy + (int)Math.Floor(y / downscale), cy, cy + ch - 1);
            for (int x = 0; x < outWidth; x++)
            {
                int sx = Math.Clamp(cx + (int)Math.Floor(x / downscale), cx, cx + cw - 1);
                int sOff = (sy * rotW + sx) * 4;
                int dOff = (y * outWidth + x) * 4;
                cropped[dOff] = oriented[sOff];
                cropped[dOff + 1] = oriented[sOff + 1];
                cropped[dOff + 2] = oriented[sOff + 2];
                cropped[dOff + 3] = oriented[sOff + 3];
            }
        }
        return cropped;
    }

    public static byte[] EncodeBgraToPng(byte[] bgraPixels, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (width <= 0 || width > 16384) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0 || height > 16384) throw new ArgumentOutOfRangeException(nameof(height));
        long required = checked((long)width * height * 4);
        if (bgraPixels.LongLength < required)
        {
            throw new ArgumentException("BGRA buffer is smaller than width * height * 4.", nameof(bgraPixels));
        }

        using var outStream = new MemoryStream();
        using var wb = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (ILockedFramebuffer fb = wb.Lock())
        {
            int copyRowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                IntPtr rowPtr = IntPtr.Add(fb.Address, y * fb.RowBytes);
                System.Runtime.InteropServices.Marshal.Copy(bgraPixels, y * copyRowBytes, rowPtr, copyRowBytes);
            }
        }
        wb.Save(outStream);
        return outStream.ToArray();
    }

    public static string ToPngDataUrl(byte[] pngBytes) =>
        $"data:image/png;base64,{Convert.ToBase64String(pngBytes)}";

    public static string NormalizeLocalFavoriteCategory(string? kind) =>
        string.Equals(kind, "world", StringComparison.OrdinalIgnoreCase) ? "world"
        : (string.Equals(kind, "avatar", StringComparison.OrdinalIgnoreCase) ? "avatar" : "friend");

    public static string GetLocalFavoriteBucketPrefix(string? kind) =>
        $"local:{NormalizeLocalFavoriteCategory(kind)}:";

    public static string BuildLocalFavoriteBucketKey(string? kind, string? groupName)
    {
        string cleanGroup = string.IsNullOrWhiteSpace(groupName) ? "默认分组" : groupName.Trim();
        return $"{GetLocalFavoriteBucketPrefix(kind)}{cleanGroup}";
    }

    public static HashSet<string> CollectLocalFavoriteTargetIds(
        IReadOnlyDictionary<string, List<FavoriteCardItem>> buckets,
        string? kind)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string prefix = GetLocalFavoriteBucketPrefix(kind);
        foreach (var kv in buckets)
        {
            if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (FavoriteCardItem card in kv.Value)
            {
                if (!string.IsNullOrWhiteSpace(card.TargetId)) ids.Add(card.TargetId);
                if (!string.IsNullOrWhiteSpace(card.Id)) ids.Add(card.Id);
            }
        }
        return ids;
    }

    public static bool RemoveTargetFromLocalFavoriteBuckets(
        IDictionary<string, List<FavoriteCardItem>> buckets,
        string? kind,
        string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return false;
        bool changed = false;
        string prefix = GetLocalFavoriteBucketPrefix(kind);
        foreach (var kv in buckets)
        {
            if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            int removed = kv.Value.RemoveAll(c =>
                string.Equals(c.TargetId, targetId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (removed > 0) changed = true;
        }
        return changed;
    }

    public static Dictionary<string, object> BuildProfilePatch(UserProfileEditDraft initial, UserProfileEditDraft edited)
    {
        var profilePatch = new Dictionary<string, object>();
        if (!string.Equals(edited.Bio, initial.Bio, StringComparison.Ordinal))
            profilePatch["bio"] = edited.Bio;
        if (!edited.BioLinks.SequenceEqual(initial.BioLinks, StringComparer.Ordinal))
            profilePatch["bioLinks"] = edited.BioLinks;
        if (!string.Equals(edited.UserIconUrl, initial.UserIconUrl, StringComparison.Ordinal))
            profilePatch["userIcon"] = edited.UserIconUrl;

        string nextBannerMode = string.IsNullOrWhiteSpace(edited.BannerMode) ? "customImage" : edited.BannerMode;
        string initBannerMode = string.IsNullOrWhiteSpace(initial.BannerMode) ? "customImage" : initial.BannerMode;
        bool bannerModeChanged = !string.Equals(nextBannerMode, initBannerMode, StringComparison.OrdinalIgnoreCase);
        if (bannerModeChanged)
            profilePatch["bannerType"] = nextBannerMode;

        if (string.Equals(nextBannerMode, "customImage", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(edited.BannerCustomUrl, initial.BannerCustomUrl, StringComparison.Ordinal))
                profilePatch["bannerCustomUrl"] = edited.BannerCustomUrl;
            if (bannerModeChanged)
                profilePatch["bannerColor"] = string.Empty;
        }
        else if (string.Equals(nextBannerMode, "color", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(edited.BannerColor, initial.BannerColor, StringComparison.OrdinalIgnoreCase))
                profilePatch["bannerColor"] = edited.BannerColor;
            if (bannerModeChanged)
                profilePatch["bannerCustomUrl"] = string.Empty;
        }
        else if (string.Equals(nextBannerMode, "avatarBanner", StringComparison.OrdinalIgnoreCase) && bannerModeChanged)
        {
            if (!string.IsNullOrEmpty(initial.BannerCustomUrl))
                profilePatch["bannerCustomUrl"] = string.Empty;
            if (!string.IsNullOrEmpty(initial.BannerColor))
                profilePatch["bannerColor"] = string.Empty;
        }

        string normalizedNextTheme = string.Equals(edited.ActiveThemeId, "default", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : edited.ActiveThemeId;
        string normalizedInitTheme = string.Equals(initial.ActiveThemeId, "default", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : initial.ActiveThemeId;
        if (!string.Equals(normalizedNextTheme, normalizedInitTheme, StringComparison.Ordinal))
            profilePatch["themeId"] = normalizedNextTheme;

        static string NormalizeBg(string? bg) =>
            string.IsNullOrWhiteSpace(bg) || string.Equals(bg, "none", StringComparison.OrdinalIgnoreCase)
                ? "default"
                : bg.Trim();

        string normalizedNextBg = NormalizeBg(edited.BackgroundType);
        string normalizedInitBg = NormalizeBg(initial.BackgroundType);
        if (!string.Equals(normalizedNextBg, normalizedInitBg, StringComparison.OrdinalIgnoreCase))
            profilePatch["backgroundType"] = normalizedNextBg;

        if (!string.Equals(edited.BackgroundTextureId, initial.BackgroundTextureId, StringComparison.Ordinal))
            profilePatch["backgroundTextureId"] = edited.BackgroundTextureId;
        if (!string.Equals(edited.NameplateEffectId, initial.NameplateEffectId, StringComparison.Ordinal))
            profilePatch["nameplateEffect"] = edited.NameplateEffectId;
        if (!string.Equals(edited.ProfileEffectId, initial.ProfileEffectId, StringComparison.Ordinal))
            profilePatch["profileEffect"] = edited.ProfileEffectId;
        if (!string.Equals(edited.AvatarBorderId, initial.AvatarBorderId, StringComparison.Ordinal))
            profilePatch["iconFrame"] = edited.AvatarBorderId;
        return profilePatch;
    }

    public static Dictionary<string, object?> BuildEventSaveBody(
        string title,
        string description,
        string category,
        string accessType,
        bool sendCreationNotification,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        int guestEarlyJoinMinutes,
        int hostEarlyJoinMinutes,
        int closeAfterEndMinutes,
        bool isCreate,
        string repeatTag,
        string? imageId,
        bool imageChanged)
    {
        var body = new Dictionary<string, object?>
        {
            ["title"] = title,
            ["description"] = description,
            ["category"] = string.IsNullOrWhiteSpace(category) ? "hangout" : category,
            ["accessType"] = string.IsNullOrWhiteSpace(accessType) ? "group" : accessType,
            ["sendCreationNotification"] = sendCreationNotification,
            ["startsAt"] = startsAt.UtcDateTime.ToString("O"),
            ["endsAt"] = endsAt.UtcDateTime.ToString("O"),
            ["guestEarlyJoinMinutes"] = guestEarlyJoinMinutes,
            ["hostEarlyJoinMinutes"] = hostEarlyJoinMinutes,
            ["closeInstanceAfterEndMinutes"] = closeAfterEndMinutes
        };
        if (!string.IsNullOrWhiteSpace(repeatTag) && isCreate)
        {
            body["occurrenceKind"] = "series";
            body["recurrence"] = new
            {
                frequency = repeatTag == "biweekly" ? "weekly" : repeatTag,
                interval = repeatTag == "biweekly" ? 2 : 1,
                timezone = TimeZoneInfo.Local.Id
            };
        }
        if (imageChanged)
            body["imageId"] = string.IsNullOrWhiteSpace(imageId) ? null : imageId;
        else if (!string.IsNullOrWhiteSpace(imageId))
            body["imageId"] = imageId;
        return body;
    }

    public static IReadOnlyList<string> ParseTargetUserIdsForBanImport(string? raw, out bool timedOut)
    {
        timedOut = false;
        var ids = new List<string>();
        string text = raw ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return ids;

        try
        {
            string[] lines = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length >= 2 && lines[0].Contains(','))
            {
                string[] headers = SplitCsvLineForImport(lines[0]);
                int uidCol = Array.FindIndex(headers, h =>
                    string.Equals(h.Trim().Trim('"'), "userId", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(h.Trim().Trim('"'), "user_id", StringComparison.OrdinalIgnoreCase));
                if (uidCol >= 0)
                {
                    for (int li = 1; li < lines.Length; li++)
                    {
                        string[] cols = SplitCsvLineForImport(lines[li]);
                        if (uidCol >= cols.Length) continue;
                        Match m = Regex.Match(cols[uidCol], @"usr_[A-Za-z0-9_-]+", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
                        if (m.Success && !ids.Any(x => string.Equals(x, m.Value, StringComparison.OrdinalIgnoreCase)))
                        {
                            ids.Add(m.Value);
                        }
                    }
                    return ids;
                }
            }

            foreach (Match m in Regex.Matches(text, @"usr_[a-f0-9-]+", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)))
            {
                if (!ids.Any(x => string.Equals(x, m.Value, StringComparison.OrdinalIgnoreCase))) ids.Add(m.Value);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            timedOut = true;
            return Array.Empty<string>();
        }
        return ids;
    }

    private static string[] SplitCsvLineForImport(string line)
    {
        var cells = new List<string>();
        var cur = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                else inQuotes = !inQuotes;
            }
            else if (c == ',' && !inQuotes)
            {
                cells.Add(cur.ToString());
                cur.Clear();
            }
            else cur.Append(c);
        }
        cells.Add(cur.ToString());
        return cells.ToArray();
    }

    public static List<string> BuildMergedAvatarTags(IReadOnlyList<string> baseTags, IReadOnlyList<string> selectedContentTags) =>
        baseTags
            .Where(t => !t.StartsWith("content_", StringComparison.OrdinalIgnoreCase))
            .Concat(selectedContentTags.Where(t => t.StartsWith("content_", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static IEnumerable<string> ParseWorldAuthorTags(string? raw)
    {
        foreach (string item in (raw ?? string.Empty).Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string cleanCustom = item.StartsWith("author_tag_", StringComparison.OrdinalIgnoreCase)
                ? item["author_tag_".Length..]
                : item;
            if (!string.IsNullOrWhiteSpace(cleanCustom))
            {
                yield return $"author_tag_{cleanCustom}";
            }
        }
    }

    public static bool IsAlreadyOwnedStoreError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        return message.Contains("CE-PUR-015", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("already own", StringComparison.OrdinalIgnoreCase);
    }

    public static string FormatFriendlyStoreApiError(string? raw)
    {
        string text = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return "请检查网络连接或稍后重试";
        if (text.Contains("429", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("too many requests", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
        {
            return "VRChat 接口请求过于频繁（HTTP 429），请稍后再试";
        }
        if (text.Contains("401", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("missing credentials", StringComparison.OrdinalIgnoreCase))
        {
            return "VRChat 登录状态已失效，请重新登录";
        }
        if (text.Contains("500", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("502", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("503", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("504", StringComparison.OrdinalIgnoreCase))
        {
            return "VRChat 或云端服务暂时不可用，请稍后重试";
        }
        if (text.StartsWith("VRChat API error", StringComparison.OrdinalIgnoreCase))
        {
            return "VRChat 商店服务返回异常，请稍后重试";
        }
        return text;
    }

    public const int MaxIgnoredFreeListingsPerUser = 500;
    public const int MaxIgnoredFreeListingUsers = 64;
    public const int MaxFreeListingIdLength = 128;

    public static HashSet<string> ParseIgnoredFreeStoreListingIds(string? json, string? userId)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string uid = (userId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(uid)) return result;
        try
        {
            var map = JsonConvert.DeserializeObject<Dictionary<string, List<string>>>(json);
            if (map == null) return result;
            foreach (KeyValuePair<string, List<string>> kv in map)
            {
                if (!string.Equals(kv.Key?.Trim(), uid, StringComparison.OrdinalIgnoreCase) || kv.Value == null)
                {
                    continue;
                }
                foreach (string id in kv.Value)
                {
                    string clean = (id ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(clean) && clean.Length <= MaxFreeListingIdLength)
                    {
                        result.Add(clean);
                    }
                }
            }
        }
        catch
        {
            // Corrupted persisted cache safely falls back to empty set.
        }
        return result;
    }

    public static string MergeIgnoredFreeStoreListingIds(string? json, string? userId, IEnumerable<string>? listingIds)
    {
        string uid = (userId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(uid) || uid.Length > MaxFreeListingIdLength) return json ?? string.Empty;

        // Preserve insertion order for LRU-like outer user bucket eviction while merging case-insensitive keys.
        var orderedUsers = new List<string>();
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        void MergeIntoBucket(string rawKey, IEnumerable<string>? ids)
        {
            string k = (rawKey ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(k) || k.Length > MaxFreeListingIdLength || ids == null) return;
            if (!map.TryGetValue(k, out List<string>? bucket))
            {
                bucket = new List<string>();
                map[k] = bucket;
                orderedUsers.Add(k);
            }
            var seen = new HashSet<string>(bucket, StringComparer.OrdinalIgnoreCase);
            foreach (string rawId in ids)
            {
                string clean = (rawId ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(clean) && clean.Length <= MaxFreeListingIdLength && seen.Add(clean))
                {
                    bucket.Add(clean);
                }
            }
            if (bucket.Count > MaxIgnoredFreeListingsPerUser)
            {
                map[k] = bucket.Skip(bucket.Count - MaxIgnoredFreeListingsPerUser).ToList();
            }
        }

        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var existing = JsonConvert.DeserializeObject<Dictionary<string, List<string>>>(json);
                if (existing != null)
                {
                    foreach (KeyValuePair<string, List<string>> kv in existing)
                    {
                        MergeIntoBucket(kv.Key, kv.Value);
                    }
                }
            }
            catch
            {
                map.Clear();
                orderedUsers.Clear();
            }
        }

        if (listingIds != null)
        {
            MergeIntoBucket(uid, listingIds);
            // Bump active user to tail so active accounts are never evicted first.
            int existingIdx = orderedUsers.FindIndex(u => string.Equals(u, uid, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0 && existingIdx < orderedUsers.Count - 1)
            {
                string activeKey = orderedUsers[existingIdx];
                orderedUsers.RemoveAt(existingIdx);
                orderedUsers.Add(activeKey);
            }
        }

        while (orderedUsers.Count > MaxIgnoredFreeListingUsers)
        {
            string evictKey = orderedUsers[0];
            orderedUsers.RemoveAt(0);
            map.Remove(evictKey);
        }

        var output = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string k in orderedUsers)
        {
            if (map.TryGetValue(k, out List<string>? list) && list.Count > 0)
            {
                output[k] = list;
            }
        }
        return JsonConvert.SerializeObject(output);
    }

    /// <summary>
    /// Thread-safe, strictly per-user in-memory exclusion cache for free store listings claimed
    /// during the current session so switching VRChat accounts never leaks exclusions across users.
    /// </summary>
    public sealed class FreeStoreSessionExclusionCache
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, HashSet<string>> _byUser = new(StringComparer.OrdinalIgnoreCase);

        public void Mark(string? userId, IEnumerable<string>? listingIds)
        {
            string uid = (userId ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(uid) || listingIds == null) return;
            lock (_lock)
            {
                if (!_byUser.TryGetValue(uid, out HashSet<string>? set))
                {
                    if (_byUser.Count >= MaxIgnoredFreeListingUsers)
                    {
                        string? first = _byUser.Keys.FirstOrDefault();
                        if (first != null) _byUser.Remove(first);
                    }
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _byUser[uid] = set;
                }
                foreach (string raw in listingIds)
                {
                    string clean = (raw ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(clean) && clean.Length <= MaxFreeListingIdLength && set.Count < MaxIgnoredFreeListingsPerUser)
                    {
                        set.Add(clean);
                    }
                }
            }
        }

        public void CopyInto(string? userId, HashSet<string> target)
        {
            string uid = (userId ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(uid) || target == null) return;
            lock (_lock)
            {
                if (_byUser.TryGetValue(uid, out HashSet<string>? set))
                {
                    foreach (string id in set) target.Add(id);
                }
            }
        }

        public void Clear()
        {
            lock (_lock) { _byUser.Clear(); }
        }
    }

    public static List<StoreFreeItemDto> FilterOutBundleSubListings(
        IReadOnlyList<(StoreFreeItemDto Item, HashSet<string> ProductIds)> candidates)
    {
        var result = new List<StoreFreeItemDto>(candidates.Count);
        foreach (var entry in candidates)
        {
            bool coveredByLargerBundle = false;
            if (entry.ProductIds.Count > 0)
            {
                foreach (var other in candidates)
                {
                    if (string.Equals(other.Item.ListingId, entry.Item.ListingId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (other.ProductIds.Count > entry.ProductIds.Count &&
                        entry.ProductIds.All(pid => other.ProductIds.Contains(pid)))
                    {
                        coveredByLargerBundle = true;
                        break;
                    }
                }
            }
            if (!coveredByLargerBundle)
            {
                result.Add(entry.Item);
            }
        }
        return result;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1:1 Web Feed Pagination, Dedup, Duration & Bio Diff Helpers
    // ─────────────────────────────────────────────────────────────────────────

    public static readonly int[] AllowedFeedPageSizes = { 10, 15, 20, 25, 50, 100 };

    public static int NormalizeFeedPageSize(int raw) =>
        raw is 10 or 15 or 20 or 25 or 50 or 100 ? raw : 20;

    /// <summary>
    /// Exact parity with Web `src/stores/feed.js:feedRowDedupKey` and Cloud `eventsData.ts:feedDedupKey`.
    /// </summary>
    public static string BuildFeedRowDedupKey(FeedEntryItem? row)
    {
        if (row == null) return string.Empty;
        string type = row.Type ?? string.Empty;
        string created = row.CreatedAt ?? string.Empty;
        string uid = row.UserId ?? string.Empty;
        return type switch
        {
            "GPS" => $"GPS|{created}|{uid}|{row.Location ?? string.Empty}",
            "Online" or "Offline" => $"{type}|{created}|{uid}",
            "Status" => $"Status|{created}|{uid}|{row.Status ?? string.Empty}|{row.StatusDescription ?? string.Empty}",
            "Bio" => $"Bio|{created}|{uid}|{row.Bio ?? string.Empty}",
            _ => $"{type}|{created}|{uid}|{row.Id}"
        };
    }

    /// <summary>
    /// Exact parity with Web `src/stores/feed.js:getOldestCreatedAtCursor`.
    /// </summary>
    public static (string Oldest, int SameTsCount) GetOldestFeedCreatedAtCursor(IEnumerable<FeedEntryItem> rows)
    {
        string oldest = string.Empty;
        var list = rows as IReadOnlyList<FeedEntryItem> ?? rows.ToList();
        foreach (FeedEntryItem r in list)
        {
            string ts = (r.CreatedAt ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(ts)) continue;
            if (string.IsNullOrEmpty(oldest) || string.CompareOrdinal(ts, oldest) < 0)
            {
                oldest = ts;
            }
        }
        if (string.IsNullOrEmpty(oldest)) return (string.Empty, 0);
        int sameCount = 0;
        foreach (FeedEntryItem r in list)
        {
            if (string.Equals((r.CreatedAt ?? string.Empty).Trim(), oldest, StringComparison.Ordinal))
            {
                sameCount++;
            }
        }
        return (oldest, sameCount);
    }

    public static string FormatFeedDuration(long durationMs)
    {
        if (durationMs <= 0) return string.Empty;
        TimeSpan ts = TimeSpan.FromMilliseconds(durationMs);
        if (ts.TotalHours >= 1)
        {
            int hours = (int)Math.Floor(ts.TotalHours);
            return $"{hours}时 {ts.Minutes:00}分";
        }
        if (ts.TotalMinutes >= 1)
        {
            return $"{ts.Minutes}分 {ts.Seconds:00}秒";
        }
        return $"{Math.Max(1, (int)Math.Round(ts.TotalSeconds))}秒";
    }

    public static string BuildBioDiffDisplay(string? previousBio, string? currentBio)
    {
        string prev = (previousBio ?? string.Empty).Trim();
        string curr = (currentBio ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(prev)) return curr;
        if (string.IsNullOrEmpty(curr)) return $"原简介：{prev}\n（已清空简介）";
        if (string.Equals(prev, curr, StringComparison.Ordinal)) return curr;
        return $"原简介：{prev}\n新简介：{curr}";
    }

    /// <summary>
    /// Formats a local date/datetime filter string into JS-compatible UTC ISO-8601 (`yyyy-MM-ddTHH:mm:ss.fffZ`)
    /// so SQLite/D1 lexicographical `&gt;=` / `&lt;=` comparisons match Web `Date.prototype.toISOString()` exactly.
    /// </summary>
    public static string BuildFeedDateIsoBound(string? raw, bool isEndOfDay)
    {
        string s = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(s)) return string.Empty;
        if (DateTime.TryParseExact(s, new[] { "yyyy-MM-dd", "yyyy/MM/dd", "yyyy-M-d", "yyyy/M/d" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dateOnly))
        {
            DateTime local = isEndOfDay
                ? dateOnly.Date.AddDays(1).AddMilliseconds(-1)
                : dateOnly.Date;
            return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local))
                .UtcDateTime
                .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTimeOffset dto))
        {
            return dto.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }
        return string.Empty;
    }

    public static bool MatchesFeedSearchLocal(FeedEntryItem item, string query)
    {
        string q = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q)) return true;
        if (item == null) return false;
        if ((item.DisplayName ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.UserId ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.Detail ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.WorldName ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.Location ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.LocationDisplayText ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.GroupName ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.Status ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.StatusDescription ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.PreviousStatusDescription ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.Bio ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.PreviousBio ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.AvatarName ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (item.PreviousAvatarName ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (item.BioLinks != null && item.BioLinks.Any(l => !string.IsNullOrEmpty(l) && l.Contains(q, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (item.PreviousBioLinks != null && item.PreviousBioLinks.Any(l => !string.IsNullOrEmpty(l) && l.Contains(q, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// Pure single-source merge algorithm shared by `MainViewModel.MergeRecentFeedSnapshot` and unit tests.
    /// Never dumps 80 RSS rows onto the paginated feed table:
    /// - When `existing.Count == 0` (cold start, empty filter, or post-reset), strictly caps to `pageSize` (default 20) and sets `HasMore`.
    /// - When `existing.Count &gt; 0`, prepends strictly newer matching rows; if `!historyExpanded` and total exceeds `pageSize`,
    ///   trims tail to `pageSize` and sets `HasMore = true` so idle/sleep bursts cannot inflate the initial page to 80 rows.
    /// </summary>
    public static (List<FeedEntryItem> MergedRows, bool HasMore, bool Changed) MergeRecentFeedRows(
        IReadOnlyList<FeedEntryItem> existing,
        IReadOnlyList<FeedEntryItem> incoming,
        int rawPageSize,
        bool alreadyLoadedFromCloud,
        Func<FeedEntryItem, bool>? predicate = null,
        bool historyExpanded = false,
        bool preserveExistingAbovePageSize = false)
    {
        int pageSize = NormalizeFeedPageSize(rawPageSize);
        if (incoming == null || incoming.Count == 0)
        {
            return (existing.ToList(), false, false);
        }

        if (existing.Count == 0)
        {
            var matched = incoming
                .Where(item => item != null && (predicate == null || predicate(item)))
                .OrderByDescending(x => x.CreatedAt ?? string.Empty, StringComparer.Ordinal)
                .ToList();
            var deduped = new List<FeedEntryItem>(Math.Min(pageSize, matched.Count));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (FeedEntryItem item in matched)
            {
                if (!seen.Add(BuildFeedRowDedupKey(item))) continue;
                deduped.Add(item);
                if (!preserveExistingAbovePageSize && deduped.Count >= pageSize) break;
            }
            bool hasMore = matched.Count > deduped.Count || (!alreadyLoadedFromCloud && !preserveExistingAbovePageSize && incoming.Count > pageSize);
            return (deduped, hasMore, deduped.Count > 0);
        }

        var existingKeys = new HashSet<string>(existing.Select(BuildFeedRowDedupKey), StringComparer.Ordinal);
        string newestExisting = existing
            .Select(x => x.CreatedAt ?? string.Empty)
            .Where(s => !string.IsNullOrEmpty(s))
            .OrderByDescending(s => s, StringComparer.Ordinal)
            .FirstOrDefault() ?? string.Empty;

        var additions = new List<FeedEntryItem>();
        foreach (FeedEntryItem item in incoming)
        {
            if (item == null || (predicate != null && !predicate(item))) continue;
            if (!string.IsNullOrEmpty(newestExisting) &&
                !string.IsNullOrEmpty(item.CreatedAt) &&
                string.CompareOrdinal(item.CreatedAt, newestExisting) < 0)
            {
                continue;
            }
            string key = BuildFeedRowDedupKey(item);
            if (!existingKeys.Add(key)) continue;
            additions.Add(item);
        }

        if (additions.Count == 0)
        {
            return (existing.ToList(), false, false);
        }

        additions.Sort((a, b) => string.CompareOrdinal(b.CreatedAt ?? string.Empty, a.CreatedAt ?? string.Empty));
        var merged = new List<FeedEntryItem>(additions.Count + existing.Count);
        merged.AddRange(additions);
        merged.AddRange(existing);

        bool trimmedByCap = false;
        if (!historyExpanded && !preserveExistingAbovePageSize && merged.Count > pageSize)
        {
            merged = merged.Take(pageSize).ToList();
            trimmedByCap = true;
        }
        return (merged, trimmedByCap, true);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1:1 Web DataTableLayout Pagination, Auto-Fill Row Height & Date Bounds
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Exact Reka-UI / Web `DataTableLayout.vue` pagination token builder (`siblingCount = 1`, `showEdges = true`).
    /// </summary>
    public static List<PaginationPageButtonItem> BuildPaginationPageTokens(int currentPage, int totalPages, int siblingCount = 1)
    {
        int total = Math.Max(1, totalPages);
        int current = Math.Clamp(currentPage, 1, total);
        int sib = Math.Max(0, siblingCount);
        var items = new List<PaginationPageButtonItem>();

        int totalSlots = sib * 2 + 5; // first + leftEllipsis + leftSibs + current + rightSibs + rightEllipsis + last
        if (total <= totalSlots)
        {
            for (int p = 1; p <= total; p++)
            {
                items.Add(new PaginationPageButtonItem { PageNumber = p, IsCurrent = p == current });
            }
            return items;
        }

        int leftSibling = Math.Max(current - sib, 1);
        int rightSibling = Math.Min(current + sib, total);
        bool showLeftDots = leftSibling > 2;
        bool showRightDots = rightSibling < total - 1;

        if (!showLeftDots && showRightDots)
        {
            int leftCount = 3 + 2 * sib;
            for (int p = 1; p <= leftCount; p++)
            {
                items.Add(new PaginationPageButtonItem { PageNumber = p, IsCurrent = p == current });
            }
            items.Add(new PaginationPageButtonItem { IsEllipsis = true });
            items.Add(new PaginationPageButtonItem { PageNumber = total, IsCurrent = total == current });
            return items;
        }

        if (showLeftDots && !showRightDots)
        {
            items.Add(new PaginationPageButtonItem { PageNumber = 1, IsCurrent = current == 1 });
            items.Add(new PaginationPageButtonItem { IsEllipsis = true });
            int rightCount = 3 + 2 * sib;
            for (int p = total - rightCount + 1; p <= total; p++)
            {
                items.Add(new PaginationPageButtonItem { PageNumber = p, IsCurrent = p == current });
            }
            return items;
        }

        items.Add(new PaginationPageButtonItem { PageNumber = 1, IsCurrent = current == 1 });
        items.Add(new PaginationPageButtonItem { IsEllipsis = true });
        for (int p = leftSibling; p <= rightSibling; p++)
        {
            items.Add(new PaginationPageButtonItem { PageNumber = p, IsCurrent = p == current });
        }
        items.Add(new PaginationPageButtonItem { IsEllipsis = true });
        items.Add(new PaginationPageButtonItem { PageNumber = total, IsCurrent = total == current });
        return items;
    }

    /// <summary>
    /// Exact parity with Web `DataTableLayout.vue:767-866` (`dt-auto-fill` CSS):
    /// dynamically stretches row height across the available viewport so 20 rows cleanly fill the table
    /// without leaving a large empty void on tall screens or crushing text on shorter windows.
    /// </summary>
    public static (double HeaderHeight, double RowHeight, double CellFontSize) ComputeAutoFillTableMetrics(
        double viewportHeight,
        int pageSize,
        string? tableDensity)
    {
        int rows = Math.Max(1, pageSize);
        string density = (tableDensity ?? "comfortable").Trim().ToLowerInvariant();
        // Align 1:1 with DesktopThemeManager.ApplyTableDensity:
        // compact = 紧凑, comfortable = 标准 (default), standard = 舒适
        double headerH;
        double minRow;
        double maxRow;
        double baseFont;
        switch (density)
        {
            case "compact":
                headerH = 30;
                minRow = 25;
                maxRow = 56;
                baseFont = 12.0;
                break;
            case "standard":
                headerH = 38;
                minRow = 33;
                maxRow = 76;
                baseFont = 13.5;
                break;
            default: // comfortable (标准, default)
                headerH = 34;
                minRow = 29;
                maxRow = 68;
                baseFont = 13.0;
                break;
        }

        if (viewportHeight <= headerH + 40)
        {
            return (headerH, minRow, baseFont);
        }

        // Subtract header, outer border (2px), and per-row 1px bottom dividers, and floor to whole integer pixels
        // so Avalonia 96-DPI UseLayoutRounding never rounds *.5 up by +0.5px/row (+10px across 20 rows).
        double usable = Math.Max(0, viewportHeight - headerH - 2 - rows);
        double ideal = Math.Floor(usable / rows);
        double rowH = Math.Clamp(ideal, minRow, maxRow);
        double font = density == "compact"
            ? (rowH < 28 ? 11.5 : baseFont)
            : (rowH >= 58 ? 14.5 : (rowH < 32 ? 12.0 : baseFont));
        return (headerH, rowH, font);
    }

    public readonly record struct FriendsLocationCardLayoutMetrics(
        double ScaleRatio,
        double PaddingH,
        double PaddingV,
        double HeaderBottomGap,
        double HeaderRightClearance,
        double BodySpacing,
        double AvatarSize,
        double DotSize,
        double DotMargin,
        double NameFontSize,
        double MetaFontSize,
        double RowMinHeight,
        double CardMinHeight);

    /// <summary>
    /// Computes proportional card layout metrics across 60%–100% scale so scaled cards NEVER clip text or collide with the avatar.
    /// </summary>
    public static FriendsLocationCardLayoutMetrics ComputeFriendsLocationCardLayoutMetrics(
        double cardScalePercent,
        bool showLocationRow)
    {
        double s = Math.Clamp(cardScalePercent / 100.0, 0.60, 1.0);
        double padH = Math.Round(14.0 * s);
        double padV = Math.Round(10.0 * s);
        double headerGap = Math.Round(7.0 * s);
        double bodySpacing = Math.Round(5.0 * s);
        double avatar = Math.Round(36.0 * s);
        double dot = Math.Round(12.0 * s);
        double dotMargin = Math.Round(10.0 * s);
        double headerRightClearance = Math.Ceiling(dot + dotMargin * 0.8);
        double nameFont = Math.Max(9.5, Math.Round(13.0 * s, 1));
        double metaFont = Math.Max(9.0, Math.Round(12.0 * s, 1));
        double rowMinH = Math.Ceiling(metaFont * 1.35);
        double locEstH = showLocationRow ? Math.Ceiling(metaFont * 1.45 * 2.0) : 0;
        double contentMinH = 2.0 + (padV * 2.0) + avatar + headerGap + rowMinH + (showLocationRow ? (bodySpacing + locEstH) : 0);
        double targetMinH = Math.Round((showLocationRow ? 126.0 : 94.0) * s);
        double cardMinH = Math.Max(targetMinH, contentMinH);
        return new FriendsLocationCardLayoutMetrics(
            s, padH, padV, headerGap, headerRightClearance, bodySpacing,
            avatar, dot, dotMargin, nameFont, metaFont, rowMinH, cardMinH);
    }

    /// <summary>
    /// Exact parity with Web `FriendsLocations.vue` 4-column responsive full-width grid math.
    /// </summary>
    public static (int Columns, double Gap, double CardWidth, double CardMinHeight) ComputeFriendsLocationGridMetrics(
        double viewportWidth,
        double cardScalePercent,
        double cardSpacingPercent)
    {
        double scale = Math.Clamp(cardScalePercent / 100.0, 0.60, 1.0);
        double spacing = Math.Clamp(cardSpacingPercent / 100.0, 0.25, 1.0);
        double available = Math.Max(220, viewportWidth);
        int cols = available >= 680 ? 4 : available >= 500 ? 3 : available >= 340 ? 2 : 1;
        double gap = Math.Max(6, Math.Round((14.0 + (scale - 1.0) * 10.0) * spacing));
        // Measured from the inner ScrollViewer content host (scrollbar width already excluded);
        // keep a 2px subpixel rounding cushion so WrapPanel never wraps column 4 onto a new row.
        double inner = Math.Max(180, available - 2);
        double cardWidth = Math.Floor((inner - gap * (cols - 1)) / cols);
        cardWidth = Math.Max(150, cardWidth);
        double cardMinHeight = ComputeFriendsLocationCardLayoutMetrics(cardScalePercent, showLocationRow: true).CardMinHeight;
        return (cols, gap, cardWidth, cardMinHeight);
    }

    public static int GetLocalJsTimezoneOffsetMinutes() =>
        -(int)Math.Round(TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes);

    private static string ToSafeLocalUtcIso(DateTime localTime)
    {
        DateTime safeLocal = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
        if (TimeZoneInfo.Local.IsInvalidTime(safeLocal))
        {
            safeLocal = safeLocal.AddHours(1);
        }
        TimeSpan offset = TimeZoneInfo.Local.GetUtcOffset(safeLocal);
        return new DateTimeOffset(safeLocal, offset)
            .UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
    }

    public static (string DateFrom, string DateTo) BuildLocalDayBoundsIso(string? yyyyMmDd)
    {
        string clean = (yyyyMmDd ?? string.Empty).Trim();
        string[] formats = { "yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d" };
        if (!DateTime.TryParseExact(clean, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day))
        {
            return (string.Empty, string.Empty);
        }
        DateTime startLocal = day.Date;
        DateTime endLocal = day.Date.AddDays(1).AddMilliseconds(-1);
        return (ToSafeLocalUtcIso(startLocal), ToSafeLocalUtcIso(endLocal));
    }

    public static (string DateFrom, string DateTo) BuildLocalMonthBoundsIso(string? yyyyMm)
    {
        string clean = (yyyyMm ?? string.Empty).Trim();
        string[] formats = { "yyyy-MM-dd", "yyyy-M-dd", "yyyy/MM/dd", "yyyy/M/dd" };
        if (!DateTime.TryParseExact(clean + "-01", formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime firstDay))
        {
            return (string.Empty, string.Empty);
        }
        DateTime startLocal = firstDay.Date;
        DateTime endLocal = firstDay.Date.AddMonths(1).AddMilliseconds(-1);
        return (ToSafeLocalUtcIso(startLocal), ToSafeLocalUtcIso(endLocal));
    }

    /// <summary>
    /// Validates and enforces the 1:1 Web 7-day maximum window for GameLog Sessions date-range queries.
    /// </summary>
    public static (bool Ok, string NormalizedFrom, string NormalizedTo, string Error) ValidateSessionsDateRange(string? rawFrom, string? rawTo)
    {
        string from = (rawFrom ?? string.Empty).Trim();
        string to = (rawTo ?? string.Empty).Trim();
        string[] formats = { "yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d" };
        DateTime? parsedFrom = null;
        DateTime? parsedTo = null;
        if (!string.IsNullOrEmpty(from))
        {
            if (!DateTime.TryParseExact(from, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime d))
            {
                return (false, string.Empty, string.Empty, "起始日期格式无效，请使用 YYYY-MM-DD");
            }
            parsedFrom = d.Date;
        }
        if (!string.IsNullOrEmpty(to))
        {
            if (!DateTime.TryParseExact(to, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime d))
            {
                return (false, string.Empty, string.Empty, "结束日期格式无效，请使用 YYYY-MM-DD");
            }
            parsedTo = d.Date;
        }
        if (parsedFrom.HasValue && parsedTo.HasValue)
        {
            if (parsedFrom.Value > parsedTo.Value)
            {
                return (false, string.Empty, string.Empty, "起始日期不能晚于结束日期");
            }
            double spanDays = (parsedTo.Value - parsedFrom.Value).TotalDays;
            if (spanDays > 7.0)
            {
                return (false, string.Empty, string.Empty, "会话日期范围最多选择 7 天，请缩小起止区间");
            }
        }
        return (
            true,
            parsedFrom.HasValue ? parsedFrom.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty,
            parsedTo.HasValue ? parsedTo.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty,
            string.Empty);
    }

    public static List<CalendarDayCellItem> BuildCalendarMonthGrid(
        string? yyyyMm,
        IReadOnlyCollection<string> recordedDays,
        string? selectedDate)
    {
        var cells = new List<CalendarDayCellItem>();
        string clean = (yyyyMm ?? string.Empty).Trim();
        if (!DateTime.TryParseExact(clean + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime firstDay))
        {
            return cells;
        }
        var recordedSet = new HashSet<string>(recordedDays ?? Array.Empty<string>(), StringComparer.Ordinal);
        // Monday = 0 .. Sunday = 6 (matches Chinese calendar convention)
        int leadingBlanks = ((int)firstDay.DayOfWeek + 6) % 7;
        for (int i = 0; i < leadingBlanks; i++)
        {
            cells.Add(new CalendarDayCellItem { IsPlaceholder = true });
        }
        int daysInMonth = DateTime.DaysInMonth(firstDay.Year, firstDay.Month);
        for (int d = 1; d <= daysInMonth; d++)
        {
            string key = $"{firstDay.Year:0000}-{firstDay.Month:00}-{d:00}";
            cells.Add(new CalendarDayCellItem
            {
                DateKey = key,
                DayText = d.ToString(CultureInfo.InvariantCulture),
                IsRecorded = recordedSet.Contains(key),
                IsSelected = string.Equals(key, selectedDate, StringComparison.Ordinal)
            });
        }
        while (cells.Count % 7 != 0)
        {
            cells.Add(new CalendarDayCellItem { IsPlaceholder = true });
        }
        return cells;
    }

    public static List<CalendarYearMonthGroupItem> BuildCalendarYearMonthGroups(
        IReadOnlyList<HistoryDateMonthItem> recordedMonths,
        string? selectedMonth)
    {
        var result = new List<CalendarYearMonthGroupItem>();
        if (recordedMonths == null || recordedMonths.Count == 0) return result;
        // 1:1 Web HistoryDateNavigator.vue (L147-177): group recorded months by year (descending), 3-column grid with compact row counts.
        var grouped = recordedMonths
            .Where(m => !string.IsNullOrWhiteSpace(m.Month) && m.Month.Length >= 7 && m.Month[4] == '-')
            .GroupBy(m => m.Month[..4], StringComparer.Ordinal)
            .OrderByDescending(g => g.Key, StringComparer.Ordinal);

        foreach (var yearGroup in grouped)
        {
            var group = new CalendarYearMonthGroupItem { Year = yearGroup.Key + " 年" };
            foreach (HistoryDateMonthItem item in yearGroup
                         .GroupBy(x => x.Month, StringComparer.Ordinal)
                         .Select(g => g.First())
                         .OrderByDescending(x => x.Month, StringComparer.Ordinal))
            {
                int monthNum = int.TryParse(item.Month.Substring(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int m) ? m : 0;
                group.Months.Add(new CalendarMonthCellItem
                {
                    MonthKey = item.Month,
                    Label = monthNum > 0 ? $"{monthNum}月" : item.Month,
                    ApproxRows = item.ApproxRows,
                    IsRecorded = true,
                    IsSelected = string.Equals(item.Month, selectedMonth, StringComparison.Ordinal)
                });
            }
            if (group.Months.Count > 0) result.Add(group);
        }
        return result;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1:1 Web GameLog Table Formatting & Sessions Segmentation (`buildGameLogSessions.js`)
    // ─────────────────────────────────────────────────────────────────────────

    public static string FormatGameLogDurationMs(long durationMs)
    {
        if (durationMs <= 0) return string.Empty;
        long totalSeconds = durationMs / 1000L;
        if (totalSeconds <= 0) return string.Empty;
        var parts = new List<string>(3);
        long days = totalSeconds / 86400;
        totalSeconds %= 86400;
        long hours = totalSeconds / 3600;
        totalSeconds %= 3600;
        long minutes = totalSeconds / 60;
        long seconds = totalSeconds % 60;
        if (days > 0) parts.Add($"{days}天");
        if (hours > 0) parts.Add($"{hours}小时");
        if (minutes > 0) parts.Add($"{minutes}分钟");
        if (parts.Count == 0 && seconds > 0) parts.Add($"{seconds}秒");
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Exact parity with Web `src/views/GameLog/columns.jsx`:
    /// `OnPlayerJoined` and `OnPlayerLeft` MUST render an EMPTY Detail cell (user is already in the User column).
    /// </summary>
    public static string FormatGameLogTableDetail(GameLogRowItem? row)
    {
        if (row == null) return string.Empty;
        return row.Type switch
        {
            "Location" => row.LocationDisplayText,
            "OnPlayerJoined" or "OnPlayerLeft" => string.Empty,
            "PortalSpawn" => !string.IsNullOrWhiteSpace(row.InstanceId)
                ? GameLogRowItem.FormatLocationDisplay(row.InstanceId, row.WorldName, row.GroupName)
                : (!string.IsNullOrWhiteSpace(row.WorldName)
                    ? row.WorldName
                    : (!string.IsNullOrWhiteSpace(row.Detail) ? row.Detail : row.LocationDisplayText)),
            "VideoPlay" => FormatVideoPlayTableDetail(row),
            "StringLoad" or "ImageLoad" => !string.IsNullOrWhiteSpace(row.ResourceUrl) ? row.ResourceUrl : row.Detail,
            "Event" or "External" => row.Detail ?? string.Empty,
            _ => row.Detail ?? string.Empty
        };
    }

    private static string FormatVideoPlayTableDetail(GameLogRowItem row)
    {
        string label = !string.IsNullOrWhiteSpace(row.VideoName)
            ? row.VideoName.Trim()
            : (!string.IsNullOrWhiteSpace(row.VideoUrl) ? row.VideoUrl.Trim() : (row.Detail ?? string.Empty).Trim());
        string vid = (row.VideoId ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(vid) &&
            !string.Equals(vid, "PopcornPalace", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(label) &&
            !label.StartsWith(vid + ":", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(vid, label, StringComparison.OrdinalIgnoreCase))
        {
            return $"{vid}: {label}";
        }
        return label;
    }

    public static string BuildGameLogRowDedupKey(GameLogRowItem? r)
    {
        if (r == null) return string.Empty;
        string type = r.Type ?? string.Empty;
        string created = r.CreatedAt ?? string.Empty;
        return type switch
        {
            "Location" => $"Location|{created}|{r.Location ?? string.Empty}",
            "OnPlayerJoined" or "OnPlayerLeft" => $"{type}|{created}|{r.DisplayName ?? string.Empty}",
            "PortalSpawn" => $"PortalSpawn|{created}|{r.DisplayName ?? string.Empty}",
            "VideoPlay" => $"VideoPlay|{created}|{r.VideoUrl ?? string.Empty}",
            "Event" => $"Event|{created}|{r.Detail ?? string.Empty}",
            "External" => $"External|{created}|{r.Detail ?? string.Empty}",
            _ => $"{type}|{created}|{r.Id}"
        };
    }

    public static (string Oldest, int SameTsCount) GetOldestGameLogCreatedAtCursor(IEnumerable<GameLogRowItem> rows)
    {
        string oldest = string.Empty;
        var list = rows as IReadOnlyList<GameLogRowItem> ?? rows.ToList();
        foreach (GameLogRowItem r in list)
        {
            string ts = (r.CreatedAt ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(ts)) continue;
            if (string.IsNullOrEmpty(oldest) || string.CompareOrdinal(ts, oldest) < 0)
            {
                oldest = ts;
            }
        }
        if (string.IsNullOrEmpty(oldest)) return (string.Empty, 0);
        int sameCount = 0;
        foreach (GameLogRowItem r in list)
        {
            if (string.Equals((r.CreatedAt ?? string.Empty).Trim(), oldest, StringComparison.Ordinal))
            {
                sameCount++;
            }
        }
        return (oldest, sameCount);
    }

    public sealed class GameLogLocationSegmentRaw
    {
        public long Id { get; init; }
        public string CreatedAt { get; init; } = string.Empty;
        public string Location { get; init; } = string.Empty;
        public string WorldId { get; init; } = string.Empty;
        public string WorldName { get; init; } = string.Empty;
        public string GroupName { get; init; } = string.Empty;
        public long TimeMs { get; init; }
    }

    public sealed class GameLogSessionRawEvent
    {
        public string Type { get; init; } = string.Empty; // OnPlayerJoined | OnPlayerLeft | VideoPlay
        public string CreatedAt { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string UserId { get; init; } = string.Empty;
        public string Location { get; init; } = string.Empty;
        public string VideoUrl { get; init; } = string.Empty;
        public string VideoName { get; init; } = string.Empty;
        public string VideoId { get; init; } = string.Empty;
        public bool IsFriend { get; set; }
        public bool IsFavorite { get; set; }
    }

    private sealed class MutableSessionEvent
    {
        public string Type = string.Empty;
        public string CreatedAt = string.Empty;
        public long EpochMs;
        public string DisplayName = string.Empty;
        public string UserId = string.Empty;
        public string Location = string.Empty;
        public string VideoUrl = string.Empty;
        public string VideoName = string.Empty;
        public string VideoId = string.Empty;
        public int PlayCount = 1;
        public int Count;
        public bool IsFriend;
        public bool IsFavorite;
        public List<GameLogSessionMemberItem>? Members;
    }

    private sealed class MutableSessionSegment
    {
        public long Id;
        public string CreatedAt = string.Empty;
        public long EpochMs;
        public string Location = string.Empty;
        public string WorldId = string.Empty;
        public string WorldName = string.Empty;
        public string GroupName = string.Empty;
        public long DurationMs;
        public List<MutableSessionEvent> Events = new();
    }

    /// <summary>
    /// 1:1 port of Web `src/views/GameLog/sessions/buildGameLogSessions.js`:
    /// Builds world session segments exclusively from real `Location` rows (never using a player's displayName as a world header),
    /// matches events by location + 1000ms tolerance, removes 5s join-burst duplicate leaves, aggregates >=5 joins/leaves within 5s
    /// into collapsible `JoinGroup`/`LeftGroup`, merges consecutive duplicate `VideoPlay` into `PlayCount`, and reverses to newest-first.
    /// </summary>
    public static List<GameLogSessionGroup> BuildGameLogSessions(
        IReadOnlyList<GameLogLocationSegmentRaw> locationSegments,
        IReadOnlyList<GameLogSessionRawEvent> flatEvents,
        bool isGameRunning = false)
    {
        const long ToleranceMs = 1000;
        const int AggregateThreshold = 5;
        const long AggregateWindowMs = 5000;

        if (locationSegments == null || locationSegments.Count == 0)
        {
            return new List<GameLogSessionGroup>();
        }

        static long ParseEpochMs(string? dateStr)
        {
            if (string.IsNullOrWhiteSpace(dateStr)) return 0;
            return DateTimeOffset.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto)
                ? dto.ToUnixTimeMilliseconds()
                : 0;
        }

        var segmentsAsc = locationSegments
            .Select(loc => new MutableSessionSegment
            {
                Id = loc.Id,
                CreatedAt = loc.CreatedAt ?? string.Empty,
                EpochMs = ParseEpochMs(loc.CreatedAt),
                Location = loc.Location ?? string.Empty,
                WorldId = loc.WorldId ?? string.Empty,
                WorldName = loc.WorldName ?? string.Empty,
                GroupName = loc.GroupName ?? string.Empty,
                DurationMs = loc.TimeMs > 0 ? loc.TimeMs : 0
            })
            .OrderBy(s => s.EpochMs)
            .ToList();

        var dedupedEvents = new List<GameLogSessionRawEvent>();
        if (flatEvents != null && flatEvents.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (GameLogSessionRawEvent e in flatEvents)
            {
                if (e == null) continue;
                string key = $"{e.Type}\0{e.CreatedAt}\0{e.UserId}\0{e.Location}\0{e.VideoUrl}";
                if (seen.Add(key)) dedupedEvents.Add(e);
            }
        }

        var locationMap = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < segmentsAsc.Count; i++)
        {
            string loc = segmentsAsc[i].Location;
            if (!locationMap.TryGetValue(loc, out List<int>? list))
            {
                list = new List<int>();
                locationMap[loc] = list;
            }
            list.Add(i);
        }

        int FindSegmentIndex(long eventEpoch)
        {
            long target = eventEpoch + ToleranceMs;
            for (int i = segmentsAsc.Count - 1; i >= 0; i--)
            {
                if (segmentsAsc[i].EpochMs <= target) return i;
            }
            return 0;
        }

        foreach (GameLogSessionRawEvent ev in dedupedEvents)
        {
            long evEpoch = ParseEpochMs(ev.CreatedAt);
            int idx;
            if (!string.IsNullOrEmpty(ev.Location) &&
                locationMap.TryGetValue(ev.Location, out List<int>? candidates) &&
                candidates.Count > 0)
            {
                idx = candidates[0];
                if (candidates.Count > 1)
                {
                    for (int j = candidates.Count - 1; j >= 0; j--)
                    {
                        if (segmentsAsc[candidates[j]].EpochMs <= evEpoch + ToleranceMs)
                        {
                            idx = candidates[j];
                            break;
                        }
                    }
                }
            }
            else
            {
                idx = FindSegmentIndex(evEpoch);
            }

            segmentsAsc[idx].Events.Add(new MutableSessionEvent
            {
                Type = ev.Type ?? string.Empty,
                CreatedAt = ev.CreatedAt ?? string.Empty,
                EpochMs = evEpoch,
                DisplayName = ev.DisplayName ?? string.Empty,
                UserId = ev.UserId ?? string.Empty,
                Location = ev.Location ?? string.Empty,
                VideoUrl = ev.VideoUrl ?? string.Empty,
                VideoName = ev.VideoName ?? string.Empty,
                VideoId = ev.VideoId ?? string.Empty,
                IsFriend = ev.IsFriend,
                IsFavorite = ev.IsFavorite,
                PlayCount = 1
            });
        }

        static MutableSessionEvent MakeGroup(string groupType, List<MutableSessionEvent> batch)
        {
            return new MutableSessionEvent
            {
                Type = groupType,
                CreatedAt = batch[0].CreatedAt,
                EpochMs = batch[0].EpochMs,
                Count = batch.Count,
                Members = batch.Select(e => new GameLogSessionMemberItem
                {
                    DisplayName = e.DisplayName,
                    UserId = e.UserId,
                    CreatedAt = e.CreatedAt,
                    IsFriend = e.IsFriend,
                    IsFavorite = e.IsFavorite
                }).ToList()
            };
        }

        static void AggregateTail(List<MutableSessionEvent> events, string matchType, string groupType)
        {
            if (events.Count == 0) return;
            int lastIdx = -1;
            for (int i = events.Count - 1; i >= 0; i--)
            {
                if (events[i].Type == matchType) { lastIdx = i; break; }
            }
            if (lastIdx == -1) return;
            long windowStart = events[lastIdx].EpochMs - AggregateWindowMs;
            var indices = new List<int>();
            for (int i = lastIdx; i >= 0; i--)
            {
                if (events[i].EpochMs < windowStart) break;
                if (events[i].Type == matchType) indices.Insert(0, i);
            }
            if (indices.Count < AggregateThreshold) return;
            var batch = indices.Select(i => events[i]).ToList();
            var group = MakeGroup(groupType, batch);
            for (int i = indices.Count - 1; i >= 0; i--) events.RemoveAt(indices[i]);
            events.Insert(indices[0], group);
        }

        static void AggregateHead(List<MutableSessionEvent> events, string matchType, string groupType)
        {
            if (events.Count == 0) return;
            int firstIdx = -1;
            for (int i = 0; i < events.Count; i++)
            {
                if (events[i].Type == matchType) { firstIdx = i; break; }
            }
            if (firstIdx == -1) return;
            long windowEnd = events[firstIdx].EpochMs + AggregateWindowMs;
            var indices = new List<int>();
            for (int i = firstIdx; i < events.Count; i++)
            {
                if (events[i].EpochMs > windowEnd) break;
                if (events[i].Type == matchType) indices.Add(i);
            }
            if (indices.Count < AggregateThreshold) return;
            var batch = indices.Select(i => events[i]).ToList();
            var group = MakeGroup(groupType, batch);
            for (int i = indices.Count - 1; i >= 0; i--) events.RemoveAt(indices[i]);
            events.Insert(indices[0], group);
        }

        foreach (MutableSessionSegment seg in segmentsAsc)
        {
            seg.Events.Sort((a, b) => a.EpochMs.CompareTo(b.EpochMs));
            long cutoff = seg.EpochMs - ToleranceMs;
            seg.Events = seg.Events.Where(e => e.EpochMs >= cutoff).ToList();

            long joinWindowEnd = seg.EpochMs + AggregateWindowMs;
            var joinedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (MutableSessionEvent e in seg.Events)
            {
                if (e.EpochMs > joinWindowEnd) break;
                if (e.Type == "OnPlayerJoined" && !string.IsNullOrEmpty(e.UserId))
                {
                    joinedIds.Add(e.UserId);
                }
            }
            if (joinedIds.Count > 0)
            {
                for (int i = seg.Events.Count - 1; i >= 0; i--)
                {
                    MutableSessionEvent e = seg.Events[i];
                    if (e.EpochMs > joinWindowEnd) continue;
                    if (e.Type == "OnPlayerLeft" && !string.IsNullOrEmpty(e.UserId) && joinedIds.Contains(e.UserId))
                    {
                        seg.Events.RemoveAt(i);
                    }
                }
            }

            AggregateTail(seg.Events, "OnPlayerLeft", "LeftGroup");
            AggregateTail(seg.Events, "OnPlayerJoined", "JoinGroup");
            AggregateHead(seg.Events, "OnPlayerJoined", "JoinGroup");

            // Deduplicate adjacent identical VideoPlay events
            for (int i = seg.Events.Count - 1; i > 0; i--)
            {
                MutableSessionEvent curr = seg.Events[i];
                MutableSessionEvent prev = seg.Events[i - 1];
                string currKey = !string.IsNullOrEmpty(curr.VideoUrl) ? curr.VideoUrl : curr.VideoName;
                string prevKey = !string.IsNullOrEmpty(prev.VideoUrl) ? prev.VideoUrl : prev.VideoName;
                if (curr.Type == "VideoPlay" && prev.Type == "VideoPlay" && string.Equals(currKey, prevKey, StringComparison.Ordinal))
                {
                    prev.PlayCount = Math.Max(1, prev.PlayCount) + Math.Max(1, curr.PlayCount);
                    seg.Events.RemoveAt(i);
                }
            }
            seg.Events.Reverse();
        }

        segmentsAsc.Reverse();
        var output = new List<GameLogSessionGroup>(segmentsAsc.Count);
        for (int i = 0; i < segmentsAsc.Count; i++)
        {
            MutableSessionSegment seg = segmentsAsc[i];
            int joins = 0, leaves = 0, videos = 0;
            var grp = new GameLogSessionGroup
            {
                Id = seg.Id,
                CreatedAt = seg.CreatedAt,
                Location = seg.Location,
                WorldId = seg.WorldId,
                WorldName = seg.WorldName,
                GroupName = seg.GroupName,
                DurationMs = seg.DurationMs,
                IsLatest = i == 0,
                IsGameRunning = isGameRunning
            };
            foreach (MutableSessionEvent e in seg.Events)
            {
                if (e.Type == "OnPlayerJoined") joins++;
                else if (e.Type == "JoinGroup") joins += e.Count;
                else if (e.Type == "OnPlayerLeft") leaves++;
                else if (e.Type == "LeftGroup") leaves += e.Count;
                else if (e.Type == "VideoPlay") videos++;

                var evItem = new GameLogSessionEventItem
                {
                    Type = e.Type,
                    CreatedAt = e.CreatedAt,
                    DisplayName = e.DisplayName,
                    UserId = e.UserId,
                    Location = e.Location,
                    VideoUrl = e.VideoUrl,
                    VideoName = e.VideoName,
                    VideoId = e.VideoId,
                    PlayCount = Math.Max(1, e.PlayCount),
                    Count = e.Count,
                    IsFriend = e.IsFriend,
                    IsFavorite = e.IsFavorite
                };
                if (e.Members != null)
                {
                    foreach (GameLogSessionMemberItem m in e.Members) evItem.Members.Add(m);
                }
                grp.Events.Add(evItem);
            }
            grp.JoinCount = joins;
            grp.LeaveCount = leaves;
            grp.VideoCount = videos;
            output.Add(grp);
        }
        return output;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1:1 Web Inventory Bundle Blacklist (`src/stores/notification/index.js`)
    // ─────────────────────────────────────────────────────────────────────────

    private static readonly HashSet<string> OfficialIgnoredInventoryBundleTemplateIds = new(StringComparer.OrdinalIgnoreCase)
    {
        // Official VRCX Web blacklist: "October Open Beta Content Drop" (buggy unredeemable bundle -> HTTP 400 No inventoryItems created)
        "invt_08e50f24-8807-4ec2-a0f9-9e008371280b"
    };

    public static bool IsIgnoredInventoryBundleTemplate(string? templateId) =>
        !string.IsNullOrWhiteSpace(templateId) &&
        OfficialIgnoredInventoryBundleTemplateIds.Contains(templateId.Trim());

    /// <summary>
    /// Template-level broken bundle errors (e.g. VRChat HTTP 400 "No inventoryItems created")
    /// where both the instance ID and template ID should be suppressed.
    /// </summary>
    public static bool IsUnredeemableBundleTemplateError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string m = message.Trim();
        return m.Contains("No inventoryItems created", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("cannot be consumed", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("not consumable", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Instance-level already-opened errors where ONLY the specific InventoryId should be ignored
    /// (never blacklist TemplateId, so future valid bundles of the same template remain claimable).
    /// </summary>
    public static bool IsAlreadyConsumedBundleError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string m = message.Trim();
        return m.Contains("already consumed", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("already redeemed", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUnredeemableInventoryBundleError(string? message) =>
        IsUnredeemableBundleTemplateError(message) || IsAlreadyConsumedBundleError(message);

    // ─────────────────────────────────────────────────────────────────────────
    // 1:1 Web Instance Activity (`useInstanceActivityData` / `useActivityDataProcessor` / `useDateNavigation`)
    // ─────────────────────────────────────────────────────────────────────────

    public static DateTimeOffset CreateLocalDateNoon(int year, int month, int day, TimeZoneInfo? localTimeZone = null)
    {
        TimeZoneInfo tz = localTimeZone ?? TimeZoneInfo.Local;
        DateTime localNoon = new DateTime(year, month, day, 12, 0, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(localNoon, tz.GetUtcOffset(localNoon));
    }

    public static (DateTimeOffset Midnight, DateTimeOffset NextMidnight) GetLocalDayBounds(
        DateTimeOffset selectedDate,
        TimeZoneInfo? localTimeZone = null)
    {
        TimeZoneInfo tz = localTimeZone ?? TimeZoneInfo.Local;
        DateTimeOffset local = TimeZoneInfo.ConvertTime(selectedDate, tz);
        DateTime startLocal = new DateTime(local.Year, local.Month, local.Day, 0, 0, 0, DateTimeKind.Unspecified);
        DateTime endLocal = startLocal.AddDays(1);
        return (
            new DateTimeOffset(startLocal, tz.GetUtcOffset(startLocal)),
            new DateTimeOffset(endLocal, tz.GetUtcOffset(endLocal)));
    }

    public static long ComputeInstanceActivityTotalOnlineMs(
        IReadOnlyList<ActivitySliceItem> slices,
        DateTimeOffset selectedLocalDate,
        TimeZoneInfo? localTimeZone = null)
    {
        if (slices == null || slices.Count == 0) return 0;
        var (midnight, nextMidnight) = GetLocalDayBounds(selectedLocalDate, localTimeZone);
        long totalMs = 0;
        for (int i = 0; i < slices.Count; i++)
        {
            ActivitySliceItem item = slices[i];
            DateTimeOffset effStart = item.StartTime < midnight ? midnight : item.StartTime;
            DateTimeOffset effEnd = item.EndTime > nextMidnight ? nextMidnight : item.EndTime;
            if (effEnd > effStart)
            {
                totalMs += (long)(effEnd - effStart).TotalMilliseconds;
            }
        }
        return Math.Max(0, totalMs);
    }

    public static string FormatInstanceActivityDurationZh(long durationMs)
    {
        if (durationMs <= 0) return "0 分钟";
        long totalSeconds = durationMs / 1000L;
        if (totalSeconds < 60)
        {
            return $"{Math.Max(1, totalSeconds)} 秒";
        }
        long hours = totalSeconds / 3600L;
        long minutes = (totalSeconds % 3600L) / 60L;
        long seconds = totalSeconds % 60L;
        if (hours > 0)
        {
            return minutes > 0 ? $"{hours} 小时 {minutes} 分钟" : $"{hours} 小时";
        }
        return seconds > 0 && minutes < 10 ? $"{minutes} 分钟 {seconds} 秒" : $"{minutes} 分钟";
    }

    /// <summary>
    /// Strict weak-order two-pass 3-second staircase sort 1:1 matching Web `useInstanceActivityData.js:57-61`
    /// without violating .NET IntroSort transitivity (prevents `ArgumentException` crashes in 16+ player rooms).
    /// </summary>
    public static void SortClusterPlayersWithThreeSecondStaircase(List<InstanceActivityPlayerRow> cluster)
    {
        if (cluster == null || cluster.Count <= 1) return;

        // Pass 1: strict total-order sort by JoinTime -> LeaveTime -> DisplayName
        cluster.Sort((a, b) =>
        {
            int cmp = a.JoinTime.CompareTo(b.JoinTime);
            if (cmp != 0) return cmp;
            cmp = a.LeaveTime.CompareTo(b.LeaveTime);
            if (cmp != 0) return cmp;
            return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });

        // Pass 2: partition into contiguous buckets anchored at bucket-head JoinTime (< 3000ms)
        // and sort each bucket strictly by LeaveTime ascending (Web staircase tie-break), then DisplayName.
        int start = 0;
        while (start < cluster.Count)
        {
            DateTimeOffset anchorJoin = cluster[start].JoinTime;
            int end = start + 1;
            while (end < cluster.Count && (cluster[end].JoinTime - anchorJoin).TotalMilliseconds < 3000.0)
            {
                end++;
            }
            if (end - start > 1)
            {
                cluster.Sort(start, end - start, Comparer<InstanceActivityPlayerRow>.Create((a, b) =>
                {
                    int cmp = a.LeaveTime.CompareTo(b.LeaveTime);
                    if (cmp != 0) return cmp;
                    return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
                }));
            }
            start = end;
        }
    }

    /// <summary>
    /// 1:1 port of Web `useInstanceActivityData.js` `handleSplitActivityDetailData`:
    /// filters DetailByLocation by visited locations, splits overlapping session clusters, tags friend/favorite markers,
    /// applies strict weak-order 3s staircase sort, and aligns SessionKeys across bridged re-entries.
    /// </summary>
    public static (List<ActivitySliceItem> Slices, List<InstanceActivityDetailGroup> DetailGroups) BuildInstanceActivityViewData(
        InstanceActivityFetchResult fetchResult,
        string? currentUserId,
        string? currentDisplayName,
        IReadOnlySet<string> friendUserIds,
        IReadOnlySet<string> favoriteFriendIds,
        Func<string, string>? resolveWorldName = null)
    {
        string cleanUid = (currentUserId ?? string.Empty).Trim();
        string cleanName = (currentDisplayName ?? string.Empty).Trim();
        var detailGroups = new List<InstanceActivityDetailGroup>();

        bool IsSelfRow(InstanceActivityPlayerRow r)
        {
            if (!string.IsNullOrEmpty(cleanUid) && !string.IsNullOrWhiteSpace(r.UserId))
            {
                return string.Equals(r.UserId.Trim(), cleanUid, StringComparison.OrdinalIgnoreCase);
            }
            if (!string.IsNullOrEmpty(cleanName) && !string.IsNullOrWhiteSpace(r.DisplayName))
            {
                return string.Equals(r.DisplayName.Trim(), cleanName, StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        string ResolveTitle(string location)
        {
            var parsed = VrchatLocationParser.ParseLocation(location);
            string wid = parsed.WorldId ?? string.Empty;
            if (resolveWorldName != null && !string.IsNullOrWhiteSpace(wid))
            {
                string resolved = resolveWorldName(wid);
                if (!string.IsNullOrWhiteSpace(resolved)) return resolved.Trim();
            }
            return !string.IsNullOrWhiteSpace(wid) ? wid : location;
        }

        // 1:1 Web useInstanceActivityData.js:64-71: when currentUserData exists, filter detailMap to locations user actually visited
        HashSet<string>? visitedLocations = fetchResult.CurrentUserRows.Count > 0
            ? new HashSet<string>(
                fetchResult.CurrentUserRows
                    .Select(r => (r.Location ?? string.Empty).Trim())
                    .Where(loc => !string.IsNullOrWhiteSpace(loc)),
                StringComparer.Ordinal)
            : null;

        // Build split session clusters per location (overlapping [JoinTime, LeaveTime] connected components)
        foreach (KeyValuePair<string, List<InstanceActivityPlayerRow>> kv in fetchResult.DetailByLocation)
        {
            string loc = (kv.Key ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(loc) || kv.Value.Count == 0) continue;
            if (visitedLocations != null && !visitedLocations.Contains(loc)) continue;

            var rows = kv.Value
                .Select(r => new InstanceActivityPlayerRow
                {
                    Id = r.Id,
                    Location = string.IsNullOrWhiteSpace(r.Location) ? loc : r.Location,
                    UserId = r.UserId,
                    DisplayName = string.IsNullOrWhiteSpace(r.DisplayName) ? r.UserId : r.DisplayName,
                    JoinTime = r.JoinTime,
                    LeaveTime = r.LeaveTime >= r.JoinTime ? r.LeaveTime : r.JoinTime.AddSeconds(1),
                    DurationMs = Math.Max(1000L, r.DurationMs > 0 ? r.DurationMs : (long)(r.LeaveTime - r.JoinTime).TotalMilliseconds),
                    IsFriend = !string.IsNullOrWhiteSpace(r.UserId) && friendUserIds.Contains(r.UserId) && !IsSelfRow(r),
                    IsFavorite = !string.IsNullOrWhiteSpace(r.UserId) && favoriteFriendIds.Contains(r.UserId) && !IsSelfRow(r),
                    CreatedAtIso = r.CreatedAtIso
                })
                .OrderBy(r => r.JoinTime)
                .ThenBy(r => r.LeaveTime)
                .ToList();

            var clusters = new List<List<InstanceActivityPlayerRow>>();
            var currentCluster = new List<InstanceActivityPlayerRow>();
            DateTimeOffset maxLeave = DateTimeOffset.MinValue;

            foreach (InstanceActivityPlayerRow row in rows)
            {
                if (currentCluster.Count == 0)
                {
                    currentCluster.Add(row);
                    maxLeave = row.LeaveTime;
                }
                else if (row.JoinTime <= maxLeave.AddSeconds(2))
                {
                    currentCluster.Add(row);
                    if (row.LeaveTime > maxLeave) maxLeave = row.LeaveTime;
                }
                else
                {
                    clusters.Add(currentCluster);
                    currentCluster = new List<InstanceActivityPlayerRow> { row };
                    maxLeave = row.LeaveTime;
                }
            }
            if (currentCluster.Count > 0) clusters.Add(currentCluster);

            var parsedLoc = VrchatLocationParser.ParseLocation(loc);
            string worldId = parsedLoc.WorldId ?? string.Empty;
            string worldName = ResolveTitle(loc);

            foreach (List<InstanceActivityPlayerRow> cluster in clusters)
            {
                SortClusterPlayersWithThreeSecondStaircase(cluster);

                // Cover all self entries inside the cluster (handles bridged re-entry when an AFK player stays between visits)
                var selfEntries = cluster.Where(IsSelfRow).ToList();
                DateTimeOffset startTime = selfEntries.Count > 0 ? selfEntries.Min(x => x.JoinTime) : cluster.Min(x => x.JoinTime);
                DateTimeOffset endTime = selfEntries.Count > 0 ? selfEntries.Max(x => x.LeaveTime) : cluster.Max(x => x.LeaveTime);
                if (endTime <= startTime) endTime = startTime.AddSeconds(1);

                var uniqueKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool hasFriend = false;
                foreach (InstanceActivityPlayerRow item in cluster)
                {
                    string key = !string.IsNullOrWhiteSpace(item.UserId) ? item.UserId : item.DisplayName;
                    if (!string.IsNullOrWhiteSpace(key)) uniqueKeys.Add(key);
                    if (item.IsFriend || item.IsFavorite) hasFriend = true;
                }

                string sessionKey = $"{loc}|{startTime.ToUnixTimeMilliseconds()}";
                detailGroups.Add(new InstanceActivityDetailGroup
                {
                    SessionKey = sessionKey,
                    Location = loc,
                    WorldId = worldId,
                    WorldName = worldName,
                    StartTime = startTime,
                    EndTime = endTime,
                    Rows = cluster,
                    UniquePlayerCount = Math.Max(1, uniqueKeys.Count),
                    HasFriend = hasFriend
                });
            }
        }

        detailGroups.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));

        // Build currentUser slices in chronological order
        var slices = new List<ActivitySliceItem>();
        var orderedSelfRows = fetchResult.CurrentUserRows
            .Where(r => !string.IsNullOrWhiteSpace(r.Location))
            .OrderBy(r => r.JoinTime)
            .ThenBy(r => r.LeaveTime)
            .ToList();

        foreach (InstanceActivityPlayerRow selfRow in orderedSelfRows)
        {
            var parsed = VrchatLocationParser.ParseLocation(selfRow.Location);
            string wid = parsed.WorldId ?? string.Empty;
            DateTimeOffset selfEnd = selfRow.LeaveTime >= selfRow.JoinTime ? selfRow.LeaveTime : selfRow.JoinTime.AddSeconds(1);

            // Match by overlapping [StartTime, EndTime] window (with 5s tolerance) so bridged re-entries match their detail cluster cleanly
            InstanceActivityDetailGroup? matchedDetail = detailGroups.FirstOrDefault(g =>
                string.Equals(g.Location, selfRow.Location, StringComparison.Ordinal) &&
                selfRow.JoinTime <= g.EndTime.AddSeconds(5) &&
                selfEnd >= g.StartTime.AddSeconds(-5));

            slices.Add(new ActivitySliceItem
            {
                Id = selfRow.Id,
                WorldId = wid,
                WorldName = ResolveTitle(selfRow.Location),
                Location = selfRow.Location,
                StartTime = selfRow.JoinTime,
                EndTime = selfEnd,
                DurationMs = Math.Max(1000L, selfRow.DurationMs),
                SessionKey = matchedDetail?.SessionKey ?? $"{selfRow.Location}|{selfRow.JoinTime.ToUnixTimeMilliseconds()}"
            });
        }

        // Fallback: if backend returned detailGroups but currentUserData was empty (e.g. userId mismatch),
        // synthesize slices from detailGroups so the user still sees their recorded activity cleanly.
        if (slices.Count == 0 && detailGroups.Count > 0)
        {
            foreach (InstanceActivityDetailGroup g in detailGroups)
            {
                slices.Add(new ActivitySliceItem
                {
                    WorldId = g.WorldId,
                    WorldName = g.WorldName,
                    Location = g.Location,
                    StartTime = g.StartTime,
                    EndTime = g.EndTime,
                    DurationMs = Math.Max(1000L, (long)(g.EndTime - g.StartTime).TotalMilliseconds),
                    SessionKey = g.SessionKey
                });
            }
        }

        return (slices, detailGroups);
    }

    public static bool IsInstanceActivityDetailFiltered(
        InstanceActivityDetailGroup? group,
        bool isSoloInstanceVisible,
        bool isNoFriendInstanceVisible)
    {
        if (group == null) return false;
        if (!isSoloInstanceVisible && group.IsSolo) return true;
        if (!isNoFriendInstanceVisible && !group.IsSolo && !group.HasFriend) return true;
        return false;
    }

    public static DateTimeOffset? ResolveLatestRecordedDateBeforeOrOn(
        IReadOnlyCollection<string> recordedDateKeys,
        DateTimeOffset todayLocal,
        TimeZoneInfo? localTimeZone = null)
    {
        if (recordedDateKeys == null || recordedDateKeys.Count == 0) return null;
        TimeZoneInfo tz = localTimeZone ?? TimeZoneInfo.Local;
        string todayKey = TimeZoneInfo.ConvertTime(todayLocal, tz).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string? latest = recordedDateKeys
            .Where(d => !string.IsNullOrWhiteSpace(d) && string.CompareOrdinal(d, todayKey) <= 0)
            .OrderBy(d => d, StringComparer.Ordinal)
            .LastOrDefault();
        if (string.IsNullOrWhiteSpace(latest)) return null;
        if (DateTime.TryParseExact(latest, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
        {
            return CreateLocalDateNoon(dt.Year, dt.Month, dt.Day, tz);
        }
        return null;
    }

    public static (bool PrevDisabled, bool NextDisabled) ComputeActivityDateNavButtonStates(
        IReadOnlyCollection<string> recordedDateKeys,
        DateTimeOffset selectedLocalDate,
        bool hasConfirmedEmptyDates = false,
        TimeZoneInfo? localTimeZone = null)
    {
        TimeZoneInfo tz = localTimeZone ?? TimeZoneInfo.Local;
        DateTimeOffset localSelected = TimeZoneInfo.ConvertTime(selectedLocalDate, tz);
        if (recordedDateKeys == null || recordedDateKeys.Count == 0)
        {
            if (hasConfirmedEmptyDates) return (true, true);
            DateTime todayDate = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).Date;
            return (false, localSelected.Date >= todayDate);
        }
        var sortedDesc = recordedDateKeys
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(d => d, StringComparer.Ordinal)
            .ToList();
        if (sortedDesc.Count == 0) return (true, true);

        string curKey = localSelected.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        bool nextDisabled = string.CompareOrdinal(curKey, sortedDesc[0]) >= 0;
        bool prevDisabled = string.CompareOrdinal(curKey, sortedDesc[^1]) <= 0;
        return (prevDisabled, nextDisabled);
    }

    public static DateTimeOffset? NavigateActivityRecordedDate(
        IReadOnlyCollection<string> recordedDateKeys,
        DateTimeOffset selectedLocalDate,
        bool isNext,
        bool hasConfirmedEmptyDates = false,
        TimeZoneInfo? localTimeZone = null)
    {
        TimeZoneInfo tz = localTimeZone ?? TimeZoneInfo.Local;
        DateTimeOffset localSelected = TimeZoneInfo.ConvertTime(selectedLocalDate, tz);
        if (recordedDateKeys == null || recordedDateKeys.Count == 0)
        {
            if (hasConfirmedEmptyDates) return null;
            DateTime nextDate = localSelected.Date.AddDays(isNext ? 1 : -1);
            DateTime todayDate = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).Date;
            if (isNext && nextDate > todayDate) return null;
            return CreateLocalDateNoon(nextDate.Year, nextDate.Month, nextDate.Day, tz);
        }
        var sortedDesc = recordedDateKeys
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(d => d, StringComparer.Ordinal)
            .ToList();
        if (sortedDesc.Count == 0) return null;

        string curKey = localSelected.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        int idx = sortedDesc.FindIndex(d => string.Equals(d, curKey, StringComparison.Ordinal));
        string? targetKey = null;

        if (idx == -1)
        {
            targetKey = isNext
                ? sortedDesc.LastOrDefault(d => string.CompareOrdinal(d, curKey) > 0) ?? sortedDesc[0]
                : sortedDesc.FirstOrDefault(d => string.CompareOrdinal(d, curKey) < 0) ?? sortedDesc[^1];
        }
        else
        {
            int nextIdx = isNext ? idx - 1 : idx + 1;
            if (nextIdx >= 0 && nextIdx < sortedDesc.Count)
            {
                targetKey = sortedDesc[nextIdx];
            }
        }

        if (string.IsNullOrWhiteSpace(targetKey) ||
            !DateTime.TryParseExact(targetKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
        {
            return null;
        }
        return CreateLocalDateNoon(dt.Year, dt.Month, dt.Day, tz);
    }

    public static List<CalendarDayCellItem> BuildActivityCalendarCells(
        int year,
        int month,
        IReadOnlySet<string> recordedDateKeys,
        string selectedDateKey,
        bool hasConfirmedEmptyDates = false)
    {
        var cells = new List<CalendarDayCellItem>();
        int safeYear = Math.Clamp(year, 2000, 2100);
        int safeMonth = Math.Clamp(month, 1, 12);
        DateTime firstDay = new DateTime(safeYear, safeMonth, 1);
        int offset = ((int)firstDay.DayOfWeek + 6) % 7; // Monday-first
        for (int i = 0; i < offset; i++)
        {
            cells.Add(new CalendarDayCellItem { IsPlaceholder = true });
        }
        int daysInMonth = DateTime.DaysInMonth(safeYear, safeMonth);
        DateTime todayLocal = DateTime.Now.Date;
        for (int d = 1; d <= daysInMonth; d++)
        {
            DateTime cur = new DateTime(safeYear, safeMonth, d);
            string key = cur.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            bool recorded = recordedDateKeys.Count == 0
                ? (!hasConfirmedEmptyDates && cur <= todayLocal)
                : (cur <= todayLocal && recordedDateKeys.Contains(key));
            cells.Add(new CalendarDayCellItem
            {
                DateKey = key,
                DayText = d.ToString(CultureInfo.InvariantCulture),
                IsPlaceholder = false,
                IsRecorded = recorded,
                IsSelected = string.Equals(key, selectedDateKey, StringComparison.Ordinal)
            });
        }
        return cells;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1:1 Web PlayerList Sorting & Metadata Helpers (`PlayerList/columns.jsx`)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 1:1 port of Web `userTransforms.js` `computeUserPlatform`:
    /// ignores empty / "offline" / "web" real-time platform privacy placeholders and falls back to `last_platform`
    /// (for live in-room PlayerList display only; never used for offline sidebar status).
    /// </summary>
    public static string ResolveActiveInstancePlatformRaw(string? platform, string? lastPlatform)
    {
        static bool IsLiveGamePlatform(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string clean = raw.Trim();
            return !string.Equals(clean, "offline", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(clean, "web", StringComparison.OrdinalIgnoreCase);
        }

        if (IsLiveGamePlatform(platform)) return platform!.Trim();
        if (IsLiveGamePlatform(lastPlatform)) return lastPlatform!.Trim();
        return string.Empty;
    }

    public static int ComputePlayerIconWeight(InstancePlayerItem? item)
    {
        if (item == null) return 0;
        int score = 0;
        if (item.IsMaster) score += 1000;
        if (item.IsModerator) score += 500;
        if (item.IsFavorite) score += 250;
        if (item.IsFriend) score += 200;
        if (item.IsBlocked) score -= 100;
        if (item.IsMuted) score -= 50;
        if (item.AgeVerified) score += 5;
        return score;
    }

    public static List<InstancePlayerItem> SortInstancePlayers(
        IEnumerable<InstancePlayerItem> players,
        string sortColumn,
        bool descending)
    {
        var list = players.ToList();
        string col = (sortColumn ?? "timer").Trim().ToLowerInvariant();
        IOrderedEnumerable<InstancePlayerItem> ordered = col switch
        {
            "displayname" => descending
                ? list.OrderByDescending(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                : list.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase),
            "rank" => descending
                ? list.OrderByDescending(p => p.TrustSortNum).ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                : list.OrderBy(p => p.TrustSortNum).ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase),
            "icon" => descending
                ? list.OrderByDescending(ComputePlayerIconWeight).ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                : list.OrderBy(ComputePlayerIconWeight).ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase),
            // Timer duration = now - JoinedAtUtcMs: descending (longest stay first) => smallest JoinedAtUtcMs first!
            _ => descending
                ? list.OrderBy(p => p.JoinedAtUtcMs == 0 ? long.MaxValue : p.JoinedAtUtcMs).ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                : list.OrderByDescending(p => p.JoinedAtUtcMs).ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
        };
        return ordered.ToList();
    }

    public static string FormatWorldLongTimestamp(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "—";
        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset dto))
        {
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        return iso.Trim();
    }

    // =========================================================================
    // 1:1 Web `chatTranslatorUtils.js` & `TranslationApiDialog.vue` Helpers
    // =========================================================================

    public const int VrcOscMaxChars = 144;
    public const int VrcOscMaxLines = 9;
    public const int DefaultOscSendPort = 9000;
    public const int DefaultOscListenPort = 9002;
    public const string DefaultCloudflareAiModel = "@cf/zai-org/glm-4.7-flash";
    public const string DefaultOpenAiEndpoint = "https://api.openai.com/v1/chat/completions";

    public sealed record ChatTranslatorLanguageOption(string Code, string Label, string EnglishName);

    public sealed record CloudflareAiPresetOption(
        string Id,
        string LabelZh,
        string QuotaDetailZh,
        double NeuronsPerMsg,
        bool IsPaid);

    public sealed record OscChatboxSanitizeResult(string Text, int CharCount, int LineCount, bool Truncated);

    public static readonly IReadOnlyList<ChatTranslatorLanguageOption> ChatTranslatorLanguages = new[]
    {
        new ChatTranslatorLanguageOption("zh-CN", "简体中文", "Simplified Chinese"),
        new ChatTranslatorLanguageOption("zh-TW", "繁體中文", "Traditional Chinese"),
        new ChatTranslatorLanguageOption("en", "English", "English"),
        new ChatTranslatorLanguageOption("ja", "日本語", "Japanese"),
        new ChatTranslatorLanguageOption("ko", "한국어", "Korean"),
        new ChatTranslatorLanguageOption("ru", "Русский", "Russian"),
        new ChatTranslatorLanguageOption("es", "Español", "Spanish"),
        new ChatTranslatorLanguageOption("fr", "Français", "French"),
        new ChatTranslatorLanguageOption("de", "Deutsch", "German"),
        new ChatTranslatorLanguageOption("pt", "Português", "Portuguese"),
        new ChatTranslatorLanguageOption("th", "ภาษาไทย", "Thai"),
        new ChatTranslatorLanguageOption("vi", "Tiếng Việt", "Vietnamese"),
        new ChatTranslatorLanguageOption("id", "Bahasa Indonesia", "Indonesian")
    };

    public static readonly IReadOnlyList<ChatTranslatorLanguageOption> BioLanguageOptions = new[]
    {
        new ChatTranslatorLanguageOption("zh-CN", "简体中文", "Simplified Chinese"),
        new ChatTranslatorLanguageOption("zh-TW", "繁體中文", "Traditional Chinese"),
        new ChatTranslatorLanguageOption("en", "English", "English"),
        new ChatTranslatorLanguageOption("ja", "日本語", "Japanese"),
        new ChatTranslatorLanguageOption("ko", "한국어", "Korean"),
        new ChatTranslatorLanguageOption("ru", "Русский", "Russian"),
        new ChatTranslatorLanguageOption("es", "Español", "Spanish"),
        new ChatTranslatorLanguageOption("fr", "Français", "French"),
        new ChatTranslatorLanguageOption("de", "Deutsch", "German"),
        new ChatTranslatorLanguageOption("pt", "Português", "Portuguese"),
        new ChatTranslatorLanguageOption("th", "ภาษาไทย", "Thai"),
        new ChatTranslatorLanguageOption("vi", "Tiếng Việt", "Vietnamese"),
        new ChatTranslatorLanguageOption("id", "Bahasa Indonesia", "Indonesian"),
        new ChatTranslatorLanguageOption("it", "Italiano", "Italian"),
        new ChatTranslatorLanguageOption("pl", "Polski", "Polish"),
        new ChatTranslatorLanguageOption("nl", "Nederlands", "Dutch"),
        new ChatTranslatorLanguageOption("cs", "Čeština", "Czech"),
        new ChatTranslatorLanguageOption("hu", "Magyar", "Hungarian")
    };

    public static readonly IReadOnlyList<CloudflareAiPresetOption> CloudflareAiTranslationPresets = new[]
    {
        new CloudflareAiPresetOption(
            "@cf/zai-org/glm-4.7-flash",
            "GLM-4.7-Flash（免费推荐 · ~63万 tok / 约 6,000 句/天）",
            "免费 10,000 Neurons/天：约 63 万 tok → 约 6,000 句/天（输入 5.5k / 输出 36.4k Neurons 每百万 tok）",
            1.66,
            false),
        new CloudflareAiPresetOption(
            "@cf/meta/llama-3.1-8b-instruct-fp8-fast",
            "Llama 3.1 8B FP8 Fast（免费 · ~69万 tok / 约 6,600 句/天）",
            "免费 10,000 Neurons/天：约 69 万 tok → 约 6,600 句/天（输入 4.1k / 输出 34.9k Neurons 每百万 tok）",
            1.51,
            false),
        new CloudflareAiPresetOption(
            "@cf/meta/llama-3.2-3b-instruct",
            "Llama 3.2 3B（免费极速 · ~75万 tok / 约 7,200 句/天）",
            "免费 10,000 Neurons/天：约 75 万 tok → 约 7,200 句/天（输入 4.6k / 输出 30.5k Neurons 每百万 tok）",
            1.39,
            false),
        new CloudflareAiPresetOption(
            "@cf/meta/m2m100-1.2b",
            "Meta M2M100 1.2B（免费直译 · ~32万 tok / 约 5,300 句/天）",
            "免费 10,000 Neurons/天：约 32 万 tok → 约 5,300 句/天（无需提示词，输入/输出各 31.1k Neurons 每百万 tok）",
            1.86,
            false),
        new CloudflareAiPresetOption(
            "@cf/zai-org/glm-5.3-flash",
            "GLM-5.3-Flash（需付费 · ~41万 tok / 约 3,900 句）",
            "需 Workers Paid / 预充额度（$0.15 输入 / $0.50 输出每百万 tok）：每 10k Neurons 约 41 万 tok → 约 3,900 句；每 $1 约 375 万 tok → 约 35,700 句",
            2.55,
            true),
        new CloudflareAiPresetOption(
            "@cf/deepseek-ai/deepseek-v4.1-flash-1017",
            "DeepSeek-V4.1-Flash-1017（需付费 · ~18万 tok / 约 1,700 句）",
            "需 Workers Paid / 预充额度（$0.30 输入 / $1.20 输出每百万 tok，已关思考）：每 10k Neurons 约 18 万 tok → 约 1,700 句；每 $1 约 167 万 tok → 约 15,800 句",
            5.73,
            true)
    };

    public static string GetChatLanguageLabel(string? code, string autoLabel = "自动检测")
    {
        if (string.IsNullOrWhiteSpace(code) || string.Equals(code.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            return autoLabel;
        string c = code.Trim();
        foreach (var lang in ChatTranslatorLanguages)
        {
            if (string.Equals(lang.Code, c, StringComparison.OrdinalIgnoreCase)) return lang.Label;
        }
        return c;
    }

    public static string GetChatLanguageEnglishName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || string.Equals(code.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            return "the detected source language";
        string c = code.Trim();
        foreach (var lang in ChatTranslatorLanguages)
        {
            if (string.Equals(lang.Code, c, StringComparison.OrdinalIgnoreCase)) return lang.EnglishName;
        }
        return c;
    }

    public static string NormalizeChatDisplayMode(string? mode)
    {
        return (mode ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "translated_only" => "translated_only",
            "translated_and_source" or "both" => "translated_and_source",
            "source_and_translated" or "source_first" => "source_and_translated",
            "source_only" => "source_only",
            _ => "translated_and_source"
        };
    }

    public static int NormalizeOscPort(int raw, int fallback = DefaultOscSendPort) =>
        raw is >= 1024 and <= 65535 ? raw : fallback;

    public static int ParseOscPortString(string? raw, int fallback = DefaultOscSendPort)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
               parsed is >= 1024 and <= 65535
            ? parsed
            : fallback;
    }

    public static bool HasOscPortConflict(bool listenEnabled, bool forwardToVrchat, int listenPort, int sendPort) =>
        listenEnabled &&
        forwardToVrchat &&
        NormalizeOscPort(listenPort, DefaultOscListenPort) == NormalizeOscPort(sendPort, DefaultOscSendPort);

    /// <summary>
    /// 1:1 Web `sanitizeOscChatboxText`: strips unsafe control chars (preserving newlines),
    /// clamps to 9 lines and 144 Unicode scalar values (runes).
    /// </summary>
    public static OscChatboxSanitizeResult SanitizeOscChatboxText(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return new OscChatboxSanitizeResult(string.Empty, 0, 0, false);
        }
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (ch == '\r')
            {
                if (i + 1 < raw.Length && raw[i + 1] == '\n') i++;
                sb.Append('\n');
                continue;
            }
            if ((ch >= '\x00' && ch <= '\x08') || ch == '\x0B' || ch == '\x0C' || (ch >= '\x0E' && ch <= '\x1F') || ch == '\x7F')
            {
                continue;
            }
            sb.Append(ch);
        }
        string cleaned = sb.ToString().Trim();
        if (string.IsNullOrEmpty(cleaned))
        {
            return new OscChatboxSanitizeResult(string.Empty, 0, 0, false);
        }

        string[] rawLines = cleaned.Split('\n');
        bool truncated = rawLines.Length > VrcOscMaxLines;
        string bounded = truncated ? string.Join('\n', rawLines.Take(VrcOscMaxLines)) : cleaned;

        var runes = bounded.EnumerateRunes().ToList();
        if (runes.Count > VrcOscMaxChars)
        {
            truncated = true;
            var runeSb = new StringBuilder(VrcOscMaxChars * 2);
            for (int i = 0; i < VrcOscMaxChars; i++)
            {
                runeSb.Append(runes[i].ToString());
            }
            bounded = runeSb.ToString().Trim();
        }

        int finalChars = bounded.EnumerateRunes().Count();
        int finalLines = string.IsNullOrEmpty(bounded) ? 0 : bounded.Split('\n').Length;
        return new OscChatboxSanitizeResult(bounded, finalChars, finalLines, truncated);
    }

    /// <summary>
    /// 1:1 Web `composeOscChatboxPayload`: formats outgoing `/chatbox/input` text per selected displayMode.
    /// </summary>
    public static OscChatboxSanitizeResult ComposeOscChatboxPayload(string? sourceText, string? translatedText, string? displayMode)
    {
        string src = (sourceText ?? string.Empty).Trim();
        string dst = (translatedText ?? string.Empty).Trim();
        string norm = NormalizeChatDisplayMode(displayMode);
        string combined = norm switch
        {
            "source_only" => src,
            "translated_and_source" => !string.IsNullOrEmpty(dst) && !string.IsNullOrEmpty(src) && !string.Equals(dst, src, StringComparison.Ordinal)
                ? $"{dst}\n({src})"
                : (!string.IsNullOrEmpty(dst) ? dst : src),
            "source_and_translated" => !string.IsNullOrEmpty(dst) && !string.IsNullOrEmpty(src) && !string.Equals(dst, src, StringComparison.Ordinal)
                ? $"{src}\n({dst})"
                : (!string.IsNullOrEmpty(dst) ? dst : src),
            _ => !string.IsNullOrEmpty(dst) ? dst : src
        };
        return SanitizeOscChatboxText(combined);
    }

    public static string BuildChatTranslationPrompt(string? sourceLang, string? targetLang, string? customPrompt = null)
    {
        if (!string.IsNullOrWhiteSpace(customPrompt))
        {
            return customPrompt.Trim();
        }
        string targetName = GetChatLanguageEnglishName(targetLang);
        string fromClause = !string.IsNullOrWhiteSpace(sourceLang) &&
                            !string.Equals(sourceLang.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
            ? $"from {GetChatLanguageEnglishName(sourceLang)} "
            : string.Empty;
        return $"You are a concise VRChat chatbox translator. Translate the user message {fromClause}into natural {targetName}. Keep it brief (under 144 characters when possible), preserve tone/emoji, and return only the translated text with no quotes or explanation.";
    }

    /// <summary>
    /// Validates that a user-supplied translation endpoint is a public `https://` URL
    /// (blocking plaintext `http://`, userinfo, localhost, `.local`/`.internal`, and private/loopback/link-local IPs),
    /// matching Cloud Worker `vrcProxy.ts:isConfiguredPublicTranslationUrl` SSRF boundary.
    /// </summary>
    public static bool IsValidPublicHttpsUrl(string? rawUrl)
    {
        string raw = (rawUrl ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw)) return false;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        string host = (uri.DnsSafeHost ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host)) return false;
        if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) ||
            host.EndsWith(".local", StringComparison.Ordinal) || host.EndsWith(".internal", StringComparison.Ordinal))
        {
            return false;
        }
        if (System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (System.Net.IPAddress.IsLoopback(ip)) return false;
            byte[] b = ip.GetAddressBytes();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && b.Length == 4)
            {
                if (b[0] == 0 || b[0] == 10 || b[0] == 127) return false;
                if (b[0] == 169 && b[1] == 254) return false; // Link-local / cloud metadata
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false; // RFC1918
                if (b[0] == 192 && b[1] == 168) return false; // RFC1918
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false; // CGNAT
                if (b[0] >= 224) return false; // Multicast / reserved
            }
            else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && b.Length == 16)
            {
                if (ip.Equals(System.Net.IPAddress.IPv6Any) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
                    return false;
                if ((b[0] & 0xFE) == 0xFC) return false; // ULA fc00::/7
            }
        }
        return true;
    }

    /// <summary>
    /// 1:1 Web `advanced.js:fetchAvailableModels` URL resolver turning `/chat/completions` into `/models`.
    /// Rejects non-HTTPS or private/loopback endpoints by returning an empty string.
    /// </summary>
    public static string ResolveOpenAiModelsUrl(string? baseEndpoint)
    {
        if (!IsValidPublicHttpsUrl(baseEndpoint)) return string.Empty;
        Uri uri = new(baseEndpoint!.Trim());
        string basePath = uri.AbsolutePath.TrimEnd('/');
        string nextPath = basePath.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? basePath[..^"/chat/completions".Length] + "/models"
            : basePath.EndsWith("/models", StringComparison.OrdinalIgnoreCase)
                ? basePath
                : basePath + "/models";
        var ub = new UriBuilder(uri)
        {
            Path = nextPath,
            Query = string.Empty,
            Fragment = string.Empty
        };
        if (ub.Port == 443) ub.Port = -1;
        return ub.Uri.ToString();
    }

    public static double ResolveCloudflareNeuronsPerMsg(string? modelId)
    {
        string m = (modelId ?? string.Empty).Trim();
        foreach (var preset in CloudflareAiTranslationPresets)
        {
            if (string.Equals(preset.Id, m, StringComparison.OrdinalIgnoreCase))
                return preset.NeuronsPerMsg;
        }
        return 1.66;
    }

    public static string FormatWorkersAiNeurons(double value)
    {
        double v = double.IsFinite(value) && value > 0 ? value : 0;
        if (Math.Abs(v - Math.Round(v)) < 0.05)
        {
            return ((long)Math.Round(v)).ToString("N0", CultureInfo.InvariantCulture);
        }
        return v.ToString("N1", CultureInfo.InvariantCulture);
    }

    public static string FormatChatDateTimeShort(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return string.Empty;
        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset dto))
        {
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        return iso.Trim();
    }
}
