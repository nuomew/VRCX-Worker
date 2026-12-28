using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;

namespace VRCX.Agent.Core;

internal sealed class SyncRequestException : HttpRequestException
{
    internal string Reason { get; }
    internal string Ray { get; }
    internal bool ResourceLimit => Reason is "WorkerResourceLimit1102" or "WorkerCpuLimit" or "WorkerMemoryLimit";
    internal bool CanSplit => ResourceLimit || StatusCode == HttpStatusCode.RequestEntityTooLarge;

    internal SyncRequestException(HttpResponseMessage response, string body, string? reason = null)
        : base(reason ?? Classify(response, body), null, response.StatusCode)
    {
        Reason = Message;
        string? ray = response.Headers.TryGetValues("CF-Ray", out var values) ? values.FirstOrDefault() : null;
        Ray = ray != null && Regex.IsMatch(ray, @"\A[0-9a-fA-F]{16}(-[A-Z]{3})?\z") ? ray : "-";
    }

    private static string Classify(HttpResponseMessage response, string body)
    {
        HttpStatusCode status = response.StatusCode;
        if (response.Headers.TryGetValues("X-VRCX-Storage-Degraded", out var values))
        {
            if (values.Contains("storage_full")) return "StorageQuotaExceeded";
            if (values.Contains("external_db_unavailable")) return "ExternalDatabaseUnavailable";
        }
        if (body.Contains("STORAGE_READ_ONLY", StringComparison.Ordinal)) return "StorageReadOnly";
        if (body.Contains("STORAGE_UNAVAILABLE", StringComparison.Ordinal)) return "StorageUnavailable";
        if (body.Contains("DEVICE_REVOKED", StringComparison.Ordinal)) return "DeviceRevoked";
        if (status == HttpStatusCode.RequestEntityTooLarge) return "PayloadTooLarge";
        if ((int)status >= 500)
        {
            if (body.Contains("exceededCpu", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("exceeded CPU time", StringComparison.OrdinalIgnoreCase)) return "WorkerCpuLimit";
            if (body.Contains("exceededMemory", StringComparison.OrdinalIgnoreCase)) return "WorkerMemoryLimit";
            if (Regex.IsMatch(body, @"(?:\berror(?:\s+code)?\s*:?\s*|""code""\s*:\s*""?|^\s*|>\s*)1102\b", RegexOptions.IgnoreCase) ||
                body.Contains("Worker exceeded resource limits", StringComparison.OrdinalIgnoreCase)) return "WorkerResourceLimit1102";
        }
        return status switch
        {
            HttpStatusCode.Unauthorized => "AuthenticationRejected",
            HttpStatusCode.Forbidden => "PermissionDenied",
            HttpStatusCode.TooManyRequests => "RateLimited",
            HttpStatusCode.ServiceUnavailable => "ServiceUnavailable",
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => "UpstreamTimeout",
            HttpStatusCode.BadRequest => "InvalidRequest",
            HttpStatusCode.InsufficientStorage => "StorageUnavailable",
            _ => status.ToString()
        };
    }
}

/// <summary>Only a final normal batch can carry state. Retries always use the write-only route.</summary>
internal static class GameLogUpload
{
    internal const int MaxEvents = 8;
    internal const int MaxBytes = 16 * 1024;
    internal const int StandaloneMaxEvents = 500;
    internal const int StandaloneMaxBytes = 1024 * 1024;
    private const int SingleEventLimit = 32 * 1024; // Worker MAX_SPLIT_UPLOAD_BYTES
    private const int MaxRequests = 12;
    internal static string Destination(AgentConfig config)
    {
        if (!HmacSigner.TryNormalizeCloudUrl(config.CloudUrl, out string origin))
            throw new InvalidOperationException("Invalid upload address.");
        return HmacSigner.Sha256Hex(origin + "\n" + (config.SyncSecret ?? string.Empty).Trim());
    }
    private static readonly Logger Log = LogManager.GetLogger("VRCX.Sync");

    internal sealed record Result(int Requests, int Accepted, Exception? Failure, AgentSyncResponse? Combined, bool IsStandaloneServer = false);

    private static bool DetectStandaloneServer(HttpResponseMessage res, JObject data)
    {
        if (res.Headers.TryGetValues("X-VRCXD-Server", out var hdrVals) &&
            hdrVals.Any(v => string.Equals(v?.Trim(), "standalone", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (data["syncIntervalUnlimited"]?.Type == JTokenType.Boolean && (bool)data["syncIntervalUnlimited"]!)
        {
            return true;
        }
        if (string.Equals(data["serverMode"]?.ToString(), "standalone", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(data["service"]?.ToString(), "vrcxd-server", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    internal static async Task<Result> DrainAsync(
        LogTailCollector queue, AgentConfig config, string version, Func<HttpClient> http, CancellationToken ct,
        LiveAgentState? state, bool standalone)
    {
        if (!HmacSigner.TryNormalizeCloudUrl(config.CloudUrl, out string origin))
            throw new InvalidOperationException("Invalid upload address.");
        string destination = Destination(config);
        var retries = queue.PendingRetries(destination, 4);
        bool isStandaloneServer = config.IsStandaloneServer;
        int maxBytes = isStandaloneServer ? StandaloneMaxBytes : MaxBytes;
        int singleEventLimit = isStandaloneServer ? StandaloneMaxBytes : SingleEventLimit;
        int requests = 0, accepted = 0, limit = isStandaloneServer ? StandaloneMaxEvents : MaxEvents;
        Exception? failure = null;
        AgentSyncResponse? combined = null;
        bool allowCombine = true;

        for (int round = 0; round < MaxRequests; round++)
        {
            ct.ThrowIfCancellationRequested();
            var retry = round < retries.Length ? retries[round] : null;
            var (batch, receipt) = retry == null
                ? queue.PeekBatchWithSeq(limit)
                : (new List<GameLogEventItem> { retry.Event }, 0L);
            if (batch.Count == 0) break;

            var payload = new Dictionary<string, object?>
            {
                ["agentVersion"] = version, ["batchIndex"] = requests, ["events"] = batch
            };
            if (!string.IsNullOrWhiteSpace(config.DeviceName)) payload["deviceName"] = config.DeviceName.Trim();
            string body = JsonConvert.SerializeObject(payload);
            while (batch.Count > 1 && Encoding.UTF8.GetByteCount(body) > maxBytes)
            {
                batch.RemoveRange(batch.Count / 2, batch.Count - batch.Count / 2);
                body = JsonConvert.SerializeObject(payload);
            }
            bool combine = false;
            if (allowCombine && retry == null && failure == null && (standalone || state != null))
            {
                var cursor = queue.SnapshotCursor();
                if (queue.PendingCount(destination) == batch.Count)
                {
                    if (!string.IsNullOrEmpty(cursor.FileName))
                        payload["cursor"] = new { fileName = cursor.FileName, byteOffset = cursor.ByteOffset, lastEventDt = cursor.LastEventDt };
                    if (state != null)
                    {
                        state.OfflineQueueCount = 0;
                        payload["state"] = state;
                    }
                    string merged = JsonConvert.SerializeObject(payload);
                    if (Encoding.UTF8.GetByteCount(merged) <= maxBytes)
                    {
                        body = merged;
                        combine = true;
                    }
                }
            }
            bool fullSync = combine && standalone;
            int bytes = Encoding.UTF8.GetByteCount(body);
            long start = Environment.TickCount64;
            // Never truncate event content. An indivisible event can use the full upload
            // allowance, but a larger row must be retained outside the runnable queue.
            if (bytes > singleEventLimit)
            {
                Log.Error("GameLog isolated locally. Single event exceeds Worker limit. Bytes={Bytes} maximum={Maximum} retry={Retry}",
                    bytes, singleEventLimit, retry != null);
                if (retry == null) queue.DeferUpload(destination, batch, receipt, oversized: true);
                else queue.FinishRetry(retry, false, oversized: true);
                failure = new InvalidDataException("Single GameLog event exceeds the Worker upload limit.");
                continue;
            }
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, origin + (fullSync ? "/api/agent/sync" : "/api/agent/sync/upload"))
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                HmacSigner.ApplySyncAuthHeaders(req, config);
                requests++;
                using var res = await http().SendAsync(req, ct).ConfigureAwait(false);
                string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode) throw new SyncRequestException(res, text);
                JObject root;
                try { root = JObject.Parse(text); }
                catch (JsonException) { throw new SyncRequestException(res, text, "MalformedResponse"); }
                if (root["ok"]?.Type != JTokenType.Boolean || !(bool)root["ok"]! || root["data"] is not JObject data)
                    throw new SyncRequestException(res, text, "InvalidUploadResponse");

                if (DetectStandaloneServer(res, data))
                {
                    isStandaloneServer = true;
                    maxBytes = StandaloneMaxBytes;
                    singleEventLimit = StandaloneMaxBytes;
                    if (limit < StandaloneMaxEvents) limit = StandaloneMaxEvents;
                }

                static int Count(JToken? value) => value?.Type == JTokenType.Integer &&
                    int.TryParse(value.ToString(), out int n) && n >= 0 ? n : -1;
                var ingest = data["ingest"] as JObject;
                int received = Count(data["accepted"]), inserted = Count(ingest?["inserted"]), skipped = Count(ingest?["skipped"]);
                // The combined /sync response (and standalone upload responses with boolean accepted=true) report inserted+skipped totals.
                if (received < 0 && (fullSync || (isStandaloneServer && data["accepted"]?.Type == JTokenType.Boolean && (bool)data["accepted"]!)))
                    received = batch.Count;
                if (received != batch.Count || inserted < 0 || skipped < 0 || (long)inserted + skipped != received)
                {
                    Log.Warn("Incomplete GameLog receipt. Sent={Sent} accepted={Accepted} inserted={Inserted} skipped={Skipped}",
                        batch.Count, received, inserted, skipped);
                    throw new SyncRequestException(res, text, "IncompleteReceipt");
                }
                if (combine) combined = data.ToObject<AgentSyncResponse>() ?? throw new SyncRequestException(res, text, "InvalidUploadResponse");
                Log.Info("GameLog upload confirmed. Batch={Batch} retry={Retry} sent={Sent} accepted={Accepted} inserted={Inserted} skipped={Skipped} bytes={Bytes} elapsedMs={Elapsed}",
                    requests, retry != null, batch.Count, received, inserted, skipped, bytes, Environment.TickCount64 - start);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                bool split = ex is SyncRequestException { CanSplit: true } && (batch.Count > 1 || combine);
                if (split)
                {
                    allowCombine = false;
                    limit = Math.Max(1, batch.Count / 2);
                }
                Log.Warn(ex, "GameLog POST failed. FullSync={FullSync} combined={Combined} batch={Batch} attempt={Attempt} retry={Retry} sent={Sent} bytes={Bytes} elapsedMs={Elapsed} queued={Queued} split={Split} nextLimit={Limit}",
                    fullSync, combine, requests, (retry?.Attempts ?? 0) + 1, retry != null, batch.Count, bytes, Environment.TickCount64 - start,
                    queue.PendingCount(destination), split, limit);
                if (split && round + 1 < MaxRequests) continue;

                if (retry != null) queue.FinishRetry(retry, false);
                else queue.DeferUpload(destination, batch, receipt);
                failure = ex;
                Log.Warn("GameLog deferred for separate retry next cycle. Events={Count} queued={Queued}", batch.Count, queue.PendingCount(destination));
                // Do not amplify outages, rate limits or credential failures. Isolated bad rows
                // rotate to the tail so a permanent rejection cannot starve newer events.
                if (ex is not (SyncRequestException { CanSplit: true } or
                    SyncRequestException { Reason: "IncompleteReceipt" } or
                    SyncRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity })) break;
                continue;
            }
            if (retry != null) queue.FinishRetry(retry, true);
            else queue.AcknowledgeBatch(batch.Count, receipt);
            accepted += batch.Count;
            if (combine) break;
        }
        return new Result(requests, accepted, failure, combined, isStandaloneServer);
    }
}
