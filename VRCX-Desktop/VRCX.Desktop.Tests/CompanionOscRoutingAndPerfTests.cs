using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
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

/// <summary>
/// Comprehensive runtime & structural tests covering:
/// 1. Built-in `VRCX.SyncPlugin` full companion sync + OSC commands + HTTP fallback + VRCXD mutual exclusion yield
/// 2. Desktop ChatTranslator OSC smart routing (Local IP direct + sendToVrc:false vs Remote PC pure cloud without local fallback)
/// 3. Removal of port spinner buttons + MySQL port text validation
/// 4. Standalone companion naming `VRCXD` while strictly preserving Desktop main app `云VRCXD`
/// 5. 1:1 Cloud User Profile (`UserDetailPanel` / `UserDetailViewModel` / `VRCX 信息` / natural Chinese durations)
/// 6. Desktop memory/CPU/visual-tree/image-cache optimization & background tray suspension
/// </summary>
public sealed class CompanionOscRoutingAndPerfTests : IDisposable
{
    private readonly string _tempDir;

    public CompanionOscRoutingAndPerfTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "vrcx-companion-perf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    private sealed class DelegatingHandlerStub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _handler;
        public DelegatingHandlerStub(Func<HttpRequestMessage, string, HttpResponseMessage> handler) => _handler = handler;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            return _handler(request, body);
        }
    }

    private static HttpResponseMessage JsonOk(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json")
        };

    private static string ResolveRepoRoot()
    {
        DirectoryInfo? cur = new(AppContext.BaseDirectory);
        while (cur != null)
        {
            if (File.Exists(Path.Combine(cur.FullName, "VRCX-Agent", "VRCX-Agent.csproj")) &&
                File.Exists(Path.Combine(cur.FullName, "VRCX-Desktop", "VRCX.Desktop", "VRCX.Desktop.csproj")))
            {
                return cur.FullName;
            }
            cur = cur.Parent;
        }
        throw new DirectoryNotFoundException("Unable to locate VRCX-Worker repository root.");
    }

    // =========================================================================
    // 1. Built-in SyncPlugin: Full Companion Sync + OSC + Fallback + VRCXD Yield
    // =========================================================================
    [Fact]
    public async Task SyncPlugin_ExecutesOscCommands_HttpChatFallback_WritesAuthoritativeDeviceId_AndYieldsToStandaloneVrcxd()
    {
        string sub = Path.Combine(_tempDir, "plugin-companion");
        var store = new DesktopConfigStore(sub);
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://companion-test.workers.dev",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey,
            DeviceId = "dev_initial_local",
            DeviceName = "LocalDesktopPC",
            OscSendPort = 9000
        };
        store.SaveConfig(cfg);

        var oscChatboxCalls = new List<(string Text, bool Immediate, bool PlaySfx, int Port)>();
        var oscTypingCalls = new List<(bool Typing, int Port)>();
        int uploadCalls = 0;
        int chatSyncCalls = 0;
        int pullClaimTrueCalls = 0;
        int pullClaimFalseCalls = 0;
        bool servePendingCmds = true;
        bool standaloneVrcxdActive = false;

        var httpHandler = new DelegatingHandlerStub((req, body) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            string query = req.RequestUri.Query;

            if (path == "/api/agent/sync/upload")
            {
                uploadCalls++;
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        accepted = 0,
                        duplicates = 0,
                        deviceId = "dev_authoritative_99",
                        deviceName = "PrimaryGamingRig",
                        syncIntervalSeconds = 60,
                        webSyncIntervalSeconds = 300
                    }
                });
            }

            if (path == "/api/agent/sync/pull")
            {
                if (query.Contains("claimCommands=0", StringComparison.Ordinal))
                {
                    pullClaimFalseCalls++;
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            deviceId = "dev_authoritative_99",
                            deviceName = "PrimaryGamingRig",
                            syncIntervalSeconds = 60,
                            webSyncIntervalSeconds = 300,
                            pendingCommands = Array.Empty<object>(),
                            rss = new { syncedAt = "2026-12-01T00:00:00Z" }
                        }
                    });
                }

                pullClaimTrueCalls++;
                object[] cmds = servePendingCmds
                    ? new object[]
                    {
                        new
                        {
                            cmdId = "cmd_osc_1",
                            action = "send_osc_chatbox",
                            @params = new { message = "Hello from Cloud", immediate = true, playSfx = false, oscPort = 9005 }
                        },
                        new
                        {
                            cmdId = "cmd_osc_2",
                            action = "send_osc_typing",
                            @params = new { typing = true, oscPort = 9005 }
                        },
                        new
                        {
                            cmdId = "cmd_osc_evil_host",
                            action = "send_osc_chatbox",
                            @params = new { message = "SSRF attempt", oscHost = "192.168.1.99", oscPort = 9000 }
                        }
                    }
                    : Array.Empty<object>();
                servePendingCmds = false;
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        deviceId = "dev_authoritative_99",
                        deviceName = "PrimaryGamingRig",
                        syncIntervalSeconds = 60,
                        webSyncIntervalSeconds = 300,
                        chatSessionActive = true,
                        pendingCommands = cmds,
                        rss = new { syncedAt = "2026-12-01T00:00:00Z" }
                    }
                });
            }

            if (path == "/api/agent/chat/sync")
            {
                chatSyncCalls++;
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        oscConfig = new
                        {
                            enabled = true,
                            sendPort = 9011,
                            listenEnabled = false,
                            listenPort = 9013,
                            forwardToVrchat = true
                        },
                        pendingCommands = chatSyncCalls == 1
                            ? new object[]
                            {
                                new
                                {
                                    cmdId = "cmd_http_fallback_1",
                                    action = "send_osc_chatbox",
                                    @params = new { message = "HTTP Fallback Msg", immediate = true, playSfx = true, oscPort = 9000 }
                                }
                            }
                            : Array.Empty<object>()
                    }
                });
            }

            if (path == "/api/desktop/rss/manifest.js")
            {
                string js = "(globalThis.__VRCX_RSS_CALLBACK__||function(k,d){})(\"manifest\"," +
                            "{\"format\":\"vrcx-rss-js-v1\",\"changed\":false,\"syncedAt\":\"2026-12-01T00:00:00Z\",\"chunks\":[]});";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(js, Encoding.UTF8, "application/javascript")
                };
            }

            return JsonOk(new { ok = true, data = new { } });
        });

        string standaloneCloudUrl = "https://companion-test.workers.dev";
        using var http = new HttpClient(httpHandler);
        var syncClient = new DualChannelSyncClient(() => http);
        string allowedShotRoot = Path.Combine(sub, "vrc-pics");
        Directory.CreateDirectory(allowedShotRoot);
        using var coordinator = new SplitSyncCoordinator(
            store,
            "mode1-foreground",
            injectedClient: syncClient,
            standaloneAgentDetector: () => standaloneVrcxdActive,
            oscSendChatboxFunc: (text, imm, sfx, port, _) =>
            {
                oscChatboxCalls.Add((text, imm, sfx, port));
                return Task.FromResult((true, "ok"));
            },
            oscSendTypingFunc: (typing, port, _) =>
            {
                oscTypingCalls.Add((typing, port));
                return Task.FromResult((true, "ok"));
            },
            standaloneAgentSummaryProvider: () => (true, standaloneCloudUrl, "dev_vrcxd_same_origin"),
            allowedScreenshotRootsOverride: new[] { allowedShotRoot },
            standaloneAgentCursorPath: string.Empty);

        // Phase A: Normal full companion + OSC execution (verifies non-default oscConfig sendPort/listenPort applied)
        DualChannelCycleReport rep1 = await coordinator.RunParallelSyncCycleAsync(CancellationToken.None);
        Assert.False(coordinator.IsYieldingToStandaloneAgent);
        Assert.True(uploadCalls >= 1);
        Assert.True(pullClaimTrueCalls >= 1);
        Assert.True(chatSyncCalls >= 1);
        Assert.Equal(9011, coordinator.OscRealtimeClient.GetRuntimeConfigSnapshot().SendPort);
        Assert.Equal(9013, coordinator.OscRealtimeClient.GetRuntimeConfigSnapshot().ListenPort);
        // Case-insensitive host override block & reverse-proxy subpath WS URI preservation
        var badCaseHost = CommandValidator.ValidateRemoteCommand(
            "send_osc_chatbox",
            new Dictionary<string, object?> { ["message"] = "hi", ["OscHost"] = "10.0.0.5" });
        Assert.False(badCaseHost.Ok);
        Assert.True(OscChatRealtimeClient.TryBuildChatAgentWebSocketUri("https://proxy.example.com/vrcx", out Uri? wsUri));
        Assert.Equal("/vrcx/ws/chat-agent", wsUri!.AbsolutePath);
        Assert.Equal(2, oscChatboxCalls.Count);
        Assert.Contains(oscChatboxCalls, c => c.Text == "Hello from Cloud" && c.Port == 9005 && !c.PlaySfx);
        Assert.Contains(oscChatboxCalls, c => c.Text == "HTTP Fallback Msg" && c.Port == 9000 && c.PlaySfx);
        Assert.Single(oscTypingCalls);
        Assert.True(oscTypingCalls[0].Typing);
        Assert.Equal(9005, oscTypingCalls[0].Port);

        // Authoritative DeviceId persisted back to DesktopConfig & RuntimeStatus
        DesktopConfig savedCfg = store.LoadConfig();
        Assert.Equal("dev_authoritative_99", savedCfg.DeviceId);
        Assert.Equal("PrimaryGamingRig", savedCfg.DeviceName);
        Assert.Equal("dev_authoritative_99", store.LoadPluginStatus().DeviceId);

        // Phase B: Same-origin standalone VRCXD running on same PC -> MUST yield companion upload/commands/OSC and pull RSS directly without touching sync/pull
        int uploadsBeforeYield = uploadCalls;
        int claimTrueBeforeYield = pullClaimTrueCalls;
        int chatSyncBeforeYield = chatSyncCalls;
        standaloneVrcxdActive = true;

        DualChannelCycleReport rep2 = await coordinator.RunParallelSyncCycleAsync(CancellationToken.None);
        Assert.True(coordinator.IsYieldingToStandaloneAgent);
        Assert.Equal(uploadsBeforeYield, uploadCalls);
        Assert.Equal(claimTrueBeforeYield, pullClaimTrueCalls);
        Assert.Equal(chatSyncBeforeYield, chatSyncCalls);
        Assert.Equal(0, pullClaimFalseCalls); // yielding directly pulls RSS manifest without refreshing agent last_seen_at
        Assert.True(store.LoadPluginStatus().YieldingToStandaloneAgent);

        // Phase C: Different-origin standalone VRCXD -> MUST NOT yield
        standaloneCloudUrl = "https://other-worker.workers.dev";
        DualChannelCycleReport rep3 = await coordinator.RunParallelSyncCycleAsync(CancellationToken.None);
        Assert.False(coordinator.IsYieldingToStandaloneAgent);
        Assert.True(uploadCalls > uploadsBeforeYield);
        Assert.True(pullClaimTrueCalls > claimTrueBeforeYield);

        // Phase D: Same-origin VRCXD exits -> resumes full companion sync cleanly
        standaloneCloudUrl = "https://companion-test.workers.dev";
        standaloneVrcxdActive = false;
        DualChannelCycleReport rep4 = await coordinator.RunParallelSyncCycleAsync(CancellationToken.None);
        Assert.False(coordinator.IsYieldingToStandaloneAgent);
        Assert.False(store.LoadPluginStatus().YieldingToStandaloneAgent);

        // Phase E: Screenshot path traversal / UNC rejection & >25 MiB metadata write rejection
        bool uncAccepted = await coordinator.TryUploadScreenshotLightweightAsync(@"\\evil-smb\share\shot.png", DateTimeOffset.UtcNow.ToString("O"), null, CancellationToken.None);
        Assert.False(uncAccepted);
        string outsidePng = Path.Combine(sub, "outside.png");
        File.WriteAllBytes(outsidePng, new byte[256]);
        bool outsideAccepted = await coordinator.TryUploadScreenshotLightweightAsync(outsidePng, DateTimeOffset.UtcNow.ToString("O"), null, CancellationToken.None);
        Assert.False(outsideAccepted);

        string hugePng = Path.Combine(allowedShotRoot, "huge.png");
        using (var fs = new FileStream(hugePng, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(26L * 1024L * 1024L); // exceeds 25 MiB safety cap
        }
        Assert.False(LightweightPngMetadataWriter.TryWriteVrcxMetadata(
            hugePng,
            new LogTailCollector.LiveRoomSnapshot("wrld_oversized:100", "wrld_oversized", "Oversized World", 1, new List<AgentPlayerSnapshot>(), new List<Dictionary<string, string>>())));
    }

    [Fact]
    public async Task SyncPlugin_PasscodeModeWithoutSyncSecret_NeverCallsAgentSyncEndpoints()
    {
        string sub = Path.Combine(_tempDir, "plugin-passcode-gate");
        var store = new DesktopConfigStore(sub);
        store.SaveConfig(new DesktopConfig
        {
            CloudUrl = "https://passcode-only.workers.dev",
            CloudAuthMode = DesktopCloudAuthModes.Passcode,
            CloudSessionCookie = "vrcx_cloud_session=cookie_only",
            SyncSecret = string.Empty
        });

        int agentEndpointCalls = 0;
        var httpHandler = new DelegatingHandlerStub((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/api/agent/", StringComparison.Ordinal))
            {
                agentEndpointCalls++;
            }
            return JsonOk(new { ok = true, data = new { } });
        });

        using var http = new HttpClient(httpHandler);
        using var coordinator = new SplitSyncCoordinator(
            store,
            "mode1-foreground",
            injectedClient: new DualChannelSyncClient(() => http),
            standaloneAgentDetector: () => false,
            standaloneAgentCursorPath: string.Empty);

        DualChannelCycleReport report = await coordinator.RunParallelSyncCycleAsync(CancellationToken.None);
        Assert.Equal(0, agentEndpointCalls);
        Assert.Equal(0, report.UploadBatches);
    }

    // =========================================================================
    // 2. Desktop ChatTranslator Smart OSC Routing (Local IP vs Remote Cloud)
    // =========================================================================
    [Fact]
    public async Task ChatTranslator_SmartOscRouting_LocalDirectIpSendsUdpWithSendToVrcFalse_RemoteDeviceNeverFallsBackToLocalUdp()
    {
        NativeDesktopClientTests.EnsureHeadlessAvalonia();
        string sub = Path.Combine(_tempDir, "chat-routing");
        var store = new DesktopConfigStore(sub);
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://route-test.workers.dev",
            SyncSecret = "vrcx_sync_abcdef0123456789abcdef0123456789",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey,
            DeviceId = "dev_local_pc_1",
            DeviceName = "MyLocalRig",
            OscSendPort = 9000
        };
        store.SaveConfig(cfg);

        var capturedChatSendBodies = new List<JObject>();
        var capturedTypingBodies = new List<JObject>();
        var capturedConfigBodies = new List<JObject>();

        var httpHandler = new DelegatingHandlerStub((req, body) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/chat/send")
            {
                JObject jo = JObject.Parse(body);
                capturedChatSendBodies.Add(jo);
                bool sendToVrc = jo.Value<bool?>("sendToVrc") ?? true;
                string localStatus = jo.Value<string>("localDeliveryStatus") ?? string.Empty;
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        deliveryStatus = sendToVrc ? "queued" : (string.IsNullOrEmpty(localStatus) ? "synced" : localStatus),
                        message = new
                        {
                            id = "msg_" + capturedChatSendBodies.Count,
                            direction = "web_to_vrc",
                            sourceText = jo.Value<string>("sourceText"),
                            sentText = jo.Value<string>("sentText"),
                            status = sendToVrc ? "queued" : "sent",
                            createdAt = DateTimeOffset.UtcNow.ToString("O")
                        }
                    }
                });
            }
            if (path == "/api/chat/typing")
            {
                capturedTypingBodies.Add(JObject.Parse(body));
                return JsonOk(new { ok = true, data = new { delivered = true } });
            }
            if (path == "/api/chat/config" && req.Method == HttpMethod.Put)
            {
                capturedConfigBodies.Add(JObject.Parse(body));
                return JsonOk(new { ok = true, data = new { saved = true } });
            }
            return JsonOk(new { ok = true, data = new { } });
        });

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vrcDirect = new LocalVrcDirectClient(store);
            using var cloud = new CloudWorkerClient(store, vrcDirect, new HttpClient(httpHandler));
            using var native = new DesktopNativeEngine(store);
            using var imgCache = new ImageCacheService(store, new HttpClient(httpHandler));
            var pluginMgr = new PluginProcessManager(store);
            var locale = new DesktopLocaleService("zh-CN");
            using var vm = new MainViewModel(store, pluginMgr, cloud, native, imgCache, locale);

            vm.IsCloudAuthenticated = true;
            vm.OscEnabled = true;
            vm.OscSendPort = 9000;
            vm.OscAutoTranslate = false;

            var localUdpChatboxCalls = new List<(string Text, int Port)>();
            var localUdpTypingCalls = new List<(bool Typing, int Port)>();
            vm.LocalOscChatboxSenderOverride = (text, _, _, port) =>
            {
                localUdpChatboxCalls.Add((text, port));
                return Task.FromResult(true);
            };
            vm.LocalOscTypingSenderOverride = (typing, port) =>
            {
                localUdpTypingCalls.Add((typing, port));
                return Task.FromResult(true);
            };

            vm.ChatAgentDevices.Clear();
            vm.ChatAgentDevices.Add(new ChatAgentDeviceItem { DeviceId = ChatAgentDeviceItem.LocalDirectVirtualId, DeviceName = "本机直连", IsLocalMachine = true });
            vm.ChatAgentDevices.Add(new ChatAgentDeviceItem { DeviceId = "dev_local_pc_1", DeviceName = "MyLocalRig", MachineName = Environment.MachineName, Online = true, RealtimeConnected = true, IsLocalMachine = true });
            vm.ChatAgentDevices.Add(new ChatAgentDeviceItem { DeviceId = "dev_remote_rig_2", DeviceName = "LivingRoomVR", MachineName = "REMOTE-LIVINGROOM-PC", Online = true, RealtimeConnected = false, IsLocalMachine = false });

            // Case A: Explicit Local Direct option ("__local__") -> direct UDP + cloud sendToVrc:false + localDeliveryStatus:sent
            vm.OscTargetDeviceId = ChatAgentDeviceItem.LocalDirectVirtualId;
            var routeLocal = vm.ResolveEffectiveOscSendRoute();
            Assert.True(routeLocal.UseLocalDirectIp);
            Assert.False(routeLocal.IsExplicitRemoteDevice);

            vm.OscInputText = "Direct Local Hello";
            await vm.SendOscChatAsync();
            Assert.Single(localUdpChatboxCalls);
            Assert.Equal(("Direct Local Hello", 9000), localUdpChatboxCalls[0]);
            Assert.Single(capturedChatSendBodies);
            Assert.False(capturedChatSendBodies[0].Value<bool>("sendToVrc"));
            Assert.Equal("sent", capturedChatSendBodies[0].Value<string>("localDeliveryStatus"));
            Assert.NotEqual(ChatAgentDeviceItem.LocalDirectVirtualId, capturedChatSendBodies[0].Value<string>("targetDeviceId"));
            // "__local__" virtual ID must never pollute cloud config targetDeviceId
            Assert.All(capturedConfigBodies, body => Assert.NotEqual(ChatAgentDeviceItem.LocalDirectVirtualId, body.Value<string>("targetDeviceId")));

            // Local typing indicator routes directly to local UDP and does NOT hit /api/chat/typing
            await vm.SendTypingIndicatorBestEffortAsync(true);
            Assert.Single(localUdpTypingCalls);
            Assert.Empty(capturedTypingBodies);

            // Case B: Explicit Remote PC ("dev_remote_rig_2") -> MUST route via Cloud (sendToVrc:true + targetDeviceId) and NEVER invoke local UDP even on queued status!
            vm.OscTargetDeviceId = "dev_remote_rig_2";
            var routeRemote = vm.ResolveEffectiveOscSendRoute();
            Assert.False(routeRemote.UseLocalDirectIp);
            Assert.True(routeRemote.IsExplicitRemoteDevice);
            Assert.Equal("dev_remote_rig_2", routeRemote.CloudTargetDeviceId);

            vm.OscInputText = "Remote Rig Hello";
            await vm.SendOscChatAsync();
            Assert.Single(localUdpChatboxCalls); // MUST NOT increase! Zero local fallback for remote PC!
            Assert.Equal(2, capturedChatSendBodies.Count);
            Assert.True(capturedChatSendBodies[1].Value<bool>("sendToVrc"));
            Assert.Equal("dev_remote_rig_2", capturedChatSendBodies[1].Value<string>("targetDeviceId"));

            // Remote typing indicator routes to Cloud /api/chat/typing, NOT local UDP
            await vm.SendTypingIndicatorBestEffortAsync(true);
            Assert.Single(localUdpTypingCalls); // still 1
            Assert.Single(capturedTypingBodies);
            Assert.Equal("dev_remote_rig_2", capturedTypingBodies[0].Value<string>("targetDeviceId"));

            // Case C: Explicit Local Companion real DeviceId ("dev_local_pc_1") -> direct local UDP + sendToVrc:false
            vm.OscTargetDeviceId = "dev_local_pc_1";
            var routeLocalRealId = vm.ResolveEffectiveOscSendRoute();
            Assert.True(routeLocalRealId.UseLocalDirectIp);
            Assert.False(routeLocalRealId.IsExplicitRemoteDevice);
            vm.OscInputText = "Local Real DeviceId Msg";
            await vm.SendOscChatAsync();
            Assert.Equal(2, localUdpChatboxCalls.Count);
            Assert.False(capturedChatSendBodies[2].Value<bool>("sendToVrc"));

            // Case D: Auto mode ("") routing branches
            vm.OscTargetDeviceId = string.Empty;
            // D1: Local companion online -> prefers Local Direct IP
            Assert.True(vm.ResolveEffectiveOscSendRoute().UseLocalDirectIp);

            // D2: Only remote companion online -> routes via Cloud to remote PC
            vm.ChatAgentDevices[1].Online = false;
            vm.ChatAgentDevices[1].RealtimeConnected = false;
            var autoRemote = vm.ResolveEffectiveOscSendRoute();
            Assert.False(autoRemote.UseLocalDirectIp);
            Assert.Equal("dev_remote_rig_2", autoRemote.CloudTargetDeviceId);

            // D3: All companions offline -> falls back to Local Direct IP on Desktop
            vm.ChatAgentDevices[2].Online = false;
            vm.ChatAgentDevices[2].RealtimeConnected = false;
            Assert.True(vm.ResolveEffectiveOscSendRoute().UseLocalDirectIp);

            // Case E: Local UDP failure reports localDeliveryStatus:"failed" with sendToVrc:false (never duplicates via cloud)
            vm.OscTargetDeviceId = ChatAgentDeviceItem.LocalDirectVirtualId;
            vm.LocalOscChatboxSenderOverride = (_, _, _, _) => Task.FromResult(false);
            vm.OscInputText = "Local Fail Msg";
            await vm.SendOscChatAsync();
            Assert.False(capturedChatSendBodies[3].Value<bool>("sendToVrc"));
            Assert.Equal("failed", capturedChatSendBodies[3].Value<string>("localDeliveryStatus"));

            // Case F: Virtual "__local__" option MUST NEVER inflate OnlineCloudAgentCount or flip IsAnyCloudAgentOnline
            vm.MergeChatDevicesIntoCloudPresence(new[]
            {
                new ChatAgentDeviceItem
                {
                    DeviceId = ChatAgentDeviceItem.LocalDirectVirtualId,
                    DeviceName = "本机直连",
                    Online = true,
                    RealtimeConnected = true,
                    VrcRunning = true,
                    IsLocalMachine = true
                }
            });
            Assert.Equal(0, vm.OnlineCloudAgentCount);
            Assert.False(vm.VrcRunning);
        });
    }

    // =========================================================================
    // 3 & 4. Port Inputs Spinner-Free + MySQL Port Validation + VRCXD Naming Isolation
    // =========================================================================
    [Fact]
    public async Task PortInputs_ZeroNumericSpinners_MysqlPortValidated_AndVrcxdNamingStrictlyPreservesCloudVrcxd()
    {
        string repoRoot = ResolveRepoRoot();

        // 3a. Static guard (Desktop XAML + Web Vue): zero spinner/number inputs for ANY port field across Desktop & Web
        string settingsXaml = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Pages", "AnalyticsToolsSettingsView.axaml"));
        Assert.DoesNotContain("Value=\"{Binding MysqlPort", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding MysqlPortText", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Watermark=\"3306\"", settingsXaml, StringComparison.Ordinal);

        string oscDlgXaml = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Dialogs", "CloudOscSettingsDialog.axaml"));
        Assert.DoesNotContain("<NumericUpDown", oscDlgXaml, StringComparison.Ordinal);

        // Web Vue port inputs MUST also be pure textboxes (type="text" inputmode="numeric", ZERO type="number" spinners)
        string webChatVue = File.ReadAllText(Path.Combine(repoRoot, "src", "views", "Tools", "ChatTranslator.vue"));
        Assert.DoesNotContain("type=\"number\"", webChatVue, StringComparison.Ordinal);
        Assert.Contains("inputmode=\"numeric\"", webChatVue, StringComparison.Ordinal);
        string webStorageVue = File.ReadAllText(Path.Combine(repoRoot, "src", "components", "cloud", "CloudStorageSettings.vue"));
        int portIdx = webStorageVue.IndexOf("v-model=\"mysqlFormPort\"", StringComparison.Ordinal);
        Assert.True(portIdx > 0, "CloudStorageSettings.vue must bind mysqlFormPort without .number modifier");
        string portInputSnippet = webStorageVue.Substring(portIdx, Math.Min(350, webStorageVue.Length - portIdx));
        Assert.Contains("type=\"text\"", portInputSnippet, StringComparison.Ordinal);
        Assert.Contains("inputmode=\"numeric\"", portInputSnippet, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"number\"", portInputSnippet, StringComparison.Ordinal);

        // 3b. Runtime MysqlPortText digit filtering & empty/out-of-range block
        NativeDesktopClientTests.EnsureHeadlessAvalonia();
        string sub = Path.Combine(_tempDir, "mysql-port-check");
        var store = new DesktopConfigStore(sub);
        store.SaveConfig(new DesktopConfig { CloudUrl = "https://port-test.workers.dev", CloudAuthMode = DesktopCloudAuthModes.Passcode, CloudSessionCookie = "vrcx_session=ok" });
        int mysqlTestCalls = 0;
        var httpHandler = new DelegatingHandlerStub((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/storage/mysql/test") mysqlTestCalls++;
            return JsonOk(new { ok = true, data = new { mysqlVersion = "8.0" } });
        });
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vrcDirect = new LocalVrcDirectClient(store);
            using var cloud = new CloudWorkerClient(store, vrcDirect, new HttpClient(httpHandler));
            using var native = new DesktopNativeEngine(store);
            using var imgCache = new ImageCacheService(store, new HttpClient(httpHandler));
            var pluginMgr = new PluginProcessManager(store);
            using var vm = new MainViewModel(store, pluginMgr, cloud, native, imgCache, new DesktopLocaleService("zh-CN"));

            vm.MysqlPortText = "33a0b7";
            Assert.Equal("3307", vm.MysqlPortText);
            Assert.Equal(3307, vm.MysqlPort);

            // Trailing space input must still raise PropertyChanged so UI textbox snaps back cleanly
            int portChangedEvents = 0;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.MysqlPortText)) portChangedEvents++; };
            vm.MysqlPortText = "3307 ";
            Assert.Equal("3307", vm.MysqlPortText);
            Assert.True(portChangedEvents >= 1);

            vm.MysqlPortText = "";
            await vm.TestCloudMysqlAsync();
            Assert.Equal(0, mysqlTestCalls);
            Assert.Contains("端口无效", vm.CloudStorageStatusMessage);

            vm.MysqlPortText = "99999";
            await vm.TestCloudMysqlAsync();
            Assert.Equal(0, mysqlTestCalls);
            Assert.Contains("端口无效", vm.CloudStorageStatusMessage);
        });

        // 4. VRCXD naming isolation: standalone companion = VRCXD, desktop main app = 云VRCXD, .iss preserves UTF-8 BOM & never deletes VRCXD.exe in [InstallDelete]
        string agentCsproj = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Agent", "VRCX-Agent.csproj"));
        Assert.Contains("<AssemblyName>VRCXD</AssemblyName>", agentCsproj, StringComparison.Ordinal);
        Assert.Contains("<Product>VRCXD</Product>", agentCsproj, StringComparison.Ordinal);

        string desktopCsproj = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "VRCX.Desktop.csproj"));
        Assert.Contains("<AssemblyName>云VRCXD</AssemblyName>", desktopCsproj, StringComparison.Ordinal);

        string issPath = Path.Combine(repoRoot, "VRCX-Agent", "Installer", "VRCX-Agent.iss");
        byte[] issBytes = File.ReadAllBytes(issPath);
        Assert.True(issBytes.Length >= 3 && issBytes[0] == 0xEF && issBytes[1] == 0xBB && issBytes[2] == 0xBF,
            "VRCX-Agent.iss MUST retain UTF-8 BOM for Inno Setup Chinese strings!");
        string issText = File.ReadAllText(issPath, Encoding.UTF8);
        Assert.Contains("AppName=VRCXD", issText, StringComparison.Ordinal);
        Assert.Contains("DefaultDirName={autopf}\\VRCXD", issText, StringComparison.Ordinal);
        Assert.Contains("VRCXD.exe", issText, StringComparison.Ordinal);
        Assert.DoesNotContain("Type: files; Name: \"{app}\\VRCXD.exe\"", issText, StringComparison.Ordinal);
        Assert.Contains("VRCX.Agent.exe", issText, StringComparison.Ordinal); // legacy cleanup
        Assert.Contains("VRCD.exe", issText, StringComparison.Ordinal); // legacy cleanup
    }

    // =========================================================================
    // 5. User Profile 1:1 Cloud Parity (`VRCX 信息`, natural durations, borderless cards)
    // =========================================================================
    [Fact]
    public async Task UserProfile_1to1CloudParity_VrcxInfoOrder_NaturalChineseDuration_AndBorderlessCards()
    {
        string repoRoot = ResolveRepoRoot();

        // 5a. Natural Chinese duration formatting matches Web screenshot ("54 分钟", no trailing "前")
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.Equal("54 分钟", VrchatLocationParser.FormatTimeAgoZh(now.AddMinutes(-54).ToString("O")));
        Assert.Equal("54 分钟", VrchatLocationParser.FormatDurationAgoZh(54 * 60_000L));
        Assert.Equal("1 小时 20 分", VrchatLocationParser.FormatDurationExactZh(80 * 60_000L));

        // 5b. Runtime UserDetailViewModel VRCX 信息 stats for friend vs self
        NativeDesktopClientTests.EnsureHeadlessAvalonia();
        string sub = Path.Combine(_tempDir, "profile-parity");
        var store = new DesktopConfigStore(sub);
        store.SaveConfig(new DesktopConfig { CloudUrl = "https://profile-test.workers.dev" });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            using var http = new HttpClient(new DelegatingHandlerStub((_, _) => JsonOk(new { ok = true, data = new { } })));
            using var vrcDirect = new LocalVrcDirectClient(store);
            using var cloud = new CloudWorkerClient(store, vrcDirect, http);
            using var native = new DesktopNativeEngine(store);
            using var imgCache = new ImageCacheService(store, http);
            var pluginMgr = new PluginProcessManager(store);
            using var mainVm = new MainViewModel(store, pluginMgr, cloud, native, imgCache, new DesktopLocaleService("zh-CN"));
            mainVm.CurrentUser = new CurrentUserProfile { UserId = "usr_self_01", DisplayName = "SelfUser" };

            var friend = new FriendItem
            {
                UserId = "usr_friend_02",
                DisplayName = "FriendA",
                State = "online",
                Status = "active",
                OnlineForMs = now.AddMinutes(-54).ToUnixTimeMilliseconds()
            };
            using var friendDetailVm = new UserDetailViewModel(mainVm, friend);
            Assert.False(friendDetailVm.IsSelf);
            Assert.Equal("本次在线时长", friendDetailVm.OnlineForHeader);
            Assert.Equal("54 分钟", friendDetailVm.OnlineForText);

            var stats = new UserVrcxInfoStats
            {
                LastSeenIso = now.AddDays(-2).ToString("O"),
                LatestFriendLogType = "Friend",
                LatestFriendLogAtIso = now.AddDays(-30).ToString("O"),
                TimeSpentMs = 95 * 60_000L,
                JoinCount = 7
            };
            friendDetailVm.ApplyVrcxInfoStats(stats);
            Assert.Equal("7", friendDetailVm.JoinCountText);
            Assert.Equal("1 小时, 35 分钟", friendDetailVm.TimeTogetherText);
            Assert.Equal("添加为好友的时间", friendDetailVm.FriendedHeader);
            Assert.Contains("天", friendDetailVm.LastSeenText);
            Assert.Equal("1 个月", friendDetailVm.FriendedText);

            var selfItem = new FriendItem { UserId = "usr_self_01", DisplayName = "SelfUser", State = "online", Status = "active" };
            using var selfDetailVm = new UserDetailViewModel(mainVm, selfItem);
            Assert.True(selfDetailVm.IsSelf);
            Assert.False(selfDetailVm.HasCustomBannerColor); // default empty -> theme soft surface (no black box in Lookbook)
            selfDetailVm.ApplyVrcxInfoStats(new UserVrcxInfoStats { TimeSpentMs = 125 * 60_000L });
            Assert.Equal("2 小时, 5 分钟", selfDetailVm.SelfPlayTimeText);

            // ShowMutualTab strictly checks CurrentUser.HasSharedConnectionsOptOut
            Assert.True(friendDetailVm.ShowMutualTab);
            mainVm.CurrentUser.HasSharedConnectionsOptOut = true;
            using var friendOptOutVm = new UserDetailViewModel(mainVm, friend);
            Assert.False(friendOptOutVm.ShowMutualTab);
        });

        // 5b2. Real HTTP API contract tests: user/{id}/economy/balance, users/{id}/clientConfig, gamelog/stats + friend-log/history
        var requestedVrcUrls = new List<(string Method, string Url, string Body)>();
        var requestedCloudPaths = new List<string>();
        var contractHandler = new DelegatingHandlerStub((req, body) =>
        {
            string pathAndQuery = req.RequestUri!.PathAndQuery;
            requestedCloudPaths.Add(pathAndQuery);

            if (req.RequestUri.AbsolutePath == "/api/vrc/execute")
            {
                JObject jo = JObject.Parse(body);
                string targetUrl = jo.Value<string>("url") ?? string.Empty;
                string method = jo.Value<string>("method") ?? "GET";
                string innerBody = jo["body"]?.ToString(Formatting.None) ?? string.Empty;
                requestedVrcUrls.Add((method, targetUrl, innerBody));

                if (targetUrl.Contains("/economy/balance", StringComparison.Ordinal))
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "{\"balance\":3450}" } });
                }
                if (targetUrl.Contains("/clientConfig", StringComparison.Ordinal))
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "{\"accessReduceDecorAnim\":true}" } });
                }
                return JsonOk(new { ok = true, data = new { status = 200, data = "{}" } });
            }

            if (req.RequestUri.AbsolutePath == "/api/gamelog/stats")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        joinCount = 12,
                        timeSpent = 7_200_000L,
                        lastSeen = now.AddHours(-5).ToString("O"),
                        lastPresenceType = "Online",
                        lastPresenceAt = now.AddMinutes(-35).ToString("O")
                    }
                });
            }

            if (req.RequestUri.AbsolutePath == "/api/friend-log/history")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        new { user_id = "usr_friend_02", type = "Friend", created_at = now.AddDays(-60).ToString("O") }
                    }
                });
            }

            return JsonOk(new { ok = true, data = new { } });
        });

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            string sub2 = Path.Combine(_tempDir, "profile-http-contract");
            var store2 = new DesktopConfigStore(sub2);
            var cfg2 = new DesktopConfig { CloudUrl = "https://contract-test.workers.dev", CloudAuthMode = DesktopCloudAuthModes.Passcode, CloudSessionCookie = "vrcx_cloud_session=ok" };
            store2.SaveConfig(cfg2);
            using var http2 = new HttpClient(contractHandler);
            using var vrcDirect2 = new LocalVrcDirectClient(store2);
            using var cloud2 = new CloudWorkerClient(store2, vrcDirect2, http2);
            using var native2 = new DesktopNativeEngine(store2);
            using var imgCache2 = new ImageCacheService(store2, http2);
            using var mainVm2 = new MainViewModel(store2, new PluginProcessManager(store2), cloud2, native2, imgCache2, new DesktopLocaleService("zh-CN"));
            mainVm2.CurrentUser = new CurrentUserProfile { UserId = "usr_self_01", DisplayName = "SelfUser" };

            int? credits = await cloud2.FetchUserVrchatCreditsAsync(cfg2, "usr_self_01");
            Assert.Equal(3450, credits);
            Assert.Contains(requestedVrcUrls, r => r.Method == "GET" && r.Url.EndsWith("/api/1/user/usr_self_01/economy/balance", StringComparison.Ordinal));

            bool? reduceAnim = await cloud2.FetchUserClientConfigAsync(cfg2, "usr_self_01");
            Assert.True(reduceAnim);
            Assert.Contains(requestedVrcUrls, r => r.Method == "GET" && r.Url.EndsWith("/api/1/users/usr_self_01/clientConfig", StringComparison.Ordinal));

            using var selfVm2 = new UserDetailViewModel(mainVm2, new FriendItem { UserId = "usr_self_01", DisplayName = "SelfUser", State = "online" });
            selfVm2.HasReducedProfileAnimations = false;
            await selfVm2.ToggleSelfPrivacyOptionAsync("hasReducedProfileAnimations");
            Assert.True(selfVm2.HasReducedProfileAnimations);
            Assert.Contains(requestedVrcUrls, r => r.Method == "PUT" && r.Url.EndsWith("/api/1/users/usr_self_01/clientConfig", StringComparison.Ordinal) && r.Body.Contains("accessReduceDecorAnim", StringComparison.Ordinal));

            UserVrcxInfoStats fetchedStats = await cloud2.FetchUserVrcxInfoStatsAsync(cfg2, "usr_friend_02", isSelf: false, displayName: "FriendA");
            Assert.Equal(12, fetchedStats.JoinCount);
            Assert.Equal(7_200_000L, fetchedStats.TimeSpentMs);
            Assert.Equal("Friend", fetchedStats.LatestFriendLogType);
            Assert.Contains(requestedCloudPaths, p => p.StartsWith("/api/gamelog/stats?kind=user&userId=usr_friend_02", StringComparison.Ordinal));
            Assert.Contains(requestedCloudPaths, p => p.StartsWith("/api/friend-log/history?userId=usr_friend_02", StringComparison.Ordinal));
        });

        // 5c. XAML visual parity guards
        string panelXaml = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Controls", "UserDetailPanel.axaml"));
        Assert.Contains("Classes=\"profile-card\"", panelXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"VRCXD 信息\"", panelXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"VRCX 信息\"", panelXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding FriendedHeader}\"", panelXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"一起游玩的时长\"", panelXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"见面的次数\"", panelXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"玩家 ID\"", panelXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"复制 ID\"", panelXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"统计信息\"", panelXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"VRC+\"", panelXaml, StringComparison.Ordinal);
        // Must have zero non-BMP surrogate pairs in XAML (prevents NotoSansSC tofu glyphs)
        Assert.DoesNotContain(panelXaml, ch => char.IsSurrogate(ch));
    }

    // =========================================================================
    // 6. Desktop Resource Optimization: LRU Byte Budget + Tray Suspend + Visual-Tree Pruning
    // =========================================================================
    [Fact]
    public async Task PerformanceOptimizations_ImageCacheLruByteBudget_TraySuspension_AndOnDemandVisualTreeProjections()
    {
        NativeDesktopClientTests.EnsureHeadlessAvalonia();
        string sub = Path.Combine(_tempDir, "perf-opts");
        var store = new DesktopConfigStore(sub);
        store.SaveConfig(new DesktopConfig { CloudUrl = "https://perf-test.workers.dev", ThemeMode = "dark" });

        // 6a. ImageCacheService real pixel byte budget LRU eviction + TrimMemoryCache + PruneDiskCache
        // Each 64x64 BGRA8888 bitmap estimates 64 * 64 * 4 = 16,384 bytes (16 KiB).
        // Set maxMemoryBytes to 64 KiB -> holds at most 4 bitmaps; inserting 6 must evict 2 oldest!
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            using var imgCache = new ImageCacheService(store, injectedHttp: new HttpClient(new DelegatingHandlerStub((_, _) => JsonOk(new { }))), maxMemoryBytes: 64L * 1024L);
            var createdBitmaps = new List<WriteableBitmap>();
            try
            {
                for (int i = 0; i < 6; i++)
                {
                    var wb = new WriteableBitmap(new PixelSize(64, 64), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                    createdBitmaps.Add(wb);
                    imgCache.StoreInMemory($"https://img.test/{i}.png", wb);
                }

                Assert.True(imgCache.CurrentMemoryBytes <= 64L * 1024L, $"Memory bytes {imgCache.CurrentMemoryBytes} exceeded 64 KiB budget!");
                Assert.Equal(4, imgCache.MemoryEntryCount);

                int trimmed = imgCache.TrimMemoryCache(32L * 1024L);
                Assert.Equal(2, trimmed);
                Assert.Equal(2, imgCache.MemoryEntryCount);
                Assert.True(imgCache.CurrentMemoryBytes <= 32L * 1024L);

                // Disk quota pruning deletes expired & over-quota .img files
                string imgDir = Path.Combine(store.DataDirectory, "img-cache");
                string oldFile = Path.Combine(imgDir, "old_expired.img");
                File.WriteAllBytes(oldFile, new byte[4096]);
                File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-20));
                for (int i = 0; i < 4; i++)
                {
                    string f = Path.Combine(imgDir, $"recent_{i}.img");
                    File.WriteAllBytes(f, new byte[4096]);
                    File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(-10 + i));
                }
                int pruned = imgCache.PruneDiskCache(maxTotalBytes: 8192, maxAge: TimeSpan.FromDays(14));
                Assert.False(File.Exists(oldFile));
                Assert.True(pruned >= 3);

                // 6b. MainViewModel background tray suspension throttles timers & trims cache, restores cleanly on wake
                using var http = new HttpClient(new DelegatingHandlerStub((_, _) => JsonOk(new { ok = true, data = new { } })));
                using var vrcDirect = new LocalVrcDirectClient(store);
                using var cloud = new CloudWorkerClient(store, vrcDirect, http);
                using var native = new DesktopNativeEngine(store);
                var pluginMgr = new PluginProcessManager(store);
                using var vm = new MainViewModel(store, pluginMgr, cloud, native, imgCache, new DesktopLocaleService("zh-CN"));

                Assert.True(vm.IsClockTimerRunning);
                Assert.Equal(TimeSpan.FromSeconds(10), vm.ProbeTimerInterval);

                vm.SetWindowBackgroundSuspended(true);
                Assert.True(vm.IsWindowBackgroundSuspended);
                Assert.False(vm.IsClockTimerRunning);
                Assert.Equal(TimeSpan.FromSeconds(30), vm.ProbeTimerInterval);

                vm.SetWindowBackgroundSuspended(false);
                Assert.False(vm.IsWindowBackgroundSuspended);
                Assert.True(vm.IsClockTimerRunning);
                Assert.Equal(TimeSpan.FromSeconds(10), vm.ProbeTimerInterval);

                // 6c. On-demand visual-tree projections prevent 3x duplicate shell trees & 5x search card trees
                vm.MergeFriendsList(new[]
                {
                    new FriendItem { UserId = "usr_1", DisplayName = "Alice", State = "online", IsFavorite = true, Location = "wrld_1:100~region(jp)" },
                    new FriendItem { UserId = "usr_2", DisplayName = "Bob", State = "online", Location = "wrld_1:100~region(jp)" },
                    new FriendItem { UserId = "usr_3", DisplayName = "Carol", State = "offline" }
                });

                // Classic Dark mode: hidden Lookbook & Archive shell bindings MUST be empty
                Assert.True(vm.IsClassicShell);
                Assert.Empty(vm.LookbookFavoriteOnlineFriends);
                Assert.Empty(vm.LookbookOnlineFriends);
                Assert.Empty(vm.LookbookOfflineFriends);
                Assert.Empty(vm.ArchiveOnlineHaloFriends);

                // SameInstance above vs below strictly mutually exclusive
                vm.SidebarSameInstanceAboveFavorites = true;
                Assert.NotEmpty(vm.SameInstanceGroupsAbove);
                Assert.Empty(vm.SameInstanceGroupsBelow);
                vm.SidebarSameInstanceAboveFavorites = false;
                Assert.Empty(vm.SameInstanceGroupsAbove);
                Assert.NotEmpty(vm.SameInstanceGroupsBelow);

                // Collapsing Offline group releases VisibleOfflineFriends visual binding immediately
                vm.IsSidebarOfflineExpanded = true;
                Assert.NotEmpty(vm.VisibleOfflineFriends);
                vm.IsSidebarOfflineExpanded = false;
                Assert.Empty(vm.VisibleOfflineFriends);

                // Switch to Lookbook shell -> Lookbook projections activate, Archive stays empty
                vm.ThemeMode = "lookbook";
                vm.IsEditorialAuxiliaryOpen = true;
                Assert.NotEmpty(vm.LookbookFavoriteOnlineFriends);
                Assert.Empty(vm.ArchiveOnlineHaloFriends);

                // Search tabs: only the active tab exposes SearchResults, the other 4 hidden tabs stay empty
                vm.SearchKind = "world";
                vm.SearchResults.Add(new SearchResultCard { Id = "wrld_abc", Name = "TestWorld" });
                Assert.Single(vm.SearchWorldResults);
                Assert.Empty(vm.SearchUserResults);
                Assert.Empty(vm.SearchGroupResults);
                Assert.Empty(vm.SearchAvatarResults);
                Assert.Empty(vm.SearchListingResults);

                // Static XAML & code-behind guard: FriendsSidebarPanel uses single shared ContextMenu with A->B close-before-open, keyboard placement, and detach cleanup
                string repoRoot = ResolveRepoRoot();
                string sidebarXaml = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Controls", "FriendsSidebarPanel.axaml"));
                Assert.Contains("ContextRequested=\"OnFriendRowContextRequested\"", sidebarXaml, StringComparison.Ordinal);
                Assert.DoesNotContain("OnFriendContextMenuOpening", sidebarXaml, StringComparison.Ordinal);
                string sidebarCs = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Controls", "FriendsSidebarPanel.axaml.cs"));
                Assert.Contains("if (menu.IsOpen)", sidebarCs, StringComparison.Ordinal);
                Assert.Contains("menu.Close();", sidebarCs, StringComparison.Ordinal);
                Assert.Contains("PlacementMode.Pointer", sidebarCs, StringComparison.Ordinal);
                Assert.Contains("DetachedFromVisualTree", sidebarCs, StringComparison.Ordinal);
                Assert.DoesNotContain("OnFriendContextMenuOpening", sidebarCs, StringComparison.Ordinal);
            }
            finally
            {
                foreach (var wb in createdBitmaps)
                {
                    try { wb.Dispose(); } catch { /* ignore */ }
                }
            }
        });
    }

    [Fact]
    public void ReleaseVersions_DesktopAndAgentInstallers_AreConsistentWithBomAndLegacyCleanup()
    {
        string repoRoot = ResolveRepoRoot();
        string desktopVer = DualChannelSyncClient.PluginVersion;
        Assert.False(string.IsNullOrWhiteSpace(desktopVer));

        string desktopCsproj = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "VRCX.Desktop.csproj"));
        string pluginCsproj = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.SyncPlugin", "VRCX.SyncPlugin.csproj"));
        string mainVmCs = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "ViewModels", "MainViewModel.cs"));
        string cloudClientCs = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Services", "CloudWorkerClient.cs"));

        Assert.Contains($"<Version>{desktopVer}</Version>", desktopCsproj, StringComparison.Ordinal);
        Assert.Contains($"<Version>{desktopVer}</Version>", pluginCsproj, StringComparison.Ordinal);
        Assert.Contains($"\"云VRCXD v{desktopVer}\"", mainVmCs, StringComparison.Ordinal);
        Assert.Contains("[\"agentVersion\"] = DualChannelSyncClient.PluginVersion", cloudClientCs, StringComparison.Ordinal);
        Assert.DoesNotContain("[\"agentVersion\"] = \"1.0.0\"", cloudClientCs, StringComparison.Ordinal);

        string desktopIssPath = Path.Combine(repoRoot, "VRCX-Desktop", "Installer", "VRCX-Desktop.iss");
        byte[] desktopIssBytes = File.ReadAllBytes(desktopIssPath);
        Assert.True(desktopIssBytes.Length >= 3 && desktopIssBytes[0] == 0xEF && desktopIssBytes[1] == 0xBB && desktopIssBytes[2] == 0xBF,
            "VRCX-Desktop.iss must retain UTF-8 BOM");
        string desktopIss = Encoding.UTF8.GetString(desktopIssBytes, 3, desktopIssBytes.Length - 3);
        Assert.Contains($"#define AppVersion \"{desktopVer}\"", desktopIss, StringComparison.Ordinal);

        string agentIssPath = Path.Combine(repoRoot, "VRCX-Agent", "Installer", "VRCX-Agent.iss");
        byte[] agentIssBytes = File.ReadAllBytes(agentIssPath);
        Assert.True(agentIssBytes.Length >= 3 && agentIssBytes[0] == 0xEF && agentIssBytes[1] == 0xBB && agentIssBytes[2] == 0xBF,
            "VRCX-Agent.iss must retain UTF-8 BOM");
        string agentIss = Encoding.UTF8.GetString(agentIssBytes, 3, agentIssBytes.Length - 3);
        Assert.Contains($"#define AppVersion \"{AgentMetadata.FallbackVersion}\"", agentIss, StringComparison.Ordinal);
        Assert.Contains("卸载 VRCX 云端伴侣.lnk", agentIss, StringComparison.Ordinal);
        Assert.Contains("Uninstall VRCX Cloud Agent.lnk", agentIss, StringComparison.Ordinal);
        Assert.Contains("procedure CurStepChanged(CurStep: TSetupStep);", agentIss, StringComparison.Ordinal);
    }

    [Fact]
    public void UserFacingBranding_UsesVrcxdAcrossDesktopWebAndAgent_WhilePreservingCompatKeys()
    {
        string repoRoot = ResolveRepoRoot();
        var strayVrcxRegex = new System.Text.RegularExpressions.Regex(
            @"(?<![A-Za-z0-9_])vrcx(?![A-Za-z0-9_]|(?:\.desktop|\.sqlite3|\.json|\.workers\.dev|-worker|-team|-chat|-legacy|-media|_sync_|_))",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // 1. Desktop retains 云VRCXD identity while clearing all stray user-facing VRCX labels, watermarks, errors, and default export names.
        string mainWindow = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "MainWindow.axaml"));
        string userPanel = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Controls", "UserDetailPanel.axaml"));
        string gateView = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Controls", "CloudAndLoginGateView.axaml"));
        string connDialog = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Dialogs", "ConnectionDialog.axaml"));
        string settingsView = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Pages", "AnalyticsToolsSettingsView.axaml"));
        string cloudClient = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Services", "CloudWorkerClient.cs"));
        string mainVm = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "ViewModels", "MainViewModel.cs"));
        string subPagesVm = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "ViewModels", "MainViewModel.SubPages.cs"));
        string toolsVm = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "ViewModels", "MainViewModel.Tools.cs"));
        string imgPreviewCs = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Dialogs", "FullscreenImagePreviewDialog.axaml.cs"));
        string calLinkCs = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop", "Views", "Dialogs", "InstanceCalendarLinkDialog.axaml.cs"));

        Assert.Contains("Text=\"云VRCXD\"", mainWindow, StringComparison.Ordinal);
        Assert.Contains("Text=\"VRCXD 信息\"", userPanel, StringComparison.Ordinal);
        Assert.Contains("ToolTip.Tip=\"VRCXD 的信息可能不准确\"", userPanel, StringComparison.Ordinal);
        Assert.DoesNotContain("VRCX 信息", userPanel, StringComparison.Ordinal);
        Assert.Contains("Watermark=\"https://your-vrcxd-worker.workers.dev\"", gateView, StringComparison.Ordinal);
        Assert.Contains("Watermark=\"https://your-vrcxd-worker.workers.dev\"", connDialog, StringComparison.Ordinal);
        Assert.Contains("云端 VRCXD 服务", connDialog, StringComparison.Ordinal);
        Assert.DoesNotContain("云端 VRCX 服务", connDialog, StringComparison.Ordinal);
        Assert.Contains("在线时长是指 VRCXD 记录的，在当天的游戏时长", settingsView, StringComparison.Ordinal);
        Assert.Contains("显示 VRCXD 备忘录", settingsView, StringComparison.Ordinal);
        Assert.Contains("正确的 VRCXD 云端 Worker 地址", cloudClient, StringComparison.Ordinal);
        Assert.Contains("非有效 VRCXD 数据脚本", cloudClient, StringComparison.Ordinal);
        Assert.Contains("而非 VRCXD API 数据", cloudClient, StringComparison.Ordinal);
        Assert.Contains("有效的 VRCXD 云端 Worker 地址", cloudClient, StringComparison.Ordinal);
        Assert.Contains("[\"X-Title\"] = \"VRCXD\"", cloudClient, StringComparison.Ordinal);
        Assert.Contains("已开启本地截图自动写入 VRCXD PNG 元数据", mainVm, StringComparison.Ordinal);
        Assert.Contains("该 PNG 尚未包含 VRCXD v2 Description iTXt 元数据块。", subPagesVm, StringComparison.Ordinal);
        Assert.Contains("$\"vrcxd-favorites-", subPagesVm, StringComparison.Ordinal);
        Assert.Contains("$\"vrcxd-export-", toolsVm, StringComparison.Ordinal);
        Assert.Contains("$\"vrcxd-image-", imgPreviewCs, StringComparison.Ordinal);
        Assert.Contains("$\"vrcxd-event-", calLinkCs, StringComparison.Ordinal);

        // Runtime verification across all 5 DesktopLocaleService languages
        foreach (string lang in new[] { "zh-CN", "zh-TW", "en", "ja", "ko" })
        {
            var loc = new DesktopLocaleService(lang);
            Assert.Equal("云VRCXD", loc["app.title"]);
            foreach (string key in new[] { "conn.desc", "conn.png_meta", "login.credits_summary" })
            {
                string val = loc[key];
                Assert.False(strayVrcxRegex.IsMatch(val), $"DesktopLocaleService({lang})[{key}] still contains VRCX: {val}");
                Assert.DoesNotContain("VRCXDD", val, StringComparison.Ordinal);
            }
        }

        // 2. Standalone VRCX-Agent user-facing defaults & metadata use VRCXD.
        string vrNotyCs = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Agent", "Core", "VrNotificationSender.cs"));
        string remoteCmdCs = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Agent", "Platform", "RemoteCommandExecutor.cs"));
        string agentStringsCs = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Agent", "Core", "AgentStrings.cs"));
        string agentCsproj = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Agent", "VRCX-Agent.csproj"));
        Assert.Contains("title ?? \"VRCXD\"", vrNotyCs, StringComparison.Ordinal);
        Assert.DoesNotContain("title ?? \"VRCX\"", vrNotyCs, StringComparison.Ordinal);
        Assert.Contains("GetString(parameters, \"title\", \"VRCXD Cloud\")", remoteCmdCs, StringComparison.Ordinal);
        Assert.Contains("\"https://vrcxd.your-domain.workers.dev\"", agentStringsCs, StringComparison.Ordinal);
        Assert.Contains("\"Connecting to VRCXD Cloud and fetching table summary...\"", agentStringsCs, StringComparison.Ordinal);
        Assert.Contains("for VRCXD Cloud (zero CEF/Electron)", agentCsproj, StringComparison.Ordinal);

        // 3. Web shell, entry points, emergency download & cloud fallback use VRCXD and parse both VRCXD and legacy VRCX version prefixes.
        string indexHtml = File.ReadAllText(Path.Combine(repoRoot, "src", "index.html"));
        string vrHtml = File.ReadAllText(Path.Combine(repoRoot, "src", "vr.html"));
        string lookbook = File.ReadAllText(Path.Combine(repoRoot, "src", "views", "Layout", "LookbookLayout.vue"));
        string archive = File.ReadAllText(Path.Combine(repoRoot, "src", "views", "Layout", "ArchiveLayout.vue"));
        string navFooter = File.ReadAllText(Path.Combine(repoRoot, "src", "components", "nav-menu", "NavMenuFooter.vue"));
        string navMenu = File.ReadAllText(Path.Combine(repoRoot, "src", "components", "nav-menu", "NavMenu.vue"));
        string appApiWeb = File.ReadAllText(Path.Combine(repoRoot, "src", "ipc-web", "appApiWeb.js"));
        string emergencyTokensVue = File.ReadAllText(Path.Combine(repoRoot, "src", "components", "cloud", "CloudEmergencyTokensSettings.vue"));
        string cloudPublicHtml = File.ReadAllText(Path.Combine(repoRoot, "cloud", "public", "index.html"));
        string cloudAuthTs = File.ReadAllText(Path.Combine(repoRoot, "cloud", "src", "auth", "auth.ts"));

        Assert.Contains("<title>VRCXD</title>", indexHtml, StringComparison.Ordinal);
        Assert.Contains("<title>VRCXDVR</title>", vrHtml, StringComparison.Ordinal);
        Assert.Contains(">VRCXD</span>", lookbook, StringComparison.Ordinal);
        Assert.Contains("split(/VRCXD?\\s+/)", lookbook, StringComparison.Ordinal);
        Assert.Contains("split(/VRCXD?\\s+/)", archive, StringComparison.Ordinal);
        Assert.Contains("split(/VRCXD?\\s+/)", navMenu, StringComparison.Ordinal);
        Assert.Contains("alt=\"VRCXD\"", navFooter, StringComparison.Ordinal);
        Assert.Contains("`VRCXD Cloud ${ver}`", appApiWeb, StringComparison.Ordinal);
        Assert.Contains("vrcxd-cloud-emergency-tokens.txt", emergencyTokensVue, StringComparison.Ordinal);
        Assert.Contains("<title>VRCXD Cloud", cloudPublicHtml, StringComparison.Ordinal);
        Assert.Contains("const issuer = 'VRCXD';", cloudAuthTs, StringComparison.Ordinal);
        Assert.DoesNotContain("<title>VRCX</title>", indexHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("split('VRCX ')", lookbook, StringComparison.Ordinal);
        Assert.DoesNotContain("split('VRCX ')", archive, StringComparison.Ordinal);
        Assert.DoesNotContain("split('VRCX ')", navMenu, StringComparison.Ordinal);

        // 4. All 14 localization JSON files are rebranded case-insensitively without VRCXDD duplication while preserving legacy migration descriptions.
        string[] localeFiles = Directory.GetFiles(Path.Combine(repoRoot, "src", "localization"), "*.json");
        Assert.Equal(14, localeFiles.Length);
        foreach (string lf in localeFiles)
        {
            string rawJson = File.ReadAllText(lf);
            Assert.DoesNotContain("VRCXDD", rawJson, StringComparison.Ordinal);
            var rootObj = Newtonsoft.Json.Linq.JObject.Parse(rawJson);
            CheckLocalizationTokens(Path.GetFileName(lf), rootObj, string.Empty, strayVrcxRegex);
        }
        string zhCn = File.ReadAllText(Path.Combine(repoRoot, "src", "localization", "zh-CN.json"));
        string enJson = File.ReadAllText(Path.Combine(repoRoot, "src", "localization", "en.json"));
        Assert.Contains("\"vrcx_info\": \"VRCXD 信息\"", zhCn, StringComparison.Ordinal);
        Assert.Contains("\"title\": \"VRCXD 云端中心\"", zhCn, StringComparison.Ordinal);
        Assert.Contains("\"vrcx_info\": \"VRCXD Info\"", enJson, StringComparison.Ordinal);
        Assert.Contains("\"title\": \"VRCXD Cloud Hub\"", enJson, StringComparison.Ordinal);
        Assert.Contains("VRCX.sqlite3", zhCn, StringComparison.Ordinal);

        // 5. Compatibility invariants strictly preserved (AES default key & PNG metadata application field).
        string securityJs = File.ReadAllText(Path.Combine(repoRoot, "src", "services", "security.js"));
        string pngMetaWriter = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.SyncPlugin", "LightweightPngMetadataWriter.cs"));
        string agentPng = File.ReadAllText(Path.Combine(repoRoot, "VRCX-Agent", "Core", "ScreenshotPipeline.cs"));
        Assert.Contains("https://github.com/pypy-vrc/VRCX", securityJs, StringComparison.Ordinal);
        Assert.Contains("application = \"VRCX\"", pngMetaWriter, StringComparison.Ordinal);
        Assert.Contains("application = \"VRCX\"", agentPng, StringComparison.Ordinal);
    }

    private static void CheckLocalizationTokens(
        string fileName,
        Newtonsoft.Json.Linq.JToken token,
        string path,
        System.Text.RegularExpressions.Regex strayRegex)
    {
        if (token is Newtonsoft.Json.Linq.JObject obj)
        {
            foreach (var prop in obj.Properties())
            {
                string nextPath = string.IsNullOrEmpty(path) ? prop.Name : $"{path}.{prop.Name}";
                CheckLocalizationTokens(fileName, prop.Value, nextPath, strayRegex);
            }
        }
        else if (token is Newtonsoft.Json.Linq.JArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                CheckLocalizationTokens(fileName, arr[i], $"{path}[{i}]", strayRegex);
            }
        }
        else if (token.Type == Newtonsoft.Json.Linq.JTokenType.String)
        {
            if (path.StartsWith("cloud_hub.migration.", StringComparison.Ordinal) ||
                string.Equals(path, "cloud_hub.settings.derivative_notice_prefix", StringComparison.Ordinal))
            {
                return;
            }
            string val = token.Value<string>() ?? string.Empty;
            Assert.False(strayRegex.IsMatch(val), $"{fileName}::{path} still contains stray VRCX: {val}");
        }
    }

    // =========================================================================
    // 8. Sitewide Desktop Zero-NumericUpDown Guard, Real TextBox Binding & Cloud Sync Safety
    // =========================================================================
    [Fact]
    public async Task DesktopAllXaml_ZeroNumericUpDownSpinners_AndPlainTextNumericInputsValidateAndCommitCleanly()
    {
        string repoRoot = ResolveRepoRoot();
        string desktopRoot = Path.Combine(repoRoot, "VRCX-Desktop", "VRCX.Desktop");

        // 1a. Static guard across EVERY .axaml AND .cs in VRCX.Desktop (excluding bin/obj): ZERO NumericUpDown / ButtonSpinner
        string[] sourceFiles = Directory.GetFiles(desktopRoot, "*.*", SearchOption.AllDirectories)
            .Where(p => (p.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) &&
                        !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.True(sourceFiles.Length >= 60, $"Expected >=60 desktop source files, found {sourceFiles.Length}");
        foreach (string path in sourceFiles)
        {
            string text = File.ReadAllText(path);
            Assert.DoesNotContain("NumericUpDown", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ButtonSpinner", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ShowButtonSpinner", text, StringComparison.OrdinalIgnoreCase);
        }

        // 1b. XAML-to-ViewModel contract closure: parse all 10 numeric TextBoxes across Settings (9) & Tools (1)
        var validNumericTags = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(MainViewModel.ProfileBackgroundOpacity),
            nameof(MainViewModel.RecentActionCooldownMinutes),
            nameof(MainViewModel.AutoStatusPlayerThreshold),
            nameof(MainViewModel.CloudTwoFactorTrustDays),
            nameof(MainViewModel.CloudStaticPasscodeTrustDays),
            nameof(MainViewModel.CloudMigrationConcurrency),
            nameof(MainViewModel.B2ThresholdGb)
        };
        var expectedCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [Path.Combine(desktopRoot, "Views", "Pages", "AnalyticsToolsSettingsView.axaml")] = 9,
            [Path.Combine(desktopRoot, "Views", "Pages", "ToolsWorkspaceView.axaml")] = 1
        };
        var observedTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (xamlPath, expectedCount) in expectedCounts)
        {
            var doc = XDocument.Load(xamlPath);
            var numericBoxes = doc.Descendants()
                .Where(e => e.Name.LocalName == "TextBox" &&
                            string.Equals(e.Attribute("LostFocus")?.Value, "OnNumericTextBoxLostFocus", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(expectedCount, numericBoxes.Count);
            foreach (var box in numericBoxes)
            {
                string? tag = box.Attribute("Tag")?.Value;
                Assert.False(string.IsNullOrWhiteSpace(tag));
                Assert.Contains(tag!, validNumericTags);
                Assert.Equal("OnNumericTextBoxTextChanged", box.Attribute("TextChanged")?.Value);
                Assert.Equal("OnNumericTextBoxKeyDown", box.Attribute("KeyDown")?.Value);
                Assert.Equal($"{{Binding {tag}Text}}", box.Attribute("Text")?.Value);
                observedTags.Add(tag!);
            }
        }
        Assert.Equal(validNumericTags.Count, observedTags.Count);

        // 2. Real Avalonia 11.2.5 TextBox TwoWay binding + deterministic async HTTP assertions (all inside vm/cloud lifetime)
        NativeDesktopClientTests.EnsureHeadlessAvalonia();
        string sub = Path.Combine(_tempDir, "plain-numeric-inputs-check");
        var store = new DesktopConfigStore(sub);
        store.SaveConfig(new DesktopConfig
        {
            CloudUrl = "https://numeric-test.workers.dev",
            CloudAuthMode = DesktopCloudAuthModes.Passcode,
            CloudSessionCookie = "vrcx_session=ok"
        });

        var configPatches = new List<string>();
        var configPatchSignal = new SemaphoreSlim(0);
        var explicitSaveBodies = new Dictionary<string, string>(StringComparer.Ordinal);

        var httpHandler = new DelegatingHandlerStub((req, body) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/config/bundle" && req.Method == HttpMethod.Put)
            {
                lock (configPatches) { configPatches.Add(body ?? string.Empty); }
                configPatchSignal.Release();
                return JsonOk(new { ok = true });
            }
            if (path == "/api/auth/2fa/settings" && req.Method == HttpMethod.Put)
            {
                lock (explicitSaveBodies) { explicitSaveBodies[path] = body ?? string.Empty; }
                return JsonOk(new { ok = true, data = new { enabled = true, defaultTrustSeconds = 2592000 } });
            }
            if (path == "/api/auth/static-passcode/settings" && req.Method == HttpMethod.Put)
            {
                lock (explicitSaveBodies) { explicitSaveBodies[path] = body ?? string.Empty; }
                return JsonOk(new { ok = true, data = new { enabled = true, defaultTrustSeconds = 2592000 } });
            }
            if (path == "/api/migration/start" && req.Method == HttpMethod.Post)
            {
                lock (explicitSaveBodies) { explicitSaveBodies[path] = body ?? string.Empty; }
                return JsonOk(new { ok = true });
            }
            if (path == "/api/storage/config" && req.Method == HttpMethod.Put)
            {
                lock (explicitSaveBodies) { explicitSaveBodies[path] = body ?? string.Empty; }
                return JsonOk(new { ok = true });
            }
            if (path == "/api/auth/2fa/status")
                return JsonOk(new { ok = true, data = new { enabled = true, defaultTrustSeconds = 14 * 86400 } });
            if (path == "/api/auth/static-passcode/status")
                return JsonOk(new { ok = true, data = new { enabled = true, defaultTrustSeconds = 21 * 86400 } });
            if (path == "/api/auth/emergency-tokens/status")
                return JsonOk(new { ok = true, data = new { enabled = false, remainingCount = 0, totalCount = 0 } });
            if (path == "/api/migration/state")
                return JsonOk(new { ok = true, data = new { migrationConcurrency = 4, legacyDbBound = true, categories = Array.Empty<object>() } });
            if (path == "/api/storage/status")
                return JsonOk(new { ok = true, data = new { r2Bound = true, externalStorage = new { enabled = true, r2OverflowThresholdBytes = 6L * 1024 * 1024 * 1024 } } });
            if (path == "/api/storage/mysql/status")
                return JsonOk(new { ok = true, data = new { enabled = false } });
            return JsonOk(new { ok = true, data = new { } });
        });

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vrcDirect = new LocalVrcDirectClient(store);
            using var cloud = new CloudWorkerClient(store, vrcDirect, new HttpClient(httpHandler));
            using var native = new DesktopNativeEngine(store);
            using var imgCache = new ImageCacheService(store, new HttpClient(httpHandler));
            var pluginMgr = new PluginProcessManager(store);
            using var vm = new MainViewModel(store, pluginMgr, cloud, native, imgCache, new DesktopLocaleService("zh-CN"));
            vm.IsCloudAuthenticated = true;
            vm.ActiveNavKey = "settings";

            bool syncing = false;
            TextBox CreateBoundBox(string tag, int maxLen)
            {
                var tb = new TextBox { Tag = tag, MaxLength = maxLen, DataContext = vm };
                tb.Bind(TextBox.TextProperty, new Binding($"{tag}Text", BindingMode.TwoWay));
                tb.TextChanged += (_, _) => MainViewModel.ApplyNumericTextBoxSanitize(tb, tag, ref syncing);
                return tb;
            }
            void TypeText(TextBox tb, string text)
            {
                tb.SetCurrentValue(TextBox.TextProperty, text);
                Dispatcher.UIThread.RunJobs();
            }

            var tbOpacity = CreateBoundBox(nameof(vm.ProfileBackgroundOpacity), 4);
            var tbCooldown = CreateBoundBox(nameof(vm.RecentActionCooldownMinutes), 4);
            var tbConc = CreateBoundBox(nameof(vm.CloudMigrationConcurrency), 2);
            var tbB2 = CreateBoundBox(nameof(vm.B2ThresholdGb), 2);
            var tbTwoFa = CreateBoundBox(nameof(vm.CloudTwoFactorTrustDays), 2);
            var tbStatic = CreateBoundBox(nameof(vm.CloudStaticPasscodeTrustDays), 2);
            var tbAuto = CreateBoundBox(nameof(vm.AutoStatusPlayerThreshold), 2);

            // 2a. Real Avalonia 11.2.5 TextBox TwoWay same-value suppression regression (P0-1)
            Assert.Equal("5", tbCooldown.Text);
            TypeText(tbCooldown, "5a");
            Assert.Equal("5", tbCooldown.Text);
            TypeText(tbCooldown, "5 ");
            Assert.Equal("5", tbCooldown.Text);

            Assert.Equal("0.50", tbOpacity.Text);
            TypeText(tbOpacity, "0.50 ");
            Assert.Equal("0.50", tbOpacity.Text);
            TypeText(tbOpacity, "0.5.3");
            Assert.Equal("0.53", tbOpacity.Text);
            TypeText(tbOpacity, ".123");
            Assert.Equal(".12", tbOpacity.Text);
            TypeText(tbOpacity, "-0.5");
            Assert.Equal("0.5", tbOpacity.Text);
            TypeText(tbOpacity, ".");
            MainViewModel.CommitAndSyncNumericTextBox(tbOpacity, vm, nameof(vm.ProfileBackgroundOpacity), ref syncing);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("0.50", tbOpacity.Text);
            Assert.Equal(0.5, vm.ProfileBackgroundOpacity, 4);

            TypeText(tbB2, "9g");
            Assert.Equal("9", tbB2.Text);
            TypeText(tbConc, "");
            TypeText(tbConc, "a");
            Assert.Equal("", tbConc.Text); // Must NEVER get stuck with illegal char
            MainViewModel.CommitAndSyncNumericTextBox(tbConc, vm, nameof(vm.CloudMigrationConcurrency), ref syncing);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("2", tbConc.Text);

            // Intermediate typing must NOT emit any cloud PATCH
            TypeText(tbOpacity, "0.");
            Assert.Equal("0.", tbOpacity.Text);
            TypeText(tbOpacity, "");
            Assert.Equal("", tbOpacity.Text);
            MainViewModel.CommitAndSyncNumericTextBox(tbOpacity, vm, nameof(vm.ProfileBackgroundOpacity), ref syncing);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("0.50", tbOpacity.Text);
            Assert.False(await configPatchSignal.WaitAsync(80));
            lock (configPatches) { Assert.Empty(configPatches); }

            // Patch #1: ".8" -> 0.80
            TypeText(tbOpacity, ".8");
            MainViewModel.CommitAndSyncNumericTextBox(tbOpacity, vm, nameof(vm.ProfileBackgroundOpacity), ref syncing);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.8, vm.ProfileBackgroundOpacity, 4);
            Assert.Equal("0.80", tbOpacity.Text);
            Assert.True(await configPatchSignal.WaitAsync(2000));

            // Patch #2: "2.5" -> clamped 1.00
            TypeText(tbOpacity, "2.5");
            MainViewModel.CommitAndSyncNumericTextBox(tbOpacity, vm, nameof(vm.ProfileBackgroundOpacity), ref syncing);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1.0, vm.ProfileBackgroundOpacity, 4);
            Assert.Equal("1.00", tbOpacity.Text);
            Assert.True(await configPatchSignal.WaitAsync(2000));

            // Patch #3: "0" -> lower bound 0.00
            TypeText(tbOpacity, "0");
            MainViewModel.CommitAndSyncNumericTextBox(tbOpacity, vm, nameof(vm.ProfileBackgroundOpacity), ref syncing);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.0, vm.ProfileBackgroundOpacity, 4);
            Assert.Equal("0.00", tbOpacity.Text);
            Assert.True(await configPatchSignal.WaitAsync(2000));

            // Patch #4: RecentActionCooldownMinutes keystroke burst "1"->"14"->"144"->"1440" emits 0 mid-keystroke PUTs; tab switch commits once
            vm.ActiveSettingsTab = "social";
            TypeText(tbCooldown, "1");
            TypeText(tbCooldown, "14");
            TypeText(tbCooldown, "144");
            TypeText(tbCooldown, "1440");
            Assert.False(await configPatchSignal.WaitAsync(80));
            vm.ActiveSettingsTab = "interface";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1440, vm.RecentActionCooldownMinutes);
            Assert.Equal("1440", tbCooldown.Text);
            Assert.True(await configPatchSignal.WaitAsync(2000));

            // Patch #5: "0" clamps to lower bound 1; blank commit restores 1 without duplicate PUT
            TypeText(tbCooldown, "0");
            MainViewModel.CommitAndSyncNumericTextBox(tbCooldown, vm, nameof(vm.RecentActionCooldownMinutes), ref syncing);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, vm.RecentActionCooldownMinutes);
            Assert.Equal("1", tbCooldown.Text);
            Assert.True(await configPatchSignal.WaitAsync(2000));
            TypeText(tbCooldown, "");
            MainViewModel.CommitAndSyncNumericTextBox(tbCooldown, vm, nameof(vm.RecentActionCooldownMinutes), ref syncing);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("1", tbCooldown.Text);
            Assert.False(await configPatchSignal.WaitAsync(80));

            // Patch #6: Leaving settings page (OnActiveNavKeyChanged) auto-commits pending draft
            TypeText(tbOpacity, "0.35");
            vm.ActiveNavKey = "feed";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.35, vm.ProfileBackgroundOpacity, 4);
            Assert.Equal("0.35", tbOpacity.Text);
            Assert.True(await configPatchSignal.WaitAsync(2000));
            vm.ActiveNavKey = "settings";

            // 2b. Unauthenticated guard: Commit / tab switch / nav leave MUST only revert draft without mutating model or sending PUT
            vm.IsCloudAuthenticated = false;
            TypeText(tbOpacity, "0.99");
            TypeText(tbCooldown, "999");
            MainViewModel.CommitAndSyncNumericTextBox(tbOpacity, vm, nameof(vm.ProfileBackgroundOpacity), ref syncing);
            vm.ActiveSettingsTab = "system";
            vm.ActiveNavKey = "feed";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.35, vm.ProfileBackgroundOpacity, 4);
            Assert.Equal("0.35", tbOpacity.Text);
            Assert.Equal(1, vm.RecentActionCooldownMinutes);
            Assert.Equal("1", tbCooldown.Text);
            Assert.False(await configPatchSignal.WaitAsync(80));

            // 2c. P0-2 regression: 401/logout/origin-switch reset clears dirty drafts & re-login OnCloudSettingsTabActivated sends 0 stale PUTs
            vm.IsCloudAuthenticated = true;
            vm.ActiveNavKey = "settings";
            vm.ActiveSettingsTab = "interface";
            TypeText(tbOpacity, "0.9");
            TypeText(tbCooldown, "120");
            vm.ResetCloudPresenceState();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.5, vm.ProfileBackgroundOpacity, 4);
            Assert.Equal("0.50", tbOpacity.Text);
            Assert.Equal(5, vm.RecentActionCooldownMinutes);
            Assert.Equal("5", tbCooldown.Text);
            vm.IsCloudAuthenticated = true;
            vm.OnCloudSettingsTabActivated("interface");
            Assert.False(await configPatchSignal.WaitAsync(80));

            // 2d. Cloud hydration syncs all *Text fields with 0 reverse PUTs and rounds 3-digit opacity to prevent spurious blur PUT
            var snap = new CloudPresenceSnapshot();
            snap.Configs["config:vrcx_profilebackgroundopacity"] = "0.504";
            snap.Configs["config:vrcx_recentactioncooldownminutes"] = "12";
            vm.ApplyCloudPresenceSnapshot(snap, mergeConfigs: true);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.50, vm.ProfileBackgroundOpacity, 4);
            Assert.Equal("0.50", tbOpacity.Text);
            Assert.Equal(12, vm.RecentActionCooldownMinutes);
            Assert.Equal("12", tbCooldown.Text);
            MainViewModel.CommitAndSyncNumericTextBox(tbOpacity, vm, nameof(vm.ProfileBackgroundOpacity), ref syncing);
            await vm.LoadCloudSecurityStatusAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("14", tbTwoFa.Text);
            Assert.Equal("21", tbStatic.Text);
            await vm.LoadCloudMigrationStateAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("4", tbConc.Text);
            await vm.LoadCloudStorageDetailsAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("6", tbB2.Text);
            Assert.False(await configPatchSignal.WaitAsync(80));

            // 2e. Explicit-save commands auto-commit & clamp unblurred drafts directly into outgoing HTTP bodies & local config
            TypeText(tbTwoFa, "45");
            await vm.SaveCloudTwoFactorTrustAsync();
            TypeText(tbStatic, "45");
            await vm.SaveCloudStaticPasscodeTrustAsync();
            TypeText(tbConc, "24");
            await vm.StartCloudMigrationAsync();
            TypeText(tbB2, "99");
            vm.B2Enabled = true;
            await vm.SaveCloudB2Async();

            TypeText(tbAuto, "99");
            vm.SaveAutoStatusRules();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(80, vm.AutoStatusPlayerThreshold);
            Assert.Equal("80", tbAuto.Text);
            Assert.Equal(80, store.LoadConfig().AutoChangeStatusPlayerThreshold);

            // Leaving auto_status tools tab reconciles unsaved out-of-range draft back to committed value
            vm.ActiveToolsTab = "auto_status";
            TypeText(tbAuto, "99");
            vm.ActiveToolsTab = "hub";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("80", tbAuto.Text);

            // Lower-bound clamp checks on explicit-save fields
            TypeText(tbConc, "0");
            MainViewModel.CommitAndSyncNumericTextBox(tbConc, vm, nameof(vm.CloudMigrationConcurrency), ref syncing);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, vm.CloudMigrationConcurrency);
            Assert.Equal("1", tbConc.Text);

            TypeText(tbB2, "0");
            MainViewModel.CommitAndSyncNumericTextBox(tbB2, vm, nameof(vm.B2ThresholdGb), ref syncing);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, vm.B2ThresholdGb);
            Assert.Equal("1", tbB2.Text);

            lock (configPatches)
            {
                Assert.Equal(6, configPatches.Count);
                Assert.Contains("0.80", configPatches[0], StringComparison.Ordinal);
                Assert.Contains("1.00", configPatches[1], StringComparison.Ordinal);
                Assert.Contains("0.00", configPatches[2], StringComparison.Ordinal);
                Assert.Contains("1440", configPatches[3], StringComparison.Ordinal);
                Assert.Contains("\"1\"", configPatches[4], StringComparison.Ordinal);
                Assert.Contains("0.35", configPatches[5], StringComparison.Ordinal);
                Assert.DoesNotContain(configPatches, p => p.Contains("0.75", StringComparison.Ordinal) || p.Contains("0.12", StringComparison.Ordinal) || p.Contains("\"14\"", StringComparison.Ordinal) || p.Contains("\"144\"", StringComparison.Ordinal));
            }
            lock (explicitSaveBodies)
            {
                Assert.Contains("2592000", explicitSaveBodies["/api/auth/2fa/settings"], StringComparison.Ordinal);
                Assert.Contains("2592000", explicitSaveBodies["/api/auth/static-passcode/settings"], StringComparison.Ordinal);
                Assert.Contains("\"concurrency\":8", explicitSaveBodies["/api/migration/start"], StringComparison.Ordinal);
                Assert.Contains("\"r2OverflowThresholdGb\":10", explicitSaveBodies["/api/storage/config"], StringComparison.Ordinal);
            }
        });
    }
}
