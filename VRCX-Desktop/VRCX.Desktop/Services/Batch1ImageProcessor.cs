using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Newtonsoft.Json;
using VRCX.Desktop.Models;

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
}
