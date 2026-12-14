using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCX.Agent.Core;
using VRCX.Desktop.Models;
using VRCX.Desktop.Shared;
using static VRCX.Desktop.Models.GalleryHistory;

namespace VRCX.Desktop.Services;

internal sealed record GalleryFeed(List<JObject> Rows, bool More = true, bool Incomplete = false,
    string Cursor = "", string Skip = "");

internal sealed record GalleryPages(GalleryFeed Logs, GalleryFeed Photos, GalleryFeed Changes)
{
    public bool More => Logs.More || Photos.More || Changes.More;
    public bool Incomplete => Logs.Incomplete || Photos.Incomplete || Changes.Incomplete;
}

public sealed partial class CloudWorkerClient
{
    internal async Task<GalleryMarks> GalleryMarksAsync(DesktopConfig cfg, string owner, CancellationToken ct)
    {
        var data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/bootstrap?part=storage", ct: ct);
        return new GalleryMarks(data?["storage"], owner);
    }

    internal Task<JToken?> WriteGalleryMarkAsync(DesktopConfig cfg, string owner, string key, JToken? value,
        CancellationToken ct) => CloudRequestAsync(cfg, HttpMethod.Put, "/api/config/bundle", new
        {
            bundleKey = "vrcx_storage",
            patch = new Dictionary<string,string?> { ["timeGallery:" + owner + ":" + key] = value?.ToString(Formatting.None) }
        }, ct);

    internal async Task<byte[]> GalleryMediaAsync(DesktopConfig cfg, string id, CancellationToken ct)
    {
        if (id is "" or "." or ".." || !HmacSigner.TryNormalizeCloudUrl(cfg.CloudUrl, out var root))
            throw new InvalidDataException();
        using var response = await SendCloudHttpAsync(GetCloudHttp(cfg), cfg, HttpMethod.Get,
            root + "/api/media/screenshots/" + Uri.EscapeDataString(id) + "?proxy=1", null,
            includeSyncKey: cfg.EffectiveCloudAuthMode != DesktopCloudAuthModes.Passcode, ct, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType?.StartsWith("image/") != true)
            throw new InvalidDataException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        await response.Content.LoadIntoBufferAsync(32 * 1024 * 1024, timeout.Token);
        return await response.Content.ReadAsByteArrayAsync(timeout.Token);
    }

    internal async Task<GalleryPages> GalleryPagesAsync(DesktopConfig cfg, GalleryPages? previous, CancellationToken ct)
    {
        // Stage fresh lists so a failure on any feed cannot advance the other two cursors.
        var logs = await Read("logs", previous?.Logs);
        var photos = await Read("photos", previous?.Photos);
        var changes = await Read("changes", previous?.Changes);
        return new(logs, photos, changes);

        async Task<GalleryFeed> Read(string feed, GalleryFeed? last)
        {
            if (last is { More: false }) return last;
            bool photo = feed == "photos", history = feed == "changes";
            int limit = feed == "logs" ? 100 : 200;
            var items = new List<JObject>(last?.Rows ?? []);
            string cursor = last?.Cursor ?? "", skip = last?.Skip ?? "";
            static string Key(JObject r) => string.Join('|', Timestamp(r), Field(r,"type"), Field(r,"userId","user_id"),
                Field(r,"displayName","display_name"), Field(r,"previousDisplayName","previous_display_name"));
            var seen = history ? items.Select(Key).ToHashSet() : null;
            for (int page = 0; page < 8; page++)
            {
                ct.ThrowIfCancellationRequested();
                string before = Uri.EscapeDataString(cursor);
                JToken? data;
                if (history)
                {
                    var url = "/api/friend-log/history?limit=200&includeDeferred=1" +
                        (cursor == "" ? "" : "&beforeCreatedAt=" + before + "&beforeInclusive=1") +
                        (skip == "" ? "" : "&skipChunks=" + Uri.EscapeDataString(skip));
                    data = await CloudRequestAsync(cfg, HttpMethod.Get, url, ct: ct, rawEnvelope: true);
                }
                else if (photo)
                    data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/screenshots?limit=200" +
                        (cursor == "" ? "" : "&before=" + before + "&beforeId=" + Uri.EscapeDataString(Field(items[^1],"id"))), ct: ct);
                else
                    data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/gamelog/query", new
                    {
                        types = new[] { "Location", "OnPlayerJoined", "OnPlayerLeft" }, limit,
                        beforeCreatedAt = cursor == "" ? null : cursor, beforeInclusive = cursor != ""
                    }, ct);
                if ((history ? data?["data"] : data) is not JArray rows || rows.Any(r => r is not JObject))
                    throw new InvalidDataException("历史记录格式无效");
                var batch = rows.Cast<JObject>().ToList();
                if (history)
                {
                    foreach (var row in batch.Concat((data?["deferredRows"] as JArray ?? []).OfType<JObject>()))
                        if (seen!.Add(Key(row))) items.Add(row);
                    bool truncated = data?["truncated"]?.Value<bool>() == true;
                    if (!truncated && batch.Count < limit) return new(items, false);
                    string next = truncated ? (string?)data?["nextCursor"] ?? "" : Timestamp(batch[^1]);
                    string chunks = string.Join(",", (data?["nextSkipChunks"] as JArray ?? []).Select(x => x.ToString()));
                    if (next == "" || string.CompareOrdinal(next,cursor) >= 0 && cursor != "" &&
                        !chunks.Split(',').Except(skip.Split(',')).Any(s => s != "")) return new(items, false, true);
                    (cursor,skip) = (next,chunks);
                }
                else
                {
                    string oldId = items.Count == 0 ? "" : Field(items[^1],"id");
                    if (!photo && cursor != "" && batch.Any(r => Timestamp(r) == cursor))
                        while (items.Count > 0 && Timestamp(items[^1]) == cursor) items.RemoveAt(items.Count-1);
                    items.AddRange(batch);
                    if (batch.Count < limit) return new(items, false);
                    string next = photo ? Field(batch[^1],"taken_at","takenAt") : Timestamp(batch[^1]);
                    // Widen a dense inclusive boundary once, without skipping any same-time events.
                    if (!photo && next == cursor && cursor != "" && limit == 100)
                    {
                        limit = 200;
                        continue;
                    }
                    if (next == "" || (photo ? Field(batch[^1],"id") == oldId : next == cursor)) return new(items,false,true);
                    if (!photo) limit = 100;
                    cursor = next;
                }
            }
            return new(items, true, false, cursor, skip);
        }
    }
}
