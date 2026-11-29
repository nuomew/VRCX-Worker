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
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCX.Agent.Core;
using VRCX.Desktop.Shared;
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

    [Fact]
    public void SliceEventsForSub10msBudget_EnforcesEventCountAndByteCap()
    {
        var events = Enumerable.Range(0, 50).Select(i => new GameLogEventItem
        {
            Type = "Event",
            CreatedAt = $"2026-11-29T03:00:{i % 60:D2}.000Z",
            Data = new string('x', 800) + $"_{i}"
        }).ToList();

        var (batch, consumed) = DualChannelSyncClient.SliceEventsForSub10msBudget(events);
        Assert.InRange(consumed, 1, DualChannelSyncClient.MaxUploadEventsPerRequest);
        Assert.Equal(consumed, batch.Count);

        int serializedBytes = Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(batch));
        Assert.True(serializedBytes <= DualChannelSyncClient.MaxUploadPayloadBytes + 512);
    }

    [Fact]
    public async Task UploadBatchWithSplitFallback_SplitsRecursivelyOn413WithoutDroppingEvents()
    {
        var seenBatchSizes = new List<int>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            JObject obj = JObject.Parse(body);
            int count = (obj["events"] as JArray)?.Count ?? 0;
            seenBatchSizes.Add(count);
            if (count > 5)
            {
                return new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge)
                {
                    Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"PAYLOAD_TOO_LARGE\"}}", Encoding.UTF8, "application/json")
                };
            }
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
            Data = $"ev_{i}"
        }).ToList();

        var (res, reqs) = await client.UploadBatchWithSplitFallbackAsync(cfg, batch, null, null, 0, CancellationToken.None);
        Assert.Equal(12, res.Accepted);
        Assert.Equal(12, res.Ingest.Inserted);
        Assert.True(reqs >= 3);
        Assert.Contains(12, seenBatchSizes);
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
        using var coordinator = new SplitSyncCoordinator(store, DesktopSyncModes.BackgroundAutoStart, client);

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
}
