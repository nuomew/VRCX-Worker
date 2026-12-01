using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Avalonia;
using Avalonia.Headless;
using VRCX.Agent.Core;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using VRCX.Desktop.ViewModels;
using VRCX.SyncPlugin;
using Xunit;

namespace VRCX.Desktop.Tests;

public sealed class NativeDesktopClientTests : IDisposable
{
    private readonly string _tempDir;

    public NativeDesktopClientTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "vrcx-native-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task CloudWorkerClient_PullsMultiChunkRssJs_HydratesCacheInstantly_AndInjectsBearerKey()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "rss-sdk"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_abcdef0123456789abcdef0123456789",
            LocalDirectVrcApi = true
        };
        store.SaveConfig(cfg);

        string? capturedAuth = null;
        var cloudHandler = new StubHttpMessageHandler((req, _) =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/desktop/rss/manifest.js")
            {
                string js = "(globalThis.__VRCX_RSS_CALLBACK__||function(k,d){})(\"manifest\"," +
                            "{\"format\":\"vrcx-rss-js-v1\",\"changed\":true,\"singleShot\":false,\"syncedAt\":\"2026-11-29T12:15:00.000Z\"," +
                            "\"chunks\":[{\"key\":\"friends-0\",\"kind\":\"friends\",\"url\":\"/api/desktop/rss/chunk/friends-0.js\"}," +
                            "{\"key\":\"feeds-0\",\"kind\":\"feeds\",\"url\":\"/api/desktop/rss/chunk/feeds-0.js\"}]});";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(js, Encoding.UTF8, "application/javascript")
                });
            }
            if (path == "/api/desktop/rss/chunk/friends-0.js")
            {
                string js = "(globalThis.__VRCX_RSS_CALLBACK__||function(k,d){})(\"friends-0\"," +
                            "{\"items\":[{\"id\":\"usr_sakura\",\"displayName\":\"Sakura\",\"status\":\"join me\",\"location\":\"wrld_123:999~region(jp)\",\"worldName\":\"Sakura Shrine\",\"platform\":\"standalonewindows\"}]});";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(js, Encoding.UTF8, "application/javascript")
                });
            }
            if (path == "/api/desktop/rss/chunk/feeds-0.js")
            {
                string js = "(globalThis.__VRCX_RSS_CALLBACK__||function(k,d){})(\"feeds-0\"," +
                            "{\"items\":[{\"id\":1,\"created_at\":\"2026-11-29T12:14:00.000Z\",\"type\":\"GPS\",\"displayName\":\"Sakura\",\"worldName\":\"Sakura Shrine\"}]});";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(js, Encoding.UTF8, "application/javascript")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var cloudHttp = new HttpClient(cloudHandler);
        using var direct = new LocalVrcDirectClient(store, cloudHttp, cloudHttp);
        using var client = new CloudWorkerClient(store, direct, cloudHttp);

        RssSnapshotBundle snap = await client.PullRssJsSnapshotAsync(cfg);
        Assert.True(snap.Changed);
        Assert.Equal("2026-11-29T12:15:00.000Z", snap.SyncedAt);
        Assert.Equal(2, snap.ChunksFetched);
        Assert.Single(snap.Friends);
        Assert.Equal("Sakura", snap.Friends[0].DisplayName);
        Assert.Equal("PC", snap.Friends[0].PlatformLabel);
        Assert.Single(snap.Feed);
        Assert.Equal("Bearer vrcx_sync_abcdef0123456789abcdef0123456789", capturedAuth);

        // Cold startup instant local RSS cache hydration (zero network calls)
        RssSnapshotBundle? localHydrated = client.TryLoadLocalCachedRssSnapshot();
        Assert.NotNull(localHydrated);
        Assert.Equal("2026-11-29T12:15:00.000Z", localHydrated!.SyncedAt);
        Assert.Single(localHydrated.Friends);
        Assert.Equal("Sakura", localHydrated.Friends[0].DisplayName);
    }

    [Fact]
    public async Task LocalVrcDirectClient_ExecutesDirectly_SyncsCookiesToCloud_AndBlocksSsrf()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "vrc-direct"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_abcdef0123456789abcdef0123456789",
            LocalDirectVrcApi = true
        };
        store.SaveConfig(cfg);

        int directCalls = 0;
        var syncedCookiesTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? capturedSyncKeyHeader = null;

        var directHandler = new StubHttpMessageHandler((_, _) =>
        {
            directCalls++;
            var res = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"usr_native_ok\"}", Encoding.UTF8, "application/json")
            };
            res.Headers.TryAddWithoutValidation("Set-Cookie", "auth=authcookie_native_777; Path=/; HttpOnly; Secure");
            return Task.FromResult(res);
        });

        var cloudHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Put && req.RequestUri!.AbsolutePath == "/api/vrc/cookies")
            {
                if (req.Headers.TryGetValues("X-Sync-Key", out var sk)) capturedSyncKeyHeader = sk.FirstOrDefault();
                syncedCookiesTcs.TrySetResult(await req.Content!.ReadAsStringAsync(ct));
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"data\":{\"cookies\":\"\"}}", Encoding.UTF8, "application/json")
            };
        });

        using var directHttp = new HttpClient(directHandler);
        using var cloudHttp = new HttpClient(cloudHandler);
        using var direct = new LocalVrcDirectClient(store, directHttp, cloudHttp);
        using var client = new CloudWorkerClient(store, direct, cloudHttp);

        var (status, data, route) = await client.ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/auth/user");
        Assert.Equal(200, status);
        Assert.Equal("desktop_local_direct", route);
        Assert.Contains("usr_native_ok", data);
        Assert.Equal(1, directCalls);

        Task done = await Task.WhenAny(syncedCookiesTcs.Task, Task.Delay(3000));
        Assert.Same(syncedCookiesTcs.Task, done);
        string putBody = await syncedCookiesTcs.Task;
        Assert.Equal(cfg.SyncSecret, capturedSyncKeyHeader);
        JObject putJson = JObject.Parse(putBody);
        string encodedCookies = putJson.Value<string>("cookies") ?? string.Empty;
        // Verify PUT /api/vrc/cookies uses Worker's canonical UTF-8 Base64 JSON jar format (not plaintext k=v)
        Dictionary<string, string> decodedJar = LocalVrcDirectClient.DecodeCloudCookiePayload(encodedCookies);
        Assert.Equal("authcookie_native_777", decodedJar["auth"]);
        string rawDecodedJson = Encoding.UTF8.GetString(Convert.FromBase64String(encodedCookies));
        Assert.Contains("\"auth\":\"authcookie_native_777\"", rawDecodedJson);

        // SSRF blocked with status 403 and zero outbound calls
        var (badStatus, _, _) = await client.ExecuteVrchatApiAsync(cfg, "http://169.254.169.254/latest/meta-data");
        Assert.Equal(403, badStatus);
        Assert.Equal(1, directCalls);
    }

    [Fact]
    public void NativeThemePalette_AndLocaleService_MatchAllFiveWebThemesAndSystemLocales()
    {
        var lookbook = DesktopThemeManager.ResolvePalette("lookbook", "default");
        Assert.False(lookbook.IsDark);
        Assert.Equal("#FBF7F2", lookbook.AppBg);
        Assert.Equal("#AD4468", lookbook.Accent);

        var archive = DesktopThemeManager.ResolvePalette("archive", "default");
        Assert.False(archive.IsDark);
        Assert.Equal("#EEF7FD", archive.AppBg);
        Assert.Equal("#0077B6", archive.Accent);
        Assert.Equal("#FFC42E", archive.GoldAccent);

        var midnight = DesktopThemeManager.ResolvePalette("midnight", "violet");
        Assert.True(midnight.IsDark);
        Assert.Equal("#09090B", midnight.AppBg);

        var dark = DesktopThemeManager.ResolvePalette("dark", "default");
        Assert.True(dark.IsDark);
        Assert.Equal("#FAFAFA", dark.Accent);
        Assert.Equal("#18181B", dark.AccentFg);

        var locale = new DesktopLocaleService("zh-CN");
        Assert.Equal("云VRCXD", locale["app.title"]);
        Assert.Equal("设置", locale["nav.settings"]);
        locale.SetLanguage("zh-TW");
        Assert.Equal("云VRCXD", locale["app.title"]);
        Assert.Equal("設定", locale["nav.settings"]);
        locale.SetLanguage("en-US");
        Assert.Equal("云VRCXD", locale["app.title"]);
        Assert.Equal("Settings", locale["nav.settings"]);
    }

    [Fact]
    public void NativeEngine_BlocksInvalidLaunchAndCacheTraversal_AndPngWriterEmbedsVrcxMetadata()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "native-engine"));
        using var engine = new DesktopNativeEngine(store);
        var (launchOk, _) = engine.LaunchVrchat("calc.exe", desktopMode: false);
        Assert.False(launchOk);

        // Minimal 1x1 PNG -> atomic VRCX v2 Description iTXt embedding (zero ImageSharp)
        byte[] minimalPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        string pngPath = Path.Combine(_tempDir, "VRChat_native_test.png");
        File.WriteAllBytes(pngPath, minimalPng);

        var room = new LogTailCollector.LiveRoomSnapshot(
            CurrentLocation: "wrld_native_1:222~region(jp)",
            CurrentWorldId: "wrld_native_1",
            CurrentWorldName: "Azure Sky Harbor",
            CurrentPlayerCount: 1,
            PlayerDetails: new List<AgentPlayerSnapshot>(),
            PlayersForMetadata: new List<Dictionary<string, string>>
            {
                new() { ["id"] = "usr_1", ["displayName"] = "Hina" }
            });

        Assert.True(LightweightPngMetadataWriter.TryWriteVrcxMetadata(pngPath, room));
        string? json = LightweightPngMetadataWriter.TryReadItxtDescription(File.ReadAllBytes(pngPath));
        Assert.NotNull(json);
        JObject meta = JObject.Parse(json!);
        Assert.Equal("VRCX", meta["application"]?.Value<string>());
        Assert.Equal(2, meta["version"]?.Value<int>());
        Assert.Equal("Azure Sky Harbor", meta["world"]?["name"]?.Value<string>());
        Assert.False(LightweightPngMetadataWriter.TryWriteVrcxMetadata(pngPath, room));
    }

    [Fact]
    public void ShutdownGuards_EngineProbeAndDispose_AndPluginClosing_AreIdempotentAndNonBlocking()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "shutdown-guards"));
        var engine = new DesktopNativeEngine(store);
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();

        var sw = Stopwatch.StartNew();
        JObject state = engine.ProbeLocalGameState(forceCacheScan: true, ct: canceledCts.Token);
        engine.Dispose();
        engine.Dispose(); // Idempotent double-dispose must never throw or hang
        sw.Stop();

        Assert.NotNull(state);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Expected non-blocking probe+dispose <500ms, got {sw.ElapsedMilliseconds}ms");

        var pluginMgr = new PluginProcessManager(store, _tempDir);
        var mode1 = new DesktopConfig { SyncMode = DesktopSyncModes.OnOpen };
        var mode2 = new DesktopConfig { SyncMode = DesktopSyncModes.BackgroundAutoStart };

        sw.Restart();
        pluginMgr.OnDesktopClosing(mode1);
        pluginMgr.OnDesktopClosing(mode1);
        pluginMgr.OnDesktopClosing(mode2);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 300, $"Expected non-blocking OnDesktopClosing <300ms, got {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void WebParityNavModel_SupportsFolderExpansion_ActiveHighlight_AndFiveLocaleMenuKeys()
    {
        var child = new NavItemModel { Key = "favorites_world", TargetPageKey = "favorites", SubTab = "world" };
        var folder = new NavItemModel { Key = "folder_favorites", IsFolder = true, IsExpanded = false };
        folder.Children.Add(child);

        Assert.False(folder.ShowExpandedChildren);
        Assert.False(folder.IsHighlighted);

        folder.IsExpanded = true;
        Assert.True(folder.ShowExpandedChildren);

        folder.HasActiveChild = true;
        Assert.True(folder.IsHighlighted);

        string[] requiredMenuKeys =
        {
            "nav.folder_favorites", "nav.fav_friend", "nav.fav_world", "nav.fav_avatar",
            "nav.folder_social", "nav.blacklist",
            "nav.folder_charts", "nav.charts_instance", "nav.charts_mutual", "nav.charts_hot_worlds",
            "nav.gallery_tools", "nav.direct_access", "nav.help_support", "nav.manage",
            "nav.collapse_menu", "nav.expand_menu", "nav.salon", "nav.settings"
        };
        foreach (string lang in new[] { "zh-CN", "zh-TW", "en", "ja", "ko" })
        {
            var locale = new DesktopLocaleService(lang);
            Assert.Equal("云VRCXD", locale["app.title"]);
            foreach (string key in requiredMenuKeys)
            {
                string val = locale[key];
                Assert.False(string.IsNullOrWhiteSpace(val));
                Assert.NotEqual(key, val);
            }
        }
        var zh = new DesktopLocaleService("zh-CN");
        Assert.Equal("云VRCXD", zh["app.title"]);
        Assert.Equal("工具", zh["nav.gallery_tools"]);
        Assert.Equal("设置", zh["nav.settings"]);
        Assert.Equal("通知", zh["nav.notifications"]);
        Assert.Equal("收藏&分组", zh["nav.folder_favorites"]);
        Assert.Equal("好友分组", zh["nav.fav_friend"]);
        Assert.Equal("帮助 & 支持", zh["nav.help_support"]);
        Assert.Equal("折叠菜单", zh["nav.collapse_menu"]);
    }

    [Fact]
    public void SoftwareBrightness_UsesTopLevelSoftDimmerPreservingVividPalette_AndRegistryBackupWorks()
    {
        // 1:1 Web useThemeBrightness.js: base editorial palette stays 100% vivid (never washed into muddy grey);
        // dimming is computed via `ComputeThemeDimOverlay` (`#161014` Lookbook / `#0E1826` Archive).
        var full = DesktopThemeManager.ResolvePalette("lookbook", "default", 100);
        var dimmed = DesktopThemeManager.ResolvePalette("lookbook", "default", 70);
        Assert.Equal("#FBF7F2", full.AppBg);
        Assert.Equal(full.AppBg, dimmed.AppBg);
        Assert.Equal(full.CardBg, dimmed.CardBg);

        var dimFull = DesktopThemeManager.ComputeThemeDimOverlay("lookbook", 100);
        Assert.False(dimFull.Active);
        Assert.Equal(0.0, dimFull.Opacity);

        var dim70 = DesktopThemeManager.ComputeThemeDimOverlay("lookbook", 70);
        Assert.True(dim70.Active);
        Assert.Equal("#161014", dim70.HexColor);
        Assert.Equal(0.255, dim70.Opacity, 3);

        // Brightness clamps safely to [50, 100]
        var minClamped = DesktopThemeManager.ComputeThemeDimOverlay("archive", 10);
        var atFifty = DesktopThemeManager.ComputeThemeDimOverlay("archive", 50);
        Assert.True(minClamped.Active);
        Assert.Equal("#0E1826", minClamped.HexColor);
        Assert.Equal(atFifty.Opacity, minClamped.Opacity);
        Assert.Equal(0.425, atFifty.Opacity, 3);

        // Registry backup snapshot creation & listing works cleanly cross-platform
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "tools-reg"));
        using var engine = new DesktopNativeEngine(store);
        var (ok, _) = engine.BackupVrchatRegistry();
        Assert.True(ok);
        var backups = engine.ListRegistryBackups();
        Assert.Single(backups);
        Assert.True(File.Exists(backups[0].FilePath));
    }

    [Fact]
    public void ParityRound2_ChineseModels_ArchiveRosePalette_AndLocalizedSettingsTabs()
    {
        var archiveRose = DesktopThemeManager.ResolvePalette("archive", "rose");
        Assert.Equal("#FBCCE4", archiveRose.AppBg);

        var activeWebFriend = new FriendItem
        {
            UserId = "usr_web_1",
            DisplayName = "Aoi",
            Status = "active",
            Location = "active",
            TrustRank = "Trusted User"
        };
        Assert.Equal("网页活跃", activeWebFriend.LocationDisplay);
        Assert.Equal("网页活跃", activeWebFriend.StatusLabelZh);
        Assert.Equal("信任用户", activeWebFriend.TrustRankZh);

        var privateFriend = new FriendItem { Location = "private", Status = "join me", TrustRank = "Known User" };
        Assert.Equal("位于私人房间", privateFriend.LocationDisplay);
        Assert.Equal("欢迎加入", privateFriend.StatusLabelZh);
        Assert.Equal("知名用户", privateFriend.TrustRankZh);

        var offlineFriend = new FriendItem { Location = "offline", Status = "offline", TrustRank = "Visitor" };
        Assert.Equal("离线", offlineFriend.LocationDisplay);
        Assert.Equal("访客", offlineFriend.TrustRankZh);

        var travelingFriend = new FriendItem { Location = "traveling", Status = "active" };
        Assert.Equal("正在传送", travelingFriend.LocationDisplay);

        Assert.Equal("解除屏蔽", new ModerationRowItem { Type = "unblock" }.TypeLabelZh);
        Assert.Equal("静音聊天", new ModerationRowItem { Type = "muteChat" }.TypeLabelZh);
        Assert.Equal("取消静音聊天", new ModerationRowItem { Type = "unmuteChat" }.TypeLabelZh);

        string[] settingsKeys =
        {
            "settings.tab_system", "settings.tab_interface", "settings.tab_storage",
            "settings.tab_social", "settings.tab_notifications", "settings.tab_integrations",
            "settings.tab_media", "settings.tab_advanced",
            "charts.instance_title", "charts.hot_worlds_title", "charts.mutual_title"
        };
        foreach (string lang in new[] { "zh-CN", "zh-TW", "en", "ja", "ko" })
        {
            var locale = new DesktopLocaleService(lang);
            foreach (string key in settingsKeys)
            {
                string val = locale[key];
                Assert.False(string.IsNullOrWhiteSpace(val));
                Assert.NotEqual(key, val);
            }
        }
    }

    [Fact]
    public void ParityRound2_DesktopConfigCloneAndStore_PreserveAllNewSettingsFields()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "cfg-round2"));
        var cfg = new DesktopConfig
        {
            SidebarGroupByInstance = true,
            SidebarSplitFavoriteFriends = false,
            SidebarShowOfflineFriends = false,
            FriendLogHideUnfriends = true,
            NotifyDesktopEnabled = false,
            NotifyFriendOnline = false,
            NotifyFriendRequests = true,
            NotifySoundEnabled = false,
            OscDisplayFormat = "translated_only",
            OscPlaySfx = false,
            OscTranslationProvider = "workers-ai",
            Use24HourClock = false,
            DiscordHidePrivateWorld = true,
            LocalFavoriteGroupsJson = "[{\"key\":\"local_1\",\"displayName\":\"常去世界\",\"type\":\"world\"}]"
        };

        DesktopConfig cloned = cfg.Clone();
        Assert.True(cloned.SidebarGroupByInstance);
        Assert.False(cloned.SidebarSplitFavoriteFriends);
        Assert.False(cloned.SidebarShowOfflineFriends);
        Assert.True(cloned.FriendLogHideUnfriends);
        Assert.False(cloned.NotifyDesktopEnabled);
        Assert.False(cloned.NotifyFriendOnline);
        Assert.True(cloned.NotifyFriendRequests);
        Assert.False(cloned.NotifySoundEnabled);
        Assert.Equal("translated_only", cloned.OscDisplayFormat);
        Assert.False(cloned.OscPlaySfx);
        Assert.False(cloned.Use24HourClock);
        Assert.True(cloned.DiscordHidePrivateWorld);
        Assert.Contains("常去世界", cloned.LocalFavoriteGroupsJson);

        store.SaveConfig(cfg);
        DesktopConfig loaded = store.LoadConfig();
        Assert.True(loaded.SidebarGroupByInstance);
        Assert.False(loaded.SidebarShowOfflineFriends);
        Assert.True(loaded.FriendLogHideUnfriends);
        Assert.False(loaded.NotifyDesktopEnabled);
        Assert.Equal("translated_only", loaded.OscDisplayFormat);
        Assert.False(loaded.Use24HourClock);
        Assert.True(loaded.DiscordHidePrivateWorld);
        Assert.Contains("常去世界", loaded.LocalFavoriteGroupsJson);
    }

    [Fact]
    public async Task ParityRound3_CloudLogDeleteRoutes_UseExactWorkerEndpoints_AndPropagateErrors()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "del-routes"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_abcdef0123456789abcdef0123456789",
            LocalDirectVrcApi = true
        };
        store.SaveConfig(cfg);

        var seenRequests = new List<string>();
        bool failNext = false;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            seenRequests.Add($"{req.Method.Method} {req.RequestUri!.PathAndQuery}");
            if (failNext)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"ok\":false,\"error\":\"not found\"}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(handler);
        using var direct = new LocalVrcDirectClient(store, http, http);
        using var client = new CloudWorkerClient(store, direct, http);

        var (okGl, errGl) = await client.DeleteCloudGameLogRowAsync(cfg, new GameLogRowItem { Id = 42, Type = "VideoPlay" });
        Assert.True(okGl);
        Assert.Equal(string.Empty, errGl);
        Assert.Contains("DELETE /api/gamelog?kind=VideoPlay&rowId=42", seenRequests);

        var (okFl, errFl) = await client.DeleteCloudFriendLogRowAsync(cfg, new FriendLogRowItem { Id = 77, Type = "Unfriend", UserId = "usr_1" });
        Assert.True(okFl);
        Assert.Equal(string.Empty, errFl);
        Assert.Contains("DELETE /api/friend-log/history?rowId=77", seenRequests);

        failNext = true;
        var (failOk, failErr) = await client.DeleteCloudGameLogRowAsync(cfg, new GameLogRowItem { Id = 99, Type = "Event" });
        Assert.False(failOk);
        Assert.False(string.IsNullOrWhiteSpace(failErr));
    }

    [Fact]
    public async Task ParityRound3_SearchAvatarVrchatProvider_AndModerationSelfBlockGuard()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "search-mod"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_abcdef0123456789abcdef0123456789",
            LocalDirectVrcApi = true
        };
        store.SaveConfig(cfg);

        string? capturedVrcUrl = null;
        var directHandler = new StubHttpMessageHandler((req, _) =>
        {
            capturedVrcUrl = req.RequestUri!.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[{\"id\":\"avtr_public_01\",\"name\":\"Airi Public\",\"authorName\":\"Haru\",\"description\":\"Cute\"}]", Encoding.UTF8, "application/json")
            });
        });
        var cloudHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"data\":{\"cookies\":\"\"}}", Encoding.UTF8, "application/json")
            }));

        using var directHttp = new HttpClient(directHandler);
        using var cloudHttp = new HttpClient(cloudHandler);
        using var direct = new LocalVrcDirectClient(store, directHttp, cloudHttp);
        using var client = new CloudWorkerClient(store, direct, cloudHttp);

        var results = await client.SearchVrchatAsync(cfg, "avatar", "Airi", avatarProvider: "vrchat");
        Assert.Single(results);
        Assert.Equal("avatar", results[0].Kind);
        Assert.Equal("avtr_public_01", results[0].Id);
        Assert.Contains("/api/1/avatars?releaseStatus=public&search=Airi", capturedVrcUrl);

        // Legacy alias "vrcdb" also resolves to VRChat public avatar search
        capturedVrcUrl = null;
        var aliasResults = await client.SearchVrchatAsync(cfg, "avatar", "Airi", avatarProvider: "vrcdb");
        Assert.Single(aliasResults);
        Assert.Contains("/api/1/avatars?releaseStatus=public&search=Airi", capturedVrcUrl);

        // Self-block and invalid userId must be blocked cleanly before hitting network
        var (badIdOk, _, _) = await client.AddPlayerModerationAsync(cfg, "not_a_user", "block", "usr_me_12345678");
        Assert.False(badIdOk);
        var (selfOk, selfMsg, _) = await client.AddPlayerModerationAsync(cfg, "usr_me_12345678", "block", "usr_me_12345678");
        Assert.False(selfOk);
        Assert.Contains("不能屏蔽", selfMsg);
    }

    [Fact]
    public void ParityRound3_LocalFolderMapping_OscPortPersistence_AndGalleryInventoryGuard()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "folders-osc"));
        using var engine = new DesktopNativeEngine(store);

        Assert.Equal(store.DataDirectory, engine.ResolveLocalFolderPath("vrcx_data"));
        Assert.Equal(store.DataDirectory, engine.ResolveLocalFolderPath("data"));
        Assert.NotEqual(store.DataDirectory, engine.ResolveLocalFolderPath("vrchat_photos"));
        Assert.Equal(engine.ResolveLocalFolderPath("vrchat_photos"), engine.ResolveLocalFolderPath("photos"));
        Assert.NotEqual(store.DataDirectory, engine.ResolveLocalFolderPath("vrchat_cache"));
        Assert.Equal(engine.ResolveLocalFolderPath("vrchat_cache"), engine.ResolveLocalFolderPath("cache"));
        Assert.NotEqual(store.DataDirectory, engine.ResolveLocalFolderPath("vrchat_logs"));
        Assert.Equal(engine.ResolveLocalFolderPath("vrchat_logs"), engine.ResolveLocalFolderPath("logs"));

        var cfg = new DesktopConfig { OscSendPort = 9123, OscTranslationProvider = "none" };
        Assert.Equal(9123, cfg.Clone().OscSendPort);
        Assert.Equal(1024, new DesktopConfig { OscSendPort = 80 }.Clone().OscSendPort);
        store.SaveConfig(cfg);
        DesktopConfig loaded = store.LoadConfig();
        Assert.Equal(9123, loaded.OscSendPort);
        Assert.Equal("none", loaded.OscTranslationProvider);

        Assert.False(new VrchatGalleryFileItem { Category = "inventory" }.CanDelete);
        Assert.True(new VrchatGalleryFileItem { Category = "icons" }.CanDelete);
    }

    [Fact]
    public void ParityRound3_MidnightSwitchUnified_SalonLocale_AndCompactFriendStatus()
    {
        var midnight = DesktopThemeManager.ResolvePalette("midnight", "default");
        Assert.Equal("#FAFAFA", midnight.SwitchTrackOn);

        var zh = new DesktopLocaleService("zh-CN");
        Assert.Equal("好友沙龙", zh["nav.salon"]);

        var withDesc = new FriendItem { Location = "wrld_1:1", Status = "join me", StatusDescription = "拍夜景写真" };
        Assert.Equal("拍夜景写真", withDesc.StatusOrDescription);
        var withoutDesc = new FriendItem { Location = "wrld_1:1", Status = "join me", StatusDescription = "" };
        Assert.Equal("欢迎加入", withoutDesc.StatusOrDescription);
    }

    [Fact]
    public void ParityRound4_BrightnessOnlyAffectsEditorialThemes_AndTableDensityPersists()
    {
        Assert.Contains("system", DesktopThemeManager.ThemeModes);
        Assert.Equal(6, DesktopThemeManager.ThemeModes.Length);

        // 1:1 Web useThemeBrightness.js: Classic modes ignore software brightness dimming (<100%)
        var darkDimReq = DesktopThemeManager.ComputeThemeDimOverlay("dark", 69);
        Assert.False(darkDimReq.Active);
        Assert.Equal(0.0, darkDimReq.Opacity);

        var lightDimReq = DesktopThemeManager.ComputeThemeDimOverlay("light", 55);
        Assert.False(lightDimReq.Active);
        Assert.Equal(0.0, lightDimReq.Opacity);

        // Lookbook & Archive activate top-level soft dimmer properly while preserving crisp base colors
        var lookDim = DesktopThemeManager.ComputeThemeDimOverlay("lookbook", 65);
        Assert.True(lookDim.Active);
        Assert.Equal("#161014", lookDim.HexColor);
        Assert.Equal(0.2975, lookDim.Opacity, 4);

        var arcDim = DesktopThemeManager.ComputeThemeDimOverlay("archive", 65);
        Assert.True(arcDim.Active);
        Assert.Equal("#0E1826", arcDim.HexColor);
        Assert.Equal(0.2975, arcDim.Opacity, 4);

        var zh = new DesktopLocaleService("zh-CN");
        Assert.Equal("行高密度", zh["density.label"]);
        Assert.Equal("自定义导航栏", zh["nav.custom_nav"]);
        Assert.Equal("退出登录", zh["nav.logout"]);

        var store = new DesktopConfigStore(Path.Combine(_tempDir, "density-gate-cfg"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            CloudAuthMode = DesktopCloudAuthModes.Passcode,
            CloudSessionCookie = "vrcx_cloud_session=abc",
            TableDensity = "compact",
            HiddenNavKeysJson = "[\"search\"]",
            SavedVrchatCredentialsJson = "[{\"userId\":\"usr_1\",\"username\":\"alice\",\"displayName\":\"Alice\"}]"
        };
        Assert.False(cfg.HasSyncKey);
        Assert.True(cfg.IsConfigured);
        store.SaveConfig(cfg);
        var reloaded = store.LoadConfig();
        Assert.Equal(DesktopCloudAuthModes.Passcode, reloaded.EffectiveCloudAuthMode);
        Assert.Equal("compact", reloaded.TableDensity);
        Assert.Contains("search", reloaded.HiddenNavKeysJson);
        Assert.Contains("Alice", reloaded.SavedVrchatCredentialsJson);
    }

    [Fact]
    public async Task ParityRound4_CloudProbe_HandlesPairingCode_Legacy401_PasscodeLogin_RedirectAuth_And401Event()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "probe-test"));
        int unauthorizedEvents = 0;

        // 1. Pairing 6-digit code must be rejected cleanly before network call
        using (var direct = new LocalVrcDirectClient(store))
        using (var dummyClient = new CloudWorkerClient(store, direct, new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))))))
        {
            var badPair = await dummyClient.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://cloud.example.com",
                SyncSecret = "123456"
            });
            Assert.False(badPair.Ok);
            Assert.Contains("配对码", badPair.Message);
        }

        // 2. Old Worker without device_key returns authMode=passcode_session, authenticated=false -> suggest Passcode fallback
        var oldWorkerHandler = new StubHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/auth/me")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":false,\"authMode\":\"passcode_session\",\"requiresTotp\":false}}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED\",\"message\":\"Authentication required\"}}", Encoding.UTF8, "application/json")
            });
        });

        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(oldWorkerHandler)))
        {
            var res = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://legacy.example.com",
                SyncSecret = "vrcx_sync_legacy_key_123"
            });
            Assert.False(res.Ok);
            Assert.True(res.Unauthorized);
            Assert.True(res.SuggestPasscodeFallback);
        }

        // 3. Passcode mode logs in via /api/auth/login -> stores Set-Cookie -> /api/desktop/rss/manifest.js 404 falls back to /api/bootstrap & /api/feed
        var passcodeHandler = new StubHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            string cookie = req.Headers.TryGetValues("Cookie", out var cv) ? string.Join("; ", cv) : string.Empty;
            if (path == "/api/auth/login" && req.Method == HttpMethod.Post)
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true}}", Encoding.UTF8, "application/json")
                };
                r.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_cloud_session=sess_xyz_999; Path=/; HttpOnly");
                return Task.FromResult(r);
            }
            if (path == "/api/auth/me")
            {
                bool authed = cookie.Contains("vrcx_cloud_session=sess_xyz_999", StringComparison.Ordinal);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"ok\":true,\"data\":{{\"authenticated\":{(authed ? "true" : "false")},\"authMode\":\"passcode_session\"}}}}", Encoding.UTF8, "application/json")
                });
            }
            if (path == "/api/desktop/rss/manifest.js")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (path == "/api/bootstrap")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{}}", Encoding.UTF8, "application/json")
                });
            }
            if (path == "/api/feed")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"entries\":[{\"id\":7,\"type\":\"GPS\",\"displayName\":\"Kiki\",\"worldName\":\"Sky Garden\"}]}}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(passcodeHandler)))
        {
            var cfg = new DesktopConfig
            {
                CloudUrl = "https://legacy.example.com",
                CloudAuthMode = DesktopCloudAuthModes.Passcode
            };
            var probe = await client.ProbeAndAuthenticateCloudAsync(cfg, passcode: "my-passcode");
            Assert.True(probe.Ok);
            Assert.True(probe.IsLegacyWorker);
            Assert.Equal("vrcx_cloud_session=sess_xyz_999", probe.SessionCookie);

            cfg.CloudSessionCookie = probe.SessionCookie;
            var fallbackBundle = await client.PullRssJsSnapshotAsync(cfg);
            Assert.Single(fallbackBundle.Feed);
            Assert.Equal("Kiki", fallbackBundle.Feed[0].DisplayName);
        }

        // 4. Same-host HTTP->HTTPS redirect preserves Bearer auth header; 401 raises event + CloudUnauthorizedException
        string? seenHttpsAuth = null;
        var redirectAnd401Handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Scheme == Uri.UriSchemeHttp)
            {
                var redir = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                redir.Headers.Location = new Uri("https://cloud.example.com" + req.RequestUri.PathAndQuery);
                return Task.FromResult(redir);
            }
            seenHttpsAuth = req.Headers.Authorization?.ToString();
            if (req.RequestUri.PathAndQuery == "/api/bootstrap?part=memos")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"part\":\"memos\",\"memos\":[]}}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED\",\"message\":\"Authentication required\"}}", Encoding.UTF8, "application/json")
            });
        });

        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(redirectAnd401Handler)))
        {
            client.UnauthorizedResponseDetected += _ => unauthorizedEvents++;
            var cfg = new DesktopConfig { CloudUrl = "http://cloud.example.com", SyncSecret = "vrcx_sync_secret_ok" };
            var memos = await client.FetchUserMemosAsync(cfg);
            Assert.Empty(memos);
            Assert.Equal("Bearer vrcx_sync_secret_ok", seenHttpsAuth);

            await Assert.ThrowsAsync<CloudUnauthorizedException>(() => client.PullRssJsSnapshotAsync(cfg));
            Assert.Equal(1, unauthorizedEvents);
        }
    }

    [Fact]
    public async Task ParityRound4_SecurityContracts_StaticPasscode_NotificationsV2_AndLocaleParity()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "sec-test"));

        // 1. Cross-host, HTTPS->HTTP downgrade & non-default port redirects MUST NOT forward Authorization or Cookie
        string[] blockedRedirectTargets =
        {
            "https://evil.example.com/steal",
            "http://cloud.example.com/downgrade",
            "https://cloud.example.com:8443/alt-port"
        };
        foreach (string nextLoc in blockedRedirectTargets)
        {
            int hitsToTarget = 0;
            var blockHandler = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri!.Authority == "cloud.example.com" && req.RequestUri.Port == 443)
                {
                    var r = new HttpResponseMessage(HttpStatusCode.Redirect);
                    r.Headers.Location = new Uri(nextLoc);
                    return Task.FromResult(r);
                }
                hitsToTarget++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });

            using var directSec = new LocalVrcDirectClient(store);
            using var secClient = new CloudWorkerClient(store, directSec, new HttpClient(blockHandler));
            var secCfg = new DesktopConfig { CloudUrl = "https://cloud.example.com", SyncSecret = "vrcx_sync_secret_sec" };
            await Assert.ThrowsAsync<InvalidOperationException>(() => secClient.CloudRequestAsync(secCfg, HttpMethod.Get, "/api/feed"));
            Assert.Equal(0, hitsToTarget);
        }

        // 2. ImageCacheService strict origin check prevents cloud.example.com.attacker.com prefix bypass & strips Bearer in Passcode mode
        var cloudOrigin = new Uri("https://cloud.example.com");
        Assert.True(ImageCacheService.IsSameCloudOrigin(new Uri("https://cloud.example.com/api/screenshots/1/image"), cloudOrigin));
        Assert.False(ImageCacheService.IsSameCloudOrigin(new Uri("https://cloud.example.com.attacker.com/api/screenshots/1/image"), cloudOrigin));
        Assert.False(ImageCacheService.IsSameCloudOrigin(new Uri("http://cloud.example.com/api/screenshots/1/image"), cloudOrigin));

        var passcodeWithLeftoverSecretCfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            CloudAuthMode = DesktopCloudAuthModes.Passcode,
            CloudSessionCookie = "vrcx_cloud_session=ok_cookie",
            SyncSecret = "vrcx_sync_leftover_secret"
        };
        Assert.False(passcodeWithLeftoverSecretCfg.CanRunSyncKey);
        Assert.True(passcodeWithLeftoverSecretCfg.IsConfigured);

        using var reqEvil = ImageCacheService.BuildSafeImageRequest(new Uri("https://cloud.example.com.attacker.com/a.png"), passcodeWithLeftoverSecretCfg, cloudOrigin);
        Assert.Null(reqEvil.Headers.Authorization);
        Assert.False(reqEvil.Headers.Contains("Cookie"));
        Assert.False(reqEvil.Headers.Contains("X-Device-Id"));

        using var reqPasscodeImg = ImageCacheService.BuildSafeImageRequest(new Uri("https://cloud.example.com/api/screenshots/1/image"), passcodeWithLeftoverSecretCfg, cloudOrigin);
        Assert.Null(reqPasscodeImg.Headers.Authorization);
        Assert.True(reqPasscodeImg.Headers.TryGetValues("Cookie", out var imgCookies));
        Assert.Contains("vrcx_cloud_session=ok_cookie", string.Join("; ", imgCookies));

        // 3. Two-step Static Passphrase Gate (/api/auth/login -> /api/auth/static-passcode/verify) + Legacy /api/bootstrap?part=presence uptime
        string? seenPassphrase = null;
        var staticGateHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            string cookie = req.Headers.TryGetValues("Cookie", out var cv) ? string.Join("; ", cv) : string.Empty;
            if (path == "/api/auth/login")
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":false}}", Encoding.UTF8, "application/json") };
                r.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_cloud_session=primary_1; Path=/; HttpOnly");
                return r;
            }
            if (path == "/api/auth/static-passcode/verify")
            {
                string rawBody = req.Content != null ? await req.Content.ReadAsStringAsync() : "{}";
                seenPassphrase = Newtonsoft.Json.Linq.JObject.Parse(rawBody).Value<string>("passphrase");
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true}}", Encoding.UTF8, "application/json") };
                r.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_static_gate=verified_1; Path=/; HttpOnly");
                return r;
            }
            if (path == "/api/auth/me")
            {
                bool hasStatic = cookie.Contains("vrcx_static_gate=verified_1", StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"ok\":true,\"data\":{{\"authenticated\":{(hasStatic ? "true" : "false")},\"authMode\":\"passcode_session\",\"staticPasscodeGateEnabled\":true}}}}", Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/desktop/rss/manifest.js") return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path == "/api/bootstrap" && req.RequestUri.Query.Contains("part=presence", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"part\":\"presence\",\"totalUptimeSeconds\":7200}}", Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/bootstrap")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"part\":\"core\",\"syncIntervalSeconds\":90}}", Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/feed") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"data\":{\"entries\":[]}}", Encoding.UTF8, "application/json") };
            if (path == "/api/notifications")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":[{\"id\":\"n1\",\"type\":\"friendRequest\",\"senderUsername\":\"alice\",\"message\":\"hi\"}]}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(staticGateHandler)))
        {
            var probeCfg = new DesktopConfig { CloudUrl = "https://static.example.com", CloudAuthMode = DesktopCloudAuthModes.Passcode };
            var needStatic = await client.ProbeAndAuthenticateCloudAsync(probeCfg, passcode: "p1");
            Assert.False(needStatic.Ok);
            Assert.True(needStatic.RequiresStaticPasscode);

            var fullOk = await client.ProbeAndAuthenticateCloudAsync(probeCfg, passcode: "p1", staticPasscode: "my-secret-phrase");
            Assert.True(fullOk.Ok);
            Assert.Equal("my-secret-phrase", seenPassphrase);
            Assert.Contains("vrcx_static_gate=verified_1", fullOk.SessionCookie);

            probeCfg.CloudSessionCookie = fullOk.SessionCookie;
            var fallback = await client.PullRssJsSnapshotAsync(probeCfg);
            Assert.Equal(7200, fallback.TotalUptimeSeconds);
            Assert.Equal(90, fallback.SyncIntervalSeconds);
            Assert.Single(fallback.Notifications);
        }

        // 4. RSS multi-chunk notifications-0 reads notificationsV1 & notificationsV2 cleanly
        var chunkHandler = new StubHttpMessageHandler((req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/api/desktop/rss/manifest.js")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("(function(k,d){window.__VRCX__[k]=d;})(\"manifest\",{\"changed\":true,\"singleShot\":false,\"syncedAt\":\"2026-11-29T10:00:00Z\",\"chunks\":[{\"key\":\"notifications-0\",\"kind\":\"notifications\",\"url\":\"/api/desktop/rss/chunk/notifications-0.js\"}]});", Encoding.UTF8, "application/javascript")
                });
            }
            if (p == "/api/desktop/rss/chunk/notifications-0.js")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("(function(k,d){window.__VRCX__[k]=d;})(\"notifications-0\",{\"key\":\"notifications-0\",\"kind\":\"notifications\",\"notificationsV1\":[{\"id\":\"v1_1\",\"type\":\"invite\",\"senderUsername\":\"bob\",\"message\":\"join\"}],\"notificationsV2\":[{\"id\":\"v2_1\",\"type\":\"friendRequest\",\"senderUsername\":\"carol\",\"message\":\"add\"}]});", Encoding.UTF8, "application/javascript")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(chunkHandler)))
        {
            var bundle = await client.PullRssJsSnapshotAsync(new DesktopConfig { CloudUrl = "https://rss.example.com", SyncSecret = "vrcx_sync_secret_rss" });
            Assert.Equal(2, bundle.Notifications.Count);
        }

        // 5. LocalVrcDirectClient blocks 302 SSRF redirect onto loopback IP
        var ssrfRedirectHandler = new StubHttpMessageHandler((_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("http://127.0.0.1:8787/internal");
            return Task.FromResult(r);
        });
        using (var directSsrf = new LocalVrcDirectClient(store, new HttpClient(ssrfRedirectHandler)))
        {
            var directRes = await directSsrf.ExecuteDirectAsync(new DesktopConfig(), new Newtonsoft.Json.Linq.JObject
            {
                ["url"] = "https://api.vrchat.cloud/api/1/config",
                ["method"] = "GET"
            }, CancellationToken.None);
            Assert.Equal(403, directRes.Value<int>("status"));
        }

        // 6. All 5 languages (zh-CN, zh-TW, en, ja, ko) have native translations for gate/menu/density keys (no fallback to raw key or English in ja/ko)
        string[] checkKeys = { "gate.title", "gate.mode_passcode", "login.saved_accounts", "density.compact", "nav.custom_nav", "nav.logout", "theme.lookbook", "theme.archive" };
        var enBundle = new DesktopLocaleService("en");
        foreach (string lang in new[] { "zh-CN", "zh-TW", "en", "ja", "ko" })
        {
            var loc = new DesktopLocaleService(lang);
            foreach (string k in checkKeys)
            {
                string val = loc[k];
                Assert.False(string.IsNullOrWhiteSpace(val), $"Empty locale value for {lang}:{k}");
                Assert.NotEqual(k, val);
                if (lang is "ja" or "ko")
                {
                    Assert.NotEqual(enBundle[k], val);
                }
            }
        }
    }

    [Fact]
    public async Task ProbeCloudAuth_ResolvesHttp200HtmlSubpaths_AccessWalls_AndSyncKeyDiagnostics()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "http200-diag"));

        // 1. TryNormalizeCloudUrl strips #fragment, ?query, trailing /index.html/ while preserving proxy subpath
        Assert.True(DualChannelSyncClient.TryNormalizeCloudUrl("https://vrcx.example.com/index.html/#/settings?tab=1", out string idxNorm));
        Assert.Equal("https://vrcx.example.com", idxNorm);
        Assert.True(HmacSigner.TryNormalizeCloudUrl("https://vrcx.example.com:443/vrcx/index.html/", out string proxySubNorm));
        Assert.Equal("https://vrcx.example.com/vrcx", proxySubNorm);

        // 2. DesktopConfig.TryBuildValidatedCandidate clears session cookie across different origins and keeps it within same origin
        var originBaseCfg = new DesktopConfig
        {
            CloudUrl = "https://alpha.example.com",
            CloudAuthMode = DesktopCloudAuthModes.Passcode,
            CloudSessionCookie = "vrcx_cloud_session=alpha_cookie"
        };
        Assert.True(DesktopConfig.TryBuildValidatedCandidate(
            originBaseCfg, "https://alpha.example.com/vrcx/index.html/#/tab", DesktopCloudAuthModes.Passcode,
            "", false, "", "zh-CN", out var sameOriginCand, out string sameNorm, out _));
        Assert.Equal("https://alpha.example.com/vrcx", sameNorm);
        Assert.Equal("vrcx_cloud_session=alpha_cookie", sameOriginCand.CloudSessionCookie);

        Assert.True(DesktopConfig.TryBuildValidatedCandidate(
            originBaseCfg, "https://beta.example.com", DesktopCloudAuthModes.Passcode,
            "", false, "", "zh-CN", out var diffOriginCand, out string diffNorm, out _));
        Assert.Equal("https://beta.example.com", diffNorm);
        Assert.Equal(string.Empty, diffOriginCand.CloudSessionCookie);

        // 3. SPA sub-path returning HTTP 200 HTML rebases cleanly, sends Bearer + X-Sync-Key + X-Device-Id + Origin, and TestConnectionAsync uses rebased root
        var seenPaths = new List<string>();
        string? seenBearer = null;
        string? seenSyncKeyHeader = null;
        string? seenDeviceId = null;
        string? seenOrigin = null;
        string? seenPullPath = null;
        var subpathSpaHandler = new StubHttpMessageHandler((req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            seenPaths.Add(p);
            if (p == "/api/auth/me")
            {
                seenBearer = req.Headers.Authorization?.ToString();
                seenSyncKeyHeader = req.Headers.TryGetValues("X-Sync-Key", out var sk) ? sk.FirstOrDefault() : null;
                seenDeviceId = req.Headers.TryGetValues("X-Device-Id", out var dv) ? dv.FirstOrDefault() : null;
                seenOrigin = req.Headers.TryGetValues("Origin", out var og) ? og.FirstOrDefault() : null;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true,\"authMode\":\"device_key\"}}", Encoding.UTF8, "application/json")
                });
            }
            if (p.StartsWith("/settings/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<!doctype html><html><body>SPA</body></html>", Encoding.UTF8, "text/html")
                });
            }
            if (p == "/api/desktop/rss/manifest.js")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("(function(k,d){window.__VRCX__[k]=d;})(\"manifest\",{\"changed\":false,\"chunks\":[]});", Encoding.UTF8, "application/javascript")
                });
            }
            if (p == "/api/agent/sync/pull")
            {
                seenPullPath = p;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"deviceName\":\"Desk-1\",\"syncIntervalSeconds\":60,\"commands\":[]}}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(subpathSpaHandler)))
        {
            var probeCfg = new DesktopConfig
            {
                CloudUrl = "https://worker.example.com/settings",
                SyncSecret = "vrcx_sync_rebased_key"
            };
            var rebased = await client.ProbeAndAuthenticateCloudAsync(probeCfg);
            Assert.True(rebased.Ok);
            Assert.Equal("https://worker.example.com", rebased.NormalizedCloudUrl);
            Assert.Equal("device_key", rebased.AuthMode);
            Assert.Equal("/settings/api/auth/me", seenPaths[0]);
            Assert.Equal("Bearer vrcx_sync_rebased_key", seenBearer);
            Assert.Equal("vrcx_sync_rebased_key", seenSyncKeyHeader);
            Assert.False(string.IsNullOrWhiteSpace(seenDeviceId));
            Assert.Equal("https://worker.example.com", seenOrigin);

            var (connOk, _, pullRes) = await client.TestConnectionAsync(probeCfg);
            Assert.True(connOk);
            Assert.NotNull(pullRes);
            Assert.Equal("/api/agent/sync/pull", seenPullPath);
        }

        // 4. Reverse-proxy subpath failing (proxy 502 HTML and root also HTML) MUST NOT overwrite proxy subpath in NormalizedCloudUrl
        var proxyDownHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<!doctype html><html><body>502 Bad Gateway</body></html>", Encoding.UTF8, "text/html")
        }));
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(proxyDownHandler)))
        {
            var proxyFail = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://proxy.example.com/vrcx",
                SyncSecret = "vrcx_sync_proxy_key"
            });
            Assert.False(proxyFail.Ok);
            Assert.False(proxyFail.Unauthorized);
            Assert.Equal(string.Empty, proxyFail.NormalizedCloudUrl);
            Assert.DoesNotContain("`", proxyFail.Message, StringComparison.Ordinal);
        }

        // 5. Outer Cloudflare Access 302 empty redirect & 200 HTML wall (in both SyncKey & Passcode) report Access block with zero "(HTTP 200)" / backticks
        var cf302Handler = new StubHttpMessageHandler((_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://team.cloudflareaccess.com/cdn-cgi/access/login");
            return Task.FromResult(r);
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(cf302Handler)))
        {
            var rSync = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://wall302.example.com",
                SyncSecret = "vrcx_sync_wall_key"
            });
            Assert.False(rSync.Ok);
            Assert.False(rSync.Unauthorized);
            Assert.Contains("Cloudflare Access", rSync.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("HTTP 302", rSync.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("`", rSync.Message, StringComparison.Ordinal);

            var rPass = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://wall302.example.com",
                CloudAuthMode = DesktopCloudAuthModes.Passcode
            }, passcode: "pw");
            Assert.False(rPass.Ok);
            Assert.False(rPass.Unauthorized);
            Assert.Contains("Cloudflare Access", rPass.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("`", rPass.Message, StringComparison.Ordinal);
        }

        // 6. Passcode mode: real Cloudflare subpath (/login -> POST /login/api/auth/login -> 401 JSON) rebases cleanly,
        //    first-round TOTP gate discovery populates RequiresTotp, Max-Age=-1 clears old cookie, and same-host HTTP->HTTPS redirect retains Set-Cookie
        var passSubHandler = new StubHttpMessageHandler((req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            string cookie = req.Headers.TryGetValues("Cookie", out var cv) ? string.Join("; ", cv) : string.Empty;
            if (p.StartsWith("/login/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED\",\"message\":\"Authentication required\"}}", Encoding.UTF8, "application/json")
                });
            }
            if (req.RequestUri.Scheme == Uri.UriSchemeHttp)
            {
                var redir = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                redir.Headers.Location = new Uri("https://" + req.RequestUri.Host + req.RequestUri.PathAndQuery);
                redir.Headers.TryAddWithoutValidation("Set-Cookie", "hop_tag=hop1; Path=/");
                return Task.FromResult(redir);
            }
            if (p == "/api/auth/login" && req.Method == HttpMethod.Post)
            {
                string rawBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var bodyObj = Newtonsoft.Json.Linq.JObject.Parse(rawBody);
                if (string.IsNullOrWhiteSpace(bodyObj.Value<string>("totp")))
                {
                    var errRes = new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"INVALID_CREDENTIALS\",\"message\":\"Invalid credentials\"}}", Encoding.UTF8, "application/json")
                    };
                    errRes.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_cloud_session=; Max-Age=-1; Path=/");
                    return Task.FromResult(errRes);
                }
                var okRes = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true}}", Encoding.UTF8, "application/json")
                };
                okRes.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_cloud_session=totp_cookie_ok; Path=/; HttpOnly");
                return Task.FromResult(okRes);
            }
            if (p == "/api/auth/me")
            {
                bool authed = cookie.Contains("vrcx_cloud_session=totp_cookie_ok", StringComparison.Ordinal);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"ok\":true,\"data\":{{\"authenticated\":{(authed ? "true" : "false")},\"authMode\":\"passcode_session\",\"totpGateEnabled\":true,\"requiresTotp\":true}}}}", Encoding.UTF8, "application/json")
                });
            }
            if (p == "/api/desktop/rss/manifest.js")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("(function(k,d){window.__VRCX__[k]=d;})(\"manifest\",{\"changed\":false,\"chunks\":[]});", Encoding.UTF8, "application/javascript")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(passSubHandler)))
        {
            var passCfg = new DesktopConfig
            {
                CloudUrl = "https://pass-sub.example.com/login",
                CloudAuthMode = DesktopCloudAuthModes.Passcode,
                CloudSessionCookie = "vrcx_cloud_session=stale_old"
            };
            var firstTry = await client.ProbeAndAuthenticateCloudAsync(passCfg, passcode: "good-pass");
            Assert.False(firstTry.Ok);
            Assert.True(firstTry.RequiresTotp);
            Assert.Equal("https://pass-sub.example.com", firstTry.NormalizedCloudUrl);
            Assert.Equal(string.Empty, firstTry.SessionCookie);
            Assert.Contains("密码或动态验证码", firstTry.Message, StringComparison.Ordinal);

            var secondTry = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "http://pass-sub.example.com",
                CloudAuthMode = DesktopCloudAuthModes.Passcode
            }, passcode: "good-pass", totp: "654321");
            Assert.True(secondTry.Ok);
            Assert.Contains("hop_tag=hop1", secondTry.SessionCookie);
            Assert.Contains("vrcx_cloud_session=totp_cookie_ok", secondTry.SessionCookie);
        }

        // 7. Passcode mode transient 502 keeps offline cookie (Unauthorized=false) & Step 2b recheck HTML fails closed
        var pass502Handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("bad gateway text", Encoding.UTF8, "text/plain")
        }));
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(pass502Handler)))
        {
            var r502 = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://gw.example.com",
                CloudAuthMode = DesktopCloudAuthModes.Passcode,
                CloudSessionCookie = "vrcx_cloud_session=keep_me"
            });
            Assert.False(r502.Ok);
            Assert.False(r502.Unauthorized);
            Assert.Equal("vrcx_cloud_session=keep_me", r502.SessionCookie);
        }

        int recheckCount = 0;
        var recheckHtmlHandler = new StubHttpMessageHandler((req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/api/auth/me")
            {
                recheckCount++;
                if (recheckCount >= 2)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("<!doctype html><html><body>WAF</body></html>", Encoding.UTF8, "text/html")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":false,\"authMode\":\"passcode_session\",\"staticPasscodeGateEnabled\":true}}", Encoding.UTF8, "application/json")
                });
            }
            if (p == "/api/auth/static-passcode/verify")
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true}}", Encoding.UTF8, "application/json") };
                r.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_static_gate=ok; Path=/");
                return Task.FromResult(r);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(recheckHtmlHandler)))
        {
            var rHtmlRecheck = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://recheck.example.com",
                CloudAuthMode = DesktopCloudAuthModes.Passcode,
                CloudSessionCookie = "vrcx_cloud_session=primary"
            }, staticPasscode: "phrase");
            Assert.False(rHtmlRecheck.Ok);
            Assert.False(rHtmlRecheck.Unauthorized);
        }

        // 8. BuildSyncKeyRejectedResult matrix + /api/agent/sync probeOnly:true payload validation + zero HTTP 200 / zero backticks
        string[] syncMatrixModes = { "device_key", "cloudflare_access", "bearer_token", "passcode_session", "open_setup" };
        foreach (string mode in syncMatrixModes)
        {
            bool? seenProbeOnly = null;
            int? seenEventsCount = null;
            bool agentShouldOk = mode != "device_key";
            var matrixHandler = new StubHttpMessageHandler(async (req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/auth/me")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"ok\":true,\"data\":{{\"authenticated\":false,\"authMode\":\"{mode}\"}}}}", Encoding.UTF8, "application/json")
                    };
                }
                if (req.RequestUri.AbsolutePath == "/api/agent/sync" && req.Method == HttpMethod.Post)
                {
                    string body = req.Content != null ? await req.Content.ReadAsStringAsync() : "{}";
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(body);
                    seenProbeOnly = obj.Value<bool?>("probeOnly");
                    seenEventsCount = (obj["events"] as Newtonsoft.Json.Linq.JArray)?.Count;
                    return agentShouldOk
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"data\":{\"deviceId\":\"d1\"}}", Encoding.UTF8, "application/json") }
                        : new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED_AGENT\"}}", Encoding.UTF8, "application/json") };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var direct = new LocalVrcDirectClient(store);
            using var client = new CloudWorkerClient(store, direct, new HttpClient(matrixHandler));
            var res = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://matrix.example.com",
                SyncSecret = "vrcx_sync_matrix_secret"
            });
            Assert.False(res.Ok);
            Assert.True(seenProbeOnly);
            Assert.Equal(0, seenEventsCount);
            Assert.Equal(mode, res.AuthMode);
            Assert.DoesNotContain("HTTP 200", res.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("`", res.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("authMode=", res.Message, StringComparison.Ordinal);
            if (mode == "passcode_session") Assert.True(res.SuggestPasscodeFallback);
        }

        // Legacy 64-hex pairing credential gets explicit modern SyncKey guidance without crashing or dead branches
        var legacy64HexHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/auth/me")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":false,\"authMode\":\"device_key\"}}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(legacy64HexHandler)))
        {
            var hexRes = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://hex.example.com",
                SyncSecret = new string('a', 64)
            });
            Assert.False(hexRes.Ok);
            Assert.Contains("64", hexRes.Message, StringComparison.Ordinal);
            Assert.Contains("vrcx_sync_", hexRes.Message, StringComparison.Ordinal);
        }

        // 9. Step 3: text/plain manifest.js fails closed, /api/bootstrap HTML fails without reporting 404, and CloudRequestAsync blocks HTML 200
        var step3InvalidManifestHandler = new StubHttpMessageHandler((req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/api/auth/me")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true,\"authMode\":\"device_key\"}}", Encoding.UTF8, "application/json")
                });
            }
            if (p == "/api/desktop/rss/manifest.js")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("plain text firewall block", Encoding.UTF8, "text/plain")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(step3InvalidManifestHandler)))
        {
            var badManifest = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://bad-rss.example.com",
                SyncSecret = "vrcx_sync_any_key"
            });
            Assert.False(badManifest.Ok);
            Assert.False(badManifest.Unauthorized);
            Assert.Contains("RSS 清单", badManifest.Message, StringComparison.Ordinal);
        }

        var step3Bootstrap502Handler = new StubHttpMessageHandler((req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/api/auth/me")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true,\"authMode\":\"device_key\"}}", Encoding.UTF8, "application/json")
                });
            }
            if (p == "/api/desktop/rss/manifest.js")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (p == "/api/bootstrap")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
                {
                    Content = new StringContent("<!doctype html><html><body>502</body></html>", Encoding.UTF8, "text/html")
                });
            }
            if (p == "/api/feed")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<!doctype html><html><body>HTML</body></html>", Encoding.UTF8, "text/html")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(step3Bootstrap502Handler)))
        {
            var bootErrRes = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://boot502.example.com",
                SyncSecret = "vrcx_sync_any_key"
            });
            Assert.False(bootErrRes.Ok);
            Assert.DoesNotContain("HTTP 404", bootErrRes.Message, StringComparison.Ordinal);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.CloudRequestAsync(new DesktopConfig
                {
                    CloudUrl = "https://boot502.example.com",
                    SyncSecret = "vrcx_sync_any_key"
                }, HttpMethod.Get, "/api/feed"));
        }
    }

    [Fact]
    public async Task ProbeCloudAuth_OpenSetupStaticAndTotpGates_AndUnifiedSyncKeyMessaging()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "open-setup-gates"));

        // 1. Legacy open_setup Worker with static passphrase gate:
        //    - SyncKey mode auto-suggests fallback with RequiresPasscode=false & RequiresStaticPasscode=true (unified wording)
        //    - Passcode mode unlocks directly via /api/auth/static-passcode/verify WITHOUT prior CloudSessionCookie or calling /api/auth/login
        int loginCalls = 0;
        string? seenPhrase = null;
        var openStaticHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            string cookie = req.Headers.TryGetValues("Cookie", out var cv) ? string.Join("; ", cv) : string.Empty;
            if (p == "/api/auth/login")
            {
                loginCalls++;
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"PASSCODE_LOGIN_DISABLED\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (p == "/api/auth/me")
            {
                bool verified = cookie.Contains("vrcx_static_gate=ok_open", StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"ok\":true,\"data\":{{\"authenticated\":{(verified ? "true" : "false")},\"primaryAuthenticated\":true,\"authMode\":\"open_setup\",\"staticPasscodeGateEnabled\":true,\"staticPasscodeVerified\":{(verified ? "true" : "false")}}}}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (p == "/api/agent/sync" && req.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"deviceId\":\"win-legacy-1\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (p == "/api/auth/static-passcode/verify" && req.Method == HttpMethod.Post)
            {
                string body = req.Content != null ? await req.Content.ReadAsStringAsync() : "{}";
                seenPhrase = Newtonsoft.Json.Linq.JObject.Parse(body).Value<string>("passphrase");
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true}}", Encoding.UTF8, "application/json")
                };
                ok.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_static_gate=ok_open; Path=/; HttpOnly");
                return ok;
            }
            if (p == "/api/desktop/rss/manifest.js")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (p == "/api/bootstrap")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"part\":\"core\"}}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(openStaticHandler)))
        {
            var syncRejected = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://open-static.example.com",
                SyncSecret = "vrcx_sync_universal_key"
            });
            Assert.False(syncRejected.Ok);
            Assert.True(syncRejected.SuggestPasscodeFallback);
            Assert.False(syncRejected.RequiresPasscode);
            Assert.True(syncRejected.RequiresStaticPasscode);
            Assert.Contains("通用同步密钥", syncRejected.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("桌面同步密钥", syncRejected.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("同步设备 -> 创建同步密钥", syncRejected.Message, StringComparison.Ordinal);

            var unlocked = await client.ProbeAndAuthenticateCloudAsync(
                new DesktopConfig
                {
                    CloudUrl = "https://open-static.example.com",
                    CloudAuthMode = DesktopCloudAuthModes.Passcode
                },
                passcode: null,
                totp: null,
                staticPasscode: "open-secret-phrase");
            Assert.True(unlocked.Ok);
            Assert.True(unlocked.IsLegacyWorker);
            Assert.Equal("open-secret-phrase", seenPhrase);
            Assert.Contains("vrcx_static_gate=ok_open", unlocked.SessionCookie, StringComparison.Ordinal);
            Assert.Equal(0, loginCalls);
        }

        // 2. Standalone 2FA gate (both open_setup without primary cookie & passcode_session with existing primary cookie)
        //    verifies via /api/auth/2fa/verify using `code` field and NEVER calls /api/auth/login when passcode is omitted.
        int totpLoginCalls = 0;
        string? seen2faCode = null;
        var standalone2faHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            string cookie = req.Headers.TryGetValues("Cookie", out var cv) ? string.Join("; ", cv) : string.Empty;
            if (p == "/api/auth/login")
            {
                totpLoginCalls++;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }
            if (p == "/api/auth/me")
            {
                bool has2fa = cookie.Contains("vrcx_2fa_trust=ok_2fa", StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"ok\":true,\"data\":{{\"authenticated\":{(has2fa ? "true" : "false")},\"primaryAuthenticated\":true,\"authMode\":\"passcode_session\",\"totpGateEnabled\":true,\"totpVerified\":{(has2fa ? "true" : "false")}}}}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (p == "/api/auth/2fa/verify" && req.Method == HttpMethod.Post)
            {
                string body = req.Content != null ? await req.Content.ReadAsStringAsync() : "{}";
                seen2faCode = Newtonsoft.Json.Linq.JObject.Parse(body).Value<string>("code");
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true}}", Encoding.UTF8, "application/json")
                };
                ok.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_2fa_trust=ok_2fa; Path=/; HttpOnly");
                return ok;
            }
            if (p == "/api/desktop/rss/manifest.js")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("(function(k,d){window.__VRCX__[k]=d;})(\"manifest\",{\"changed\":false,\"chunks\":[]});", Encoding.UTF8, "application/javascript")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(standalone2faHandler)))
        {
            var twoFaOk = await client.ProbeAndAuthenticateCloudAsync(
                new DesktopConfig
                {
                    CloudUrl = "https://2fa-only.example.com",
                    CloudAuthMode = DesktopCloudAuthModes.Passcode,
                    CloudSessionCookie = "vrcx_cloud_session=keep_primary"
                },
                passcode: null,
                totp: "123456");
            Assert.True(twoFaOk.Ok);
            Assert.Equal("123456", seen2faCode);
            Assert.Equal(0, totpLoginCalls);
            Assert.Contains("vrcx_cloud_session=keep_primary", twoFaOk.SessionCookie, StringComparison.Ordinal);
            Assert.Contains("vrcx_2fa_trust=ok_2fa", twoFaOk.SessionCookie, StringComparison.Ordinal);
        }

        // 3. Revoked device_key guidance points accurately to 「云端中心 -> 同步密钥」
        var revokedKeyHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/auth/me")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":false,\"authMode\":\"device_key\"}}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(revokedKeyHandler)))
        {
            var revoked = await client.ProbeAndAuthenticateCloudAsync(new DesktopConfig
            {
                CloudUrl = "https://revoked.example.com",
                SyncSecret = "vrcx_sync_revoked_key"
            });
            Assert.False(revoked.Ok);
            Assert.Contains("云端中心 -> 同步密钥", revoked.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("同步设备 -> 创建同步密钥", revoked.Message, StringComparison.Ordinal);
        }

        // 4. Two-step passcode_session + static gate using PendingCloudSessionState:
        //    Step 1 with primary password only returns RequiresPasscode=false + SessionCookie;
        //    Step 2 injects pending cookie for same origin (never cross-origin!) and succeeds with passcode:null!
        int twoStepLoginCalls = 0;
        var twoStepHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            string cookie = req.Headers.TryGetValues("Cookie", out var cv) ? string.Join("; ", cv) : string.Empty;
            if (p == "/api/auth/login")
            {
                twoStepLoginCalls++;
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":false}}", Encoding.UTF8, "application/json")
                };
                ok.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_cloud_session=primary_tok_2step; Path=/; HttpOnly");
                return ok;
            }
            if (p == "/api/auth/me")
            {
                bool hasPrimary = cookie.Contains("vrcx_cloud_session=primary_tok_2step", StringComparison.Ordinal);
                bool hasStatic = cookie.Contains("vrcx_static_gate=static_tok_2step", StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"ok\":true,\"data\":{{\"authenticated\":{(hasPrimary && hasStatic ? "true" : "false")},\"primaryAuthenticated\":{(hasPrimary ? "true" : "false")},\"authMode\":\"passcode_session\",\"staticPasscodeGateEnabled\":true,\"staticPasscodeVerified\":{(hasStatic ? "true" : "false")}}}}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (p == "/api/auth/static-passcode/verify")
            {
                if (!cookie.Contains("vrcx_cloud_session=primary_tok_2step", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED\",\"message\":\"Primary authentication required\"}}", Encoding.UTF8, "application/json")
                    };
                }
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true}}", Encoding.UTF8, "application/json")
                };
                ok.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_static_gate=static_tok_2step; Path=/; HttpOnly");
                return ok;
            }
            if (p == "/api/desktop/rss/manifest.js")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("(function(k,d){window.__VRCX__[k]=d;})(\"manifest\",{\"changed\":false,\"chunks\":[]});", Encoding.UTF8, "application/javascript")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(twoStepHandler)))
        {
            var pending = new PendingCloudSessionState();
            var step1Cfg = new DesktopConfig { CloudUrl = "https://two-step.example.com", CloudAuthMode = DesktopCloudAuthModes.Passcode };
            var step1Res = await client.ProbeAndAuthenticateCloudAsync(step1Cfg, passcode: "primary-pass");
            Assert.False(step1Res.Ok);
            Assert.False(step1Res.RequiresPasscode);
            Assert.True(step1Res.RequiresStaticPasscode);
            Assert.Contains("vrcx_cloud_session=primary_tok_2step", step1Res.SessionCookie, StringComparison.Ordinal);

            pending.Store(step1Cfg.CloudUrl, step1Res.SessionCookie);
            Assert.False(pending.TryGetForUrl("https://evil.example.com", out _));
            Assert.True(pending.TryGetForUrl("https://two-step.example.com/subpath", out string injectedCookie));

            var step2Cfg = new DesktopConfig
            {
                CloudUrl = "https://two-step.example.com",
                CloudAuthMode = DesktopCloudAuthModes.Passcode,
                CloudSessionCookie = injectedCookie
            };
            var step2Res = await client.ProbeAndAuthenticateCloudAsync(step2Cfg, passcode: null, staticPasscode: "static-pass");
            Assert.True(step2Res.Ok);
            Assert.Equal(1, twoStepLoginCalls);
            Assert.Contains("vrcx_cloud_session=primary_tok_2step", step2Res.SessionCookie, StringComparison.Ordinal);
            Assert.Contains("vrcx_static_gate=static_tok_2step", step2Res.SessionCookie, StringComparison.Ordinal);
        }

        // 5. Step 2b consumes TOTP + recheck hits 502 MUST short-circuit and NEVER re-submit TOTP to Step 2c (/api/auth/2fa/verify)
        int step2cCallsAfter2b = 0;
        int recheckMeCount = 0;
        var recheck502Handler = new StubHttpMessageHandler((req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/api/auth/me")
            {
                recheckMeCount++;
                if (recheckMeCount == 1)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"ok\":true,\"data\":{\"authenticated\":false,\"primaryAuthenticated\":true,\"authMode\":\"open_setup\",\"staticPasscodeGateEnabled\":true,\"staticPasscodeVerified\":false,\"totpGateEnabled\":true,\"totpVerified\":false}}",
                            Encoding.UTF8,
                            "application/json")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
                {
                    Content = new StringContent("bad gateway", Encoding.UTF8, "text/plain")
                });
            }
            if (p == "/api/auth/static-passcode/verify")
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true,\"totpVerified\":true}}", Encoding.UTF8, "application/json")
                };
                ok.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_static_gate=ok_2b; Path=/");
                ok.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_2fa_trust=ok_2b_totp; Path=/");
                return Task.FromResult(ok);
            }
            if (p == "/api/auth/2fa/verify")
            {
                step2cCallsAfter2b++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"TOTP_CODE_REUSED\"}}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(recheck502Handler)))
        {
            var r = await client.ProbeAndAuthenticateCloudAsync(
                new DesktopConfig { CloudUrl = "https://recheck-502.example.com", CloudAuthMode = DesktopCloudAuthModes.Passcode },
                passcode: null,
                totp: "112233",
                staticPasscode: "phrase-ok");
            Assert.False(r.Ok);
            Assert.False(r.Unauthorized);
            Assert.False(r.RequiresPasscode);
            Assert.Equal(0, step2cCallsAfter2b);
            Assert.Contains("502", r.Message, StringComparison.Ordinal);
        }

        // 5b. Passcode + TOTP "Test Connection -> immediate Save & Connect" reuses fresh PendingCloudSessionState,
        //     overrides any stale same-origin disk cookie, and NEVER re-posts /api/auth/login without TOTP.
        int testThenSaveLoginCalls = 0;
        var testThenSaveHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            string cookie = req.Headers.TryGetValues("Cookie", out var cv) ? string.Join("; ", cv) : string.Empty;
            if (p == "/api/auth/login")
            {
                testThenSaveLoginCalls++;
                string rawBody = req.Content != null ? await req.Content.ReadAsStringAsync() : "{}";
                var obj = Newtonsoft.Json.Linq.JObject.Parse(rawBody);
                if (obj.Value<string>("passcode") == "p1" && obj.Value<string>("totp") == "654321" && testThenSaveLoginCalls == 1)
                {
                    var ok = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"ok\":true,\"data\":{\"authenticated\":true}}", Encoding.UTF8, "application/json")
                    };
                    ok.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_cloud_session=fresh_totp_session; Path=/; HttpOnly");
                    return ok;
                }
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"INVALID_CREDENTIALS\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (p == "/api/auth/me")
            {
                bool authed = cookie.Contains("vrcx_cloud_session=fresh_totp_session", StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"ok\":true,\"data\":{{\"authenticated\":{(authed ? "true" : "false")},\"primaryAuthenticated\":{(authed ? "true" : "false")},\"authMode\":\"passcode_session\",\"requiresTotp\":true,\"totpGateEnabled\":true,\"totpVerified\":{(authed ? "true" : "false")}}}}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (p == "/api/desktop/rss/manifest.js")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("(function(k,d){window.__VRCX__[k]=d;})(\"manifest\",{\"changed\":false,\"chunks\":[]});", Encoding.UTF8, "application/javascript")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(testThenSaveHandler)))
        {
            var diskStaleCfg = new DesktopConfig
            {
                CloudUrl = "https://totp-reuse.example.com",
                CloudAuthMode = DesktopCloudAuthModes.Passcode,
                CloudSessionCookie = "vrcx_cloud_session=stale_expired_disk_cookie"
            };
            var pendingReuse = new PendingCloudSessionState();

            var testProbe = await client.ProbeAndAuthenticateCloudAsync(diskStaleCfg.Clone(), passcode: "p1", totp: "654321");
            Assert.True(testProbe.Ok);
            Assert.Contains("vrcx_cloud_session=fresh_totp_session", testProbe.SessionCookie, StringComparison.Ordinal);
            pendingReuse.Store(diskStaleCfg.CloudUrl, testProbe.SessionCookie);

            // Simulate clicking Save immediately after Test: raw passcode/TOTP boxes were cleared;
            // TryBuildValidatedCandidate preserves the stale same-origin disk cookie, then pendingReuse overrides it!
            Assert.True(DesktopConfig.TryBuildValidatedCandidate(
                diskStaleCfg, "https://totp-reuse.example.com", DesktopCloudAuthModes.Passcode,
                "", false, "", "zh-CN", out var saveCand, out _, out _));
            Assert.Equal("vrcx_cloud_session=stale_expired_disk_cookie", saveCand.CloudSessionCookie);
            Assert.True(pendingReuse.TryGetForUrl(saveCand.CloudUrl, out string freshCookie));
            saveCand.CloudSessionCookie = freshCookie;

            var saveProbe = await client.ProbeAndAuthenticateCloudAsync(saveCand, passcode: null, totp: null);
            Assert.True(saveProbe.Ok);
            Assert.Equal(1, testThenSaveLoginCalls);
            Assert.Contains("vrcx_cloud_session=fresh_totp_session", saveProbe.SessionCookie, StringComparison.Ordinal);
        }

        // 6. Legacy Worker missing primaryAuthenticated + expired vrcx_cloud_session hitting 401 UNAUTHORIZED (Primary authentication required)
        //    must self-heal: clear stale cookie, set RequiresPasscode=true, and NOT mistranslate as wrong static passphrase.
        var expiredPrimaryHandler = new StubHttpMessageHandler((req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/api/auth/me")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"ok\":true,\"data\":{\"authenticated\":false,\"authMode\":\"passcode_session\",\"staticPasscodeGateEnabled\":true}}",
                        Encoding.UTF8,
                        "application/json")
                });
            }
            if (p == "/api/auth/static-passcode/verify")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED\",\"message\":\"Primary authentication required\"}}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(expiredPrimaryHandler)))
        {
            var r = await client.ProbeAndAuthenticateCloudAsync(
                new DesktopConfig
                {
                    CloudUrl = "https://stale-primary.example.com",
                    CloudAuthMode = DesktopCloudAuthModes.Passcode,
                    CloudSessionCookie = "vrcx_cloud_session=expired_123"
                },
                passcode: null,
                staticPasscode: "valid-static-phrase");
            Assert.False(r.Ok);
            Assert.True(r.Unauthorized);
            Assert.True(r.RequiresPasscode);
            Assert.Equal(string.Empty, r.SessionCookie);
            Assert.Contains("主会话已失效", r.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("静态安全口令不正确", r.Message, StringComparison.Ordinal);
        }

        // 7. Standalone 2FA failure branches (TOTP_CODE_REUSED / INVALID_TOTP / HTML wall) + open_setup pure 2FA without cookie
        foreach (var (status, contentType, body, expectedSubstr) in new[]
        {
            (HttpStatusCode.Unauthorized, "application/json", "{\"ok\":false,\"error\":{\"code\":\"TOTP_CODE_REUSED\",\"message\":\"Verification code already used\"}}", "已使用过"),
            (HttpStatusCode.Unauthorized, "application/json", "{\"ok\":false,\"error\":{\"code\":\"INVALID_TOTP\",\"message\":\"Invalid 6-digit verification code\"}}", "不正确或已过期"),
            (HttpStatusCode.OK, "text/html", "<!doctype html><html><body>WAF</body></html>", "网页 HTML")
        })
        {
            var err2faHandler = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/auth/me")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"ok\":true,\"data\":{\"authenticated\":false,\"primaryAuthenticated\":true,\"authMode\":\"open_setup\",\"totpGateEnabled\":true,\"totpVerified\":false}}",
                            Encoding.UTF8,
                            "application/json")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, contentType)
                });
            });
            using var direct = new LocalVrcDirectClient(store);
            using var client = new CloudWorkerClient(store, direct, new HttpClient(err2faHandler));
            var r = await client.ProbeAndAuthenticateCloudAsync(
                new DesktopConfig { CloudUrl = "https://2fa-err.example.com", CloudAuthMode = DesktopCloudAuthModes.Passcode },
                passcode: null,
                totp: "000000");
            Assert.False(r.Ok);
            Assert.True(r.RequiresTotp);
            Assert.False(r.RequiresPasscode);
            Assert.Contains(expectedSubstr, r.Message, StringComparison.Ordinal);
        }

        // 8. Five-language unified Sync Key & conn.desc symmetry check
        foreach (string lang in new[] { "zh-CN", "zh-TW", "en", "ja", "ko" })
        {
            var loc = new DesktopLocaleService(lang);
            Assert.False(string.IsNullOrWhiteSpace(loc["conn.secret"]));
            Assert.False(string.IsNullOrWhiteSpace(loc["conn.desc"]));
            Assert.False(string.IsNullOrWhiteSpace(loc["gate.mode_sync_key"]));
            Assert.False(string.IsNullOrWhiteSpace(loc["gate.mode_passcode"]));
            Assert.DoesNotContain("VRCX.Agent", loc["conn.secret"], StringComparison.Ordinal);
        }
        Assert.Contains("通用", new DesktopLocaleService("zh-CN")["conn.secret"], StringComparison.Ordinal);
        Assert.Contains("密码", new DesktopLocaleService("zh-CN")["conn.desc"], StringComparison.Ordinal);
        Assert.Contains("Passcode", new DesktopLocaleService("en")["conn.desc"], StringComparison.Ordinal);
        Assert.DoesNotContain("Sync Key", new DesktopLocaleService("ja")["conn.desc"], StringComparison.Ordinal);
        Assert.DoesNotContain("Sync Key", new DesktopLocaleService("ko")["conn.desc"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task CloudVrchatSessionReuse_HydratesBase64Cookies_ReusesCloudLoginWithoutReauth_AndFallsBackSafely()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "cloud-vrc-reuse"));

        // 1. Canonical Worker Base64 JSON cookie encode/decode + legacy plaintext compatibility
        var sampleJar = new Dictionary<string, string>
        {
            ["auth"] = "authcookie_cloud_123",
            ["twoFactorAuth"] = "tfa_cloud_456"
        };
        string encoded = LocalVrcDirectClient.EncodeCloudCookiePayload(sampleJar);
        Assert.False(string.IsNullOrWhiteSpace(encoded));
        Dictionary<string, string> decoded = LocalVrcDirectClient.DecodeCloudCookiePayload(encoded);
        Assert.Equal("authcookie_cloud_123", decoded["auth"]);
        Assert.Equal("tfa_cloud_456", decoded["twoFactorAuth"]);

        Dictionary<string, string> fromLegacy = LocalVrcDirectClient.DecodeCloudCookiePayload("auth=legacy_a; twoFactorAuth=legacy_b");
        Assert.Equal("legacy_a", fromLegacy["auth"]);
        Assert.Equal("legacy_b", fromLegacy["twoFactorAuth"]);

        // Default DesktopConfig uses Cloud relay (1:1 Web parity)
        Assert.False(new DesktopConfig().LocalDirectVrcApi);

        // 2. Existing Cloud VRChat login is reused immediately even when persisted legacy config has LocalDirectVrcApi=true
        //    and direct api.vrchat.cloud is unreachable (no local proxy)
        var legacyDirectCfg = new DesktopConfig
        {
            CloudUrl = "https://cloud-logged.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            LocalDirectVrcApi = true
        };
        store.SaveConfig(legacyDirectCfg);

        int unreachableDirectAttempts = 0;
        var failingDirectHandler = new StubHttpMessageHandler((_, _) =>
        {
            unreachableDirectAttempts++;
            throw new HttpRequestException("Simulated blocked direct connection to api.vrchat.cloud");
        });

        int cloudExecCalls = 0;
        var cloudLoggedInHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                cloudExecCalls++;
                string body = await req.Content!.ReadAsStringAsync(ct);
                JObject payload = JObject.Parse(body);
                string targetUrl = payload.Value<string>("url") ?? string.Empty;
                if (targetUrl.EndsWith("/api/1/auth/user", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{\\\"id\\\":\\\"usr_cloud_already\\\",\\\"displayName\\\":\\\"PrincessCloud\\\",\\\"username\\\":\\\"princess\\\"}\"}}",
                            Encoding.UTF8,
                            "application/json")
                    };
                }
                if (targetUrl.Contains("/api/1/auth/user/friends", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"[{\\\"id\\\":\\\"usr_f1\\\",\\\"displayName\\\":\\\"Alice\\\",\\\"status\\\":\\\"active\\\"}]\"}}",
                            Encoding.UTF8,
                            "application/json")
                    };
                }
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using (var direct = new LocalVrcDirectClient(store, new HttpClient(failingDirectHandler), new HttpClient(cloudLoggedInHandler)))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(cloudLoggedInHandler)))
        {
            CurrentUserProfile? user = await client.FetchCurrentVrchatUserAsync(legacyDirectCfg);
            Assert.NotNull(user);
            Assert.Equal("usr_cloud_already", user!.UserId);
            Assert.Equal("PrincessCloud", user.DisplayName);
            Assert.Equal(0, unreachableDirectAttempts);
            Assert.True(client.IsUsingCloudRelayForSession);

            // Subsequent VRChat API calls stay on Cloud relay without stalling on unreachable local direct
            var friends = await client.FetchVrchatFriendsDirectAsync(legacyDirectCfg, offline: false);
            Assert.Single(friends);
            Assert.Equal("Alice", friends[0].DisplayName);
            Assert.Equal(0, unreachableDirectAttempts);
            Assert.Equal(2, cloudExecCalls);
        }

        // 3. When online Agent returns 401 on /api/vrc/execute, automatically retries with preferCloudDirect=true to use Cloud Vault
        int agentFallbackStage = 0;
        var agent401ThenVaultHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                string body = await req.Content!.ReadAsStringAsync(ct);
                JObject payload = JObject.Parse(body);
                bool preferCloudDirect = payload.Value<bool?>("preferCloudDirect") == true;
                agentFallbackStage++;
                if (!preferCloudDirect)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"ok\":true,\"data\":{\"status\":401,\"route\":\"agent_residential_ip\",\"data\":\"{\\\"error\\\":{\\\"message\\\":\\\"Requires Authentication\\\"}}\"}}",
                            Encoding.UTF8,
                            "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{\\\"id\\\":\\\"usr_vault_ok\\\",\\\"displayName\\\":\\\"VaultUser\\\"}\"}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(agent401ThenVaultHandler)))
        {
            var cfgCloud = new DesktopConfig
            {
                CloudUrl = "https://vault-retry.example.com",
                SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
                LocalDirectVrcApi = false
            };
            CurrentUserProfile? user = await client.FetchCurrentVrchatUserAsync(cfgCloud);
            Assert.NotNull(user);
            Assert.Equal("usr_vault_ok", user!.UserId);
            Assert.Equal(2, agentFallbackStage);
        }

        // 4. When Cloud truly has no VRChat session (401), returns null (stays at Stage 2 Login);
        //    when Cloud Worker itself returns 401, propagates CloudUnauthorizedException (never swallowed)
        var cloudUnauthVrcHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"ok\":true,\"data\":{\"status\":401,\"route\":\"cloud_direct\",\"data\":\"{\\\"error\\\":{\\\"message\\\":\\\"Requires Authentication\\\"}}\"}}",
                Encoding.UTF8,
                "application/json")
        }));
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(cloudUnauthVrcHandler)))
        {
            var cfg = new DesktopConfig
            {
                CloudUrl = "https://no-vrc.example.com",
                SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
                LocalDirectVrcApi = false
            };
            Assert.Null(await client.FetchCurrentVrchatUserAsync(cfg));
        }

        var worker401Handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED\",\"message\":\"Invalid token\"}}", Encoding.UTF8, "application/json")
        }));
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(worker401Handler)))
        {
            var cfg = new DesktopConfig
            {
                CloudUrl = "https://worker-401.example.com",
                SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
                LocalDirectVrcApi = false
            };
            await Assert.ThrowsAsync<CloudUnauthorizedException>(() => client.FetchCurrentVrchatUserAsync(cfg));
        }

        // 5. When Cloud disables fallback (503 AGENT_OFFLINE_READONLY) and LocalDirectVrcApi=true,
        //    hydrates Base64 JSON cookies from GET /api/vrc/cookies (with X-Sync-Key) and recovers via local direct;
        //    also verifies stale local cookie 401 triggers force-refresh from Cloud Base64 jar
        var directRecoveryStore = new DesktopConfigStore(Path.Combine(_tempDir, "cloud-503-direct-recovery"));
        var directRecoveryCfg = new DesktopConfig
        {
            CloudUrl = "https://fallback-off.example.com",
            SyncSecret = "vrcx_sync_abcdef0123456789abcdef0123456789",
            LocalDirectVrcApi = true
        };
        directRecoveryStore.SaveConfig(directRecoveryCfg);

        string cloudB64Fresh = LocalVrcDirectClient.EncodeCloudCookiePayload(new Dictionary<string, string>
        {
            ["auth"] = "authcookie_fresh_from_cloud",
            ["twoFactorAuth"] = "tfa_fresh_789"
        });
        int cookieGetCount = 0;
        int cloud503ExecuteCalls = 0;
        string? seenCookieGetSyncKey = null;
        var cloud503WithCookiesHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                cloud503ExecuteCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"AGENT_OFFLINE_READONLY\",\"message\":\"Cloud direct fallback is disabled\"}}", Encoding.UTF8, "application/json")
                });
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/vrc/cookies")
            {
                cookieGetCount++;
                if (req.Headers.TryGetValues("X-Sync-Key", out var sk)) seenCookieGetSyncKey = sk.FirstOrDefault();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        new JObject
                        {
                            ["ok"] = true,
                            ["data"] = new JObject
                            {
                                ["cookies"] = cloudB64Fresh,
                                ["count"] = 2
                            }
                        }.ToString(),
                        Encoding.UTF8,
                        "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        int directVrcAttempts = 0;
        var vrcNeedsFreshCookieHandler = new StubHttpMessageHandler((req, _) =>
        {
            directVrcAttempts++;
            string cookie = req.Headers.TryGetValues("Cookie", out var cv) ? string.Join("; ", cv) : string.Empty;
            if (cookie.Contains("auth=authcookie_fresh_from_cloud", StringComparison.Ordinal) &&
                cookie.Contains("twoFactorAuth=tfa_fresh_789", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":\"usr_direct_b64_ok\",\"displayName\":\"DirectRecovered\"}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":{\"message\":\"Requires Authentication\"}}", Encoding.UTF8, "application/json")
            });
        });

        using (var direct = new LocalVrcDirectClient(directRecoveryStore, new HttpClient(vrcNeedsFreshCookieHandler), new HttpClient(cloud503WithCookiesHandler)))
        using (var client = new CloudWorkerClient(directRecoveryStore, direct, new HttpClient(cloud503WithCookiesHandler)))
        {
            // Seed a stale local cookie first to also test 401 -> force refresh from Cloud Base64 jar
            await direct.SetCookiesAsync(directRecoveryCfg, "auth=stale_expired_cookie", syncToCloud: false, CancellationToken.None);
            Assert.True(direct.HasLocalAuthCookie);

            CurrentUserProfile? user = await client.FetchCurrentVrchatUserAsync(directRecoveryCfg);
            Assert.NotNull(user);
            Assert.Equal("usr_direct_b64_ok", user!.UserId);
            Assert.Equal("DirectRecovered", user.DisplayName);
            Assert.Equal(directRecoveryCfg.SyncSecret, seenCookieGetSyncKey);
            Assert.Equal(1, cookieGetCount);
            Assert.Equal(2, directVrcAttempts);
            Assert.Equal(0, cloud503ExecuteCalls);
        }

        // 5b. Empty local jar + Cloud 503 AGENT_OFFLINE_READONLY -> MUST NOT double-call /api/vrc/execute (strictly 1 call),
        //     then hydrates Base64 jar on demand and signs in directly when LocalDirectVrcApi=true
        var emptyJar503Store = new DesktopConfigStore(Path.Combine(_tempDir, "cloud-503-empty-jar"));
        emptyJar503Store.SaveConfig(directRecoveryCfg);
        cookieGetCount = 0;
        directVrcAttempts = 0;
        cloud503ExecuteCalls = 0;
        using (var direct = new LocalVrcDirectClient(emptyJar503Store, new HttpClient(vrcNeedsFreshCookieHandler), new HttpClient(cloud503WithCookiesHandler)))
        using (var client = new CloudWorkerClient(emptyJar503Store, direct, new HttpClient(cloud503WithCookiesHandler)))
        {
            Assert.False(direct.HasLocalAuthCookie);
            CurrentUserProfile? user = await client.FetchCurrentVrchatUserAsync(directRecoveryCfg);
            Assert.NotNull(user);
            Assert.Equal("usr_direct_b64_ok", user!.UserId);
            Assert.Equal(1, cloud503ExecuteCalls);
            Assert.Equal(1, cookieGetCount);
            Assert.Equal(1, directVrcAttempts);
            Assert.True(direct.HasLocalAuthCookie);
        }

        // 5c. Default LocalDirectVrcApi=false + Cloud 503 AGENT_OFFLINE_READONLY -> strictly 1 call, returns TransientError with clear Chinese guidance (NOT "请核对密码")
        cloud503ExecuteCalls = 0;
        using (var direct = new LocalVrcDirectClient(emptyJar503Store, new HttpClient(vrcNeedsFreshCookieHandler), new HttpClient(cloud503WithCookiesHandler)))
        using (var client = new CloudWorkerClient(emptyJar503Store, direct, new HttpClient(cloud503WithCookiesHandler)))
        {
            var defaultCloudCfg = new DesktopConfig
            {
                CloudUrl = "https://fallback-off.example.com",
                SyncSecret = "vrcx_sync_abcdef0123456789abcdef0123456789",
                LocalDirectVrcApi = false
            };
            VrchatSessionProbeResult probe503 = await client.ProbeCurrentVrchatSessionAsync(defaultCloudCfg);
            Assert.Equal(VrchatSessionProbeStatus.TransientError, probe503.Status);
            Assert.True(probe503.IsCloudFallbackDisabled);
            Assert.Equal(1, cloud503ExecuteCalls);
            Assert.Contains("本机直连", probe503.ErrorMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("核对密码", probe503.ErrorMessage, StringComparison.Ordinal);
        }

        // 6. LoginVrchatAsync falls back seamlessly to Cloud relay when LocalDirectVrcApi=true cannot reach api.vrchat.cloud
        var loginFallbackHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                string body = await req.Content!.ReadAsStringAsync(ct);
                Assert.Contains("Basic ", body, StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{\\\"id\\\":\\\"usr_login_fallback\\\",\\\"displayName\\\":\\\"LoginFallback\\\"}\"}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using (var direct = new LocalVrcDirectClient(store, new HttpClient(failingDirectHandler), new HttpClient(loginFallbackHandler)))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(loginFallbackHandler)))
        {
            var (ok, req2fa, _, user, _) = await client.LoginVrchatAsync(legacyDirectCfg, "alice", "secret");
            Assert.True(ok);
            Assert.False(req2fa);
            Assert.NotNull(user);
            Assert.Equal("usr_login_fallback", user!.UserId);
            Assert.True(client.IsUsingCloudRelayForSession);
        }
    }

    [Fact]
    public async Task CloudExecuteWriteContract_Agent502TwoFactor_AndDirectCookieSafetyHardening()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "hardening-suite"));
        var cloudCfg = new DesktopConfig
        {
            CloudUrl = "https://hardened.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            LocalDirectVrcApi = false
        };
        store.SaveConfig(cloudCfg);

        // 1. /api/vrc/execute write contract: body MUST be JSON string + Content-Type application/json;charset=utf-8
        //    + Agent 502 AGENT_HTTP_ERROR on Basic Auth login retries via preferCloudDirect=true and keeps Vault sticky for 2FA POST
        var recordedExecPayloads = new List<JObject>();
        int loginExecCount = 0;
        var agent502Then2FaHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                JObject p = JObject.Parse(await req.Content!.ReadAsStringAsync(ct));
                recordedExecPayloads.Add(p);
                string target = p.Value<string>("url") ?? string.Empty;
                bool preferDirect = p.Value<bool?>("preferCloudDirect") == true;

                if (target.EndsWith("/api/1/auth/user", StringComparison.Ordinal) &&
                    p["headers"]?["Authorization"] != null)
                {
                    loginExecCount++;
                    if (!preferDirect)
                    {
                        return new HttpResponseMessage(HttpStatusCode.BadGateway)
                        {
                            Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"AGENT_HTTP_ERROR\",\"message\":\"Agent proxy down\"}}", Encoding.UTF8, "application/json")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{\\\"requiresTwoFactorAuth\\\":[\\\"totp\\\"]}\"}}",
                            Encoding.UTF8,
                            "application/json")
                    };
                }
                if (target.EndsWith("/api/1/auth/twofactorauth/totp/verify", StringComparison.Ordinal))
                {
                    // Must stay sticky on Cloud Vault AND send stringified JSON body with JSON Content-Type
                    Assert.True(preferDirect);
                    Assert.Equal(JTokenType.String, p["body"]!.Type);
                    Assert.Contains("\"code\":\"123456\"", p["body"]!.Value<string>());
                    Assert.Contains("application/json", p["headers"]?["Content-Type"]?.Value<string>() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{\\\"verified\\\":true}\"}}", Encoding.UTF8, "application/json")
                    };
                }
                if (target.EndsWith("/api/1/auth/user", StringComparison.Ordinal))
                {
                    Assert.True(preferDirect);
                    // Also verifies ParseCurrentUser handles requiresTwoFactorAuth: null and empty [] cleanly
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{\\\"id\\\":\\\"usr_2fa_ok\\\",\\\"displayName\\\":\\\"TwoFactorOk\\\",\\\"requiresTwoFactorAuth\\\":[]}\"}}",
                            Encoding.UTF8,
                            "application/json")
                    };
                }
                if (target.Contains("/api/1/users/usr_2fa_ok", StringComparison.Ordinal))
                {
                    Assert.Equal("PUT", p.Value<string>("method"));
                    Assert.Equal(JTokenType.String, p["body"]!.Type);
                    Assert.Contains("\"status\":\"join me\"", p["body"]!.Value<string>());
                    Assert.Contains("application/json", p["headers"]?["Content-Type"]?.Value<string>() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{\\\"id\\\":\\\"usr_2fa_ok\\\"}\"}}", Encoding.UTF8, "application/json")
                    };
                }
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(agent502Then2FaHandler)))
        {
            var (ok, req2fa, kind, _, _) = await client.LoginVrchatAsync(cloudCfg, "alice", "pw");
            Assert.True(ok);
            Assert.True(req2fa);
            Assert.Equal("totp", kind);
            Assert.Equal(2, loginExecCount);

            var (vOk, user, _) = await client.VerifyVrchatTwoFactorAsync(cloudCfg, "totp", "123456");
            Assert.True(vOk);
            Assert.NotNull(user);
            Assert.Equal("usr_2fa_ok", user!.UserId);

            bool statusUpdated = await client.UpdateOwnVrchatStatusAsync(cloudCfg, "usr_2fa_ok", "join me", "hello");
            Assert.True(statusUpdated);
        }

        // 2. Non-idempotent write request MUST NOT replay /api/vrc/execute to Cloud on local direct network timeout (status <= 0),
        //    and MUST replay safely when explicitly rejected with 401
        int writeCloudExecCalls = 0;
        var writeFallbackCloudHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/vrc/cookies")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"cookies\":\"e30=\"}}", Encoding.UTF8, "application/json")
                });
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                writeCloudExecCalls++;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{\\\"ok\\\":true}\"}}", Encoding.UTF8, "application/json")
            });
        });
        var timeoutDirectHandler = new StubHttpMessageHandler((_, _) => throw new HttpRequestException("Timed out"));
        var unauthDirectHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":{\"message\":\"Requires Authentication\"}}", Encoding.UTF8, "application/json")
        }));
        var directCfg = new DesktopConfig
        {
            CloudUrl = "https://write-guard.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            LocalDirectVrcApi = true
        };
        using (var direct = new LocalVrcDirectClient(store, new HttpClient(timeoutDirectHandler), new HttpClient(writeFallbackCloudHandler)))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(writeFallbackCloudHandler)))
        {
            var (st, _, route) = await client.ExecuteVrchatApiAsync(directCfg, "https://api.vrchat.cloud/api/1/favorites", "POST", new { type = "world" });
            Assert.Equal(-1, st);
            Assert.Equal("desktop_local_direct", route);
            Assert.Equal(0, writeCloudExecCalls);
        }
        using (var direct = new LocalVrcDirectClient(store, new HttpClient(unauthDirectHandler), new HttpClient(writeFallbackCloudHandler)))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(writeFallbackCloudHandler)))
        {
            var (st, _, route) = await client.ExecuteVrchatApiAsync(directCfg, "https://api.vrchat.cloud/api/1/favorites", "POST", new { type = "world" });
            Assert.Equal(200, st);
            Assert.Equal("cloud_direct", route);
            Assert.Equal(1, writeCloudExecCalls);
        }

        // 3. Direct 401 with Set-Cookie __cf_bm or auth=; Max-Age=0 MUST NEVER PUT/DELETE Cloud Vault,
        //    and __cf_bm alone MUST NOT count as HasLocalAuthCookie
        var vaultProtectStore = new DesktopConfigStore(Path.Combine(_tempDir, "vault-protect"));
        int vaultWriteOrDeleteCalls = 0;
        var vaultProtectCloudHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/vrc/cookies" && (req.Method == HttpMethod.Put || req.Method == HttpMethod.Delete))
            {
                vaultWriteOrDeleteCalls++;
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/vrc/cookies")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"cookies\":\"e30=\"}}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{\\\"id\\\":\\\"usr_safe_vault\\\"}\"}}", Encoding.UTF8, "application/json")
            });
        });
        var cfBm401DirectHandler = new StubHttpMessageHandler((_, _) =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":{\"message\":\"Requires Authentication\"}}", Encoding.UTF8, "application/json")
            };
            res.Headers.TryAddWithoutValidation("Set-Cookie", "__cf_bm=bot_token_123; Path=/; HttpOnly");
            res.Headers.TryAddWithoutValidation("Set-Cookie", "auth=; Max-Age=0; Path=/");
            return Task.FromResult(res);
        });
        using (var direct = new LocalVrcDirectClient(vaultProtectStore, new HttpClient(cfBm401DirectHandler), new HttpClient(vaultProtectCloudHandler)))
        using (var client = new CloudWorkerClient(vaultProtectStore, direct, new HttpClient(vaultProtectCloudHandler)))
        {
            await direct.SetCookiesAsync(directCfg, "__cf_bm=only_bot_cookie", syncToCloud: false, CancellationToken.None);
            Assert.True(direct.HasLocalCookies);
            Assert.False(direct.HasLocalAuthCookie);

            // Because HasLocalAuthCookie is false, FetchCurrentVrchatUserAsync prefers Cloud directly without blocking on local direct
            CurrentUserProfile? cloudUser = await client.FetchCurrentVrchatUserAsync(directCfg);
            Assert.NotNull(cloudUser);
            Assert.Equal("usr_safe_vault", cloudUser!.UserId);

            // Even if ExecuteDirectAsync hits 401 with __cf_bm + auth=; Max-Age=0, Cloud Vault is NEVER overwritten or deleted
            JObject raw401 = await direct.ExecuteDirectAsync(directCfg, new JObject { ["url"] = "https://api.vrchat.cloud/api/1/auth/user", ["method"] = "GET" }, CancellationToken.None);
            Assert.Equal(401, raw401.Value<int>("status"));
            await Task.Delay(120);
            Assert.Equal(0, vaultWriteOrDeleteCalls);
        }

        // 4. Basic Auth login isolates from stale local cookies & replaces previous twoFactorAuth;
        //    2FA verify 401 MUST NOT trigger cloud cookie hydration or replay
        var basicIsoStore = new DesktopConfigStore(Path.Combine(_tempDir, "basic-iso"));
        int basicCloudGetCalls = 0;
        int twoFaDirectCalls = 0;
        string? seenBasicReqCookie = "NOT_SET";
        var basicIsoCloudHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/vrc/cookies")
            {
                basicCloudGetCalls++;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"data\":{\"cookies\":\"e30=\"}}", Encoding.UTF8, "application/json")
            });
        });
        var basicIsoDirectHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/auth/user", StringComparison.Ordinal))
            {
                seenBasicReqCookie = req.Headers.TryGetValues("Cookie", out var c) ? string.Join("; ", c) : null;
                var okRes = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":\"usr_new_acc\"}", Encoding.UTF8, "application/json")
                };
                okRes.Headers.TryAddWithoutValidation("Set-Cookie", "auth=new_auth_only; Path=/");
                return Task.FromResult(okRes);
            }
            if (req.RequestUri!.AbsolutePath.Contains("/twofactorauth/", StringComparison.Ordinal))
            {
                twoFaDirectCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Invalid code\"}}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using (var direct = new LocalVrcDirectClient(basicIsoStore, new HttpClient(basicIsoDirectHandler), new HttpClient(basicIsoCloudHandler)))
        {
            await direct.SetCookiesAsync(directCfg, "auth=old_auth; twoFactorAuth=old_tfa_secret", syncToCloud: false, CancellationToken.None);
            JObject loginRes = await direct.ExecuteDirectAsync(
                directCfg,
                new JObject
                {
                    ["url"] = "https://api.vrchat.cloud/api/1/auth/user",
                    ["method"] = "GET",
                    ["headers"] = new JObject { ["Authorization"] = "Basic dXNlcjpwdw==" }
                },
                CancellationToken.None);
            Assert.Equal(200, loginRes.Value<int>("status"));
            Assert.Null(seenBasicReqCookie);
            Assert.Equal(0, basicCloudGetCalls);
            Assert.Equal("auth=new_auth_only", direct.GetCookieHeaderString());

            JObject bad2FaRes = await direct.ExecuteDirectAsync(
                directCfg,
                new JObject
                {
                    ["url"] = "https://api.vrchat.cloud/api/1/auth/twofactorauth/totp/verify",
                    ["method"] = "POST",
                    ["body"] = "{\"code\":\"000000\"}"
                },
                CancellationToken.None);
            Assert.Equal(401, bad2FaRes.Value<int>("status"));
            Assert.Equal(1, twoFaDirectCalls);
            Assert.Equal(0, basicCloudGetCalls);
        }

        // 5. Passcode mode zero SyncSecret leakage on GET/PUT/DELETE /api/vrc/cookies + Origin header + Cloud 401 throws CloudUnauthorizedException
        var passcodeStore = new DesktopConfigStore(Path.Combine(_tempDir, "passcode-cookies"));
        var passcodeCfg = new DesktopConfig
        {
            CloudUrl = "https://passcode.example.com",
            CloudAuthMode = DesktopCloudAuthModes.Passcode,
            SyncSecret = "vrcx_sync_should_never_leak_0123456789ab",
            CloudSessionCookie = "vrcx_cloud_session=pc_sess_1",
            LocalDirectVrcApi = true
        };
        var observedMethods = new List<HttpMethod>();
        var passcodeCloudHandler = new StubHttpMessageHandler((req, _) =>
        {
            observedMethods.Add(req.Method);
            Assert.Null(req.Headers.Authorization);
            Assert.False(req.Headers.Contains("X-Sync-Key"));
            Assert.True(req.Headers.TryGetValues("Cookie", out var ck) && ck.Any(v => v.Contains("vrcx_cloud_session=pc_sess_1", StringComparison.Ordinal)));
            Assert.True(req.Headers.TryGetValues("Origin", out var orig) && orig.Contains("https://passcode.example.com"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"data\":{\"cookies\":\"e30=\"}}", Encoding.UTF8, "application/json")
            });
        });
        using (var direct = new LocalVrcDirectClient(passcodeStore, new HttpClient(unauthDirectHandler), new HttpClient(passcodeCloudHandler)))
        {
            await direct.SetCookiesAsync(passcodeCfg, "auth=pc_vrc_1", syncToCloud: true, CancellationToken.None);
            bool deleted = await direct.ClearCookiesAsync(passcodeCfg, syncToCloud: true, CancellationToken.None);
            Assert.True(deleted);
            await direct.GetCookiesWithCloudFallbackAsync(passcodeCfg, CancellationToken.None);
        }
        Assert.Equal(new[] { HttpMethod.Put, HttpMethod.Delete, HttpMethod.Get }, observedMethods);

        // Cloud 401 during direct cookie hydration MUST throw CloudUnauthorizedException (never swallowed)
        var worker401CookieHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED\"}}", Encoding.UTF8, "application/json")
        }));
        var unauthDirectStore = new DesktopConfigStore(Path.Combine(_tempDir, "direct-401-throw"));
        using (var direct = new LocalVrcDirectClient(unauthDirectStore, new HttpClient(unauthDirectHandler), new HttpClient(worker401CookieHandler)))
        using (var client = new CloudWorkerClient(unauthDirectStore, direct, new HttpClient(worker401CookieHandler)))
        {
            await Assert.ThrowsAsync<CloudUnauthorizedException>(() =>
                direct.ExecuteDirectAsync(directCfg, new JObject { ["url"] = "https://api.vrchat.cloud/api/1/auth/user", ["method"] = "GET" }, CancellationToken.None));
        }

        // 6. Codec edge cases: ISO date strings (DateParseHandling.None), UTF-8, "e30=", malformed base64, key casing normalization,
        //    non-VRCX JSON (missing ok:true) MUST NOT lock _cloudHydratedAttempted
        var isoUtf8Jar = new Dictionary<string, string>
        {
            ["auth"] = "authcookie_中文_utf8",
            ["expiresAt"] = "2026-11-29T12:00:00Z"
        };
        string isoUtf8B64 = LocalVrcDirectClient.EncodeCloudCookiePayload(isoUtf8Jar);
        Dictionary<string, string> decodedIso = LocalVrcDirectClient.DecodeCloudCookiePayload(isoUtf8B64);
        Assert.Equal("authcookie_中文_utf8", decodedIso["auth"]);
        Assert.Equal("2026-11-29T12:00:00Z", decodedIso["expiresAt"]);
        Assert.Empty(LocalVrcDirectClient.DecodeCloudCookiePayload("e30="));
        Assert.Empty(LocalVrcDirectClient.DecodeCloudCookiePayload("!!!not-valid-base64!!!"));

        string normalizedCaseJson = Encoding.UTF8.GetString(Convert.FromBase64String(
            LocalVrcDirectClient.EncodeCloudCookiePayload(new Dictionary<string, string> { ["auth"] = "val1" })));
        Assert.Contains("\"auth\":\"val1\"", normalizedCaseJson);

        int hydrateAttempt = 0;
        var gatewayThenRealCloudHandler = new StubHttpMessageHandler((_, _) =>
        {
            hydrateAttempt++;
            if (hydrateAttempt == 1)
            {
                // Arbitrary non-VRCX 200 JSON (missing ok:true) must NOT lock hydration
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"healthy\"}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    new JObject { ["ok"] = true, ["data"] = new JObject { ["cookies"] = isoUtf8B64 } }.ToString(),
                    Encoding.UTF8,
                    "application/json")
            });
        });
        var retryHydrateStore = new DesktopConfigStore(Path.Combine(_tempDir, "retry-hydrate"));
        using (var direct = new LocalVrcDirectClient(retryHydrateStore, new HttpClient(unauthDirectHandler), new HttpClient(gatewayThenRealCloudHandler)))
        {
            Assert.Equal(string.Empty, await direct.GetCookiesWithCloudFallbackAsync(directCfg, CancellationToken.None));
            string second = await direct.GetCookiesWithCloudFallbackAsync(directCfg, CancellationToken.None);
            Assert.Contains("auth=authcookie_中文_utf8", second, StringComparison.Ordinal);
            Assert.Equal(2, hydrateAttempt);
        }

        // 7. Local valid auth cookie uses local direct with 0 Cloud calls; empty JSON {} rejected by ParseCurrentUser;
        //    expired local cookie with unreachable direct falls back to Cloud relay
        int zeroCloudCalls = 0;
        var zeroCloudHandler = new StubHttpMessageHandler((_, _) =>
        {
            zeroCloudCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{\\\"id\\\":\\\"usr_cloud_fb\\\"}\"}}", Encoding.UTF8, "application/json")
            });
        });
        var validLocalDirectHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"usr_local_direct\",\"displayName\":\"LocalOk\",\"requiresTwoFactorAuth\":null}", Encoding.UTF8, "application/json")
        }));
        var localOkStore = new DesktopConfigStore(Path.Combine(_tempDir, "local-valid-direct"));
        using (var direct = new LocalVrcDirectClient(localOkStore, new HttpClient(validLocalDirectHandler), new HttpClient(zeroCloudHandler)))
        using (var client = new CloudWorkerClient(localOkStore, direct, new HttpClient(zeroCloudHandler)))
        {
            await direct.SetCookiesAsync(directCfg, "auth=valid_local_cookie", syncToCloud: false, CancellationToken.None);
            CurrentUserProfile? localUser = await client.FetchCurrentVrchatUserAsync(directCfg);
            Assert.NotNull(localUser);
            Assert.Equal("usr_local_direct", localUser!.UserId);
            Assert.Equal(0, zeroCloudCalls);
            Assert.False(client.IsUsingCloudRelayForSession);
        }

        // Expired local auth cookie (direct 401 even after cloud cookie check) falls back seamlessly to Cloud /api/vrc/execute
        var expiredLocalFallbackStore = new DesktopConfigStore(Path.Combine(_tempDir, "expired-local-to-cloud"));
        using (var direct = new LocalVrcDirectClient(expiredLocalFallbackStore, new HttpClient(unauthDirectHandler), new HttpClient(zeroCloudHandler)))
        using (var client = new CloudWorkerClient(expiredLocalFallbackStore, direct, new HttpClient(zeroCloudHandler)))
        {
            await direct.SetCookiesAsync(directCfg, "auth=expired_local_cookie", syncToCloud: false, CancellationToken.None);
            CurrentUserProfile? recovered = await client.FetchCurrentVrchatUserAsync(directCfg);
            Assert.NotNull(recovered);
            Assert.Equal("usr_cloud_fb", recovered!.UserId);
            Assert.True(client.IsUsingCloudRelayForSession);
        }

        // Empty {} JSON must NOT be treated as signed in
        var emptyUserJsonHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ok\":true,\"data\":{\"status\":200,\"route\":\"cloud_direct\",\"data\":\"{}\"}}", Encoding.UTF8, "application/json")
        }));
        using (var direct = new LocalVrcDirectClient(store))
        using (var client = new CloudWorkerClient(store, direct, new HttpClient(emptyUserJsonHandler)))
        {
            VrchatSessionProbeResult emptyProbe = await client.ProbeCurrentVrchatSessionAsync(cloudCfg);
            Assert.Equal(VrchatSessionProbeStatus.TransientError, emptyProbe.Status);
            Assert.Null(emptyProbe.User);
        }

        // 8. DesktopSessionHandoffEvaluator state-machine unit assertions (zero-flash, same-origin protection, cross-origin no empty shell)
        var signedInProbe = new VrchatSessionProbeResult
        {
            Status = VrchatSessionProbeStatus.SignedIn,
            User = new CurrentUserProfile { UserId = "usr_1", DisplayName = "Princess" }
        };
        var d1 = DesktopSessionHandoffEvaluator.Evaluate(signedInProbe, wasCloudAuthenticated: false, wasVrchatLoggedIn: false, switchedOrigin: false);
        Assert.Equal(VrchatHandoffTarget.MainWorkspace, d1.Target);
        Assert.True(d1.NextCloudAuthenticated && d1.NextVrchatLoggedIn);

        var unauthProbe = new VrchatSessionProbeResult { Status = VrchatSessionProbeStatus.Unauthenticated };
        var d2 = DesktopSessionHandoffEvaluator.Evaluate(unauthProbe, wasCloudAuthenticated: false, wasVrchatLoggedIn: false, switchedOrigin: false);
        Assert.Equal(VrchatHandoffTarget.Stage2VrchatLogin, d2.Target);
        Assert.True(d2.NextCloudAuthenticated && !d2.NextVrchatLoggedIn && d2.ClearLoginFeedback);

        var transientProbe = new VrchatSessionProbeResult { Status = VrchatSessionProbeStatus.TransientError, ErrorMessage = "HTTP 503" };
        var d3 = DesktopSessionHandoffEvaluator.Evaluate(transientProbe, wasCloudAuthenticated: false, wasVrchatLoggedIn: false, switchedOrigin: false);
        Assert.Equal(VrchatHandoffTarget.Stage1CloudGateRetry, d3.Target);
        Assert.False(d3.NextCloudAuthenticated || d3.NextVrchatLoggedIn);
        Assert.Contains("HTTP 503", d3.GateErrorMessage, StringComparison.Ordinal);

        // Same-origin settings save encountering transient error keeps Main Workspace intact
        var d4 = DesktopSessionHandoffEvaluator.Evaluate(transientProbe, wasCloudAuthenticated: true, wasVrchatLoggedIn: true, switchedOrigin: false);
        Assert.Equal(VrchatHandoffTarget.KeepCurrentWorkspaceWithError, d4.Target);
        Assert.True(d4.NextCloudAuthenticated && d4.NextVrchatLoggedIn);
        Assert.Equal("HTTP 503", d4.GlobalErrorMessage);

        // Cross-origin switch encountering transient error NEVER leaves an empty Main Workspace shell
        var d5 = DesktopSessionHandoffEvaluator.Evaluate(transientProbe, wasCloudAuthenticated: true, wasVrchatLoggedIn: true, switchedOrigin: true);
        Assert.Equal(VrchatHandoffTarget.Stage1CloudGateRetry, d5.Target);
        Assert.False(d5.NextCloudAuthenticated || d5.NextVrchatLoggedIn);
    }

    [Fact]
    public async Task ParityRound5_AvatarImageRelay_LocationParser_AndUserDialogContracts()
    {
        // 1. 1:1 Web `convertFileUrlToImageUrl` & `userImage` resolution priority
        Assert.Equal(
            "https://api.vrchat.cloud/api/1/image/file_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c/3/128",
            VrchatImageUrlHelper.ConvertFileUrlToImageUrl("https://api.vrchat.cloud/api/1/file/file_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c/3/file", 128));
        Assert.Equal(
            "https://api.vrchat.cloud/api/1/image/file_aaaa1111-2222-3333-4444-555566667777/2/128",
            VrchatImageUrlHelper.ResolveUserAvatarThumbUrl(
                userIcon: null,
                profilePicOverrideThumbnail: null,
                profilePicOverride: null,
                currentAvatarThumbnailImageUrl: "https://api.vrchat.cloud/api/1/image/file_aaaa1111-2222-3333-4444-555566667777/2/256",
                currentAvatarImageUrl: null,
                resolution: 128));
        Assert.Equal(
            "https://api.vrchat.cloud/api/1/image/file_bbbb1111-2222-3333-4444-555566667777/1/128",
            VrchatImageUrlHelper.ResolveUserAvatarThumbUrl(
                userIcon: "https://api.vrchat.cloud/api/1/file/file_bbbb1111-2222-3333-4444-555566667777/1/file",
                profilePicOverrideThumbnail: "https://example.com/override.png",
                profilePicOverride: null,
                currentAvatarThumbnailImageUrl: "https://example.com/avatar.png",
                currentAvatarImageUrl: null));

        // 1x1 PNG sample DataURL decode
        const string samplePngB64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";
        Assert.True(VrchatImageUrlHelper.TryDecodeDataUrl($"data:image/png;base64,{samplePngB64}", out byte[] pngBytes));
        Assert.True(pngBytes.Length > 8 && pngBytes[0] == 0x89 && pngBytes[1] == 0x50);

        // 2. 1:1 Web `parseLocation` & localized formatting
        ParsedLocationInfo jpInst = VrchatLocationParser.ParseLocation("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:48219~hidden(usr_owner1)~region(jp)~canRequestInvite");
        Assert.True(jpInst.IsRealInstance);
        Assert.Equal("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c", jpInst.WorldId);
        Assert.Equal("friends+", jpInst.AccessType);
        Assert.Equal("好友+", jpInst.AccessTypeLabelZh);
        Assert.Equal("JP", jpInst.RegionUpper);
        Assert.Equal(
            "JP Tutorial · 好友+",
            VrchatLocationParser.FormatLocationDisplayText(jpInst.Tag, "JP Tutorial"));

        ParsedLocationInfo grpInst = VrchatLocationParser.ParseLocation("wrld_11111111-2222-3333-4444-555566667777:99999~group(grp_abc)~groupAccessType(plus)~region(eu)~ageGate");
        Assert.Equal("groupPlus", grpInst.AccessTypeName);
        Assert.Equal("EU", grpInst.RegionUpper);
        Assert.True(grpInst.AgeGate);
        Assert.Equal(
            "NightClub · 群组+ (Midnight)",
            VrchatLocationParser.FormatLocationDisplayText(grpInst.Tag, "NightClub", "Midnight"));

        // Active / Offline friend subtitle preserves authentic statusDescription rather than hardcoded label
        var offlineWithStatus = new FriendItem { State = "offline", Location = "offline", Status = "offline", StatusDescription = "在写代码" };
        Assert.Equal("在写代码", offlineWithStatus.SidebarSubtitleFlat);
        var offlineBlank = new FriendItem { State = "offline", Location = "offline", Status = "offline", StatusDescription = "" };
        Assert.Equal(string.Empty, offlineBlank.SidebarSubtitleFlat);

        // 3. ImageCacheService Cloud /api/vrc/execute relay fallback + disk persistence + cooldown reset
        var imgStore = new DesktopConfigStore(Path.Combine(_tempDir, "img-relay-test"));
        var cloudImgCfg = new DesktopConfig { CloudUrl = "https://cloud.example.com", SyncSecret = "vrcx_sync_img_123", LocalDirectVrcApi = false };
        int relayCalls = 0;
        byte[] samplePngBytes = Convert.FromBase64String(samplePngB64);
        using (var imgCache = new ImageCacheService(imgStore))
        {
            imgCache.SetCloudRelayImageFetcher((cfg, url, ct) =>
            {
                relayCalls++;
                return Task.FromResult<byte[]?>(relayCalls == 1 ? null : samplePngBytes);
            });
            string targetAvatar = "https://api.vrchat.cloud/api/1/image/file_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c/1/128";
            // First attempt fails -> negative cache triggers
            Assert.Null(await imgCache.FetchImageBytesAsync(targetAvatar, cloudImgCfg));
            Assert.Equal(1, relayCalls);
            // Still in cooldown -> no duplicate network hit
            Assert.Null(await imgCache.FetchImageBytesAsync(targetAvatar, cloudImgCfg));
            Assert.Equal(1, relayCalls);
            // Clearing cooldown allows immediate retry & disk caching
            imgCache.ClearFailedCache();
            byte[]? fetchedBytes = await imgCache.FetchImageBytesAsync(targetAvatar, cloudImgCfg);
            Assert.NotNull(fetchedBytes);
            Assert.Equal(samplePngBytes, fetchedBytes);
            Assert.Equal(2, relayCalls);
            Assert.Single(Directory.GetFiles(Path.Combine(imgStore.DataDirectory, "img-cache"), "*.img"));
            // Subsequent call serves directly from local disk cache without invoking relay again
            byte[]? diskHit = await imgCache.FetchImageBytesAsync(targetAvatar, cloudImgCfg);
            Assert.Equal(samplePngBytes, diskHit);
            Assert.Equal(2, relayCalls);
        }

        // 4. CloudWorkerClient.Parity VRChat routes & UserDialog full parsing contracts
        var seenRoutes = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                string raw = req.Content != null ? await req.Content.ReadAsStringAsync() : "{}";
                var payload = Newtonsoft.Json.Linq.JObject.Parse(raw);
                string method = payload.Value<string>("method") ?? "GET";
                string targetUrl = payload.Value<string>("url") ?? string.Empty;
                seenRoutes.Add($"{method} {targetUrl}");

                string respJson = "{}";
                if (targetUrl.Contains("/api/1/worlds/wrld_5036fe9b", StringComparison.Ordinal))
                {
                    respJson = "{\"id\":\"wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c\",\"name\":\"JP Tutorial World\",\"authorName\":\"VRCJP\",\"capacity\":32,\"occupants\":12,\"thumbnailImageUrl\":\"https://api.vrchat.cloud/api/1/image/file_w1/1/256\"}";
                }
                else if (targetUrl.Contains("/api/1/users/usr_futon/groups/represented", StringComparison.Ordinal))
                {
                    respJson = "{\"groupId\":\"grp_futon\",\"name\":\"Futon Club\",\"memberCount\":88,\"ownerId\":\"usr_futon\",\"isRepresenting\":true,\"iconUrl\":\"https://api.vrchat.cloud/api/1/image/file_g1/1/128\"}";
                }
                else if (targetUrl.Contains("/api/1/users/usr_futon", StringComparison.Ordinal))
                {
                    respJson = "{\"id\":\"usr_futon\",\"displayName\":\"ふとん (futon)\",\"status\":\"active\",\"statusDescription\":\"人生とは何か?\",\"bio\":\"Hello VR\",\"bioLinks\":[\"https://example.com\"],\"location\":\"private\",\"tags\":[\"system_trust_veteran\",\"system_supporter\",\"language_jpn\"],\"ageVerified\":true,\"currentAvatarThumbnailImageUrl\":\"https://api.vrchat.cloud/api/1/image/file_a1/1/256\",\"isFriend\":true}";
                }
                else if (targetUrl.Contains("/api/1/profile/usr_futon", StringComparison.Ordinal))
                {
                    respJson = "{\"pronouns\":\"they/them\",\"badges\":[{\"badgeId\":\"bdg_1\",\"badgeName\":\"Early Supporter\",\"badgeImageUrl\":\"https://api.vrchat.cloud/api/1/image/file_b1/1/128\"}]}";
                }
                else if (targetUrl.Contains("/api/1/userNotes", StringComparison.Ordinal))
                {
                    respJson = "{\"id\":\"note_1\"}";
                }
                else if (targetUrl.Contains("/api/1/favorites?type=friend", StringComparison.Ordinal))
                {
                    respJson = "[{\"id\":\"fvrt_1\",\"favoriteId\":\"usr_futon\",\"tags\":[\"group_0\"]}]";
                }
                else if (targetUrl.Contains("/api/1/favorite/groups?ownerId=usr_futon", StringComparison.Ordinal))
                {
                    respJson = "[{\"name\":\"worlds1\",\"displayName\":\"Fav Worlds\",\"type\":\"world\",\"visibility\":\"public\"}]";
                }
                else if (targetUrl.Contains("/api/1/worlds/favorites", StringComparison.Ordinal))
                {
                    respJson = "[{\"id\":\"wrld_fav1\",\"name\":\"Starry Hill\",\"occupants\":5}]";
                }
                else if (targetUrl.Contains("/api/1/groups/grp_night", StringComparison.Ordinal))
                {
                    respJson = "{\"id\":\"grp_night\",\"name\":\"Night Group\",\"memberCount\":42}";
                }

                var envelope = new Newtonsoft.Json.Linq.JObject
                {
                    ["ok"] = true,
                    ["data"] = new Newtonsoft.Json.Linq.JObject
                    {
                        ["status"] = 200,
                        ["route"] = "cloud_direct",
                        ["data"] = respJson
                    }
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(envelope.ToString(), Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var parityStore = new DesktopConfigStore(Path.Combine(_tempDir, "parity-client"));
        using (var direct = new LocalVrcDirectClient(parityStore))
        using (var client = new CloudWorkerClient(parityStore, direct, new HttpClient(handler)))
        {
            WorldSummaryInfo? w1 = await client.FetchWorldSummaryAsync(cloudImgCfg, "wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c");
            Assert.NotNull(w1);
            Assert.Equal("JP Tutorial World", w1!.Name);
            Assert.True(client.TryGetCachedWorldName("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c", out string cachedWName));
            Assert.Equal("JP Tutorial World", cachedWName);
            // Second fetch hits local memory cache (0 new HTTP requests)
            int countBefore = seenRoutes.Count;
            _ = await client.FetchWorldSummaryAsync(cloudImgCfg, "wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c");
            Assert.Equal(countBefore, seenRoutes.Count);

            UserDetailFullPayload? userFull = await client.FetchUserDetailFullAsync(cloudImgCfg, "usr_futon");
            Assert.NotNull(userFull);
            Assert.Equal("ふとん (futon)", userFull!.DisplayName);
            Assert.Equal("they/them", userFull.Pronouns);
            Assert.True(userFull.IsVrcPlus);
            Assert.True(userFull.AgeVerified);
            Assert.Single(userFull.Badges);
            Assert.Single(userFull.BioLinks);
            Assert.Contains(userFull.Languages, l => l.Key == "jpn" && l.Label == "日本語");
            Assert.Contains("\"displayName\"", userFull.RawJsonPretty, StringComparison.Ordinal);

            GroupSummaryInfo? repGrp = await client.FetchUserRepresentedGroupAsync(cloudImgCfg, "usr_futon");
            Assert.NotNull(repGrp);
            Assert.Equal("Futon Club", repGrp!.Name);
            Assert.True(repGrp.IsRepresenting);

            var (noteOk, _) = await client.SaveVrchatUserNoteAsync(cloudImgCfg, "usr_futon", "Nice person");
            Assert.True(noteOk);
            Assert.Contains(seenRoutes, r => r == "POST https://api.vrchat.cloud/api/1/userNotes");
            Assert.Contains(seenRoutes, r => r == "GET https://api.vrchat.cloud/api/1/users/usr_futon/groups/represented");

            var favMap = await client.FetchFriendFavoriteMapAsync(cloudImgCfg);
            Assert.True(favMap.ContainsKey("usr_futon"));

            var favWorlds = await client.FetchUserFavoriteWorldsAsync(cloudImgCfg, "usr_futon");
            Assert.Single(favWorlds);
            Assert.Equal("Fav Worlds", favWorlds[0].DisplayName);
            Assert.Single(favWorlds[0].Worlds);
            Assert.Equal("Starry Hill", favWorlds[0].Worlds[0].Name);

            GroupSummaryInfo? gNight = await client.FetchGroupSummaryAsync(cloudImgCfg, "grp_night");
            Assert.NotNull(gNight);
            Assert.Equal("Night Group", gNight!.Name);
        }
    }

    [Fact]
    public async Task ParityRound5_RegressionGuards_Ssrf_ApiContracts_ThreeState_AndFavorites()
    {
        // 1. VrchatImageUrlHelper: iconUrl priority, query string preservation, HTTPS-only & vrcdn.cloud, safe DataURL
        string resolvedWithIcon = VrchatImageUrlHelper.ResolveUserAvatarThumbUrl(
            "https://api.vrchat.cloud/api/1/file/file_user/1/file",
            null,
            null,
            null,
            null,
            128,
            iconUrl: "https://media.vrcdn.cloud/file/file_11111111-1111-1111-1111-111111111111/3/file?token=xyz");
        Assert.Equal("https://api.vrchat.cloud/api/1/image/file_11111111-1111-1111-1111-111111111111/3/128", resolvedWithIcon);

        string resolvedThumbQuery = VrchatImageUrlHelper.ResolveUserAvatarThumbUrl(
            null,
            "https://api.vrchat.cloud/api/1/image/file_22222222-2222-2222-2222-222222222222/1/256?v=9",
            null,
            null,
            null,
            128);
        Assert.Equal("https://api.vrchat.cloud/api/1/image/file_22222222-2222-2222-2222-222222222222/1/128?v=9", resolvedThumbQuery);

        Assert.True(VrchatImageUrlHelper.IsVrchatHostedImageUrl("https://cdn.vrcdn.cloud/files/a.png"));
        Assert.False(VrchatImageUrlHelper.IsVrchatHostedImageUrl("http://api.vrchat.cloud/api/1/image/file_a/1/128"));
        Assert.False(VrchatImageUrlHelper.TryDecodeDataUrl("data:text/html;base64,PGh0bWw+", out _));
        Assert.True(VrchatImageUrlHelper.TryDecodeDataUrl("data:image/png;base64,iVBORw0KGgo=", out byte[] decodedPng) && decodedPng.Length > 0);

        // 2. FriendItem 3-state without last_platform / status leakage & BuildLaunchUrl strict real-instance guard
        var offlineCustomStatus = new FriendItem { State = "", Location = "offline", Status = "ask me", Platform = "" };
        Assert.False(offlineCustomStatus.IsOnline);
        Assert.False(offlineCustomStatus.IsActiveWeb);

        Assert.Equal(string.Empty, VrchatLocationParser.BuildLaunchUrl("private"));
        Assert.Equal(string.Empty, VrchatLocationParser.BuildLaunchUrl("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c"));
        Assert.Equal(string.Empty, VrchatLocationParser.BuildLaunchUrl("https://evil.com:443/path"));
        // Strict query/delimiter/whitespace injection rejection
        Assert.Equal(string.Empty, VrchatLocationParser.BuildLaunchUrl("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:48120&attach=0&ref=evil"));
        Assert.Equal(string.Empty, VrchatLocationParser.BuildLaunchUrl("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:48120?foo=bar"));
        Assert.Equal(string.Empty, VrchatLocationParser.BuildLaunchUrl("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:48120#frag"));
        Assert.Equal(string.Empty, VrchatLocationParser.BuildLaunchUrl("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:48120\"quote"));
        Assert.Equal(string.Empty, VrchatLocationParser.BuildLaunchUrl("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:48120\r\n--evil"));
        string validAttachLaunch = VrchatLocationParser.BuildLaunchUrl("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:48120~hidden(usr_1)~region(jp)", attach: true);
        Assert.Equal("vrchat://launch?ref=vrcx.app&id=wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:48120~hidden(usr_1)~region(jp)&attach=1", validAttachLaunch);
        string validDesktopLaunch = VrchatLocationParser.BuildLaunchUrl("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:48120&shortName=abc", attach: false);
        Assert.Equal("vrchat://launch?ref=vrcx.app&id=wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:48120", validDesktopLaunch);

        // Private / CGNAT / Loopback / Multicast / Cloud metadata / IPv6 ULA & IPv4-mapped IPv6 SSRF guard coverage
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("127.0.0.1")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("::1")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("224.0.0.1")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("::ffff:127.0.0.1")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("::ffff:10.0.0.1")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("::ffff:169.254.169.254")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("10.0.0.1")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("172.16.5.4")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("192.168.1.10")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("100.64.1.2")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("169.254.169.254")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("fc00::1")));
        Assert.True(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("fe80::1")));
        Assert.False(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("8.8.8.8")));
        Assert.False(ImageCacheService.IsDisallowedIpAddress(IPAddress.Parse("2606:4700:4700::1111")));

        // Literal "offline" platform never surfaces a fake platform badge
        var offlinePlatformUser = new FriendItem { UserId = "usr_off_p", State = "offline", Location = "offline", Platform = "offline" };
        Assert.Equal(string.Empty, offlinePlatformUser.PlatformLabel);
        Assert.False(offlinePlatformUser.HasPlatformBadge);

        // 3. DesktopConfig new sidebar switch persistence round-trip
        var cfgStore = new DesktopConfigStore(Path.Combine(_tempDir, "sidebar-cfg-test"));
        var customCfg = new DesktopConfig
        {
            SidebarHideFriendsInSameInstance = false,
            SidebarSameInstanceAboveFavorites = false
        };
        Assert.False(customCfg.Clone().SidebarHideFriendsInSameInstance);
        Assert.False(customCfg.Clone().SidebarSameInstanceAboveFavorites);
        cfgStore.SaveConfig(customCfg);
        DesktopConfig reloaded = cfgStore.LoadConfig();
        Assert.False(reloaded.SidebarHideFriendsInSameInstance);
        Assert.False(reloaded.SidebarSameInstanceAboveFavorites);

        // 4. ImageCacheService SSRF / HTTPS downgrade blocking, 401 propagation (no 30s cooldown poisoning)
        var imgSecStore = new DesktopConfigStore(Path.Combine(_tempDir, "img-ssrf-test"));
        var secCfg = new DesktopConfig { CloudUrl = "https://cloud.example.com", SyncSecret = "vrcx_sec", LocalDirectVrcApi = false };
        int directHttpHits = 0;
        var redirectHandler = new StubHttpMessageHandler((req, _) =>
        {
            directHttpHits++;
            if (req.RequestUri!.AbsoluteUri == "https://cdn.example.com/downgrade.png")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("http://cdn.example.com/plaintext.png");
                return Task.FromResult(r);
            }
            if (req.RequestUri.AbsoluteUri == "https://cdn.example.com/ssrf-redirect.png")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://169.254.169.254/latest/meta-data/");
                return Task.FromResult(r);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using (var secImgCache = new ImageCacheService(imgSecStore, new HttpClient(redirectHandler)))
        {
            Assert.Null(await secImgCache.FetchImageBytesAsync("http://cdn.example.com/plain.png", secCfg));
            Assert.Null(await secImgCache.FetchImageBytesAsync("https://127.0.0.1/loopback.png", secCfg));
            Assert.Null(await secImgCache.FetchImageBytesAsync("https://169.254.169.254/meta.png", secCfg));
            Assert.Null(await secImgCache.FetchImageBytesAsync("https://localhost/local.png", secCfg));
            Assert.Equal(0, directHttpHits);

            Assert.Null(await secImgCache.FetchImageBytesAsync("https://cdn.example.com/downgrade.png", secCfg));
            Assert.Null(await secImgCache.FetchImageBytesAsync("https://cdn.example.com/ssrf-redirect.png", secCfg));
            Assert.Equal(2, directHttpHits); // Stopped immediately at redirect validation, never requested evil target

            int relayStep = 0;
            byte[] validBytes = { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
            secImgCache.SetCloudRelayImageFetcher((_, _, _) =>
            {
                relayStep++;
                if (relayStep == 1) throw new CloudUnauthorizedException("401");
                return Task.FromResult<byte[]?>(validBytes);
            });
            string relayAvatar = "https://api.vrchat.cloud/api/1/image/file_99999999-9999-9999-9999-999999999999/1/128";
            await Assert.ThrowsAsync<CloudUnauthorizedException>(() => secImgCache.FetchImageBytesAsync(relayAvatar, secCfg));
            // Must NOT enter 30s negative cache on 401; immediate retry after re-auth succeeds
            byte[]? recovered = await secImgCache.FetchImageBytesAsync(relayAvatar, secCfg);
            Assert.Equal(validBytes, recovered);
        }

        // 5. CloudWorkerClient contracts: requestSlot, boop emojiId, AddFriendFavoriteAsync FavoriteId,
        //    avtrdb authorId query=, moderation cache invalidation, peer stats TimeTogetherMinutes, self activity isolation, cancellation isolation
        var apiLogs = new List<(string Method, string Url, string Body)>();
        var statsQueries = new List<string>();
        var worldDelayGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool peerBlockedOnServer = true;
        var apiHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                string raw = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : "{}";
                var payload = Newtonsoft.Json.Linq.JObject.Parse(raw);
                string method = payload.Value<string>("method") ?? "GET";
                string targetUrl = payload.Value<string>("url") ?? string.Empty;
                string bodyStr = payload.Value<string>("body") ?? string.Empty;
                apiLogs.Add((method, targetUrl, bodyStr));

                string respJson = "{}";
                if (targetUrl.Contains("/api/1/worlds/wrld_slow_isolation", StringComparison.Ordinal))
                {
                    await worldDelayGate.Task;
                    respJson = "{\"id\":\"wrld_slow_isolation\",\"name\":\"Slow Safe World\"}";
                }
                else if (targetUrl.Contains("/api/1/auth/user/unplayermoderate", StringComparison.Ordinal))
                {
                    peerBlockedOnServer = false;
                    respJson = "{\"success\":{\"message\":\"ok\",\"status_code\":200}}";
                }
                else if (targetUrl.Contains("/api/1/auth/user/playermoderations", StringComparison.Ordinal))
                {
                    respJson = peerBlockedOnServer
                        ? "[{\"targetUserId\":\"usr_blocked_peer\",\"type\":\"block\"}]"
                        : "[]";
                }
                else if (targetUrl.Contains("/api/1/favorites", StringComparison.Ordinal) && method == "POST")
                {
                    respJson = "{\"id\":\"fvrt_created_8899\",\"type\":\"friend\",\"favoriteId\":\"usr_1\",\"tags\":[\"group_0\"]}";
                }
                else if (targetUrl.Contains("/api/1/users/usr_blocked_peer", StringComparison.Ordinal))
                {
                    respJson = "{\"id\":\"usr_blocked_peer\",\"displayName\":\"BlockedPeer\",\"last_platform\":\"standalonewindows\",\"location\":\"offline\",\"tags\":[]}";
                }
                else if (targetUrl.Contains("/api/1/profile/usr_blocked_peer", StringComparison.Ordinal))
                {
                    respJson = "{\"bio\":\"Remote bio\"}";
                }
                else if (targetUrl.StartsWith("https://api.avtrdb.com/v2/avatar/search", StringComparison.Ordinal))
                {
                    respJson = "{\"avatars\":[{\"vrc_id\":\"avtr_11111111-1111-1111-1111-111111111111\",\"name\":\"MatchedModel\",\"author\":{\"vrc_id\":\"usr_target_author\",\"name\":\"AuthorA\"},\"image_url\":\"https://api.vrchat.cloud/api/1/file/file_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/1/file\"},{\"vrc_id\":\"avtr_22222222-2222-2222-2222-222222222222\",\"name\":\"OtherModel\",\"author\":{\"vrc_id\":\"usr_other\",\"name\":\"AuthorB\"}}]}";
                }

                var envelope = new Newtonsoft.Json.Linq.JObject
                {
                    ["ok"] = true,
                    ["data"] = new Newtonsoft.Json.Linq.JObject
                    {
                        ["status"] = 200,
                        ["route"] = "cloud_direct",
                        ["data"] = respJson
                    }
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(envelope.ToString(), Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath == "/api/feed")
            {
                string nowIso = DateTimeOffset.UtcNow.ToString("O");
                string feedJson = "{\"ok\":true,\"data\":{\"items\":[{\"id\":1,\"type\":\"Online\",\"userId\":\"usr_other_friend\",\"displayName\":\"OtherFriend\",\"createdAt\":\"" + nowIso + "\"},{\"id\":2,\"type\":\"Online\",\"userId\":\"usr_me_self\",\"displayName\":\"MeSelf\",\"createdAt\":\"" + nowIso + "\"},{\"id\":3,\"type\":\"Online\",\"userId\":\"usr_blocked_peer\",\"displayName\":\"BlockedPeer\",\"createdAt\":\"" + nowIso + "\"}]}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feedJson, Encoding.UTF8, "application/json") };
            }
            if (req.RequestUri.AbsolutePath == "/api/gamelog/stats")
            {
                statsQueries.Add(req.RequestUri.Query);
                string statsJson = "{\"ok\":true,\"data\":{\"joinCount\":19,\"timeSpent\":7680000,\"lastSeen\":\"" + DateTimeOffset.UtcNow.AddMinutes(-12).ToString("O") + "\"}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(statsJson, Encoding.UTF8, "application/json") };
            }
            if (req.RequestUri.AbsolutePath == "/api/gamelog")
            {
                string glJson = "{\"ok\":true,\"data\":{\"items\":[{\"id\":99,\"type\":\"Location\",\"worldId\":\"wrld_me\",\"worldName\":\"SelfHome\",\"createdAt\":\"" + DateTimeOffset.UtcNow.ToString("O") + "\"}]}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(glJson, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var parityStore2 = new DesktopConfigStore(Path.Combine(_tempDir, "parity-client-r5"));
        using (var direct = new LocalVrcDirectClient(parityStore2))
        using (var client = new CloudWorkerClient(parityStore2, direct, new HttpClient(apiHandler)))
        {
            var (reqOk, _) = await client.RequestInviteFromUserAsync(secCfg, "usr_1", requestSlot: 3);
            Assert.True(reqOk);
            Assert.Contains(apiLogs, l => l.Url.Contains("/api/1/requestInvite/usr_1") && l.Body.Contains("\"requestSlot\":3") && !l.Body.Contains("messageSlot"));

            var (boopOk, _) = await client.SendBoopAsync(secCfg, "usr_1", emojiId: "default_wave");
            Assert.True(boopOk);
            Assert.Contains(apiLogs, l => l.Url.Contains("/api/1/users/usr_1/boop") && l.Body.Contains("\"emojiId\":\"default_wave\""));

            var (favOk, _, createdFavId) = await client.AddFriendFavoriteAsync(secCfg, "usr_1", "group_0");
            Assert.True(favOk);
            Assert.Equal("fvrt_created_8899", createdFavId);
            Assert.Contains(apiLogs, l => l.Method == "POST" && l.Url.Contains("/api/1/favorites") && l.Body.Contains("\"favoriteId\":\"usr_1\""));

            var authorAvatars = await client.SearchPublicAvatarsAsync(secCfg, "usr_target_author", "authorId", "all", 0);
            Assert.Single(authorAvatars);
            Assert.Equal("avtr_11111111-1111-1111-1111-111111111111", authorAvatars[0].Id);
            Assert.Contains("/api/1/image/file_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/1/256", authorAvatars[0].ThumbnailUrl);
            Assert.Contains(apiLogs, l => l.Url.Contains("api.avtrdb.com/v2/avatar/search?query=usr_target_author"));

            UserDetailFullPayload? blockedDetail = await client.FetchUserDetailFullAsync(secCfg, "usr_blocked_peer", isSelf: false);
            Assert.NotNull(blockedDetail);
            Assert.True(blockedDetail!.IsBlocked);
            Assert.False(blockedDetail.IsMuted);
            Assert.Equal(string.Empty, blockedDetail.Platform); // never leaks last_platform when offline

            // Moderation cache invalidation: deleting moderation immediately clears cached block state
            Assert.True(await client.DeleteModerationAsync(secCfg, "usr_blocked_peer", "block"));
            UserDetailFullPayload? unblockedDetail = await client.FetchUserDetailFullAsync(secCfg, "usr_blocked_peer", isSelf: false);
            Assert.NotNull(unblockedDetail);
            Assert.False(unblockedDetail!.IsBlocked);

            // Peer activity summary calls /api/gamelog/stats?kind=user and converts ms timeSpent -> TimeTogetherMinutes without double-counting recent feed events
            UserActivityStatsSummary peerStats = await client.FetchUserActivitySummaryAsync(secCfg, "usr_blocked_peer", isSelf: false, days: 30, displayName: "BlockedPeer");
            Assert.Equal(19, peerStats.JoinCount);
            Assert.Equal(128, peerStats.TimeTogetherMinutes);
            Assert.Equal(1, peerStats.TotalEvents);
            Assert.Contains(statsQueries, q => q.Contains("kind=user") && q.Contains("userId=usr_blocked_peer") && q.Contains("displayName=BlockedPeer"));

            UserActivityStatsSummary selfStats = await client.FetchUserActivitySummaryAsync(secCfg, "usr_me_self", isSelf: true, days: 30);
            Assert.Equal(2, selfStats.TotalEvents); // 1 own feed + 1 own game-log location; excluded usr_other_friend
            Assert.Equal(2, selfStats.JoinCount);

            // Cancellation isolation on _worldInFlight: caller A cancels without aborting caller B
            using var ctsA = new CancellationTokenSource();
            Task<WorldSummaryInfo?> taskA = client.FetchWorldSummaryAsync(secCfg, "wrld_slow_isolation", forceRefresh: true, ctsA.Token);
            Task<WorldSummaryInfo?> taskB = client.FetchWorldSummaryAsync(secCfg, "wrld_slow_isolation", forceRefresh: true, CancellationToken.None);
            ctsA.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taskA);
            worldDelayGate.SetResult(true);
            WorldSummaryInfo? resB = await taskB;
            Assert.NotNull(resB);
            Assert.Equal("Slow Safe World", resB!.Name);
        }
    }

    [Fact]
    public void DesktopSwrCacheService_IsolatesScopes_RejectsSecrets_DetectsChanges_AndSelfHealsCorruption()
    {
        string cacheRoot = Path.Combine(_tempDir, "swr-cache-unit");
        var swr = new DesktopSwrCacheService(cacheRoot);

        // 1. Scope isolation & unauthenticated rejection
        Assert.Equal(string.Empty, DesktopSwrCacheService.BuildScopeKey("", "usr_a"));
        Assert.Equal(string.Empty, DesktopSwrCacheService.BuildScopeKey("https://a.workers.dev", ""));
        string scopeA = DesktopSwrCacheService.BuildScopeKey("https://cloud-a.workers.dev", "usr_alice");
        string scopeB = DesktopSwrCacheService.BuildScopeKey("https://cloud-a.workers.dev", "usr_bob");
        string scopeOtherOrigin = DesktopSwrCacheService.BuildScopeKey("https://cloud-b.workers.dev", "usr_alice");
        Assert.NotEqual(scopeA, scopeB);
        Assert.NotEqual(scopeA, scopeOtherOrigin);

        // 2. Strictly reject credential / secret / auth / token keys and path traversal
        foreach (string badKey in new[]
        {
            "auth_cookie", "cloud_secret", "user_token", "totp_setup", "emergency_codes",
            "passcode_state", "api_key_list", "../escape", "sub/dir", ""
        })
        {
            Assert.False(DesktopSwrCacheService.IsAllowedCacheKey(badKey), $"Expected forbidden key rejected: {badKey}");
            Assert.False(swr.WriteIfChanged(scopeA, badKey, new { value = "leak" }, out _));
        }

        // 3. Safe serialization skips read-only computed props / Bitmap types & detects real content changes
        var friendsV1 = new List<FriendItem>
        {
            new() { UserId = "usr_1", DisplayName = "Mika", State = "online", Location = "wrld_1:100~region(jp)", WorldName = "Sky Plaza" }
        };
        Assert.True(swr.WriteIfChanged(scopeA, "friends_full", friendsV1, out string hash1));
        Assert.False(string.IsNullOrWhiteSpace(hash1));
        Assert.True(swr.TryRead<List<FriendItem>>(scopeA, "friends_full", out var read1, out string readHash1));
        Assert.Equal(hash1, readHash1);
        Assert.Single(read1!);
        Assert.Equal("Mika", read1![0].DisplayName);

        // Account B cannot read Account A's cache
        Assert.False(swr.TryRead<List<FriendItem>>(scopeB, "friends_full", out _, out _));

        // Identical payload returns changed=false (no redundant UI rebuild or disk churn)
        Assert.False(swr.WriteIfChanged(scopeA, "friends_full", friendsV1, out string hash1Repeat));
        Assert.Equal(hash1, hash1Repeat);

        // Mutated payload returns changed=true and atomically replaces disk entry
        friendsV1[0].WorldName = "Moonlight Bar";
        Assert.True(swr.WriteIfChanged(scopeA, "friends_full", friendsV1, out string hash2));
        Assert.NotEqual(hash1, hash2);
        Assert.True(swr.TryRead<List<FriendItem>>(scopeA, "friends_full", out var read2, out _));
        Assert.Equal("Moonlight Bar", read2![0].WorldName);

        // 4. Stats, prefix invalidation, corruption self-heal, and ClearAll
        Assert.True(swr.WriteIfChanged(scopeA, "gamelog_default_20", new List<string> { "row1" }, out _));
        Assert.True(swr.WriteIfChanged(scopeA, "gamelog_sessions_default", new List<string> { "sess1" }, out _));
        SwrCacheStats stats = swr.GetStats(scopeA);
        Assert.Equal(3, stats.EntryCount);
        Assert.True(stats.TotalBytes > 0);

        swr.InvalidateByPrefix(scopeA, "gamelog_");
        Assert.False(swr.TryRead<List<string>>(scopeA, "gamelog_default_20", out _, out _));
        Assert.False(swr.TryRead<List<string>>(scopeA, "gamelog_sessions_default", out _, out _));
        Assert.True(swr.TryRead<List<FriendItem>>(scopeA, "friends_full", out _, out _));

        // Corrupt JSON file on disk -> TryRead self-heals and removes file
        string corruptedFile = Directory.EnumerateFiles(cacheRoot, "friends_full.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(corruptedFile, "{broken-json");
        Assert.False(swr.TryRead<List<FriendItem>>(scopeA, "friends_full", out _, out _));
        Assert.False(File.Exists(corruptedFile));

        Assert.True(swr.WriteIfChanged(scopeB, "my_avatars", new List<string> { "avtr_1" }, out _));
        swr.ClearAll();
        Assert.Equal(0, swr.GetStats().EntryCount);
    }

    [Fact]
    public void CloudPresenceParsing_AggregatesCloudVrchatAndSteamVrStatesAndSyncInterval()
    {
        JObject corePayload = JObject.Parse("""
        {
          "syncIntervalSeconds": 60,
          "webSyncIntervalSeconds": 180,
          "configs": {
            "cloud:webSyncIntervalSeconds": "180",
            "config:vrcx_dtisoformat": "true"
          },
          "agentStatus": {
            "agentsOnline": ["dev_win_main"],
            "wsAgentsOnline": ["dev_win_main"],
            "httpAgentsOnline": ["dev_win_main"],
            "deviceLastSeen": { "dev_win_main": 1796054000000 },
            "deviceStates": {
              "dev_win_main": {
                "updatedAt": "2026-12-01T01:00:00Z",
                "state": {
                  "vrcRunning": true,
                  "steamVrRunning": true,
                  "vrcStartedAt": "2026-12-01T00:15:00Z",
                  "steamVrStartedAt": "2026-12-01T00:10:00Z"
                }
              }
            }
          }
        }
        """);

        CloudPresenceSnapshot coreSnap = CloudWorkerClient.ParseCloudCorePresence(corePayload);
        Assert.Equal(180, coreSnap.WebSyncIntervalSeconds);
        Assert.Contains("dev_win_main", coreSnap.WsAgentsOnline);
        Assert.True(coreSnap.DeviceStates.ContainsKey("dev_win_main"));
        Assert.True(coreSnap.DeviceStates["dev_win_main"].VrcRunning);
        Assert.True(coreSnap.DeviceStates["dev_win_main"].SteamVrRunning);
        Assert.Equal("true", coreSnap.Configs["config:vrcx_dtisoformat"]);

        JObject uptimePayload = JObject.Parse("""
        {
          "totalUptimeSeconds": 86420,
          "wsAgentsOnline": ["dev_win_2"],
          "deviceStates": {
            "dev_win_2": {
              "updatedAt": "2026-12-01T01:05:00Z",
              "state": {
                "isGameRunning": true,
                "isVrRunning": false
              }
            }
          }
        }
        """);
        CloudPresenceSnapshot upSnap = CloudWorkerClient.ParseCloudUptimePresence(uptimePayload);
        Assert.Equal(86420, upSnap.TotalUptimeSeconds);
        Assert.True(upSnap.DeviceStates["dev_win_2"].VrcRunning);
        Assert.False(upSnap.DeviceStates["dev_win_2"].SteamVrRunning);

        var zhLocale = new DesktopLocaleService("zh-CN");
        Assert.Equal("云端 · Win", zhLocale["status.cloud_win"]);
        Assert.Equal("云端", zhLocale["status.cloud_idle"]);
        Assert.Equal("安全", zhLocale["settings.tab_security"]);
        Assert.Equal("桌面迁移", zhLocale["settings.tab_desktop_migration"]);
    }

    [Fact]
    public void TransparentAppIcon_AndMultiFrameIco_ExistWithCleanAlphaChannel()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string pngPath = Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Assets", "AppIcon.png");
        string icoPath = Path.Combine(repoRoot, "images", "VRCX.ico");

        Assert.True(File.Exists(pngPath), $"Missing AppIcon.png at {pngPath}");
        Assert.True(File.Exists(icoPath), $"Missing VRCX.ico at {icoPath}");

        byte[] png = File.ReadAllBytes(pngPath);
        Assert.True(png.Length > 4096);
        // PNG signature + IHDR 256x256 RGBA (colorType == 6)
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        int width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        int height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        byte colorType = png[25];
        Assert.Equal(256, width);
        Assert.Equal(256, height);
        Assert.Equal(6, colorType); // RGBA truecolor with alpha

        byte[] ico = File.ReadAllBytes(icoPath);
        Assert.True(ico.Length > 10_000);
        Assert.Equal(0, ico[0]);
        Assert.Equal(0, ico[1]);
        Assert.Equal(1, ico[2]); // ICO type
        Assert.Equal(0, ico[3]);
        int frameCount = ico[4] | (ico[5] << 8);
        Assert.Equal(7, frameCount); // 16, 24, 32, 48, 64, 128, 256
    }

    [Fact]
    public void UiContracts_EnforceCloud9TabSettings_CloudStatusBar_UnclippedArchiveSkew_AndGlobalBrightnessCoverage()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string desktopRoot = Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop");

        // 1. Settings view has 1:1 Web 9 tabs and removes hidden `media` tab
        string settingsXaml = File.ReadAllText(Path.Combine(desktopRoot, "Views", "Pages", "AnalyticsToolsSettingsView.axaml"));
        foreach (string requiredTab in new[]
        {
            "Tag=\"system\"", "Tag=\"security\"", "Tag=\"desktop_migration\"", "Tag=\"storage\"",
            "Tag=\"interface\"", "Tag=\"social\"", "Tag=\"notifications\"", "Tag=\"integrations\"", "Tag=\"advanced\""
        })
        {
            Assert.Contains(requiredTab, settingsXaml, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("IsSettingsMediaTab", settingsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenTranslationApiDialogCommand", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("OpenTranslationApiSettingsCommand", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"skip_verify\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"verify\"", settingsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Tag=\"preferred\"", settingsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Tag=\"required\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("SwrCacheEntryCount", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("CloudTableSizes.Gps", settingsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("DynamicResource MonoFontFamily", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("DynamicResource AppMonoFontFamily", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"system_ui\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"noto_sans\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"jetbrains_mono\"", settingsXaml, StringComparison.Ordinal);
        // 1b. Settings UI enforces 1:1 Web Settings.vue card-based SettingsGroup layout (centered 672px, SettingsGroup cards, segmented ToggleGroups)
        Assert.Contains("MaxWidth=\"672\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"settings-tab\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"settings-card\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"settings-group-title\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"toggle-group\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"mode-card\"", settingsXaml, StringComparison.Ordinal);

        // 2. MainWindow StatusBar matches Web StatusBar (no 桌面·云端中转, no 代理; uses StatusBarCloudLabel + durations + AppIcon.png + 云VRCXD)
        string mainXaml = File.ReadAllText(Path.Combine(desktopRoot, "Views", "MainWindow.axaml"));
        Assert.Contains("StatusBarCloudLabel", mainXaml, StringComparison.Ordinal);
        Assert.Contains("VrcSessionDurationText", mainXaml, StringComparison.Ordinal);
        Assert.Contains("SteamVrSessionDurationText", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("status.direct", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ProxyStatusLabel", mainXaml, StringComparison.Ordinal);
        Assert.Contains("avares://云VRCXD/Assets/AppIcon.png", mainXaml, StringComparison.Ordinal);
        Assert.Contains("云VRCXD // ARCHIVE", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Run Text=\"好友沙龙 \"", mainXaml, StringComparison.Ordinal);

        // 2b. Desktop binary renamed from VRCX.Desktop.exe -> 云VRCXD.exe with zero stale avares://VRCX.Desktop/ or avares://VRCX/ URIs
        string desktopCsproj = File.ReadAllText(Path.Combine(desktopRoot, "VRCX.Desktop.csproj"));
        Assert.Contains("<AssemblyName>云VRCXD</AssemblyName>", desktopCsproj, StringComparison.Ordinal);
        Assert.Contains("<Product>云VRCXD</Product>", desktopCsproj, StringComparison.Ordinal);
        string pluginTrayCs = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.SyncPlugin", "PluginTrayContext.cs"));
        Assert.Contains("\"云VRCXD.exe\"", pluginTrayCs, StringComparison.Ordinal);

        string desktopIssPath = Path.Combine(repoRoot, "VRCX-Desktop", "Installer", "VRCX-Desktop.iss");
        byte[] desktopIssBytes = File.ReadAllBytes(desktopIssPath);
        Assert.True(desktopIssBytes.Length >= 3 && desktopIssBytes[0] == 0xEF && desktopIssBytes[1] == 0xBB && desktopIssBytes[2] == 0xBF,
            "VRCX-Desktop.iss must be saved with UTF-8 BOM so Inno Setup 6 accurately decodes 云VRCXD.exe paths");
        string desktopIss = File.ReadAllText(desktopIssPath);
        Assert.Contains("OutputBaseFilename \"CloudVRCXD-Setup-win-x64\"", desktopIss, StringComparison.Ordinal);
        Assert.Contains("CloseApplications=force", desktopIss, StringComparison.Ordinal);
        Assert.Contains("{app}\\云VRCXD.exe", desktopIss, StringComparison.Ordinal);
        Assert.Contains("Name: \"{app}\\VRCX.Desktop.exe\"", desktopIss, StringComparison.Ordinal);
        Assert.Contains("Name: \"{app}\\VRCX.Desktop.pdb\"", desktopIss, StringComparison.Ordinal);
        Assert.Contains("Name: \"{autoprograms}\\VRCX Cloud Desktop.lnk\"", desktopIss, StringComparison.Ordinal);
        Assert.Contains("Name: \"{autodesktop}\\VRCX Cloud Desktop.lnk\"", desktopIss, StringComparison.Ordinal);

        string desktopWorkflow = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release-vrcx-desktop.yml"));
        Assert.Contains("\"云VRCXD.exe\"", desktopWorkflow, StringComparison.Ordinal);
        Assert.Contains("Test-Path \"$stage\\bundle\\VRCX.Desktop.exe\"", desktopWorkflow, StringComparison.Ordinal);
        Assert.Contains("Test-Path \"$stage\\bundle\\VRCX.exe\"", desktopWorkflow, StringComparison.Ordinal);
        Assert.Contains("-Filter \"*.pdb\"", desktopWorkflow, StringComparison.Ordinal);
        Assert.Contains("CloudVRCXD-$tag-Setup-win-x64", desktopWorkflow, StringComparison.Ordinal);
        Assert.Contains("CloudVRCXD-$tag-win-x64-standalone.zip", desktopWorkflow, StringComparison.Ordinal);

        foreach (string scanDir in new[]
        {
            desktopRoot,
            Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.SyncPlugin"),
            Path.Combine(repoRoot, "VRCX-Desktop", "Shared")
        })
        {
            foreach (string srcFile in Directory.EnumerateFiles(scanDir, "*.*", SearchOption.AllDirectories))
            {
                if (srcFile.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") ||
                    srcFile.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
                if (!srcFile.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                    !srcFile.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase)) continue;
                string content = File.ReadAllText(srcFile);
                Assert.DoesNotContain("avares://VRCX.Desktop/", content, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("avares://VRCX/", content, StringComparison.OrdinalIgnoreCase);
            }
        }

        // 3. App.axaml applies ThemeDimOverlayBrush globally to FlyoutPresenter/MenuFlyoutPresenter/ContextMenu/ToolTip/ComboBox and uses unclipped PART_SkewChrome
        string appXaml = File.ReadAllText(Path.Combine(desktopRoot, "App.axaml"));
        Assert.Contains("FlyoutThemeDimOverlay", appXaml, StringComparison.Ordinal);
        Assert.Contains("MenuFlyoutThemeDimOverlay", appXaml, StringComparison.Ordinal);
        Assert.Contains("ContextMenuThemeDimOverlay", appXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTipThemeDimOverlay", appXaml, StringComparison.Ordinal);
        Assert.Contains("ComboPopupThemeDimOverlay", appXaml, StringComparison.Ordinal);
        Assert.Contains("PART_SkewChrome", appXaml, StringComparison.Ordinal);
        Assert.Contains("Button.archive-brand-btn", appXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("StaticResource AppFontFamily", appXaml, StringComparison.Ordinal);
        Assert.Contains("DynamicResource AppFontFamily", appXaml, StringComparison.Ordinal);

        // 4. Every single secondary dialog Window must wire ConfigureModalWindow or AttachGlobalBrightnessOverlay
        string dialogsDir = Path.Combine(desktopRoot, "Views", "Dialogs");
        string[] dialogFiles = Directory.GetFiles(dialogsDir, "*.axaml.cs");
        Assert.True(dialogFiles.Length >= 40);
        foreach (string df in dialogFiles)
        {
            string code = File.ReadAllText(df);
            bool wired = code.Contains("ConfigureModalWindow", StringComparison.Ordinal) ||
                         code.Contains("AttachGlobalBrightnessOverlay", StringComparison.Ordinal);
            Assert.True(wired, $"Dialog missing global brightness overlay hook: {Path.GetFileName(df)}");
        }

        // 5. VRCX-Agent named VRCXD (while Desktop main app stays 云VRCXD)
        string agentCsproj = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Agent", "VRCX-Agent.csproj"));
        Assert.Contains("<AssemblyName>VRCXD</AssemblyName>", agentCsproj, StringComparison.Ordinal);
        Assert.Contains("<Product>VRCXD</Product>", agentCsproj, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CloudSettingsRealBackendContracts_StorageMigrationMysqlSecuritySetCookie_AndOfflinePresenceGuard()
    {
        string tempSub = Path.Combine(_tempDir, "cloud-settings-contracts");
        var store = new DesktopConfigStore(tempSub);
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud-contract.workers.dev",
            CloudAuthMode = DesktopCloudAuthModes.Passcode,
            CloudSessionCookie = "vrcx_session=initial_tok",
            Language = "zh-CN"
        };
        store.SaveConfig(cfg);

        string? capturedMysqlPutBody = null;
        string? capturedConfigPatchBody = null;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            string reqBody = req.Content != null ? await req.Content.ReadAsStringAsync() : string.Empty;

            if (path == "/api/storage/status")
            {
                return JsonOk("""
                {
                  "ok": true,
                  "data": {
                    "r2": { "bound": true, "usedBytes": 123456, "objectCount": 12 },
                    "b2": { "bound": true, "usedBytes": 987654, "objectCount": 34 },
                    "externalStorage": {
                      "enabled": true,
                      "useWorkerDirectProxy": true,
                      "endpoint": "https://s3.us-west-004.backblazeb2.com",
                      "region": "us-west-004",
                      "bucket": "my-b2-bucket",
                      "keyPrefix": "vrcx/",
                      "accessKeyId": "ak_test_1",
                      "hasSecretKey": true,
                      "r2OverflowThresholdBytes": 8589934592
                    },
                    "overflowActive": true
                  }
                }
                """);
            }
            if (path == "/api/migration/state")
            {
                return JsonOk("""
                {
                  "ok": true,
                  "data": {
                    "legacyDbBound": true,
                    "legacyDbBytes": 104857600,
                    "legacyDbLimitBytes": 524288000,
                    "legacyDbPercent": 20.0,
                    "migrationConcurrency": 4,
                    "devices": [{ "deviceId": "dev_1", "online": true }],
                    "inventory": {
                      "scannedAt": "2026-12-01T01:00:00Z",
                      "sharedCategories": [
                        { "key": "memos_notes", "rowCount": 42 },
                        { "key": "settings", "rowCount": 18 }
                      ],
                      "accounts": [{
                        "prefix": "usr_me",
                        "categories": [
                          { "key": "feed", "rowCount": 500 },
                          { "key": "moderation_profiles", "rowCount": 7 }
                        ]
                      }]
                    },
                    "importedStats": { "memos_notes": 42, "feed": 250, "moderation_profiles": 7 },
                    "job": {
                      "status": "running",
                      "processedRows": 300,
                      "totalEstimatedRows": 567,
                      "errorMessage": ""
                    }
                  }
                }
                """);
            }
            if (path == "/api/storage/mysql/status")
            {
                return JsonOk("""
                {
                  "ok": true,
                  "data": {
                    "config": {
                      "enabled": true,
                      "mode": "full_migrate",
                      "connectionType": "hyperdrive",
                      "hyperdriveBound": true,
                      "host": "db.example.com",
                      "port": 3307,
                      "database": "vrcx_cloud",
                      "username": "vrcx",
                      "sslMode": "verify",
                      "tablePrefix": "vx_",
                      "hasPassword": true
                    },
                    "mysqlUsage": { "connected": true, "mysqlVersion": "8.0.36", "usedBytes": 4096, "totalLogicalRows": 99 }
                  }
                }
                """);
            }
            if (path == "/api/storage/mysql/config" && req.Method == HttpMethod.Put)
            {
                capturedMysqlPutBody = reqBody;
                return JsonOk("""{ "ok": true, "data": { "config": { "enabled": true, "sslMode": "verify", "connectionType": "hyperdrive" } } }""");
            }
            if (path == "/api/auth/emergency-tokens/status")
            {
                return JsonOk("""
                {
                  "ok": true,
                  "data": {
                    "enabled": false,
                    "totalCount": 0,
                    "usedCount": 0,
                    "remainingCount": 0,
                    "canResetWithoutVerification": false,
                    "hasUsableTokens": false,
                    "keyAvailable": true,
                    "staticPasscodeGateEnabled": false,
                    "totpGateEnabled": false
                  }
                }
                """);
            }
            if (path == "/api/auth/2fa/enable")
            {
                var res = JsonOk("""{ "ok": true, "data": { "enabled": true, "defaultTrustSeconds": 604800, "trustExpiresAt": "2026-12-08T00:00:00Z" } }""");
                res.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_2fa_trust=fresh_epoch_2; Path=/; HttpOnly; Secure");
                return res;
            }
            if (path == "/api/auth/unauthorized-cookie-test")
            {
                var res = new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"ok":false,"error":{"code":"UNAUTHORIZED","message":"denied"}}""", Encoding.UTF8, "application/json")
                };
                res.Headers.TryAddWithoutValidation("Set-Cookie", "vrcx_2fa_trust=poisoned_on_401; Path=/");
                return res;
            }
            if (path == "/api/config/bundle" && req.Method == HttpMethod.Put)
            {
                capturedConfigPatchBody = reqBody;
                return JsonOk("""{ "ok": true, "data": { "updated": 1 } }""");
            }
            if (path == "/api/vrc/execute" && req.Method == HttpMethod.Post)
            {
                JObject reqObj = JObject.Parse(reqBody ?? "{}");
                string targetUrl = reqObj.Value<string>("url") ?? string.Empty;
                if (targetUrl.EndsWith("/api/1/visits", StringComparison.Ordinal))
                {
                    return JsonOk("""{ "ok": true, "data": { "status": 200, "data": "48210", "route": "cloud_direct" } }""");
                }
                if (targetUrl.EndsWith("/api/1/instances/count", StringComparison.Ordinal))
                {
                    return JsonOk("""{ "ok": true, "data": { "status": 200, "data": "{\"instances\":3912}", "route": "cloud_direct" } }""");
                }
                if (targetUrl.EndsWith("/api/1/config", StringComparison.Ordinal))
                {
                    return JsonOk("""{ "ok": true, "data": { "status": 200, "data": "{\"releaseServerVersionStandalone\":\"2026.4.1\",\"clientApiKey\":\"pub\"}", "route": "cloud_direct" } }""");
                }
            }
            if (path == "/api/chat/messages")
            {
                // Cloud returns only msg_2 (msg_1 was deleted remotely)
                return JsonOk("""
                {
                  "ok": true,
                  "data": {
                    "messages": [
                      { "id": "msg_2", "direction": "outgoing", "sourceText": "still here", "createdAt": "2026-12-01T01:02:00Z", "status": "sent" }
                    ],
                    "hasMore": false,
                    "devices": []
                  }
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var vrcDirect = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, vrcDirect, new HttpClient(handler));

        string? updatedCookieEvent = null;
        string? updatedOriginEvent = null;
        client.SessionCookieUpdated += (origin, c) =>
        {
            updatedOriginEvent = origin;
            updatedCookieEvent = c;
        };

        // 1. Object storage parses real `externalStorage`, `usedBytes`, `objectCount`, `hasSecretKey`, `r2OverflowThresholdBytes`
        CloudObjectStorageStatusDto objSt = await client.FetchCloudObjectStorageStatusAsync(cfg);
        Assert.True(objSt.R2Bound);
        Assert.Equal(123456, objSt.R2Bytes);
        Assert.Equal(12, objSt.R2Objects);
        Assert.True(objSt.B2Enabled);
        Assert.True(objSt.HasSavedSecret);
        Assert.Equal(8, objSt.ThresholdGb);
        Assert.Equal("https://s3.us-west-004.backblazeb2.com", objSt.Endpoint);
        Assert.Equal("my-b2-bucket", objSt.Bucket);
        Assert.Equal(987654, objSt.B2Bytes);
        Assert.Equal(34, objSt.B2Objects);
        Assert.True(objSt.OverflowActive);

        // 2. Migration state parses real JArray `sharedCategories` + `accounts[0].categories`, all 9 categories, and `processedRows`/`totalEstimatedRows`
        CloudMigrationStateDto mig = await client.FetchCloudMigrationStateAsync(cfg);
        Assert.Equal(9, mig.Categories.Count);
        Assert.Equal(42, mig.Categories.Single(c => c.Key == "memos_notes").LocalRows);
        Assert.Equal(7, mig.Categories.Single(c => c.Key == "moderation_profiles").LocalRows);
        Assert.Equal(500, mig.Categories.Single(c => c.Key == "feed").LocalRows);
        Assert.Contains("300", mig.JobSummary);
        Assert.Contains("567", mig.JobSummary);

        // 3. MySQL parses `config.hyperdriveBound` and strictly sends valid `verify`/`skip_verify`/`disabled` SSL mode
        CloudMysqlStatusDto mysql = await client.FetchCloudMysqlStatusAsync(cfg);
        Assert.True(mysql.HyperdriveBound);
        Assert.Equal("hyperdrive", mysql.ConnectionType);
        Assert.Equal("verify", mysql.SslMode);
        await client.SaveCloudMysqlConfigAsync(cfg, true, "full_migrate", "hyperdrive", "db.example.com", 3307, "vrcx_cloud", "vrcx", null, "verify", "vx_");
        Assert.NotNull(capturedMysqlPutBody);
        Assert.Contains("\"sslMode\":\"verify\"", capturedMysqlPutBody);
        Assert.Contains("\"connectionType\":\"hyperdrive\"", capturedMysqlPutBody);
        Assert.Equal("verify", CloudWorkerClient.NormalizeExternalMysqlSslMode("required"));
        Assert.Equal("skip_verify", CloudWorkerClient.NormalizeExternalMysqlSslMode("preferred"));

        // 4. Emergency tokens status uses `keyAvailable` (not missing `available`)
        CloudEmergencyTokensStatusDto em = await client.FetchCloudEmergencyTokensStatusAsync(cfg);
        Assert.False(em.Enabled);
        Assert.True(em.KeyAvailable);

        // 5. Passcode mode `Set-Cookie` rotation from 2FA enable immediately updates cfg.CloudSessionCookie with origin; 401 MUST NOT poison cookie
        await client.EnableCloudTwoFactorAsync(cfg, "setup_1", "123456", 604800);
        Assert.Contains("vrcx_2fa_trust=fresh_epoch_2", cfg.CloudSessionCookie);
        Assert.Contains("vrcx_session=initial_tok", cfg.CloudSessionCookie);
        Assert.Equal("https://cloud-contract.workers.dev", updatedOriginEvent);
        Assert.Equal(cfg.CloudSessionCookie, updatedCookieEvent);

        await Assert.ThrowsAsync<CloudUnauthorizedException>(() =>
            client.CloudRequestAsync(cfg, HttpMethod.Get, "/api/auth/unauthorized-cookie-test"));
        Assert.DoesNotContain("poisoned_on_401", cfg.CloudSessionCookie);

        // 6. Config key transformation, VIP favorite groups JSON array round-trip, Font enum normalization, & TotalUptime `Xd HH:MM:SS`
        Assert.Equal("config:vrcx_dtisoformat", CloudWorkerClient.ToCloudConfigKey("VRCX_dtIsoFormat"));
        Assert.Equal("config:vrcx_datatablestriped", CloudWorkerClient.ToCloudConfigKey("VRCX_dataTableStriped"));
        Assert.Equal("config:discordworldintegration", CloudWorkerClient.ToCloudConfigKey("discordWorldIntegration"));
        Assert.Equal("cloud:webSyncIntervalSeconds", CloudWorkerClient.ToCloudConfigKey("cloud:webSyncIntervalSeconds"));
        Assert.Equal("1d 01:02:05", CloudWorkerClient.FormatTotalUptimeSeconds(90125));
        Assert.Equal("23:59:59", CloudWorkerClient.FormatTotalUptimeSeconds(86399));

        string vipJson = CloudWorkerClient.SerializeVipFavoriteGroupsJson("group_0, local:常用，group_0\nlocal:核心");
        var parsedVipArr = JArray.Parse(vipJson); // Must never throw Web JSON.parse SyntaxError
        Assert.Equal(new[] { "group_0", "local:常用", "local:核心" }, parsedVipArr.Select(t => t.Value<string>()).ToArray());
        Assert.Equal("group_0, local:常用, local:核心", CloudWorkerClient.ParseVipFavoriteGroupsDisplay(vipJson));
        Assert.Equal("group_0, local:legacy", CloudWorkerClient.ParseVipFavoriteGroupsDisplay("group_0, local:legacy"));
        Assert.Equal("[]", CloudWorkerClient.SerializeVipFavoriteGroupsJson("   "));

        // 6b. VRChat Visits / Active Instances / Config JSON unpacks Data (2nd tuple slot), NOT Route (3rd tuple slot)
        var (visitsCount, instancesCount, vrcStatsWarning) = await client.FetchVrchatVisitsAndInstancesAsync(cfg);
        Assert.Equal(48210L, visitsCount);
        Assert.Equal(3912L, instancesCount);
        Assert.Null(vrcStatsWarning);
        string vrcConfigPretty = await client.FetchVrchatConfigJsonAsync(cfg);
        Assert.Contains("\"releaseServerVersionStandalone\": \"2026.4.1\"", vrcConfigPretty);
        Assert.DoesNotContain("cloud_direct", vrcConfigPretty);

        Assert.Equal("system_ui", CloudWorkerClient.NormalizeCloudFontFamilyKey("system"));
        Assert.Equal("noto_sans", CloudWorkerClient.NormalizeCloudFontFamilyKey("noto"));
        Assert.Equal("noto_sans", CloudWorkerClient.NormalizeCloudFontFamilyKey("noto_sans_sc"));
        Assert.Equal("jetbrains_mono", CloudWorkerClient.NormalizeCloudFontFamilyKey("mono"));
        Assert.Equal("inter", CloudWorkerClient.NormalizeCloudFontFamilyKey("unknown"));

        // 7. SaveCloudConfigPatchAsync writes exact `config:<lowercase>` wire key
        await client.SaveCloudConfigPatchAsync(cfg, new Dictionary<string, string>
        {
            [CloudWorkerClient.ToCloudConfigKey("VRCX_youtubeAPIKey")] = "yt_demo_key"
        });
        Assert.NotNull(capturedConfigPatchBody);
        Assert.Contains("\"config:vrcx_youtubeapikey\"", capturedConfigPatchBody);

        // 8. GameLogRowItem SWR round-trip preserves millisecond precision & AvatarCardItem preserves AuthorName (not stripped by bare "auth")
        string swrParentDir = Path.Combine(tempSub, "swr-parent");
        Directory.CreateDirectory(swrParentDir);
        string sentinelParentFile = Path.Combine(swrParentDir, "desktop-config.sentinel");
        File.WriteAllText(sentinelParentFile, "must-survive");
        using var swr = new DesktopSwrCacheService(Path.Combine(swrParentDir, "swr-ms"));
        string scope = DesktopSwrCacheService.BuildScopeKey(cfg.CloudUrl, "usr_ms");

        swr.WriteIfChanged(scope, "gamelog_default_20", new List<GameLogRowItem> { new() { Type = "Location", DurationMs = 12_345 } }, out _);
        Assert.True(swr.TryRead<List<GameLogRowItem>>(scope, "gamelog_default_20", out var glRead, out _));
        Assert.Equal(12_345L, glRead![0].DurationMs);

        swr.WriteIfChanged(scope, "my_avatars", new List<AvatarCardItem>
        {
            new() { Id = "avtr_1", Name = "Kitsune", AuthorName = "AuthorAlice", ReleaseStatus = "private" }
        }, out _);
        Assert.True(swr.TryRead<List<AvatarCardItem>>(scope, "my_avatars", out var avRead, out _));
        Assert.Equal("AuthorAlice", avRead![0].AuthorName);
        Assert.Equal("private", avRead[0].ReleaseStatus);

        // 9. SwrSafeContractResolver strips true credential-named properties while keeping AuthorName
        swr.WriteIfChanged(scope, "safe_dto_check", new SwrSecretStripSampleDto
        {
            DisplayName = "SafeUser",
            AuthorName = "SafeAuthor",
            Password = "never_write_me",
            ApiSecret = "never_write_me_2",
            AuthToken = "never_write_me_3"
        }, out _);
        string rawCachedFile = File.ReadAllText(Directory.EnumerateFiles(Path.Combine(swrParentDir, "swr-ms"), "safe_dto_check.json", SearchOption.AllDirectories).Single());
        Assert.Contains("SafeUser", rawCachedFile);
        Assert.Contains("SafeAuthor", rawCachedFile);
        Assert.DoesNotContain("never_write_me", rawCachedFile);

        // 10. ScopeKey path traversal protection: "..", ".", "../escape" are strictly rejected and NEVER touch parent directory
        foreach (string badScope in new[] { "..", ".", "../escape", "a/b", "a\\b", "foo.bar" })
        {
            Assert.False(DesktopSwrCacheService.IsAllowedScopeKey(badScope), $"Expected bad scope rejected: {badScope}");
            Assert.False(swr.WriteIfChanged(badScope, "friends_full", new List<string> { "x" }, out _));
            Assert.False(swr.TryRead<List<string>>(badScope, "friends_full", out _, out _));
            swr.Invalidate(badScope, "friends_full");
            swr.InvalidateByPrefix(badScope, "friends_");
            swr.ClearScope(badScope);
        }
        Assert.True(File.Exists(sentinelParentFile), "ClearScope(\"..\") must NEVER delete parent directory files");

        static HttpResponseMessage JsonOk(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private static readonly object HeadlessInitLock = new();
    private static bool _headlessInitialized;

    internal static void EnsureHeadlessAvalonia()
    {
        if (_headlessInitialized) return;
        lock (HeadlessInitLock)
        {
            if (_headlessInitialized) return;
            using var ready = new ManualResetEventSlim(false);
            Exception? initError = null;
            var uiThread = new Thread(() =>
            {
                try
                {
                    AppBuilder.Configure<Application>()
                        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
                        .SetupWithoutStarting();
                }
                catch (Exception ex)
                {
                    initError = ex;
                    ready.Set();
                    return;
                }
                ready.Set();
                Avalonia.Threading.Dispatcher.UIThread.MainLoop(CancellationToken.None);
            })
            {
                IsBackground = true,
                Name = "AvaloniaHeadlessTestUI"
            };
            uiThread.Start();
            ready.Wait();
            if (initError != null) throw new InvalidOperationException("Failed to initialize headless Avalonia", initError);
            _headlessInitialized = true;
        }
    }

    private sealed class DelegatingMockHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _handler;
        public DelegatingMockHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) => _handler = handler;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return _handler(request, body);
        }
    }

    private MainViewModel CreateTestMainViewModel(Func<HttpRequestMessage, string?, HttpResponseMessage> handler, out string subDir)
    {
        EnsureHeadlessAvalonia();
        subDir = Path.Combine(_tempDir, "vm_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(subDir);
        var store = new DesktopConfigStore(subDir);
        store.SaveConfig(new DesktopConfig
        {
            CloudUrl = "https://vrcx-test.workers.dev",
            CloudAuthMode = DesktopCloudAuthModes.Passcode,
            CloudSessionCookie = "vrcx_session=unit_test_cookie",
            Language = "zh-CN",
            ThemeMode = "dark",
            ThemeColor = "red",
            Use24HourClock = true
        });
        var pluginMgr = new PluginProcessManager(store, subDir);
        var directClient = new LocalVrcDirectClient(store);
        var nativeEngine = new DesktopNativeEngine(store);
        var cloudClient = new CloudWorkerClient(store, directClient, new HttpClient(new DelegatingMockHandler(handler)));
        var imgCache = new ImageCacheService(store);
        var locale = new DesktopLocaleService("zh-CN");
        var vm = Avalonia.Threading.Dispatcher.UIThread.Invoke(() =>
            new MainViewModel(store, pluginMgr, cloudClient, nativeEngine, imgCache, locale));
        vm.IsCloudAuthenticated = true;
        return vm;
    }

    [Fact]
    public async Task SettingsV2_ToggleGroups_BidirectionalHour12Sync_AndSecondaryGuards_WorkAtRuntime()
    {
        var configWrites = new List<JObject>();
        var writeReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int expectedWrites = 0;

        using var vm = CreateTestMainViewModel((req, body) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (req.Method == HttpMethod.Put && path == "/api/config/bundle" && !string.IsNullOrWhiteSpace(body))
            {
                var jo = JObject.Parse(body);
                lock (configWrites)
                {
                    configWrites.Add(jo);
                    if (expectedWrites > 0 && configWrites.Count >= expectedWrites)
                    {
                        writeReceived.TrySetResult(true);
                    }
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"data":{}}""", Encoding.UTF8, "application/json") };
            }
            if (req.Method == HttpMethod.Get && path == "/api/config/bundle")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"data":{"configs":{"config:vrcx_dthour12":"true","config:vrcx_sortfavorites":"true","config:vrcx_instanceuserssortalphabetical":"true"}}}""", Encoding.UTF8, "application/json")
                };
            }
            if (path == "/api/vrc/execute")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"data":{"status":200,"data":"{}","route":"cloud_direct"}}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"data":{}}""", Encoding.UTF8, "application/json") };
        }, out _);

        // 1. User executes 3 Web ToggleGroup commands -> real PUT /api/config/bundle wire payloads
        expectedWrites = 3;
        vm.SetUse24HourClockCommand.Execute("false"); // 12h -> VRCX_dtHour12 = "true"
        vm.SetSortFavoritesByDateCommand.Execute("true");
        vm.SetInstanceUsersSortAlphabeticalCommand.Execute("true");

        Task completed = await Task.WhenAny(writeReceived.Task, Task.Delay(3000));
        Assert.Same(writeReceived.Task, completed);
        Assert.False(vm.Use24HourClock);
        Assert.True(vm.SortFavoritesByDate);
        Assert.True(vm.InstanceUsersSortAlphabetical);

        string mergedWrites;
        lock (configWrites) mergedWrites = string.Join("\n", configWrites.Select(w => w.ToString(Newtonsoft.Json.Formatting.None)));
        Assert.Contains("\"config:vrcx_dthour12\":\"true\"", mergedWrites);
        Assert.Contains("\"config:vrcx_sortfavorites\":\"true\"", mergedWrites);
        Assert.Contains("\"config:vrcx_instanceuserssortalphabetical\":\"true\"", mergedWrites);

        // 2. Switching back to 24h writes VRCX_dtHour12 = "false"
        writeReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        expectedWrites = 4;
        vm.SetUse24HourClockCommand.Execute("true");
        Assert.Same(writeReceived.Task, await Task.WhenAny(writeReceived.Task, Task.Delay(3000)));
        Assert.True(vm.Use24HourClock);
        lock (configWrites)
        {
            Assert.Contains("\"config:vrcx_dthour12\":\"false\"", configWrites[^1].ToString(Newtonsoft.Json.Formatting.None));
        }

        // 3. Hydrating remote VRCX_dtHour12="true" via ApplyCloudConfigsDictionary flips Use24HourClock=false WITHOUT echoing a PUT write
        int writesBeforeHydrate;
        lock (configWrites) writesBeforeHydrate = configWrites.Count;
        var applyMethod = typeof(MainViewModel).GetMethod("ApplyCloudConfigsDictionary", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(applyMethod);
        applyMethod!.Invoke(vm, new object[]
        {
            new Dictionary<string, string>
            {
                ["config:vrcx_dthour12"] = "true",
                ["config:vrcx_notificationtts"] = "Always",
                ["config:discordinstance"] = "false",
                ["config:discordhideimage"] = "true"
            }
        });
        await Task.Delay(150);
        Assert.False(vm.Use24HourClock);
        lock (configWrites) Assert.Equal(writesBeforeHydrate, configWrites.Count);

        // 4. Secondary disabled-state guards match Web NotificationsTab & IntegrationsTab
        Assert.True(vm.CanToggleTtsUseNickname);
        vm.NotificationTtsCondition = "Never";
        Assert.False(vm.CanToggleTtsUseNickname);

        vm.DiscordRpcEnabled = true;
        Assert.False(vm.CanToggleDiscordPlatform); // discordInstance == false
        Assert.False(vm.CanToggleDiscordMediaCover); // discordHideImage == true -> DiscordShowImages == false
        vm.DiscordInstance = true;
        vm.DiscordShowImages = true;
        Assert.True(vm.CanToggleDiscordPlatform);
        Assert.True(vm.CanToggleDiscordMediaCover);
        vm.DiscordRpcEnabled = false;
        Assert.False(vm.CanToggleDiscordPlatform);
        Assert.False(vm.CanToggleDiscordMediaCover);

        vm.CurrentUser = new CurrentUserProfile { UserId = "u1", Status = "busy" };
        Assert.True(vm.IsCurrentUserBusyForNotifWarning);
        vm.CurrentUser = new CurrentUserProfile { UserId = "u1", Status = "active" };
        Assert.False(vm.IsCurrentUserBusyForNotifWarning);

        // 5. In-place CurrentUser.Status mutation via ChangeOwnStatusAsync must also raise IsCurrentUserBusyForNotifWarning PropertyChanged
        int busyNotifChangedCount = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsCurrentUserBusyForNotifWarning)) busyNotifChangedCount++;
        };
        await vm.ChangeOwnStatusAsync("busy");
        Assert.True(vm.IsCurrentUserBusyForNotifWarning);
        Assert.True(busyNotifChangedCount >= 1);
        await vm.ChangeOwnStatusAsync("active");
        Assert.False(vm.IsCurrentUserBusyForNotifWarning);
        Assert.True(busyNotifChangedCount >= 2);
    }

    [Fact]
    public async Task SettingsV2_MysqlB2DisableFlow_AndSecurityFormWipe_WorkWithoutDeadlockOrSecretLeak()
    {
        bool remoteMysqlEnabled = true;
        bool remoteB2Enabled = true;
        bool failNextDisable = true;
        bool failNextStatusRefresh = false;
        int mysqlDisableCalls = 0;
        int b2DisableCalls = 0;
        var mysqlDisableBodies = new List<JObject>();
        var b2DisableBodies = new List<JObject>();
        bool remoteTwoFactorEnabled = false;
        bool remotePasscodeEnabled = false;
        string remotePasscodeExpires = "2026-12-08T12:00:00Z";
        bool remoteEmergencyEnabled = true;

        using var vm = CreateTestMainViewModel((req, body) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (req.Method == HttpMethod.Get && path == "/api/storage/mysql/status")
            {
                if (failNextStatusRefresh)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("""{"ok":false,"error":"transient_refresh_timeout"}""", Encoding.UTF8, "application/json")
                    };
                }
                string en = remoteMysqlEnabled ? "true" : "false";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"config\":{\"enabled\":" + en + ",\"mode\":\"full_migrate\",\"connectionType\":\"direct\",\"host\":\"db.local\",\"port\":3306,\"database\":\"vrcx\",\"username\":\"root\",\"sslMode\":\"disabled\",\"tablePrefix\":\"vrcx_\"},\"runtime\":{\"connected\":" + en + "}}}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Put && path == "/api/storage/mysql/config")
            {
                var jo = JObject.Parse(body ?? "{}");
                bool want = jo.Value<bool?>("enabled") == true;
                if (!want)
                {
                    mysqlDisableCalls++;
                    lock (mysqlDisableBodies) mysqlDisableBodies.Add(jo);
                    if (failNextDisable)
                    {
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                        {
                            Content = new StringContent("""{"ok":false,"error":"simulated_mysql_disable_failure"}""", Encoding.UTF8, "application/json")
                        };
                    }
                    remoteMysqlEnabled = false;
                }
                else remoteMysqlEnabled = true;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"data":{}}""", Encoding.UTF8, "application/json") };
            }
            if (req.Method == HttpMethod.Get && path == "/api/storage/status")
            {
                if (failNextStatusRefresh)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("""{"ok":false,"error":"transient_refresh_timeout"}""", Encoding.UTF8, "application/json")
                    };
                }
                string en = remoteB2Enabled ? "true" : "false";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"r2\":{\"bound\":true,\"usedBytes\":1024,\"objectCount\":2},\"externalStorage\":{\"enabled\":" + en + ",\"r2OverflowThresholdGb\":9,\"endpoint\":\"https://s3.us-west-004.backblazeb2.com\",\"bucket\":\"b\",\"region\":\"us-west-004\",\"accessKeyId\":\"k\",\"useWorkerDirectProxy\":true}}}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Put && path == "/api/storage/config")
            {
                var jo = JObject.Parse(body ?? "{}");
                bool want = jo.Value<bool?>("enabled") == true;
                if (!want)
                {
                    b2DisableCalls++;
                    lock (b2DisableBodies) b2DisableBodies.Add(jo);
                    if (failNextDisable)
                    {
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                        {
                            Content = new StringContent("""{"ok":false,"error":"simulated_b2_disable_failure"}""", Encoding.UTF8, "application/json")
                        };
                    }
                    remoteB2Enabled = false;
                }
                else
                {
                    Assert.InRange(jo.Value<int>("r2OverflowThresholdGb"), 1, 10);
                    remoteB2Enabled = true;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"data":{}}""", Encoding.UTF8, "application/json") };
            }
            if (req.Method == HttpMethod.Get && path == "/api/auth/2fa/status")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"enabled\":" + (remoteTwoFactorEnabled ? "true" : "false") + ",\"defaultTrustSeconds\":604800}}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Post && path == "/api/auth/2fa/setup")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"data":{"setupToken":"tok_setup_1","secret":"JBSWY3DPEHPK3PXP","otpauthUrl":"otpauth://totp/test","defaultTrustSeconds":604800}}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Get && path == "/api/auth/static-passcode/status")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"enabled\":" + (remotePasscodeEnabled ? "true" : "false") + ",\"defaultTrustSeconds\":604800,\"trustExpiresAt\":\"" + remotePasscodeExpires + "\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Put && path == "/api/auth/static-passcode/change")
            {
                remotePasscodeExpires = "2026-12-20T09:30:00Z";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"data":{}}""", Encoding.UTF8, "application/json") };
            }
            if (req.Method == HttpMethod.Get && path == "/api/auth/emergency-tokens/status")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"data\":{\"enabled\":" + (remoteEmergencyEnabled ? "true" : "false") + ",\"keyAvailable\":true,\"remainingCount\":10,\"totalCount\":10}}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"data":{}}""", Encoding.UTF8, "application/json") };
        }, out _);

        // 1. Hydrate enabled MySQL & B2, dirty the unsaved form fields + secrets, then toggle OFF via real UI property setter:
        //    - First attempt fails with 500 -> switch MUST roll back from false -> true, secret cleared, AND payload MUST be minimal `{"enabled":false}` only!
        await vm.LoadCloudStorageDetailsAsync();
        Assert.True(vm.MysqlSavedEnabled);
        Assert.True(vm.MysqlEnabled);
        Assert.True(vm.IsMysqlBadgeEnabled);
        Assert.False(vm.IsMysqlUnsavedBadge);
        Assert.True(vm.B2SavedEnabled);
        Assert.True(vm.B2Enabled);

        vm.MysqlHost = "dirty-invalid host !!";
        vm.MysqlPasswordInput = "mysql_secret_draft";
        vm.MysqlEnabled = false;
        for (int i = 0; i < 60 && (mysqlDisableCalls < 1 || vm.IsCloudStorageExtraLoading); i++) await Task.Delay(25);
        Assert.Equal(1, mysqlDisableCalls);
        Assert.True(vm.MysqlEnabled); // genuinely rolled back from false -> true!
        Assert.True(vm.MysqlSavedEnabled);
        Assert.Equal(string.Empty, vm.MysqlPasswordInput);
        Assert.Contains("停用 MySQL 失败", vm.CloudStorageStatusMessage);
        lock (mysqlDisableBodies)
        {
            Assert.Single(mysqlDisableBodies[0].Properties());
            Assert.False(mysqlDisableBodies[0].Value<bool>("enabled"));
            Assert.Null(mysqlDisableBodies[0]["host"]);
        }

        vm.B2Endpoint = "not-a-valid-url";
        vm.B2SecretAccessKeyInput = "b2_secret_draft";
        vm.B2Enabled = false;
        for (int i = 0; i < 60 && (b2DisableCalls < 1 || vm.IsCloudStorageExtraLoading); i++) await Task.Delay(25);
        Assert.Equal(1, b2DisableCalls);
        Assert.True(vm.B2Enabled); // genuinely rolled back from false -> true!
        Assert.True(vm.B2SavedEnabled);
        Assert.Equal(string.Empty, vm.B2SecretAccessKeyInput);
        Assert.Contains("停用 B2 失败", vm.CloudStorageStatusMessage);
        lock (b2DisableBodies)
        {
            Assert.Single(b2DisableBodies[0].Properties());
            Assert.False(b2DisableBodies[0].Value<bool>("enabled"));
            Assert.Null(b2DisableBodies[0]["endpoint"]);
        }

        // 1b. Now allow PUT disable to return 200 while post-disable refresh throws 500:
        //     Must NOT falsely roll back toggle to true once cloud disable succeeded!
        failNextDisable = false;
        failNextStatusRefresh = true;
        vm.MysqlEnabled = false;
        for (int i = 0; i < 60 && (mysqlDisableCalls < 2 || vm.IsCloudStorageExtraLoading); i++) await Task.Delay(25);
        Assert.Equal(2, mysqlDisableCalls);
        Assert.False(vm.MysqlSavedEnabled);
        Assert.False(vm.MysqlEnabled);
        Assert.Contains("外部 MySQL 已停用", vm.CloudStorageStatusMessage);

        vm.B2Enabled = false;
        for (int i = 0; i < 60 && (b2DisableCalls < 2 || vm.IsCloudStorageExtraLoading); i++) await Task.Delay(25);
        Assert.Equal(2, b2DisableCalls);
        Assert.False(vm.B2SavedEnabled);
        Assert.False(vm.B2Enabled);
        Assert.Contains("Backblaze B2 溢出存储已停用", vm.CloudStorageStatusMessage);
        failNextStatusRefresh = false;

        // 2. Security mutual exclusion (including disabled-state 2FA setup vs static passcode enable) & form toggle secret wiping
        await vm.LoadCloudSecurityStatusAsync();
        Assert.True(vm.CanStartTwoFactorSetup);
        Assert.True(vm.CanOpenStaticPasscodeEnable);

        // Open Enable Static Passcode form with draft secrets, then start 2FA Setup -> must close & wipe passcode enable form and disable CanOpenStaticPasscodeEnable
        vm.ToggleStaticPasscodeEnableFormCommand.Execute(null);
        Assert.True(vm.CanShowStaticPasscodeEnableCard);
        vm.StaticPassphraseInput = "DraftPass123!";
        vm.StaticPassphraseConfirmInput = "DraftPass123!";
        await vm.StartCloudTwoFactorSetupAsync();
        Assert.True(vm.CanShowTwoFactorSetupCard);
        Assert.False(vm.IsStaticPasscodeEnableFormOpen);
        Assert.False(vm.CanOpenStaticPasscodeEnable);
        Assert.Equal(string.Empty, vm.StaticPassphraseInput);
        Assert.Equal(string.Empty, vm.StaticPassphraseConfirmInput);

        // Opening static passcode enable form while 2FA setup is open must cancel 2FA setup and wipe its secret
        vm.ToggleStaticPasscodeEnableFormCommand.Execute(null);
        Assert.False(vm.IsTwoFactorSetupInProgress);
        Assert.Equal(string.Empty, vm.TwoFactorSetupSecret);
        Assert.True(vm.CanShowStaticPasscodeEnableCard);
        vm.StaticPassphraseInput = "DraftPass456!";
        vm.StaticPassphraseConfirmInput = "DraftPass456!";

        // Remote status flips to enabled -> refresh must auto-close enable form & clear inputs
        remotePasscodeEnabled = true;
        await vm.LoadCloudSecurityStatusAsync();
        Assert.False(vm.IsStaticPasscodeEnableFormOpen);
        Assert.False(vm.CanShowStaticPasscodeEnableCard);
        Assert.False(vm.CanStartTwoFactorSetup); // 2FA disabled while Static Passcode is enabled
        Assert.Equal(string.Empty, vm.StaticPassphraseInput);

        // Mutual switch between Change & Disable Static Passcode forms must wipe the closed form's secrets immediately
        vm.ToggleStaticPasscodeChangeFormCommand.Execute(null);
        Assert.True(vm.IsStaticPasscodeChangeFormOpen);
        vm.StaticPassphraseCurrentInput = "OldPass999!";
        vm.StaticPassphraseInput = "NewPass999!";
        vm.StaticPassphraseConfirmInput = "NewPass999!";

        vm.ToggleStaticPasscodeDisableFormCommand.Execute(null);
        Assert.False(vm.IsStaticPasscodeChangeFormOpen);
        Assert.True(vm.IsStaticPasscodeDisableFormOpen);
        Assert.Equal(string.Empty, vm.StaticPassphraseCurrentInput);
        Assert.Equal(string.Empty, vm.StaticPassphraseInput);
        Assert.Equal(string.Empty, vm.StaticPassphraseConfirmInput);

        vm.StaticPassphraseDisableInput = "DisablePass999!";
        vm.StaticPassphraseDisableEmergencyInput = "EMERG-1234-5678";
        vm.ToggleStaticPasscodeChangeFormCommand.Execute(null);
        Assert.False(vm.IsStaticPasscodeDisableFormOpen);
        Assert.True(vm.IsStaticPasscodeChangeFormOpen);
        Assert.Equal(string.Empty, vm.StaticPassphraseDisableInput);
        Assert.Equal(string.Empty, vm.StaticPassphraseDisableEmergencyInput);

        // Changing static passcode must refresh updated trustExpiresAt from backend
        string expiresBeforeChange = vm.CloudStaticPasscodeTrustExpiresText;
        vm.StaticPassphraseCurrentInput = "OldPass999!";
        vm.StaticPassphraseInput = "NewPass1234!";
        vm.StaticPassphraseConfirmInput = "NewPass1234!";
        await vm.ChangeCloudStaticPasscodeAsync();
        Assert.False(vm.IsStaticPasscodeChangeFormOpen);
        Assert.NotEqual(expiresBeforeChange, vm.CloudStaticPasscodeTrustExpiresText);

        // 3. Emergency reset form & fresh one-time tokens wiped on Dispose()
        vm.ToggleEmergencyResetFormCommand.Execute(null);
        Assert.True(vm.CanShowEmergencyResetCard);
        vm.EmergencyResetPassphraseInput = "ResetPass!";
        vm.EmergencyResetTotpInput = "123456";
        vm.FreshEmergencyBackupTokens.Add("ABCD-EFGH-1234");
        Assert.True(vm.HasFreshEmergencyBackupTokens);

        vm.Dispose();
        Assert.False(vm.IsStaticPasscodeChangeFormOpen);
        Assert.False(vm.IsEmergencyResetFormOpen);
        Assert.False(vm.HasFreshEmergencyBackupTokens);
        Assert.Equal(string.Empty, vm.EmergencyResetPassphraseInput);
        Assert.Equal(string.Empty, vm.EmergencyResetTotpInput);
    }

    private sealed class SwrSecretStripSampleDto
    {
        public string DisplayName { get; set; } = string.Empty;
        public string AuthorName { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string ApiSecret { get; set; } = string.Empty;
        public string AuthToken { get; set; } = string.Empty;
    }
}
