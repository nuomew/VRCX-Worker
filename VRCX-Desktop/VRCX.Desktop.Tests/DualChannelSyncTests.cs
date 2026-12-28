using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCX.Agent.Core;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using VRCX.Desktop.ViewModels;
using VRCX.SyncPlugin;
using Xunit;

namespace VRCX.Desktop.Tests;

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

    public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return _handler(request, cancellationToken);
    }
}

public sealed class DualChannelSyncTests : IDisposable
{
    private readonly string _tempDir;

    public DualChannelSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "vrcx-desktop-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    private static string WrapRssJs(string slot, object payload)
    {
        return $"/* VRCX Cloud RSS JS v1 ({slot}) */\n" +
               $"(globalThis.__VRCX_RSS_CALLBACK__||function(k,d){{globalThis.__VRCX_RSS_STORE__=globalThis.__VRCX_RSS_STORE__||{{}};globalThis.__VRCX_RSS_STORE__[k]=d;}})({JsonConvert.SerializeObject(slot)},{JsonConvert.SerializeObject(payload)});\n";
    }

    [Theory]
    [InlineData(200)]
    [InlineData(413)]
    [InlineData(503)]
    public async Task FailedUploadSurvivesRestartAndRetriesSeparately(int status)
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "retry"));
        store.SaveConfig(new DesktopConfig
        {
            CloudUrl = "https://vrcx.example.com",
            SyncSecret = "vrcx_sync_" + new string('a', 32),
            VrChatLogDirectory = _tempDir
        });
        bool failing = true;
        var sent = new List<JObject>();
        using var http = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath != "/api/agent/sync/upload")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            var body = JObject.Parse(await req.Content!.ReadAsStringAsync(ct));
            sent.Add(body);
            int count = ((JArray)body["events"]!).Count;
            if (failing && count > 0 && status != 200)
                return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("Error 1102") };
            int accepted = failing ? 0 : count;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(
                new { ok = true, data = new { accepted, ingest = new { inserted = accepted, skipped = 0 } } })) };
        }));
        SplitSyncCoordinator Open() => new(store, DesktopSyncModes.OnOpen, new DualChannelSyncClient(http),
            standaloneAgentDetector: () => false, standaloneAgentCursorPath: string.Empty);
        using (var first = Open())
        {
            first.LogCollector.EnqueueEvent(new GameLogEventItem { Type = "Event", Data = "failed" });
            Assert.NotNull((await first.RunParallelSyncCycleAsync(CancellationToken.None)).UploadError);
            Assert.Equal(1, first.LogCollector.OfflineQueueCount);
        }
        failing = false;
        var original = store.LoadConfig();
        var alternate = original.Clone();
        alternate.CloudUrl = "https://other.example.org";
        store.SaveConfig(alternate);
        using (var other = Open())
        {
            sent.Clear();
            await other.RunParallelSyncCycleAsync(CancellationToken.None);
            Assert.Empty((JArray)Assert.Single(sent)["events"]!);
            sent.Clear();
            await other.RunParallelSyncCycleAsync(CancellationToken.None);
            Assert.Empty(sent);
        }
        store.SaveConfig(original);
        sent.Clear();
        using var next = Open();
        next.LogCollector.EnqueueEvent(new GameLogEventItem { Type = "Event", Data = "fresh" });
        var report = await next.RunParallelSyncCycleAsync(CancellationToken.None);
        Assert.Null(report.UploadError);
        Assert.Equal(2, report.UploadedEvents);
        Assert.Equal(0, next.LogCollector.OfflineQueueCount);
        Assert.Equal("failed", sent[0]["events"]!.Single()["data"]!.Value<string>());
        Assert.Null(sent[0]["cursor"]);
        Assert.Null(sent[0]["state"]);
        Assert.Equal("fresh", sent[1]["events"]!.Single()["data"]!.Value<string>());
    }

    [Theory]
    [InlineData(413)]
    [InlineData(503)]
    public async Task GameLogUpload_HalvesRejectedBatchesAndConfirmsEachPrefix(int status)
    {
        var seenBatchSizes = new List<int>();
        var confirmed = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            JObject obj = JObject.Parse(body);
            int count = (obj["events"] as JArray)?.Count ?? 0;
            seenBatchSizes.Add(count);
            Assert.InRange(Encoding.UTF8.GetByteCount(body), 1, GameLogUpload.MaxBytes);
            Assert.InRange(count, 1, GameLogUpload.MaxEvents);
            if (count > 2)
            {
                return new HttpResponseMessage((HttpStatusCode)status)
                {
                    Content = new StringContent(status == 413 ? "Payload too large" : "Error 1102")
                };
            }
            confirmed.AddRange(obj["events"]!.Select(item => item["data"]!.Value<string>()!));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonConvert.SerializeObject(new
                {
                    ok = true,
                    data = new
                    {
                        deviceId = "desk-1",
                        deviceName = "Princess-PC",
                        syncedAt = "2026-11-29T03:00:00.000Z",
                        accepted = count,
                        ingest = new { inserted = count, skipped = 0 }
                    }
                }), Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var client = new DualChannelSyncClient(http);
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://vrcx.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef"
        };
        var batch = Enumerable.Range(0, 12).Select(i => new GameLogEventItem
        {
            Type = "Event",
            CreatedAt = $"2026-11-29T03:10:{i:D2}.000Z",
            Data = new string((char)(0x4e00 + i), 850)
        }).ToList();

        var queue = new LogTailCollector(_tempDir);
        foreach (var item in batch) queue.EnqueueEvent(item);
        var result = await client.UploadGameLogsAsync(queue, cfg, CancellationToken.None);
        Assert.Null(result.Failure);
        Assert.Equal(12, result.Accepted);
        Assert.Equal(seenBatchSizes.Count, result.Requests);
        Assert.Equal(new[] { 4, 2, 2, 2, 2, 2, 2 }, seenBatchSizes);
        Assert.Equal(batch.Select(item => item.Data), confirmed);
        Assert.Equal(0, new LogTailCollector(_tempDir).OfflineQueueCount);
    }

    [Fact]
    public async Task PullRssJsToCache_FetchesMultiChunkFilesAndSkipsUnchangedOnNextCycle()
    {
        var requestedPaths = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri!.PathAndQuery;
            requestedPaths.Add(path);
            if (path.StartsWith("/api/desktop/rss/manifest.js", StringComparison.Ordinal))
            {
                string js = WrapRssJs("manifest", new
                {
                    format = "vrcx-rss-js-v1",
                    changed = true,
                    singleShot = false,
                    syncedAt = "2026-11-29T03:30:00.000Z",
                    version = "v-multi-1",
                    chunks = new object[]
                    {
                        new { key = "friends-0", kind = "friends", url = "/api/desktop/rss/chunk/friends-0.js", index = 0 },
                        new { key = "friends-1", kind = "friends", url = "/api/desktop/rss/chunk/friends-1.js", index = 1 },
                        new { key = "feeds-0", kind = "feeds", url = "/api/desktop/rss/chunk/feeds-0.js", index = 0 }
                    }
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(js, Encoding.UTF8, "application/javascript")
                });
            }
            if (path == "/api/desktop/rss/chunk/friends-0.js")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(WrapRssJs("friends-0", new { items = new[] { new { id = "usr_1" } } }), Encoding.UTF8, "application/javascript")
                });
            }
            if (path == "/api/desktop/rss/chunk/friends-1.js")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(WrapRssJs("friends-1", new { items = new[] { new { id = "usr_2" } } }), Encoding.UTF8, "application/javascript")
                });
            }
            if (path == "/api/desktop/rss/chunk/feeds-0.js")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(WrapRssJs("feeds-0", new { items = new[] { new { type = "Online", userId = "usr_1" } } }), Encoding.UTF8, "application/javascript")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var http = new HttpClient(handler);
        var client = new DualChannelSyncClient(http);
        var cache = new RssJsLocalCache(Path.Combine(_tempDir, "rss-cache"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://vrcx.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef"
        };

        RssPullSummary first = await client.PullRssJsToCacheAsync(cfg, cache, "2026-11-29T03:30:00.000Z", CancellationToken.None);
        Assert.True(first.Changed);
        Assert.False(first.SingleShot);
        Assert.Equal(4, first.RequestsIssued); // manifest + 3 chunks
        Assert.Equal(4, first.CachedChunkCount);
        Assert.True(cache.TryReadManifestJs(out _));
        Assert.True(cache.TryReadChunkJs("friends-0", out string c0));
        Assert.Contains("usr_1", c0);
        Assert.True(cache.TryReadChunkJs("friends-1", out _));
        Assert.True(cache.TryReadChunkJs("feeds-0", out _));

        // Second cycle with identical cloud watermark executes 0 HTTP requests
        RssPullSummary second = await client.PullRssJsToCacheAsync(cfg, cache, "2026-11-29T03:30:00.000Z", CancellationToken.None);
        Assert.False(second.Changed);
        Assert.Equal(0, second.RequestsIssued);
        Assert.Equal(4, requestedPaths.Count);
    }

    [Fact]
    public async Task SplitSyncCoordinator_RunsUploadAndPullChannelsConcurrentlyInParallel()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "coord"));
        store.SaveConfig(new DesktopConfig
        {
            CloudUrl = "https://vrcx.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            SyncMode = DesktopSyncModes.BackgroundAutoStart
        });

        // Prove concurrency: upload and pull must both enter the handler before either completes.
        var uploadEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pullEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pathsSeen = new ConcurrentBag<string>();

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            pathsSeen.Add(path);
            if (path == "/api/agent/sync/upload")
            {
                uploadEntered.TrySetResult(true);
                await Task.WhenAny(pullEntered.Task, Task.Delay(2000, ct));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = new
                        {
                            deviceId = "desk-1",
                            deviceName = "Princess-PC",
                            syncedAt = "2026-11-29T04:00:00.000Z",
                            accepted = 0,
                            ingest = new { inserted = 0, skipped = 0 }
                        }
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/agent/sync/pull")
            {
                pullEntered.TrySetResult(true);
                await Task.WhenAny(uploadEntered.Task, Task.Delay(2000, ct));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = new
                        {
                            deviceId = "desk-1",
                            deviceName = "Princess-PC",
                            serverTime = "2026-11-29T04:00:00.000Z",
                            syncIntervalSeconds = 60,
                            webSyncIntervalSeconds = 300,
                            rss = new { syncedAt = "2026-11-29T04:00:00.000Z", manifestUrl = "/api/desktop/rss/manifest.js" },
                            pendingCommands = Array.Empty<object>(),
                            hasMoreCommands = false
                        }
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/desktop/rss/manifest.js")
            {
                string js = WrapRssJs("manifest", new
                {
                    format = "vrcx-rss-js-v1",
                    changed = true,
                    singleShot = true,
                    syncedAt = "2026-11-29T04:00:00.000Z",
                    version = "v-single",
                    chunks = Array.Empty<object>(),
                    inline = new { onlineFriends = Array.Empty<object>() }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(js, Encoding.UTF8, "application/javascript")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var client = new DualChannelSyncClient(http);
        using var coordinator = new SplitSyncCoordinator(
            store,
            DesktopSyncModes.BackgroundAutoStart,
            client,
            standaloneAgentDetector: () => false,
            standaloneAgentCursorPath: string.Empty);

        DualChannelCycleReport report = await coordinator.RunParallelSyncCycleAsync(CancellationToken.None);

        Assert.True(uploadEntered.Task.IsCompletedSuccessfully, "Upload channel did not start concurrently with Pull channel.");
        Assert.True(pullEntered.Task.IsCompletedSuccessfully, "Pull channel did not start concurrently with Upload channel.");
        Assert.Null(report.UploadError);
        Assert.Null(report.PullError);
        Assert.Equal(1, report.UploadBatches);
        Assert.Equal(1, report.PullRequests);
        Assert.Equal(1, report.RssRequests);
        Assert.Equal("Princess-PC", report.DeviceName);
        Assert.Contains("/api/agent/sync/upload", pathsSeen);
        Assert.Contains("/api/agent/sync/pull", pathsSeen);
        Assert.Contains("/api/desktop/rss/manifest.js", pathsSeen);
    }

    [Fact]
    public async Task SplitSyncCoordinator_UploadsLiveRoomAndPlayerJoinFirstEvenWithLargeHistoricalLogs()
    {
        string logDir = Path.Combine(_tempDir, "vrc-logs");
        Directory.CreateDirectory(logDir);

        string oldLog = Path.Combine(logDir, "output_log_2026-11-28_10-00-00.txt");
        var oldSb = new StringBuilder();
        for (int i = 0; i < 1200; i++)
        {
            oldSb.Append("2026.11.28 10:00:01 Log        -  [Video Playback] Attempting to resolve URL 'https://example.com/old/")
                 .Append(i).AppendLine("'");
        }
        await File.WriteAllTextAsync(oldLog, oldSb.ToString(), new UTF8Encoding(false));

        string todayLog = Path.Combine(logDir, "output_log_2026-12-01_16-40-00.txt");
        await File.WriteAllTextAsync(
            todayLog,
            "2026.12.01 16:41:00 Debug      -  [Behaviour] Entering Room: 崩铁小窝-愿此行，终抵群星 1.0.3-5\n" +
            "2026.12.01 16:41:01 Debug      -  [Behaviour] Joining wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee:59681~private(usr_00000000-0000-0000-0000-000000000001)~region(jp)\n" +
            "2026.12.01 16:46:10 Debug      -  [Behaviour] OnPlayerJoined 白いバラの夜 (usr_11111111-2222-3333-4444-555555555555)\n",
            new UTF8Encoding(false));

        var store = new DesktopConfigStore(Path.Combine(_tempDir, "coord-live"));
        store.SaveConfig(new DesktopConfig
        {
            CloudUrl = "https://vrcx.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            SyncMode = DesktopSyncModes.OnOpen,
            VrChatLogDirectory = logDir
        });

        var uploadedBodies = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/agent/sync/upload")
            {
                string body = await req.Content!.ReadAsStringAsync(ct);
                lock (uploadedBodies) uploadedBodies.Add(body);
                JObject parsed = JObject.Parse(body);
                int count = (parsed["events"] as JArray)?.Count ?? 0;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = new
                        {
                            deviceId = "desk-live-1",
                            deviceName = "Princess-PC",
                            syncedAt = "2026-12-01T08:47:00.000Z",
                            accepted = count,
                            ingest = new { inserted = count, skipped = 0 }
                        }
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/agent/sync/pull")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = new
                        {
                            deviceId = "desk-live-1",
                            deviceName = "Princess-PC",
                            serverTime = "2026-12-01T08:47:00.000Z",
                            syncIntervalSeconds = 60,
                            webSyncIntervalSeconds = 300,
                            rss = new { syncedAt = "2026-12-01T08:47:00.000Z", manifestUrl = "/api/desktop/rss/manifest.js" },
                            pendingCommands = Array.Empty<object>(),
                            hasMoreCommands = false
                        }
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/desktop/rss/manifest.js")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        WrapRssJs("manifest", new
                        {
                            format = "vrcx-rss-js-v1",
                            changed = false,
                            singleShot = true,
                            syncedAt = "2026-12-01T08:47:00.000Z",
                            version = "v1",
                            chunks = Array.Empty<object>()
                        }),
                        Encoding.UTF8,
                        "application/javascript")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var client = new DualChannelSyncClient(http);
        using var coordinator = new SplitSyncCoordinator(
            store,
            DesktopSyncModes.OnOpen,
            client,
            standaloneAgentDetector: () => false,
            standaloneAgentCursorPath: string.Empty);

        DualChannelCycleReport report = await coordinator.RunParallelSyncCycleAsync(CancellationToken.None);
        Assert.Null(report.UploadError);
        Assert.NotEmpty(uploadedBodies);

        // The very FIRST upload request MUST already contain today's live room entry and friend join!
        string firstUpload = uploadedBodies[0];
        Assert.Contains("崩铁小窝-愿此行，终抵群星 1.0.3-5", firstUpload);
        Assert.Contains("白いバラの夜", firstUpload);
        // Real upload must advance LastGameLogUploadAt and TotalUploadedEvents.
        SyncPluginRuntimeStatus afterUpload = store.LoadPluginStatus();
        Assert.False(string.IsNullOrWhiteSpace(afterUpload.LastGameLogUploadAt));
        Assert.True(afterUpload.TotalUploadedEvents >= 2);
    }

    [Fact]
    public async Task SplitSyncCoordinator_ZeroEventHeartbeatDoesNotAdvanceGameLogWatermark_AndReloadConfigSeedsCursor()
    {
        string logDir = Path.Combine(_tempDir, "hb-logs");
        Directory.CreateDirectory(logDir);
        string oldLog = Path.Combine(logDir, "output_log_2026-11-28_10-00-00.txt");
        string todayLog = Path.Combine(logDir, "output_log_2026-12-01_16-40-00.txt");
        await File.WriteAllTextAsync(
            oldLog,
            "2026.11.28 10:00:01 Log        -  [Video Playback] Attempting to resolve URL 'https://example.com/old/1'\n",
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            todayLog,
            "2026.12.01 16:41:00 Debug      -  [Behaviour] Entering Room: Test World\n" +
            "2026.12.01 16:41:01 Debug      -  [Behaviour] Joining wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee:59681~region(jp)\n",
            new UTF8Encoding(false));

        string standaloneDir = Path.Combine(_tempDir, "standalone-agent");
        Directory.CreateDirectory(standaloneDir);
        string standaloneCursor = Path.Combine(standaloneDir, "cursor.json");
        await File.WriteAllTextAsync(
            standaloneCursor,
            JsonConvert.SerializeObject(new LogCursorState
            {
                FileName = Path.GetFileName(todayLog),
                ByteOffset = new FileInfo(todayLog).Length,
                FileOffsets = new Dictionary<string, long>
                {
                    [Path.GetFileName(oldLog)] = new FileInfo(oldLog).Length,
                    [Path.GetFileName(todayLog)] = new FileInfo(todayLog).Length
                }
            }),
            Encoding.UTF8);

        // Start unconfigured so initial constructor cannot seed yet; then configure via ReloadConfig.
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "hb-coord"));
        store.SaveConfig(new DesktopConfig { CloudUrl = "", SyncSecret = "", VrChatLogDirectory = logDir });

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/agent/sync/upload")
            {
                string body = await req.Content!.ReadAsStringAsync(ct);
                int count = (JObject.Parse(body)["events"] as JArray)?.Count ?? 0;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = new
                        {
                            deviceId = "desk-hb",
                            deviceName = "HB-PC",
                            syncedAt = "2026-12-01T09:00:00.000Z",
                            accepted = count,
                            ingest = new { inserted = count, skipped = 0 }
                        }
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/agent/sync/pull")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = new
                        {
                            deviceId = "desk-hb",
                            deviceName = "HB-PC",
                            syncIntervalSeconds = 60,
                            webSyncIntervalSeconds = 300,
                            rss = new { syncedAt = "2026-12-01T09:00:00.000Z", manifestUrl = "/api/desktop/rss/manifest.js" },
                            pendingCommands = Array.Empty<object>(),
                            hasMoreCommands = false
                        }
                    }), Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    WrapRssJs("manifest", new { format = "vrcx-rss-js-v1", changed = false, syncedAt = "2026-12-01T09:00:00.000Z", chunks = Array.Empty<object>() }),
                    Encoding.UTF8,
                    "application/javascript")
            };
        });

        using var http = new HttpClient(handler);
        using var coordinator = new SplitSyncCoordinator(
            store,
            DesktopSyncModes.OnOpen,
            new DualChannelSyncClient(http),
            standaloneAgentDetector: () => false,
            standaloneAgentSummaryProvider: () => (true, "https://vrcx.example.com", "dev-standalone"),
            standaloneAgentCursorPath: standaloneCursor);

        Assert.Empty(coordinator.LogCollector.SnapshotCursor().FileOffsets);

        // Now save valid SyncKey config & ReloadConfig -> seeds oldLog cursor (skipping todayLog).
        store.SaveConfig(new DesktopConfig
        {
            CloudUrl = "https://vrcx.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey,
            VrChatLogDirectory = logDir
        });
        coordinator.ReloadConfig(force: true);
        LogCursorState seededCursor = coordinator.LogCollector.SnapshotCursor();
        Assert.True(seededCursor.FileOffsets.ContainsKey(Path.GetFileName(oldLog)));
        Assert.False(seededCursor.FileOffsets.ContainsKey(Path.GetFileName(todayLog)));

        // Cycle 1: uploads todayLog's 1 Location event (0 historical backfill events re-scanned!)
        DualChannelCycleReport r1 = await coordinator.RunParallelSyncCycleAsync(CancellationToken.None);
        Assert.Equal(1, r1.UploadedEvents);
        Assert.Equal(0, coordinator.LogCollector.BackfillQueueCount);
        SyncPluginRuntimeStatus st1 = store.LoadPluginStatus();
        Assert.Equal(1, st1.TotalUploadedEvents);
        Assert.False(string.IsNullOrWhiteSpace(st1.LastGameLogUploadAt));
        string watermarkAfterRealUpload = st1.LastGameLogUploadAt;

        Assert.Equal(1, r1.UploadBatches);
        // Cycle 2 only checks control when state and RSS are unchanged.
        await Task.Delay(20);
        DualChannelCycleReport r2 = await coordinator.RunParallelSyncCycleAsync(CancellationToken.None);
        Assert.Equal(0, r2.UploadedEvents);
        Assert.Equal(0, r2.UploadBatches);
        Assert.Equal(1, r2.PullRequests);
        Assert.Equal(0, r2.RssRequests);
        SyncPluginRuntimeStatus st2 = store.LoadPluginStatus();
        Assert.Equal(1, st2.TotalUploadedEvents);
        Assert.Equal(watermarkAfterRealUpload, st2.LastGameLogUploadAt);
    }

    [Fact]
    public void SplitSyncCoordinator_ComputeNextSyncIntervalSeconds_GuardsPasscodeErrorsStallsAndSteppedBackoff()
    {
        var okReport = new DualChannelCycleReport { UploadBatches = 1, UploadedEvents = 20 };

        // 1. Passcode / unconfigured -> never fast-loops even if LiveQueueCount > 0
        Assert.Equal(60, SplitSyncCoordinator.ComputeNextSyncIntervalSeconds(okReport, 30, 10, 60, canRunSyncKey: false, 0, out int d1));
        Assert.Equal(0, d1);

        // 2. Yielding or PullError or UploadError -> returns normal interval and resets streak
        Assert.Equal(60, SplitSyncCoordinator.ComputeNextSyncIntervalSeconds(new DualChannelCycleReport { UploadBatches = 1, YieldingToStandaloneAgent = true }, 30, 10, 60, true, 2, out int d2));
        Assert.Equal(0, d2);
        Assert.Equal(60, SplitSyncCoordinator.ComputeNextSyncIntervalSeconds(new DualChannelCycleReport { UploadBatches = 1, PullError = "503" }, 30, 10, 60, true, 2, out int d3));
        Assert.Equal(0, d3);
        Assert.Equal(60, SplitSyncCoordinator.ComputeNextSyncIntervalSeconds(new DualChannelCycleReport { UploadBatches = 1, UploadError = "timeout" }, 30, 10, 60, true, 2, out int d4));
        Assert.Equal(0, d4);

        // 3. No progress (liveAfter >= liveBefore) -> returns normal interval (no busy-spin)
        Assert.Equal(60, SplitSyncCoordinator.ComputeNextSyncIntervalSeconds(okReport, 10, 10, 60, true, 1, out int d5));
        Assert.Equal(0, d5);

        // 4. Genuine shrinking live backlog -> stepped backoff: 5s x3 -> 15s x2 -> 60s cap
        int streak = 0;
        int[] observed = new int[6];
        for (int i = 0; i < 6; i++)
        {
            observed[i] = SplitSyncCoordinator.ComputeNextSyncIntervalSeconds(okReport, 100 - i * 10, 90 - i * 10, 60, true, streak, out streak);
        }
        Assert.Equal(new[] { 5, 5, 5, 15, 15, 60 }, observed);
    }

    [Fact]
    public void SplitSyncCoordinator_ComputeNextSyncIntervalSeconds_StandaloneServerDisablesWorkerIntervalFloor()
    {
        var standaloneOk = new DualChannelCycleReport
        {
            IsStandaloneServer = true,
            UploadBatches = 1,
            UploadedEvents = 50
        };
        // Standalone server drains backlog every 1s with no 5s/15s/60s Worker throttle, and idles at 5s
        Assert.Equal(1, SplitSyncCoordinator.ComputeNextSyncIntervalSeconds(standaloneOk, 100, 50, 60, true, 5, out int dDrain));
        Assert.Equal(0, dDrain);
        Assert.Equal(5, SplitSyncCoordinator.ComputeNextSyncIntervalSeconds(standaloneOk, 0, 0, 300, true, 0, out int dIdle));
        Assert.Equal(0, dIdle);

        // Yielded RSS-only pull against standalone server also stays at 5s instead of falling back to 60s Workers cap
        var standaloneYield = new DualChannelCycleReport
        {
            IsStandaloneServer = true,
            YieldingToStandaloneAgent = true
        };
        Assert.Equal(5, SplitSyncCoordinator.ComputeNextSyncIntervalSeconds(standaloneYield, 0, 0, 300, true, 0, out int dYield));
        Assert.Equal(0, dYield);

        // Standalone server detection works via any of service / serverMode / syncIntervalUnlimited while Worker stays false
        var pullStandalone = new SplitPullResponse { Service = "vrcxd-server", ServerMode = "standalone", SyncIntervalUnlimited = true, SyncIntervalSeconds = 1 };
        var pullWorker = new SplitPullResponse { SyncIntervalSeconds = 10 };
        Assert.True(pullStandalone.IsStandaloneServer);
        Assert.False(pullWorker.IsStandaloneServer);
        Assert.Equal(0, SyncScheduleGate.ClampInterval(pullStandalone.SyncIntervalSeconds, pullStandalone.IsStandaloneServer));
        Assert.Equal(AgentConfig.MinSyncIntervalSeconds, SyncScheduleGate.ClampInterval(pullWorker.SyncIntervalSeconds, pullWorker.IsStandaloneServer));
        Assert.Equal(GameLogUpload.MaxEvents, DualChannelSyncClient.MaxUploadEventsPerRequest);
        Assert.Equal(GameLogUpload.StandaloneMaxEvents, DualChannelSyncClient.StandaloneMaxUploadEventsPerRequest);

        // Desktop CloudPresenceSnapshot & MainViewModel RSS timer detect standalone server while preserving Workers defaults
        var standalonePresence = CloudWorkerClient.ParseCloudCorePresence(JObject.Parse("""{"service":"vrcxd-server","serverMode":"standalone","syncIntervalUnlimited":true,"syncIntervalSeconds":1,"webSyncIntervalSeconds":1}"""));
        var workerPresence = CloudWorkerClient.ParseCloudCorePresence(JObject.Parse("""{"syncIntervalSeconds":10,"webSyncIntervalSeconds":10}"""));
        Assert.True(standalonePresence.IsStandaloneServer);
        Assert.Equal(0, standalonePresence.SyncIntervalSeconds);
        Assert.Equal(1, standalonePresence.WebSyncIntervalSeconds);
        Assert.False(workerPresence.IsStandaloneServer);
        Assert.Equal(30, workerPresence.SyncIntervalSeconds);
        Assert.Equal(60, workerPresence.WebSyncIntervalSeconds);

        Assert.Equal(TimeSpan.FromSeconds(10), MainViewModel.ResolveRssTimerInterval(isStandaloneServer: true, isBackgroundSuspended: false));
        Assert.Equal(TimeSpan.FromSeconds(30), MainViewModel.ResolveRssTimerInterval(isStandaloneServer: true, isBackgroundSuspended: true));
        Assert.Equal(TimeSpan.FromSeconds(60), MainViewModel.ResolveRssTimerInterval(isStandaloneServer: false, isBackgroundSuspended: false));
        Assert.Equal(TimeSpan.FromSeconds(60), MainViewModel.ResolveRssTimerInterval(isStandaloneServer: false, isBackgroundSuspended: true));
    }

    [Fact]
    public async Task MainViewModel_SilentGameLogRefresh_ProtectsOlderDatesBusyNavSessionsFilterAndAvoidsFlicker()
    {
        NativeDesktopClientTests.EnsureHeadlessAvalonia();
        string sub = Path.Combine(_tempDir, "vm-gamelog-refresh");
        var store = new DesktopConfigStore(sub);
        store.SaveConfig(new DesktopConfig
        {
            CloudUrl = "https://vrcx.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey
        });

        int gameLogRequests = 0;
        int dateIndexRequests = 0;
        int sessionLocRequests = 0;
        var delayedDateGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool holdNextDateIndex = false;
        string latestDayServed = "2026-12-01";
        List<object> servedRows = new()
        {
            new
            {
                id = 101,
                type = "Location",
                created_at = "2026-12-01T08:41:01.000Z",
                location = "wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee:59681~region(jp)",
                world_id = "wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                world_name = "崩铁小窝"
            }
        };

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            string query = req.RequestUri.Query;
            if (path == "/api/history/dates")
            {
                dateIndexRequests++;
                if (holdNextDateIndex)
                {
                    holdNextDateIndex = false;
                    await delayedDateGate.Task.WaitAsync(ct);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = new
                        {
                            months = new[] { new { month = "2026-12", approxRows = 5 }, new { month = "2026-11", approxRows = 3 } },
                            activeMonth = "2026-12",
                            days = latestDayServed == "2026-12-02" ? new[] { "2026-12-01", "2026-12-02" } : new[] { "2026-12-01" },
                            earliestDay = "2026-11-30",
                            latestDay = latestDayServed,
                            daysPartial = false
                        }
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/gamelog/query" || path == "/api/gamelog")
            {
                gameLogRequests++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = servedRows
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/gamelog/stats")
            {
                sessionLocRequests++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = Array.Empty<object>()
                    }), Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"data\":{}}", Encoding.UTF8, "application/json")
            };
        });

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vrcDirect = new LocalVrcDirectClient(store);
            using var cloud = new CloudWorkerClient(store, vrcDirect, new HttpClient(handler));
            using var native = new DesktopNativeEngine(store);
            using var imgCache = new ImageCacheService(store, new HttpClient(handler));
            var pluginMgr = new PluginProcessManager(store);
            var locale = new DesktopLocaleService("zh-CN");
            using var vm = new MainViewModel(store, pluginMgr, cloud, native, imgCache, locale);

            vm.IsCloudAuthenticated = true;
            vm.IsVrchatLoggedIn = true;
            vm.ActiveNavKey = "game_log";

            // Initial non-silent load populates 2026-12-01.
            await vm.LookupGameLogTableAsync();
            Assert.Single(vm.GameLogEntries);
            Assert.Equal("2026-12-01", vm.GameLogPagination!.SelectedDate);
            Assert.True(vm.GameLogPagination.IsViewingLatestDate);

            // 1. Silent refresh with unchanged rows MUST NOT flash GameLogLoading or replace collection items.
            bool loadingFlashed = false;
            bool collectionReset = false;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.GameLogLoading) && vm.GameLogLoading) loadingFlashed = true; };
            vm.GameLogEntries.CollectionChanged += (_, _) => collectionReset = true;
            await vm.RefreshActiveGameLogSilentlyAsync(forceDateRefresh: false);
            Assert.False(loadingFlashed);
            Assert.False(collectionReset);

            // 2. When a new player join arrives, silent refresh updates rows cleanly without flashing loading.
            servedRows = new List<object>(servedRows)
            {
                new
                {
                    id = 102,
                    type = "OnPlayerJoined",
                    created_at = "2026-12-01T08:46:10.000Z",
                    display_name = "白いバラの夜",
                    user_id = "usr_11111111-2222-3333-4444-555555555555"
                }
            };
            await vm.RefreshActiveGameLogSilentlyAsync(forceDateRefresh: true);
            Assert.False(loadingFlashed);
            Assert.Equal(2, vm.GameLogEntries.Count);

            // 3. In-flight EnsureInitializedAsync(forceRefresh: true) MUST NOT override user selecting an older day,
            //    and IsLoadingDateIndex MUST cleanly return to false afterwards!
            latestDayServed = "2026-12-02";
            holdNextDateIndex = true;
            Task inflightInit = vm.GameLogPagination.EnsureInitializedAsync(forceRefresh: true);
            Assert.True(vm.GameLogPagination.IsLoadingDateIndex);
            await vm.GameLogPagination.SelectCalendarDayAsync("2026-11-30");
            delayedDateGate.TrySetResult(true);
            await inflightInit;
            Assert.False(vm.GameLogPagination.IsLoadingDateIndex);
            Assert.Equal("2026-11-30", vm.GameLogPagination.SelectedDate);
            Assert.False(vm.GameLogPagination.IsViewingLatestDate);

            // 4. While viewing older day (even if IsDateNavBusy toggles), silent refresh MUST NOT kick user back to latest day.
            int reqsBeforeOlder = gameLogRequests;
            await vm.RefreshActiveGameLogSilentlyAsync(forceDateRefresh: true);
            Assert.Equal(reqsBeforeOlder, gameLogRequests);
            Assert.Equal("2026-11-30", vm.GameLogPagination.SelectedDate);

            // 5. Sessions mode with active date filter MUST skip silent refresh.
            vm.GameLogViewMode = "sessions";
            vm.GameLogDateFromApplied = "2026-11-29";
            int sessBefore = sessionLocRequests;
            await vm.RefreshActiveGameLogSilentlyAsync(forceDateRefresh: true);
            Assert.Equal(sessBefore, sessionLocRequests);

            // 6. PluginStatusText distinguishes SyncKey running, standalone VRCXD yield, Passcode mode, and raises PropertyChanged on IsCloudConfigured changes.
            bool statusNotifiedOnConfigToggle = false;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.PluginStatusText)) statusNotifiedOnConfigToggle = true; };
            vm.IsCloudConfigured = true;
            vm.IsSyncKeyAuthMode = true;
            vm.PluginRunning = true;
            vm.PluginYieldingToStandaloneAgent = false;
            Assert.Equal("运行中", vm.PluginStatusText);
            vm.PluginYieldingToStandaloneAgent = true;
            Assert.Contains("VRCXD", vm.PluginStatusText);
            vm.IsSyncKeyAuthMode = false;
            Assert.Contains("口令", vm.PluginStatusText);
            vm.PluginYieldingToStandaloneAgent = false;
            statusNotifiedOnConfigToggle = false;
            vm.IsCloudConfigured = false;
            Assert.True(statusNotifiedOnConfigToggle);
            Assert.Equal("运行中", vm.PluginStatusText);

            // 7. In-place DurationMs update on same dedup key MUST trigger silent UI refresh (not falsely treated as equal).
            vm.IsCloudConfigured = true;
            vm.GameLogViewMode = "table";
            await vm.GameLogPagination.SelectCalendarDayAsync("2026-12-01");
            vm.GameLogPagination.LatestDay = "2026-12-01";
            servedRows = new List<object>
            {
                new
                {
                    id = 101,
                    type = "Location",
                    created_at = "2026-12-01T08:41:01.000Z",
                    location = "wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee:59681~region(jp)",
                    world_id = "wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                    world_name = "崩铁小窝",
                    time = 120_000
                }
            };
            await vm.RefreshActiveGameLogSilentlyAsync(forceDateRefresh: false);
            Assert.Single(vm.GameLogEntries);
            Assert.Equal(120_000, vm.GameLogEntries[0].DurationMs);
        });
    }

    [Fact]
    public async Task MainViewModel_SilentGameLogRefresh_DoesNotStallOrCancelConcurrentNonSilentLookup()
    {
        NativeDesktopClientTests.EnsureHeadlessAvalonia();
        string sub = Path.Combine(_tempDir, "vm-gamelog-concurrency");
        var store = new DesktopConfigStore(sub);
        store.SaveConfig(new DesktopConfig
        {
            CloudUrl = "https://vrcx.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey
        });

        var dateIndexEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dateIndexGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var userLookupEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var userLookupGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var userSessionsEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var userSessionsGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        bool holdNextDateIndex = false;
        bool holdNextGameLogQuery = false;
        bool holdNextSessionsQuery = false;
        int gameLogQueryCalls = 0;
        int sessionLocCalls = 0;

        List<object> servedRows = new()
        {
            new
            {
                id = 201,
                type = "Location",
                created_at = "2026-12-01T08:41:01.000Z",
                location = "wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee:59681~region(jp)",
                world_id = "wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                world_name = "崩铁小窝"
            }
        };

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/history/dates")
            {
                if (holdNextDateIndex)
                {
                    holdNextDateIndex = false;
                    dateIndexEntered.TrySetResult(true);
                    await dateIndexGate.Task.WaitAsync(ct);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = new
                        {
                            months = new[] { new { month = "2026-12", approxRows = 5 } },
                            activeMonth = "2026-12",
                            days = new[] { "2026-12-01" },
                            earliestDay = "2026-12-01",
                            latestDay = "2026-12-01",
                            daysPartial = false
                        }
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/gamelog/query" || path == "/api/gamelog")
            {
                gameLogQueryCalls++;
                if (holdNextGameLogQuery)
                {
                    holdNextGameLogQuery = false;
                    userLookupEntered.TrySetResult(true);
                    await userLookupGate.Task.WaitAsync(ct);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = servedRows
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/gamelog/stats")
            {
                sessionLocCalls++;
                if (holdNextSessionsQuery)
                {
                    holdNextSessionsQuery = false;
                    userSessionsEntered.TrySetResult(true);
                    await userSessionsGate.Task.WaitAsync(ct);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new
                    {
                        ok = true,
                        data = Array.Empty<object>()
                    }), Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"data\":{}}", Encoding.UTF8, "application/json")
            };
        });

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vrcDirect = new LocalVrcDirectClient(store);
            using var cloud = new CloudWorkerClient(store, vrcDirect, new HttpClient(handler));
            using var native = new DesktopNativeEngine(store);
            using var imgCache = new ImageCacheService(store, new HttpClient(handler));
            var pluginMgr = new PluginProcessManager(store);
            var locale = new DesktopLocaleService("zh-CN");
            using var vm = new MainViewModel(store, pluginMgr, cloud, native, imgCache, locale);

            vm.IsCloudAuthenticated = true;
            vm.IsVrchatLoggedIn = true;
            vm.ActiveNavKey = "game_log";

            // Initial non-silent load populates 2026-12-01.
            await vm.LookupGameLogTableAsync();
            Assert.Single(vm.GameLogEntries);
            Assert.False(vm.GameLogLoading);
            Assert.False(vm.IsLoading);

            // 1. Start silent refresh and pause inside EnsureInitializedAsync(forceRefresh: true).
            holdNextDateIndex = true;
            Task silentTask = vm.RefreshActiveGameLogSilentlyAsync(forceDateRefresh: true);
            await dateIndexEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 2. While silent refresh is suspended on date index, start a user non-silent lookup and pause it in flight.
            servedRows = new List<object>(servedRows)
            {
                new
                {
                    id = 202,
                    type = "OnPlayerJoined",
                    created_at = "2026-12-01T08:46:10.000Z",
                    display_name = "白いバラの夜",
                    user_id = "usr_11111111-2222-3333-4444-555555555555"
                }
            };
            int queriesBeforeUser = gameLogQueryCalls;
            holdNextGameLogQuery = true;
            Task userLookupTask = vm.LookupGameLogTableAsync(silent: false);
            await userLookupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.GameLogLoading);
            Assert.True(vm.IsLoading);

            // 3. Release date index so silent refresh resumes; it MUST short-circuit without bumping _gameLogLookupEpoch,
            //    and a direct silent call MUST also short-circuit immediately.
            dateIndexGate.TrySetResult(true);
            await silentTask.WaitAsync(TimeSpan.FromSeconds(5));
            await vm.LookupGameLogTableAsync(silent: true);
            Assert.Equal(queriesBeforeUser + 1, gameLogQueryCalls);

            // 4. Release user non-silent lookup; its 2 rows MUST commit and GameLogLoading/IsLoading MUST clear to false.
            userLookupGate.TrySetResult(true);
            await userLookupTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, vm.GameLogEntries.Count);
            Assert.False(vm.GameLogLoading);
            Assert.False(vm.IsLoading);

            // 5. Sessions mode symmetry: direct silent LoadGameLogSessionsAsync MUST NOT bump _gameLogSessionsEpoch
            //    or leave GameLogSessionsLoading/IsLoading stuck when a non-silent sessions load is in flight.
            vm.GameLogViewMode = "sessions";
            int sessCallsBefore = sessionLocCalls;
            holdNextSessionsQuery = true;
            Task userSessTask = vm.LoadGameLogSessionsAsync(silent: false);
            await userSessionsEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.GameLogSessionsLoading);
            Assert.True(vm.IsLoading);

            await vm.LoadGameLogSessionsAsync(silent: true);
            Assert.Equal(sessCallsBefore + 1, sessionLocCalls);

            userSessionsGate.TrySetResult(true);
            await userSessTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.GameLogSessionsLoading);
            Assert.False(vm.IsLoading);
        });
    }

    [Fact]
    public async Task MainViewModel_PullCloudRssIncrementally_TracksGameLogWatermarkAcrossUnchangedAndDegradedResponses()
    {
        NativeDesktopClientTests.EnsureHeadlessAvalonia();
        string sub = Path.Combine(_tempDir, "vm-gamelog-watermark");
        var store = new DesktopConfigStore(sub);
        store.SaveConfig(new DesktopConfig
        {
            CloudUrl = "https://vrcx.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.Passcode,
            CloudSessionCookie = "vrcx_passcode_session=test-passcode-cookie"
        });

        string? currentWatermark = string.Empty;
        int manifestCalls = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/desktop/rss/manifest.js")
            {
                manifestCalls++;
                string js = WrapRssJs("manifest", new
                {
                    changed = false,
                    syncedAt = "2026-12-01T09:00:00.000Z",
                    gamelogWatermark = currentWatermark,
                    syncIntervalSeconds = 60,
                    webSyncIntervalSeconds = 300
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(js, Encoding.UTF8, "application/javascript")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"data\":{\"healthy\":true,\"status\":\"operational\"}}", Encoding.UTF8, "application/json")
            });
        });

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vrcDirect = new LocalVrcDirectClient(store);
            using var cloud = new CloudWorkerClient(store, vrcDirect, new HttpClient(handler));
            using var native = new DesktopNativeEngine(store);
            using var imgCache = new ImageCacheService(store, new HttpClient(handler));
            var pluginMgr = new PluginProcessManager(store);
            var locale = new DesktopLocaleService("zh-CN");
            using var vm = new MainViewModel(store, pluginMgr, cloud, native, imgCache, locale);

            vm.IsCloudAuthenticated = true;

            // 1. Initial empty-DB baseline ("") establishes baseline without triggering false advance.
            currentWatermark = string.Empty;
            Assert.False(await vm.PullCloudRssIncrementallyCoreAsync(forceSync: false));

            // 2. First real gamelog event advances watermark even when RSS manifest has changed=false!
            currentWatermark = "2026-12-01T09:00:00.000Z|5";
            Assert.True(await vm.PullCloudRssIncrementallyCoreAsync(forceSync: false));

            // 3. Repeated identical watermark does NOT re-trigger advance.
            Assert.False(await vm.PullCloudRssIncrementallyCoreAsync(forceSync: false));

            // 4. Transient cloud read degradation returning "" MUST NOT overwrite the established watermark.
            currentWatermark = string.Empty;
            Assert.False(await vm.PullCloudRssIncrementallyCoreAsync(forceSync: false));

            // 5. Recovering back to the same watermark MUST still return false (not false-positive).
            currentWatermark = "2026-12-01T09:00:00.000Z|5";
            Assert.False(await vm.PullCloudRssIncrementallyCoreAsync(forceSync: false));

            // 6. Genuine newer watermark advances again.
            currentWatermark = "2026-12-01T09:05:00.000Z|6";
            Assert.True(await vm.PullCloudRssIncrementallyCoreAsync(forceSync: false));
            Assert.Equal(6, manifestCalls);
        });
    }
}
