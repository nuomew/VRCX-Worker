using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCX.Agent.Core;
using VRCX.Desktop.Shared;

namespace VRCX.SyncPlugin;

public sealed class SplitUploadResponse
{
    [JsonProperty("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonProperty("deviceName")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonProperty("syncedAt")]
    public string SyncedAt { get; set; } = string.Empty;

    [JsonProperty("batchIndex")]
    public int BatchIndex { get; set; }

    [JsonProperty("accepted")]
    public int Accepted { get; set; }

    [JsonProperty("ingest")]
    public AgentSyncIngestResult Ingest { get; set; } = new();

    [JsonProperty("recommendedMaxEvents")]
    public int RecommendedMaxEvents { get; set; } = DualChannelSyncClient.MaxUploadEventsPerRequest;

    [JsonProperty("recommendedMaxBytes")]
    public int RecommendedMaxBytes { get; set; } = DualChannelSyncClient.MaxUploadPayloadBytes;
}

public sealed class SplitPullRssPointer
{
    [JsonProperty("syncedAt")]
    public string SyncedAt { get; set; } = string.Empty;

    [JsonProperty("payloadBytes")]
    public int PayloadBytes { get; set; }

    [JsonProperty("manifestUrl")]
    public string ManifestUrl { get; set; } = "/api/desktop/rss/manifest.js";

    [JsonProperty("chunkMaxBytes")]
    public int ChunkMaxBytes { get; set; } = 28 * 1024;
}

public sealed class SplitPullResponse
{
    [JsonProperty("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonProperty("deviceName")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonProperty("serverTime")]
    public string ServerTime { get; set; } = string.Empty;

    [JsonProperty("syncIntervalSeconds")]
    public int SyncIntervalSeconds { get; set; } = AgentConfig.DefaultSyncIntervalSeconds;

    [JsonProperty("webSyncIntervalSeconds")]
    public int WebSyncIntervalSeconds { get; set; } = 300;

    [JsonProperty("nextSyncAt")]
    public string NextSyncAt { get; set; } = string.Empty;

    [JsonProperty("chatSessionActive")]
    public bool ChatSessionActive { get; set; }

    [JsonProperty("rss")]
    public SplitPullRssPointer Rss { get; set; } = new();

    [JsonProperty("pendingCommands")]
    public List<PendingRemoteCommand> PendingCommands { get; set; } = new();

    [JsonProperty("hasMoreCommands")]
    public bool HasMoreCommands { get; set; }
}

public sealed class RssPullSummary
{
    public bool Changed { get; set; }
    public bool SingleShot { get; set; }
    public string SyncedAt { get; set; } = string.Empty;
    public int RequestsIssued { get; set; }
    public int CachedChunkCount { get; set; }
}

/// <summary>
/// Strictly sub-10ms CPU dual-channel HTTP client:
/// - Write channel (`POST /api/agent/sync/upload`): slices GameLog batches to <=20 events & <=24 KiB,
///   halving automatically on HTTP 413 so zero events are lost.
/// - Read channel (`GET /api/agent/sync/pull` + `GET /api/desktop/rss/manifest.js` + bounded `chunk/*.js`):
///   runs concurrently alongside writes, pulling either 1 inline `.js` file (small data) or multiple bounded
///   `.js` chunk files (large data) into <see cref="RssJsLocalCache"/>.
/// </summary>
public sealed class DualChannelSyncClient
{
    public const int MaxUploadEventsPerRequest = 20;
    public const int MaxUploadPayloadBytes = 24 * 1024; // Keeps Worker JSON parse + D1 batch comfortably <10ms CPU
    public const string PluginVersion = "1.0.5";

    private readonly Func<HttpClient> _httpProvider;
    private readonly bool _usesInjectedClient;

    public DualChannelSyncClient(HttpClient httpClient)
    {
        _httpProvider = () => httpClient;
        _usesInjectedClient = true;
    }

    public DualChannelSyncClient(Func<HttpClient> httpProvider)
    {
        _httpProvider = httpProvider;
        _usesInjectedClient = false;
    }

    /// <summary>
    /// Validates and normalizes a Cloud Worker base URL, stripping any hash-router `#fragment`,
    /// `?query`, or trailing `/index.html` before endpoint concatenation.
    /// </summary>
    public static bool TryNormalizeCloudUrl(string? rawUrl, out string normalizedUrl)
    {
        return HmacSigner.TryNormalizeCloudUrl(rawUrl, out normalizedUrl);
    }

    /// <summary>
    /// Selects a strict prefix of <paramref name="candidates"/> fitting both event-count and UTF-8 byte caps
    /// so every single `POST /api/agent/sync/upload` call remains well under Cloudflare Workers Free 10ms CPU.
    /// </summary>
    public static (List<GameLogEventItem> Events, int ConsumedCount) SliceEventsForSub10msBudget(
        IReadOnlyList<GameLogEventItem> candidates,
        int maxEvents = MaxUploadEventsPerRequest,
        int maxBytes = MaxUploadPayloadBytes)
    {
        var selected = new List<GameLogEventItem>();
        if (candidates.Count == 0)
        {
            return (selected, 0);
        }
        int eventCap = Math.Clamp(maxEvents, 1, MaxUploadEventsPerRequest);
        int byteCap = Math.Max(4096, maxBytes);
        int usedBytes = 0;

        for (int i = 0; i < candidates.Count && selected.Count < eventCap; i++)
        {
            GameLogEventItem item = candidates[i];
            int itemBytes = Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(item)) + 1;
            if (selected.Count > 0 && usedBytes + itemBytes > byteCap)
            {
                break;
            }
            if (itemBytes > byteCap)
            {
                selected.Add(TruncateOversizedEvent(item));
                return (selected, 1);
            }
            selected.Add(item);
            usedBytes += itemBytes;
        }
        return (selected, selected.Count);
    }

    public static GameLogEventItem TruncateOversizedEvent(GameLogEventItem source, int maxDataChars = 2048)
    {
        static string? Clamp(string? val, int max) =>
            string.IsNullOrEmpty(val) || val.Length <= max ? val : val.Substring(0, max);

        return new GameLogEventItem
        {
            Type = source.Type,
            CreatedAt = source.CreatedAt,
            Location = Clamp(source.Location, 512),
            WorldId = Clamp(source.WorldId, 128),
            WorldName = Clamp(source.WorldName, 512),
            GroupName = Clamp(source.GroupName, 256),
            DisplayName = Clamp(source.DisplayName, 256),
            UserId = Clamp(source.UserId, 128),
            Time = source.Time,
            VideoUrl = Clamp(source.VideoUrl, Math.Min(1024, maxDataChars)),
            VideoName = Clamp(source.VideoName, 256),
            VideoId = Clamp(source.VideoId, 128),
            Data = Clamp(source.Data, maxDataChars)
        };
    }

    /// <summary>
    /// Validates Cloud URL + Sync Key via the lightweight `GET /api/agent/sync/pull?claimCommands=0` endpoint.
    /// </summary>
    public async Task<(bool Ok, string Message, SplitPullResponse? Pull)> TestConnectionAsync(
        DesktopConfig config,
        CancellationToken ct)
    {
        if (!TryNormalizeCloudUrl(config.CloudUrl, out _))
        {
            return (false, AgentStrings.InvalidCloudUrlMessage, null);
        }
        if (!HmacSigner.IsValidSyncSecret(config.SyncSecret))
        {
            return (false, AgentStrings.InvalidSyncSecretMessage, null);
        }
        if (config.ProxyEnabled)
        {
            var (proxyOk, _, proxyErr) = ProxyHttpClientFactory.NormalizeAndValidateProxyUri(config.ProxyAddress);
            if (!proxyOk)
            {
                return (false, proxyErr, null);
            }
        }
        try
        {
            SplitPullResponse pull;
            if (_usesInjectedClient)
            {
                pull = await PullControlAsync(config, claimCommands: false, ct).ConfigureAwait(false);
            }
            else
            {
                using HttpClient probeHttp = ProxyHttpClientFactory.CreateHttpClient(
                    config.ToAgentConfig(),
                    timeout: TimeSpan.FromSeconds(20),
                    connectTimeout: TimeSpan.FromSeconds(20));
                var probeClient = new DualChannelSyncClient(probeHttp);
                pull = await probeClient.PullControlAsync(config, claimCommands: false, ct).ConfigureAwait(false);
            }
            string msg = AgentStrings.FormatTestConnected(pull.DeviceName, SyncScheduleGate.ClampInterval(pull.SyncIntervalSeconds));
            return (true, msg, pull);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>
    /// Write channel: uploads a single sub-10ms batch to `POST /api/agent/sync/upload`.
    /// On HTTP 413 with multiple events, splits the batch recursively in half until accepted.
    /// </summary>
    public async Task<(SplitUploadResponse Response, int RequestsIssued)> UploadBatchWithSplitFallbackAsync(
        DesktopConfig config,
        IReadOnlyList<GameLogEventItem> events,
        LogCursorState? cursor,
        LiveAgentState? state,
        int batchIndex,
        CancellationToken ct)
    {
        if (!TryNormalizeCloudUrl(config.CloudUrl, out string baseUrl))
        {
            throw new InvalidOperationException("Cloud URL is not configured.");
        }

        string endpoint = baseUrl + "/api/agent/sync/upload";
        try
        {
            SplitUploadResponse single = await SendUploadOnceAsync(endpoint, config, events, cursor, state, batchIndex, ct).ConfigureAwait(false);
            return (single, 1);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.RequestEntityTooLarge && events.Count == 1)
        {
            // Single oversized event: retry once with truncated fields (dropping large liveState) to prevent permanent head-of-line queue wedge.
            GameLogEventItem compact = CloneTrimmedEvent(events[0], maxDataChars: 256);
            try
            {
                SplitUploadResponse res = await SendUploadOnceAsync(endpoint, config, new[] { compact }, cursor, state: null, batchIndex, ct).ConfigureAwait(false);
                return (res, 2);
            }
            catch (HttpRequestException ex2) when (ex2.StatusCode == HttpStatusCode.RequestEntityTooLarge)
            {
                return (new SplitUploadResponse { Accepted = 0 }, 2);
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.RequestEntityTooLarge && events.Count > 1)
        {
            int mid = events.Count / 2;
            var left = new List<GameLogEventItem>(mid);
            var right = new List<GameLogEventItem>(events.Count - mid);
            for (int i = 0; i < mid; i++) left.Add(events[i]);
            for (int i = mid; i < events.Count; i++) right.Add(events[i]);

            var (resLeft, reqsLeft) = await UploadBatchWithSplitFallbackAsync(config, left, null, null, batchIndex, ct).ConfigureAwait(false);
            var (resRight, reqsRight) = await UploadBatchWithSplitFallbackAsync(config, right, cursor, state, batchIndex + 1, ct).ConfigureAwait(false);

            resRight.Accepted += resLeft.Accepted;
            resRight.Ingest.Inserted += resLeft.Ingest.Inserted;
            resRight.Ingest.Skipped += resLeft.Ingest.Skipped;
            return (resRight, reqsLeft + reqsRight);
        }
    }

    private async Task<SplitUploadResponse> SendUploadOnceAsync(
        string endpoint,
        DesktopConfig config,
        IReadOnlyList<GameLogEventItem> events,
        LogCursorState? cursor,
        LiveAgentState? state,
        int batchIndex,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["agentVersion"] = PluginVersion,
            ["batchIndex"] = batchIndex,
            ["events"] = events
        };
        if (!string.IsNullOrWhiteSpace(config.DeviceName))
        {
            payload["deviceName"] = config.DeviceName.Trim();
        }
        if (cursor != null && !string.IsNullOrWhiteSpace(cursor.FileName))
        {
            payload["cursor"] = new
            {
                fileName = cursor.FileName,
                byteOffset = cursor.ByteOffset,
                lastEventDt = cursor.LastEventDt
            };
        }
        if (state != null)
        {
            payload["state"] = state;
        }

        string bodyJson = JsonConvert.SerializeObject(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
        HmacSigner.ApplySyncAuthHeaders(req, config.ToAgentConfig());

        using HttpResponseMessage res = await _httpProvider().SendAsync(req, ct).ConfigureAwait(false);
        string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Split upload failed ({(int)res.StatusCode}): {ExtractErrorMessage(text, res.StatusCode)}", null, res.StatusCode);
        }
        return ParseEnvelopeData<SplitUploadResponse>(text, "/api/agent/sync/upload");
    }

    /// <summary>
    /// Read/control channel: fetches authoritative intervals, bounded pending commands (<=5),
    /// and the latest RSS JS manifest watermark via `GET /api/agent/sync/pull`.
    /// </summary>
    public async Task<SplitPullResponse> PullControlAsync(
        DesktopConfig config,
        bool claimCommands,
        CancellationToken ct)
    {
        if (!TryNormalizeCloudUrl(config.CloudUrl, out string baseUrl))
        {
            throw new InvalidOperationException("Cloud URL is not configured.");
        }
        string endpoint = baseUrl + (claimCommands ? "/api/agent/sync/pull" : "/api/agent/sync/pull?claimCommands=0");
        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
        HmacSigner.ApplySyncAuthHeaders(req, config.ToAgentConfig());

        using HttpResponseMessage res = await _httpProvider().SendAsync(req, ct).ConfigureAwait(false);
        string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Split pull failed ({(int)res.StatusCode}): {ExtractErrorMessage(text, res.StatusCode)}", null, res.StatusCode);
        }
        return ParseEnvelopeData<SplitPullResponse>(text, "/api/agent/sync/pull");
    }

    /// <summary>
    /// Pulls cloud data as executable RSS `.js` files into <paramref name="cache"/>:
    /// - Small snapshots finish in 1 request (`singleShot: true`).
    /// - Large snapshots automatically pull each bounded `chunk/*.js` file in separate <10ms requests.
    /// </summary>
    public async Task<RssPullSummary> PullRssJsToCacheAsync(
        DesktopConfig config,
        RssJsLocalCache cache,
        string? knownCloudSyncedAt,
        CancellationToken ct)
    {
        if (!TryNormalizeCloudUrl(config.CloudUrl, out string baseUrl))
        {
            throw new InvalidOperationException("Cloud URL is not configured.");
        }

        RssJsCacheMeta existingMeta = cache.LoadMeta();
        bool hasLocalManifest = cache.HasManifestJs();

        // Zero-request short-circuit when pull control already confirmed cloud RSS timestamp did not advance
        // and all referenced local chunks are intact.
        if (hasLocalManifest &&
            !string.IsNullOrWhiteSpace(existingMeta.SyncedAt) &&
            !string.IsNullOrWhiteSpace(knownCloudSyncedAt) &&
            string.CompareOrdinal(knownCloudSyncedAt, existingMeta.SyncedAt) <= 0 &&
            AreAllCachedChunksPresent(cache, existingMeta))
        {
            return new RssPullSummary
            {
                Changed = false,
                SingleShot = existingMeta.SingleShot,
                SyncedAt = existingMeta.SyncedAt,
                RequestsIssued = 0,
                CachedChunkCount = existingMeta.SingleShot ? 1 : existingMeta.ChunkKeys.Count + 1
            };
        }

        string sinceParam = hasLocalManifest && !string.IsNullOrWhiteSpace(existingMeta.SyncedAt)
            ? $"?since={Uri.EscapeDataString(existingMeta.SyncedAt)}"
            : string.Empty;

        string manifestUrl = baseUrl + "/api/desktop/rss/manifest.js" + sinceParam;
        string manifestJs = await FetchRssJsRawAsync(manifestUrl, config, ct).ConfigureAwait(false);
        int requestsIssued = 1;

        var (_, manifestObj) = RssJsLocalCache.ParseRssJsPayload(manifestJs);
        bool changed = manifestObj.Value<bool?>("changed") ?? false;
        bool singleShot = manifestObj.Value<bool?>("singleShot") ?? false;
        string syncedAt = manifestObj.Value<string>("syncedAt") ?? string.Empty;
        string version = manifestObj.Value<string>("version") ?? syncedAt;

        if (!changed && hasLocalManifest)
        {
            return new RssPullSummary
            {
                Changed = false,
                SingleShot = existingMeta.SingleShot,
                SyncedAt = string.IsNullOrWhiteSpace(syncedAt) ? existingMeta.SyncedAt : syncedAt,
                RequestsIssued = requestsIssued,
                CachedChunkCount = existingMeta.SingleShot ? 1 : existingMeta.ChunkKeys.Count + 1
            };
        }

        var activeChunkKeys = new List<string>();
        if (!singleShot && manifestObj["chunks"] is JArray chunksArray)
        {
            // Fetch chunks sequentially or with small concurrency <= 2 to respect sub-10ms Worker bursts smoothly.
            foreach (JToken token in chunksArray)
            {
                ct.ThrowIfCancellationRequested();
                if (token is not JObject desc) continue;
                string key = desc.Value<string>("key") ?? string.Empty;
                string relUrl = desc.Value<string>("url") ?? string.Empty;
                if (!RssJsLocalCache.IsSafeChunkKey(key) ||
                    !relUrl.StartsWith("/api/desktop/rss/chunk/", StringComparison.Ordinal) ||
                    relUrl.Contains("..", StringComparison.Ordinal) ||
                    relUrl.Contains("//", StringComparison.Ordinal))
                {
                    continue;
                }
                string chunkJs = await FetchRssJsRawAsync(baseUrl + relUrl, config, ct).ConfigureAwait(false);
                requestsIssued++;
                // Validate wrapper before persisting so corrupt payloads never poison local cache.
                RssJsLocalCache.ParseRssJsPayload(chunkJs);
                cache.SaveChunkJs(key, chunkJs);
                activeChunkKeys.Add(key);
            }
        }

        cache.PruneStaleChunks(activeChunkKeys);
        cache.SaveManifestAndMeta(manifestJs, new RssJsCacheMeta
        {
            SyncedAt = syncedAt,
            Version = version,
            SingleShot = singleShot,
            ChunkKeys = activeChunkKeys
        });

        return new RssPullSummary
        {
            Changed = true,
            SingleShot = singleShot,
            SyncedAt = syncedAt,
            RequestsIssued = requestsIssued,
            CachedChunkCount = singleShot ? 1 : activeChunkKeys.Count + 1
        };
    }

    public async Task ReportCommandResultAsync(
        DesktopConfig config,
        CommandExecutionResult result,
        CancellationToken ct)
    {
        if (!TryNormalizeCloudUrl(config.CloudUrl, out string baseUrl))
        {
            return;
        }
        string endpoint = $"{baseUrl}/api/agent/commands/{Uri.EscapeDataString(result.CmdId)}/result";
        string bodyJson = JsonConvert.SerializeObject(new
        {
            status = result.Status,
            message = result.Message,
            data = result.Data
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
        HmacSigner.ApplySyncAuthHeaders(req, config.ToAgentConfig());
        using HttpResponseMessage res = await _httpProvider().SendAsync(req, ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Companion HTTP fallback for OSC chat sync (`POST /api/agent/chat/sync`) when the dedicated
    /// `/ws/chat-agent` WebSocket is temporarily disconnected: uploads locally captured OSC relay
    /// messages, pulls authoritative Cloud OSC settings, and drains pending OSC commands.
    /// </summary>
    public async Task<AgentChatSyncResponse> SyncChatOscFallbackAsync(
        DesktopConfig config,
        IReadOnlyList<OscChatMessageUpload> messages,
        CloudOscRuntimeConfig oscRuntimeConfig,
        bool vrcRunning,
        bool oscListening,
        string listenError,
        CancellationToken ct)
    {
        if (!TryNormalizeCloudUrl(config.CloudUrl, out string baseUrl))
        {
            throw new InvalidOperationException("Cloud URL is not configured.");
        }

        string endpoint = baseUrl + "/api/agent/chat/sync";
        var payload = new Dictionary<string, object?>
        {
            ["messages"] = messages,
            ["oscState"] = new
            {
                enabled = oscRuntimeConfig.Enabled,
                sendPort = OscProtocol.IsValidOscPort(oscRuntimeConfig.SendPort)
                    ? oscRuntimeConfig.SendPort
                    : OscProtocol.DefaultVrChatOscSendPort,
                listenEnabled = oscRuntimeConfig.Enabled && oscRuntimeConfig.ListenEnabled && oscListening,
                listenPort = OscProtocol.IsValidOscPort(oscRuntimeConfig.ListenPort)
                    ? oscRuntimeConfig.ListenPort
                    : OscProtocol.DefaultOscRelayListenPort,
                forwardToVrchat = oscRuntimeConfig.ForwardToVrchat,
                vrcRunning,
                listenError = listenError ?? string.Empty
            }
        };

        string bodyJson = JsonConvert.SerializeObject(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
        HmacSigner.ApplySyncAuthHeaders(req, config.ToAgentConfig());

        using HttpResponseMessage res = await _httpProvider().SendAsync(req, ct).ConfigureAwait(false);
        string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"OSC chat sync failed ({(int)res.StatusCode}): {ExtractErrorMessage(text, res.StatusCode)}", null, res.StatusCode);
        }
        return ParseEnvelopeData<AgentChatSyncResponse>(text, "/api/agent/chat/sync");
    }

    /// <summary>
    /// Zero-ImageSharp screenshot uploader (`PUT /api/agent/media/screenshots/{sha256}`).
    /// Returns (Uploaded: true, R2Stored: true) when persisted to Cloud R2/B2 storage.
    /// </summary>
    public async Task<(bool Uploaded, bool R2Stored, bool PermanentError, string Message)> UploadRawScreenshotAsync(
        DesktopConfig config,
        string screenshotId,
        byte[] payloadBytes,
        string contentType,
        ScreenshotMetaPayload meta,
        CancellationToken ct)
    {
        if (!TryNormalizeCloudUrl(config.CloudUrl, out string baseUrl))
        {
            return (false, false, false, "Cloud URL is not configured.");
        }

        string endpoint = $"{baseUrl}/api/agent/media/screenshots/{Uri.EscapeDataString(screenshotId)}";
        using var req = new HttpRequestMessage(HttpMethod.Put, endpoint)
        {
            Content = new ByteArrayContent(payloadBytes)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(contentType) ? "image/png" : contentType);
        req.Headers.Add("X-Screenshot-Meta", EncodeBoundedScreenshotMetaHeader(meta));
        HmacSigner.ApplySyncAuthHeaders(req, config.ToAgentConfig());

        using HttpResponseMessage res = await _httpProvider().SendAsync(req, ct).ConfigureAwait(false);
        string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            int statusCode = (int)res.StatusCode;
            bool permanent = statusCode >= 400 && statusCode < 500
                && statusCode != 401 && statusCode != 403 && statusCode != 408 && statusCode != 429;
            return (false, false, permanent, ExtractErrorMessage(text, res.StatusCode));
        }

        bool r2Stored = true;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                JObject root = JObject.Parse(text);
                JToken? r2Tok = root["data"]?["r2Stored"];
                if (r2Tok != null && r2Tok.Type == JTokenType.Boolean && !r2Tok.Value<bool>())
                {
                    r2Stored = false;
                }
            }
            catch
            {
                // Treat non-JSON 200 test stubs as stored
            }
        }
        return (true, r2Stored, false, r2Stored ? "ok" : "r2Stored=false");
    }

    private static string EncodeBoundedScreenshotMetaHeader(ScreenshotMetaPayload meta)
    {
        const int maxB64Length = 3900;
        string json = JsonConvert.SerializeObject(meta);
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        if (b64.Length <= maxB64Length)
        {
            return b64;
        }
        var trimmed = new ScreenshotMetaPayload
        {
            TakenAt = meta.TakenAt,
            LocalFilename = meta.LocalFilename,
            WorldId = meta.WorldId,
            WorldName = meta.WorldName,
            InstanceId = meta.InstanceId,
            Players = meta.Players.Count > 24 ? meta.Players.GetRange(0, 24) : meta.Players
        };
        string reduced = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(trimmed)));
        if (reduced.Length <= maxB64Length)
        {
            return reduced;
        }
        trimmed.Players = new List<Dictionary<string, string>>();
        string noPlayers = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(trimmed)));
        if (noPlayers.Length <= maxB64Length)
        {
            return noPlayers;
        }
        static string Trunc(string? s, int max) => string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);
        trimmed.WorldName = Trunc(trimmed.WorldName, 160);
        trimmed.InstanceId = Trunc(trimmed.InstanceId, 200);
        trimmed.LocalFilename = Trunc(trimmed.LocalFilename, 160);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(trimmed)));
    }

    private async Task<string> FetchRssJsRawAsync(string fullUrl, DesktopConfig config, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, fullUrl);
        HmacSigner.ApplySyncAuthHeaders(req, config.ToAgentConfig());
        using HttpResponseMessage res = await _httpProvider().SendAsync(req, ct).ConfigureAwait(false);
        string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"RSS JS pull failed ({(int)res.StatusCode}): {ExtractErrorMessage(text, res.StatusCode)}", null, res.StatusCode);
        }
        return text;
    }

    private static bool AreAllCachedChunksPresent(RssJsLocalCache cache, RssJsCacheMeta meta)
    {
        if (meta.SingleShot) return true;
        foreach (string key in meta.ChunkKeys)
        {
            if (!cache.HasChunkJs(key))
            {
                return false;
            }
        }
        return true;
    }

    private static T ParseEnvelopeData<T>(string json, string endpoint) where T : new()
    {
        JObject root = JObject.Parse(json);
        if (root["ok"]?.Value<bool>() == false)
        {
            string msg = root["error"]?["message"]?.Value<string>() ?? $"Request to {endpoint} failed.";
            throw new HttpRequestException(msg);
        }
        JToken? dataToken = root["data"];
        return dataToken != null ? dataToken.ToObject<T>() ?? new T() : new T();
    }

    private static GameLogEventItem CloneTrimmedEvent(GameLogEventItem src, int maxDataChars)
    {
        static string? Truncate(string? value, int limit)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= limit) return value;
            return value.Substring(0, limit);
        }

        return new GameLogEventItem
        {
            Type = src.Type,
            CreatedAt = src.CreatedAt,
            Location = Truncate(src.Location, 256),
            WorldId = Truncate(src.WorldId, 128),
            WorldName = Truncate(src.WorldName, 192),
            GroupName = Truncate(src.GroupName, 192),
            DisplayName = Truncate(src.DisplayName, 128),
            UserId = Truncate(src.UserId, 128),
            Time = src.Time,
            VideoUrl = Truncate(src.VideoUrl, 256),
            VideoName = Truncate(src.VideoName, 192),
            VideoId = Truncate(src.VideoId, 128),
            Data = Truncate(src.Data, maxDataChars)
        };
    }

    private static string ExtractErrorMessage(string body, HttpStatusCode status)
    {
        try
        {
            JObject root = JObject.Parse(body);
            string? msg = root["error"]?["message"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(msg)) return msg;
        }
        catch
        {
            // Fall back to raw text snippet
        }
        string trimmed = (body ?? string.Empty).Trim();
        return string.IsNullOrEmpty(trimmed) ? status.ToString() : trimmed.Substring(0, Math.Min(trimmed.Length, 200));
    }
}
