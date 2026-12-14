using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using Xunit;

namespace VRCX.Desktop.Tests;

public sealed class Batch1DialogsTests : IDisposable
{
    private readonly string _tempDir;

    public Batch1DialogsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "vrcx-batch1-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void DialogNavigationStack_SupportsMultiTypeOverflowAndReverseCascadeClosing()
    {
        var stack = new DialogNavigationStack();
        int changeEvents = 0;
        stack.StackChanged += () => changeEvents++;

        // Push 7 distinct entities across all 6 multi-type dialog kinds
        stack.ResetWith(new DialogNavEntry(DialogNavKind.User, "usr_1", "玩家一"));
        stack.PushOrActivate(new DialogNavEntry(DialogNavKind.World, "wrld_1", "樱花神社"));
        stack.PushOrActivate(new DialogNavEntry(DialogNavKind.Avatar, "avtr_1", "初号模型"));
        stack.PushOrActivate(new DialogNavEntry(DialogNavKind.Group, "grp_1", "测试群组"));
        stack.PushOrActivate(new DialogNavEntry(DialogNavKind.PreviousInstancesList, "usr_1", "曾加入", HistoryMode: PreviousInstancesMode.User));
        stack.PushOrActivate(new DialogNavEntry(DialogNavKind.PreviousInstancesInfo, "wrld_1:100~public", "房间详情"));
        stack.PushOrActivate(new DialogNavEntry(DialogNavKind.World, "wrld_2", "月下庭院"));

        // Duplicate head updates payload without growing depth
        stack.PushOrActivate(new DialogNavEntry(DialogNavKind.World, "wrld_2", "月下庭院 · 新"));
        Assert.Equal(7, stack.Entries.Count);
        Assert.Equal("月下庭院 · 新", stack.Current?.Label);
        Assert.True(stack.CanGoBack);
        Assert.True(stack.HasOverflowBreadcrumbs);

        // > 5 items splits into 3 overflow + 4 trailing inline chips
        var (overflow, inline) = stack.GetBreadcrumbs();
        Assert.Equal(3, overflow.Count);
        Assert.Equal(new[] { 0, 1, 2 }, overflow.Select(x => x.StackIndex).ToArray());
        Assert.Equal(4, inline.Count);
        Assert.Equal(new[] { 3, 4, 5, 6 }, inline.Select(x => x.StackIndex).ToArray());
        Assert.False(inline[0].IsCurrent);
        Assert.True(inline[^1].IsCurrent);

        // Jump back to Group (index 3 -> 4 total entries -> no overflow)
        Assert.True(stack.JumpToIndex(3));
        Assert.Equal(4, stack.Entries.Count);
        Assert.Equal(DialogNavKind.Group, stack.Current?.Kind);
        var (ovAfter, inAfter) = stack.GetBreadcrumbs();
        Assert.Empty(ovAfter);
        Assert.Equal(4, inAfter.Count);

        // GoBack until root
        Assert.True(stack.GoBack());
        Assert.True(stack.GoBack());
        Assert.True(stack.GoBack());
        Assert.False(stack.GoBack());
        Assert.Single(stack.Entries);
        Assert.True(changeEvents > 0);

        // Cascade close must execute in reverse LIFO order and clear registrations
        var closedOrder = new List<int>();
        using var r1 = stack.RegisterCascadeMember("invite-flow", () => closedOrder.Add(1));
        stack.RegisterCascadeMember("invite-flow", () => closedOrder.Add(2));
        stack.RegisterCascadeMember("invite-flow", () => closedOrder.Add(3));
        stack.RegisterCascadeMember("invite-flow", () => closedOrder.Add(4));

        int closed = stack.CloseCascadeGroup("invite-flow");
        Assert.Equal(4, closed);
        Assert.Equal(new[] { 4, 3, 2, 1 }, closedOrder);
        Assert.Equal(0, stack.CloseCascadeGroup("invite-flow"));
    }

    [Fact]
    public void Batch1ImageProcessor_RotatesFlipsCropsDownscales_ResolvesVrcdn_AndGuardsCsv()
    {
        // 4x2 BGRA image where pixel(x,y) has B = (byte)(x*10+y), A = 255
        int w = 4, h = 2, stride = w * 4;
        var src = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int off = y * stride + x * 4;
                src[off] = (byte)(x * 10 + y);
                src[off + 1] = 128;
                src[off + 2] = 64;
                src[off + 3] = 255;
            }
        }

        // 1. 90-deg clockwise turn: size 2x4; old (0,0) -> (1,0), old (0,1) -> (0,0)
        byte[] rot90 = Batch1ImageProcessor.TransformRawBgra(src, w, h, stride, 1, false, false, 0, 0, 1, 1, out int rw, out int rh, maxOutputEdge: 0);
        Assert.Equal(2, rw);
        Assert.Equal(4, rh);
        Assert.Equal(1, rot90[0]);     // (x=0,y=0) in rotated = old (0,1) => 0*10+1
        Assert.Equal(0, rot90[4]);     // (x=1,y=0) in rotated = old (0,0) => 0
        Assert.Equal(30, rot90[(3 * rw + 1) * 4]); // old (3,0) => (1,3)

        // 2. Horizontal + vertical flip without rotation preserves dims and flips (0,0) <-> (3,1)
        byte[] flipped = Batch1ImageProcessor.TransformRawBgra(src, w, h, stride, 0, true, true, 0, 0, 1, 1, out int fw, out int fh, maxOutputEdge: 0);
        Assert.Equal(4, fw);
        Assert.Equal(2, fh);
        Assert.Equal(31, flipped[0]); // old (3,1) = 31

        // 3. Crop right half [0.5..1.0, 0..1.0] (2x2) and downscale to maxOutputEdge = 1 => 1x1
        byte[] cropped = Batch1ImageProcessor.TransformRawBgra(src, w, h, stride, 0, false, false, 0.5, 0, 0.5, 1, out int cw, out int ch, maxOutputEdge: 1);
        Assert.Equal(1, cw);
        Assert.Equal(1, ch);
        Assert.Equal(20, cropped[0]); // top-left of right half = old (2,0) = 20

        // 4. Data URL helper
        string dataUrl = Batch1ImageProcessor.ToPngDataUrl(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        Assert.StartsWith("data:image/png;base64,", dataUrl, StringComparison.Ordinal);

        // 5. VRCDN stream resolver whitelist
        Assert.Equal("https://panel.vrcdn.live/preview/demo_room_1", Batch1ImageProcessor.ResolveVrcdnPreviewUrl("https://stream.vrcdn.live/live/demo_room_1.live.flv?t=1"));
        Assert.Null(Batch1ImageProcessor.ResolveVrcdnPreviewUrl("https://attacker.example/live/demo"));
        Assert.Null(Batch1ImageProcessor.ResolveVrcdnPreviewUrl("javascript:alert(1)"));

        // 6. ICS calendar content formatting
        string ics = Batch1ImageProcessor.BuildEventIcsContent(new GroupCalendarEventEntry
        {
            EventId = "cal_001",
            Title = "周五歌会;测试",
            Description = "第一行\n第二行,欢迎",
            StartsAt = "2026-12-01T12:00:00Z",
            EndsAt = "2026-12-01T14:00:00Z"
        }, "wrld_abc:123~public");
        Assert.Contains("BEGIN:VCALENDAR", ics);
        Assert.Contains("SUMMARY:周五歌会\\;测试", ics);
        Assert.Contains("DESCRIPTION:第一行\\n第二行\\,欢迎", ics);
        Assert.Contains("LOCATION:wrld_abc:123~public", ics);
        Assert.Contains("DTSTART:20261201T120000Z", ics);
        Assert.Contains("END:VCALENDAR", ics);

        // 7. RFC 4180 CSV escaping + CWE-1236 formula injection guard
        string csv = Batch1ImageProcessor.BuildCsv(
            new[]
            {
                ("usr_1", "Alice, \"Wonder\"", "=CMD|' /C calc'!A0", "-42.5"),
                ("usr_2", "@Admin", "+HYPERLINK()", "-evil")
            },
            new (string Header, Func<(string, string, string, string), string?> Selector)[]
            {
                ("编号", x => x.Item1),
                ("名称", x => x.Item2),
                ("备注", x => x.Item3),
                ("分值", x => x.Item4)
            });
        Assert.Contains("\"Alice, \"\"Wonder\"\"\"", csv);
        Assert.Contains("'=CMD|' /C calc'!A0", csv);
        Assert.Contains("'@Admin", csv);
        Assert.Contains("'+HYPERLINK()", csv);
        Assert.Contains("'-evil", csv);
        Assert.Contains("-42.5", csv); // negative numeric values stay numeric
    }

    [Fact]
    public async Task CloudWorkerClient_Batch1CloudAndVrchatContracts_MatchRoutesAndErrorParsing()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "batch1-contracts"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            LocalDirectVrcApi = false
        };
        store.SaveConfig(cfg);

        var recordedCloud = new List<(string Method, string PathAndQuery, string Body)>();
        var recordedVrc = new List<(string Method, string Url, string Body, bool UploadImage, bool UploadImageLegacy, string PostData)>();
        bool forceBoopError = false;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string body = req.Content != null ? await req.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
            string pathAndQuery = req.RequestUri!.PathAndQuery;
            string path = req.RequestUri.AbsolutePath;

            if (path == "/api/vrc/execute")
            {
                JObject reqJson = JObject.Parse(body);
                string targetUrl = reqJson.Value<string>("url") ?? string.Empty;
                string vrcMethod = reqJson.Value<string>("method") ?? "GET";
                string vrcBody = reqJson.Value<string>("body") ?? string.Empty;
                bool uploadImage = reqJson.Value<bool?>("uploadImage") == true;
                bool uploadImageLegacy = reqJson.Value<bool?>("uploadImageLegacy") == true;
                string postData = reqJson.Value<string>("postData") ?? string.Empty;
                recordedVrc.Add((vrcMethod, targetUrl, vrcBody, uploadImage, uploadImageLegacy, postData));

                if (forceBoopError && targetUrl.Contains("/boop"))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 400,
                            route = "cloud_direct",
                            data = JsonConvert.SerializeObject(new { error = new { message = "Invalid Boop Target", status_code = 400 } })
                        }
                    });
                }

                if (uploadImage || uploadImageLegacy)
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            route = "cloud_direct",
                            data = JsonConvert.SerializeObject(new { id = "file_uploaded_99", versions = new[] { new { file = new { url = "https://api.vrchat.cloud/api/1/file/file_uploaded_99/1/file" } } } })
                        }
                    });
                }

                if (vrcMethod == "GET" && targetUrl.EndsWith("/worlds/wrld_demo_01", StringComparison.Ordinal))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            route = "cloud_direct",
                            data = JsonConvert.SerializeObject(new
                            {
                                id = "wrld_demo_01",
                                name = "Demo World",
                                description = "A peaceful world",
                                authorId = "usr_author_1",
                                authorName = "Author1",
                                capacity = 40,
                                recommendedCapacity = 20,
                                occupants = 12,
                                releaseStatus = "public",
                                tags = new[] { "author_tag_relax", "system_approved" },
                                urlList = new[] { "https://youtube.com" },
                                instances = new[] { new object[] { "12345~region(jp)", 12 } }
                            })
                        }
                    });
                }

                if (vrcMethod == "GET" && targetUrl.Contains("/groups/grp_demo_01?includeRoles=true"))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            route = "cloud_direct",
                            data = JsonConvert.SerializeObject(new
                            {
                                id = "grp_demo_01",
                                name = "Demo Group",
                                shortCode = "DEMO",
                                discriminator = "1234",
                                ownerId = "usr_me",
                                memberCount = 42,
                                myMember = new { membershipStatus = "member", isRepresenting = true, permissions = new[] { "group-roles-manage" }, roleIds = new[] { "role_admin" } },
                                roles = new[] { new { id = "role_admin", name = "Admin", order = 1, permissions = new[] { "*" } } },
                                galleries = new[] { new { id = "gal_1", name = "Main Gallery" } }
                            })
                        }
                    });
                }

                if (vrcMethod == "GET" && targetUrl.Contains("/transfer?transferTargetId="))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            route = "cloud_direct",
                            data = JsonConvert.SerializeObject(new { allowed = true, reasons = Array.Empty<string>() })
                        }
                    });
                }

                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        status = 200,
                        route = "cloud_direct",
                        data = "{}"
                    }
                });
            }

            recordedCloud.Add((req.Method.Method, pathAndQuery, body));

            if (path == "/api/bootstrap" && pathAndQuery.Contains("part=memos"))
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        memos = new[] { new { user_id = "usr_1", memo = "u_memo" } },
                        worldMemos = new[] { new { world_id = "wrld_1", memo = "w_memo" } },
                        avatarMemos = new[] { new { avatar_id = "avtr_1", memo = "a_memo" } },
                        notes = new[] { new { user_id = "usr_1", note = "u_note" } }
                    }
                });
            }

            if (path == "/api/gamelog/stats")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        joinCount = 3,
                        timeSpent = 3600000L,
                        instances = new[]
                        {
                            new { location = "wrld_demo_01:100~group(grp_demo_01)~region(jp)", worldId = "wrld_demo_01", worldName = "Demo World", groupName = "Demo Group", created_at = "2026-11-30T01:00:00Z", time = 1800000L }
                        }
                    }
                });
            }

            if (path == "/api/gamelog/by-location")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        new { type = "OnPlayerJoined", userId = "usr_v1", displayName = "VisitorA", created_at = "2026-11-30T01:00:00Z", time = 300000L },
                        new { type = "OnPlayerJoined", userId = "usr_v1", displayName = "VisitorA", created_at = "2026-11-30T01:15:00Z", time = 200000L },
                        new { type = "Location", userId = "usr_ignore", displayName = "IgnoreMe", created_at = "2026-11-30T01:20:00Z", time = 100000L }
                    }
                });
            }

            return JsonOk(new { ok = true, data = new { } });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        // 1. Fixed SaveUserMemoAsync sends PUT /api/memos { kind: "user", id, memo } (no legacy type/targetId!)
        await client.SaveUserMemoAsync(cfg, "usr_42", "好友测试备注");
        await client.SaveUserMemoAsync(cfg, "usr_42", "   ");
        await client.SaveEntityMemoAsync(cfg, "world", "wrld_42", "世界备注");
        await client.SaveEntityMemoAsync(cfg, "avatar", "avtr_42", "模型备注");
        await client.SaveCloudNoteSnapshotAsync(cfg, "usr_42", "用户42", "线上快照");
        await client.ToggleLocalFavoriteAsync(cfg, "world", "wrld_42", "常用世界", true);
        await client.SetCloudAvatarTagAsync(cfg, "avtr_42", "可爱系", true);

        Assert.Contains(recordedCloud, r => r.Method == "PUT" && r.PathAndQuery == "/api/memos" && r.Body.Contains("\"kind\":\"user\"") && r.Body.Contains("\"id\":\"usr_42\"") && !r.Body.Contains("targetId"));
        Assert.Contains(recordedCloud, r => r.Method == "DELETE" && r.PathAndQuery == "/api/memos?kind=user&id=usr_42");
        Assert.Contains(recordedCloud, r => r.Method == "PUT" && r.PathAndQuery == "/api/memos" && r.Body.Contains("\"kind\":\"world\""));
        Assert.Contains(recordedCloud, r => r.Method == "PUT" && r.PathAndQuery == "/api/memos" && r.Body.Contains("\"kind\":\"avatar\""));
        Assert.Contains(recordedCloud, r => r.Method == "PUT" && r.PathAndQuery == "/api/notes" && r.Body.Contains("\"userId\":\"usr_42\""));
        Assert.Contains(recordedCloud, r => r.Method == "POST" && r.PathAndQuery == "/api/favorites" && r.Body.Contains("\"groupName\":\"常用世界\""));
        Assert.Contains(recordedCloud, r => r.Method == "POST" && r.PathAndQuery == "/api/avatar-tags" && r.Body.Contains("\"avatarId\":\"avtr_42\""));

        // 2. Bootstrap memos + gamelog stats + by-location visitors
        var bundle = await client.FetchBootstrapMemosBundleAsync(cfg);
        Assert.Equal("u_memo", bundle.UserMemos["usr_1"]);
        Assert.Equal("w_memo", bundle.WorldMemos["wrld_1"]);
        Assert.Equal("a_memo", bundle.AvatarMemos["avtr_1"]);
        Assert.Equal("u_note", bundle.SavedNotes["usr_1"]);

        var prevWorld = await client.FetchPreviousInstancesAsync(cfg, PreviousInstancesMode.World, "wrld_demo_01");
        Assert.Equal(3, prevWorld.TotalVisits);
        Assert.Single(prevWorld.Rows);
        Assert.Equal(1800, prevWorld.Rows[0].DurationSeconds);
        Assert.Equal("2026-11-30T01:00:00Z", prevWorld.Rows[0].RawCreatedAt);
        Assert.Contains(recordedCloud, r => r.PathAndQuery.StartsWith("/api/gamelog/stats?kind=world", StringComparison.Ordinal));

        var visitors = await client.FetchPreviousInstanceVisitorsAsync(cfg, "wrld_demo_01:100~region(jp)");
        var v1 = Assert.Single(visitors);
        Assert.Equal("VisitorA", v1.DisplayName);
        Assert.Equal(2, v1.JoinCount);
        Assert.Equal(500, v1.StaySeconds);

        // 3. VRChat Batch 1 API contracts
        var worldRes = await client.FetchWorldFullAsync(cfg, "wrld_demo_01", "wrld_demo_01:999~region(us)");
        Assert.True(worldRes.Ok);
        Assert.NotNull(worldRes.World);
        Assert.Equal(2, worldRes.World!.Instances.Count); // fetched + priorityLocation injected

        var grpRes = await client.FetchGroupFullAsync(cfg, "grp_demo_01", "usr_me");
        Assert.True(grpRes.Ok);
        Assert.True(grpRes.Group!.IsOwner("usr_me"));
        Assert.True(grpRes.Group.HasAnyPermission("group-roles-manage"));

        var (invPhotoOk, _) = await client.SendInviteWithOptionalPhotoAsync(
            cfg, "usr_target", "wrld_demo_01:100~region(jp)", "Demo World", 2, false, "data:image/png;base64,AAAA");
        Assert.True(invPhotoOk);
        Assert.Contains(recordedVrc, r => r.UploadImageLegacy && !r.UploadImage && r.Url.EndsWith("/invite/usr_target/photo") && r.PostData.Contains("messageSlot"));

        var (calOk, _) = await client.UpdateInstanceCalendarLinkAsync(cfg, "wrld_demo_01:100~region(jp)", "cal_99");
        Assert.True(calOk);
        Assert.Contains(recordedVrc, r => r.Method == "PUT" && r.Url.Contains("/instances/wrld_demo_01") && r.Body.Contains("\"calendarEntryId\":\"cal_99\""));

        var (eligOk, _, _) = await client.CheckGroupTransferEligibilityAsync(cfg, "grp_demo_01", "usr_next");
        Assert.True(eligOk);
        var (xferOk, _) = await client.ExecuteGroupTransferAsync(cfg, "grp_demo_01", "usr_next");
        Assert.True(xferOk);
        Assert.Contains(recordedVrc, r => r.Method == "POST" && r.Url.EndsWith("/groups/grp_demo_01/transfer") && r.Body.Contains("\"transferTargetId\":\"usr_next\""));

        // 4. Regression check: failed VRChat call MUST return ExtractVrcErrorMessage, NOT "cloud_direct"
        forceBoopError = true;
        var (boopErrOk, boopErrMsg) = await client.SendBoopAsync(cfg, "usr_bad");
        Assert.False(boopErrOk);
        Assert.Contains("Invalid Boop Target", boopErrMsg);
        Assert.DoesNotContain("cloud_direct", boopErrMsg);
    }

    [Fact]
    public void PureNativeArchitecture_HasZeroWebViewArtifactsAndCompleteBatch1Models()
    {
        // Locate VRCX-Desktop root from test execution path
        string? dir = AppContext.BaseDirectory;
        string? desktopRoot = null;
        while (!string.IsNullOrEmpty(dir))
        {
            string probe = Path.Combine(dir, "VRCX.Desktop", "VRCX.Desktop.csproj");
            if (File.Exists(probe))
            {
                desktopRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(desktopRoot);

        string csprojText = File.ReadAllText(Path.Combine(desktopRoot!, "VRCX.Desktop", "VRCX.Desktop.csproj"));
        Assert.DoesNotContain("<PackageReference Include=\"Microsoft.Web.WebView2", csprojText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<PackageReference Include=\"CefSharp", csprojText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<PackageReference Include=\"Photino", csprojText, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(desktopRoot, "web")));
        Assert.False(File.Exists(Path.Combine(desktopRoot, "VRCX.Desktop", "WebView2Loader.dll")));

        // Verify all 6 multi-type dialog kinds & helper formatting
        Assert.Equal(6, Enum.GetValues<DialogNavKind>().Length);
        Assert.Equal("0 分钟 45 秒", PreviousInstanceRowItem.FormatDuration(45));
        Assert.Equal("12 分钟 00 秒", PreviousInstanceRowItem.FormatDuration(720));
        Assert.Equal("02:05:00", PreviousInstanceRowItem.FormatDuration(7500));
    }

    [Fact]
    public void Batch1ImageProcessor_TransformGuardsAndSecuritySanitizers_EnforceExactContracts()
    {
        int w = 4, h = 2, stride = w * 4;
        var src = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int off = y * stride + x * 4;
                src[off] = (byte)(x * 10 + y);
                src[off + 1] = 128;
                src[off + 2] = 64;
                src[off + 3] = 255;
            }
        }

        // Combined Flip-H + Rotate-90CW MUST match step-by-step Flip-H then Rotate-90CW
        byte[] stepFlip = Batch1ImageProcessor.TransformRawBgra(src, w, h, stride, 0, true, false, 0, 0, 1, 1, out int fw, out int fh, maxOutputEdge: 0);
        byte[] stepThenRot = Batch1ImageProcessor.TransformRawBgra(stepFlip, fw, fh, fw * 4, 1, false, false, 0, 0, 1, 1, out int sw, out int sh, maxOutputEdge: 0);
        byte[] combined = Batch1ImageProcessor.TransformRawBgra(src, w, h, stride, 1, true, false, 0, 0, 1, 1, out int cw, out int ch, maxOutputEdge: 0);
        Assert.Equal(sw, cw);
        Assert.Equal(sh, ch);
        Assert.Equal(stepThenRot, combined);

        // Guard invalid non-finite crop & insufficient stride/buffer arguments, while finite out-of-range crop is clamped safely
        Assert.ThrowsAny<ArgumentException>(() =>
            Batch1ImageProcessor.TransformRawBgra(src, w, h, stride, 0, false, false, double.NaN, 0, 1, 1, out _, out _, maxOutputEdge: 0));
        Assert.ThrowsAny<ArgumentException>(() =>
            Batch1ImageProcessor.TransformRawBgra(src, w, h, stride - 4, 0, false, false, 0, 0, 1, 1, out _, out _, maxOutputEdge: 0));
        byte[] clamped = Batch1ImageProcessor.TransformRawBgra(src, w, h, stride, 0, false, false, -0.5, -0.5, 2.0, 2.0, out int clW, out int clH, maxOutputEdge: 0);
        Assert.Equal(w, clW);
        Assert.Equal(h, clH);
        Assert.Equal(src.Length, clamped.Length);

        // ICS CR stripping & escaped folding + CSV CWE-1236 leading-space protection + BOM + filename sanitization
        string ics = Batch1ImageProcessor.BuildEventIcsContent(new GroupCalendarEventEntry
        {
            EventId = "cal_cr",
            Title = "歌会\r\n副标题;测试",
            Description = "第一行\r\n第二行\\结束,欢迎",
            StartsAt = "2026-12-01T12:00:00Z",
            EndsAt = "2026-12-01T14:00:00Z"
        }, "wrld_abc:1~public");
        Assert.DoesNotContain("副标题\r\nSUMMARY", ics);
        Assert.Contains("SUMMARY:歌会\\n副标题\\;测试\r\n", ics);
        Assert.Contains("DESCRIPTION:第一行\\n第二行\\\\结束\\,欢迎\r\n", ics);

        string csv = Batch1ImageProcessor.BuildCsv(
            new[] { ("  =HYPERLINK(\"http://x\")", " \t\n=CMD()", "-19.5") },
            new (string Header, Func<(string, string, string), string?> Selector)[]
            {
                ("C1", x => x.Item1),
                ("C2", x => x.Item2),
                ("C3", x => x.Item3)
            });
        Assert.Contains("'  =HYPERLINK(", csv);
        Assert.Contains("' \t\n=CMD()", csv);
        Assert.Contains("-19.5", csv);

        byte[] bomBytes = Batch1ImageProcessor.ToUtf8WithBomBytes("编号,名称\r\n");
        Assert.True(bomBytes.Length > 3);
        Assert.Equal(0xEF, bomBytes[0]);
        Assert.Equal(0xBB, bomBytes[1]);
        Assert.Equal(0xBF, bomBytes[2]);

        string safeName = Batch1ImageProcessor.SanitizeFileNameSegment("..\\/bad:group*name?|<x>");
        Assert.DoesNotContain("/", safeName);
        Assert.DoesNotContain("\\", safeName);
        Assert.DoesNotContain(":", safeName);
        Assert.DoesNotContain("*", safeName);
        Assert.DoesNotContain("?", safeName);
        Assert.DoesNotContain("<", safeName);
        Assert.DoesNotContain("..", safeName);
    }

    [Fact]
    public async Task CloudWorkerClient_FreeStoreInventoryAndTransfer_FollowOfficialContracts()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "store-inv-xfer"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            LocalDirectVrcApi = false
        };
        store.SaveConfig(cfg);

        var recordedUrls = new List<(string Method, string Url, string Body)>();
        bool transferAllOk = false;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string body = req.Content != null ? await req.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
            if (req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                JObject reqJson = JObject.Parse(body);
                string url = reqJson.Value<string>("url") ?? string.Empty;
                string method = reqJson.Value<string>("method") ?? "GET";
                string vrcBody = reqJson.Value<string>("body") ?? string.Empty;
                recordedUrls.Add((method, url, vrcBody));

                if (url.Contains("economy/purchases"))
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
                }
                if (url.Contains("economy/store/shelves"))
                {
                    if (url.Contains("storeId=esto_00000000-0000-0000-0000-000000000000"))
                    {
                        return JsonOk(new
                        {
                            ok = true,
                            data = new
                            {
                                status = 200,
                                data = JsonConvert.SerializeObject(new[]
                                {
                                    new
                                    {
                                        listings = new object[]
                                        {
                                            new { id = "lst_free", displayName = "免费贴纸包", priceTokens = 0, vrcPlusDiscountPrice = (int?)null, active = true },
                                            new { id = "lst_vrcp", displayName = "会员免费头像框", priceTokens = 300, vrcPlusDiscountPrice = (int?)0, active = true },
                                            new { id = "lst_paid", displayName = "付费道具", priceTokens = 500, vrcPlusDiscountPrice = (int?)400, active = true }
                                        }
                                    }
                                })
                            }
                        });
                    }
                    return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
                }
                if (url.Contains("inventory?"))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new[]
                            {
                                new { id = "inv_bnd_1", name = "新手欢迎礼包", description = "内含表情" }
                            })
                        }
                    });
                }
                if (url.Contains("economy/purchase/listing"))
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "{\"id\":\"pur_1\"}" } });
                }
                if (url.Contains("/groups/grp_demo/transfer"))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new
                            {
                                allowed = transferAllOk,
                                requirements = new
                                {
                                    groupNotMonetized = true,
                                    hasVRCPlus = transferAllOk,
                                    hasVerifiedEmail = true,
                                    targetCanOwnMoreGroups = true,
                                    targetIsGroupMember = transferAllOk
                                }
                            })
                        }
                    });
                }
            }
            return JsonOk(new { ok = true, data = new { } });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        // 1. Free store items: non-VRC+ sees lst_free only; VRC+ also sees lst_vrcp; traverses all 3 official stores with official buyerId & n=50
        var freeNormal = await client.FetchFreeStoreItemsAsync(cfg, isVrcPlusSupporter: false, currentUserId: "usr_store_test");
        Assert.Single(freeNormal);
        Assert.Equal("lst_free", freeNormal[0].ListingId);
        Assert.Contains(recordedUrls, u => u.Url.Contains("economy/purchases?buyerId=usr_store_test&order=desc&sort=purchaseDate&n=50&offset=0"));
        Assert.Contains(recordedUrls, u => u.Url.Contains("storeId=esto_00000000-0000-0000-0000-000000000000"));
        Assert.Contains(recordedUrls, u => u.Url.Contains("storeId=esto_00000000-0000-0000-0000-000000000001"));
        Assert.Contains(recordedUrls, u => u.Url.Contains("storeId=esto_00000000-0000-0000-0000-000000000002"));

        var freeVrcPlus = await client.FetchFreeStoreItemsAsync(cfg, isVrcPlusSupporter: true, currentUserId: "usr_store_test");
        Assert.Equal(2, freeVrcPlus.Count);

        var (claimOk, _) = await client.ClaimFreeStoreItemAsync(cfg, "lst_free");
        Assert.True(claimOk);
        Assert.Contains(recordedUrls, u =>
            u.Method == "POST" &&
            u.Url.EndsWith("economy/purchase/listing") &&
            u.Body.Contains("\"listingId\":\"lst_free\"") &&
            u.Body.Contains("\"totalPrice\":0") &&
            u.Body.Contains("\"quantity\":1"));

        // 2. Inventory bundles MUST NOT attach invalid flags=unconsumed
        var bundles = await client.FetchUnopenedInventoryBundlesAsync(cfg);
        Assert.Single(bundles);
        Assert.DoesNotContain(recordedUrls, u => u.Url.Contains("flags=unconsumed", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(recordedUrls, u => u.Url.EndsWith("inventory?n=100&offset=0&types=bundle&order=newest"));

        // 3. Group transfer 5-flag requirements
        var (eligFailOk, _, failWarnings) = await client.CheckGroupTransferEligibilityAsync(cfg, "grp_demo", "usr_next");
        Assert.False(eligFailOk);
        Assert.Equal(2, failWarnings.Count);
        Assert.Contains(failWarnings, w => w.Contains("接收方账号未订阅有效的 VRChat+ 会员"));
        Assert.Contains(failWarnings, w => w.Contains("成员"));

        transferAllOk = true;
        var (eligPassOk, _, passWarnings) = await client.CheckGroupTransferEligibilityAsync(cfg, "grp_demo", "usr_next");
        Assert.True(eligPassOk);
        Assert.Empty(passWarnings);
    }

    [Fact]
    public async Task CloudWorkerClient_GanttTimelineAvatarStylesRenameAndOnlineFavs_WorkAccurately()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "gantt-styles-fav"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            LocalDirectVrcApi = false
        };
        store.SaveConfig(cfg);

        var recordedVrc = new List<(string Method, string Url, string Body)>();
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string body = req.Content != null ? await req.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/gamelog/by-location")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        new { type = "OnPlayerJoined", userId = "usr_early", displayName = "早到玩家", created_at = "2026-11-30T01:00:00Z", time = 100000L },
                        new { type = "OnPlayerJoined", userId = "usr_late", displayName = "晚到玩家", created_at = "2026-11-30T01:05:00Z", time = 120000L }
                    }
                });
            }
            if (path == "/api/vrc/execute")
            {
                JObject reqJson = JObject.Parse(body);
                string url = reqJson.Value<string>("url") ?? string.Empty;
                string method = reqJson.Value<string>("method") ?? "GET";
                string vrcBody = reqJson.Value<string>("body") ?? string.Empty;
                recordedVrc.Add((method, url, vrcBody));

                if (url.EndsWith("/avatarStyles"))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new[]
                            {
                                new { id = "ast_anime", styleName = "二次元" },
                                new { id = "ast_scifi", styleName = "科幻" }
                            })
                        }
                    });
                }
                if (url.Contains("favorite/groups?"))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new object[]
                            {
                                new { name = "worlds1", displayName = "常用在线世界" },
                                new { name = "worlds2", displayName = "备用世界夹", numFavorites = 7 }
                            })
                        }
                    });
                }
                if (url.Contains("favorites?"))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new[]
                            {
                                new { id = "fv_rec_1", favoriteId = "wrld_target", tags = new[] { "worlds1" } },
                                new { id = "fv_rec_2", favoriteId = "wrld_other", tags = new[] { "worlds1" } }
                            })
                        }
                    });
                }
                if (url.EndsWith("/favorites") && method == "POST")
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "{\"id\":\"fv_new_9\"}" } });
                }
                return JsonOk(new { ok = true, data = new { status = 200, data = "{}" } });
            }
            return JsonOk(new { ok = true, data = new { } });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        // 1. Real Gantt timestamps (01:00:00Z + 100s vs 01:05:00Z + 120s -> span = 420s -> offset ~0.714, width ~0.286)
        var visitors = await client.FetchPreviousInstanceVisitorsAsync(cfg, "wrld_1:100~public");
        Assert.Equal(2, visitors.Count);
        var early = Assert.Single(visitors, v => v.UserId == "usr_early");
        var late = Assert.Single(visitors, v => v.UserId == "usr_late");
        Assert.Equal(0.0, early.TimelineStartRatio, precision: 3);
        Assert.InRange(late.TimelineStartRatio, 0.70, 0.73);
        Assert.InRange(late.TimelineWidthRatio, 0.27, 0.30);
        Assert.True(late.TimelineBarMargin.Left > 360);

        // 2. Avatar styles preserve ID -> StyleName
        var styles = await client.FetchAvatarStylesAsync(cfg);
        Assert.Equal(2, styles.Count);
        Assert.Equal("ast_anime", styles[0].Id);
        Assert.Equal("二次元", styles[0].StyleName);

        // 3. Instance rename PUT endpoint
        var (badRenameOk, _) = await client.RenameInstanceDisplayNameAsync(cfg, "wrld_1:100~public", "   ");
        Assert.False(badRenameOk);
        var (renameOk, _) = await client.RenameInstanceDisplayNameAsync(cfg, "wrld_1:100~public", "周末茶话会");
        Assert.True(renameOk);
        Assert.Contains(recordedVrc, r => r.Method == "PUT" && r.Url.Contains("/instances/wrld_1:100") && r.Body.Contains("\"displayName\":\"周末茶话会\""));

        // 4. Online favorite groups pre-check, count & add
        var (favOk, _, groups) = await client.FetchOnlineFavoriteGroupsAsync(cfg, "world", "wrld_target");
        Assert.True(favOk);
        Assert.Equal(2, groups.Count);
        var g1 = Assert.Single(groups, g => g.GroupKey == "worlds1");
        Assert.True(g1.IsChecked);
        Assert.Equal("fv_rec_1", g1.FavoriteRecordId);
        Assert.Equal(2, g1.CurrentCount);

        var (addOk, _, newFavId) = await client.AddOnlineFavoriteAsync(cfg, "world", "wrld_target", "worlds2");
        Assert.True(addOk);
        Assert.Equal("fv_new_9", newFavId);
    }

    [Fact]
    public void LocalVrcDirectClient_UploadImageLegacy_EncodesImageAndDataMultipartParts()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "direct-legacy"));
        using var direct = new LocalVrcDirectClient(store);
        MethodInfo? buildMethod = typeof(LocalVrcDirectClient).GetMethod("BuildDirectRequest", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(buildMethod);

        var options = new JObject
        {
            ["uploadImageLegacy"] = true,
            ["imageData"] = "data:image/png;base64,iVBORw0KGgo=",
            ["postData"] = "{\"messageSlot\":2}"
        };
        var req = (HttpRequestMessage)buildMethod!.Invoke(
            direct,
            new object[] { new Uri("https://api.vrchat.cloud/api/1/invite/usr_1/photo"), "POST", options, false, false })!;

        var multipart = Assert.IsType<MultipartFormDataContent>(req.Content);
        var partNames = multipart.Select(p => p.Headers.ContentDisposition?.Name?.Trim('"')).ToList();
        Assert.Contains("image", partNames);
        Assert.Contains("data", partNames);
        Assert.DoesNotContain("file", partNames);
    }

    [Fact]
    public async Task CloudWorkerClient_Round2DeepRegressions_AuditCreatedAt_GanttTimeZero_Pagination_UserDelete_AvatarTags_AndSupporter()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "r2-regressions"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            LocalDirectVrcApi = false
        };
        store.SaveConfig(cfg);

        var deletedUrls = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string body = req.Content != null ? await req.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
            string path = req.RequestUri!.AbsolutePath;
            string pq = req.RequestUri.PathAndQuery;

            if (req.Method == HttpMethod.Delete && path == "/api/gamelog")
            {
                deletedUrls.Add(pq);
                return JsonOk(new { ok = true, data = new { deleted = 1 } });
            }

            if (path == "/api/gamelog/by-location")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        new { type = "OnPlayerJoined", userId = "usr_pair", displayName = "配对玩家", created_at = "2026-11-30T10:00:00Z", time = 0L },
                        new { type = "OnPlayerLeft", userId = "usr_pair", displayName = "配对玩家", created_at = "2026-11-30T10:10:00Z", time = 0L }
                    }
                });
            }

            if (path == "/api/vrc/execute")
            {
                JObject reqJson = JObject.Parse(body);
                string url = reqJson.Value<string>("url") ?? string.Empty;

                if (url.EndsWith("/auth/user", StringComparison.Ordinal))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new
                            {
                                id = "usr_vrcp",
                                displayName = "会员玩家",
                                tags = new[] { "system_supporter", "system_trust_known" }
                            })
                        }
                    });
                }
                if (url.Contains("/auditLogs", StringComparison.Ordinal))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new
                            {
                                results = new[]
                                {
                                    new { id = "aud_1", actorId = "usr_admin", actorDisplayName = "管理喵", eventType = "group.member.kick", description = "踢出成员", created_at = "2026-11-30T10:00:00Z" }
                                }
                            })
                        }
                    });
                }
                if (url.Contains("/avatars?", StringComparison.Ordinal))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new[]
                            {
                                new { id = "avtr_keep", name = "保留标签模型", releaseStatus = "private", tags = new[] { "author_tag_cute", "content_horror" } }
                            })
                        }
                    });
                }
                if (url.Contains("favorite/groups", StringComparison.Ordinal))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new[]
                            {
                                new { name = "worlds1", displayName = "分页收藏夹" }
                            })
                        }
                    });
                }
                if (url.Contains("favorites?type=world&n=100&offset=0", StringComparison.Ordinal))
                {
                    var page1 = Enumerable.Range(0, 100)
                        .Select(i => new { id = $"fv_p1_{i}", favoriteId = $"wrld_p1_{i}", tags = new[] { "worlds1" } })
                        .ToArray();
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(page1) } });
                }
                if (url.Contains("favorites?type=world&n=100&offset=100", StringComparison.Ordinal))
                {
                    var page2 = Enumerable.Range(0, 5)
                        .Select(i => new { id = $"fv_p2_{i}", favoriteId = i == 3 ? "wrld_page2_target" : $"wrld_p2_{i}", tags = new[] { "worlds1" } })
                        .ToArray();
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(page2) } });
                }
                return JsonOk(new { ok = true, data = new { status = 200, data = "{}" } });
            }
            return JsonOk(new { ok = true, data = new { } });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        // 1. ParseCurrentUser resolves system_supporter -> IsVrcPlusSupporter
        var probe = await client.ProbeCurrentVrchatSessionAsync(cfg);
        Assert.NotNull(probe.User);
        Assert.True(probe.User!.IsVrcPlusSupporter);

        // 2. Audit logs parse snake_case created_at
        var logs = await client.FetchGroupModerationListAsync(cfg, "grp_1", "logs");
        var logItem = Assert.Single(logs);
        Assert.False(string.IsNullOrWhiteSpace(logItem.CreatedAt));
        Assert.NotEqual("—", logItem.CreatedAt);

        // 3. Pair OnPlayerJoined / OnPlayerLeft when time=0
        var pairedVisitors = await client.FetchPreviousInstanceVisitorsAsync(cfg, "wrld_pair:100~public");
        var p = Assert.Single(pairedVisitors);
        Assert.Equal(600, p.StaySeconds);
        Assert.Equal(1.0, p.TimelineWidthRatio, precision: 3);

        // 4. DeleteCloudGameLogRowAsync passes userId for user_instance
        var (delOk, _) = await client.DeleteCloudGameLogRowAsync(cfg, new GameLogRowItem
        {
            Type = "user_instance",
            CreatedAt = "2026-11-30T01:00:00Z",
            Location = "wrld_demo:1~public",
            UserId = "usr_u1",
            DisplayName = "测试玩家"
        });
        Assert.True(delOk);
        Assert.Contains(deletedUrls, u => u.Contains("userId=usr_u1") && u.Contains("kind=user_instance"));

        // 5. FetchOwnAvatarsAsync preserves full Tags list so SetAvatarTagsDialog does not wipe author tags
        var avatars = await client.FetchOwnAvatarsAsync(cfg, "avtr_keep");
        var av = Assert.Single(avatars);
        Assert.Contains("author_tag_cute", av.Tags);
        Assert.Contains("content_horror", av.Tags);

        // 6. FetchOnlineFavoriteGroupsAsync aggregates multi-page favorites (> 100 items)
        var (favOk, _, groups) = await client.FetchOnlineFavoriteGroupsAsync(cfg, "world", "wrld_page2_target");
        Assert.True(favOk);
        var grp = Assert.Single(groups);
        Assert.Equal(105, grp.CurrentCount);
        Assert.True(grp.IsChecked);
        Assert.Equal("fv_p2_3", grp.FavoriteRecordId);
    }

    [Fact]
    public void Batch1RegressionGuards_ZeroResidualTokensAndPureChineseUi()
    {
        string? dir = AppContext.BaseDirectory;
        string? desktopProjectDir = null;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "VRCX.Desktop", "VRCX.Desktop.csproj");
            if (File.Exists(candidate))
            {
                desktopProjectDir = Path.Combine(dir, "VRCX.Desktop");
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(desktopProjectDir);

        string[] forbiddenTokens =
        {
            "btn-pri", "flags=unconsumed", "\"role_only\"", "(Boop)", "复制 User ID",
            "(Join Me)", "(Active)", "(Ask Me)", "(Busy)",
            "\"emo_", "发送 Boop 失败", "VRChat User ID", "当前账号未订阅有效的 VRChat+ 会员"
        };
        foreach (string file in Directory.EnumerateFiles(desktopProjectDir!, "*.*", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            {
                continue;
            }
            if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string text = File.ReadAllText(file);
            foreach (string token in forbiddenTokens)
            {
                Assert.False(text.Contains(token, StringComparison.Ordinal), $"Forbidden token '{token}' found in {Path.GetFileName(file)}");
            }
            if (!file.EndsWith("SetWorldTagsDialog.axaml.cs", StringComparison.OrdinalIgnoreCase))
            {
                Assert.False(text.Contains("content_sexually_suggestive", StringComparison.Ordinal), $"Legacy world tag found in {Path.GetFileName(file)}");
            }
            for (int idx = 0; idx < text.Length - 1; idx++)
            {
                Assert.False(char.IsSurrogatePair(text, idx), $"Non-BMP Emoji surrogate pair found in {Path.GetFileName(file)} at index {idx} (breaks NotoSansSC font fallback in Skia)");
            }
            if (file.Contains($"{Path.DirectorySeparatorChar}Views{Path.DirectorySeparatorChar}") &&
                file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                    text,
                    @"async\s+void\s+([A-Za-z_][A-Za-z0-9_]*)\s*\("))
                {
                    string methodName = m.Groups[1].Value;
                    bool isEventStyle = methodName.StartsWith("On", StringComparison.Ordinal) &&
                                        (methodName.EndsWith("Click", StringComparison.Ordinal) ||
                                         methodName.EndsWith("Changed", StringComparison.Ordinal) ||
                                         methodName.EndsWith("Opened", StringComparison.Ordinal) ||
                                         methodName.EndsWith("Pressed", StringComparison.Ordinal) ||
                                         methodName.EndsWith("Moved", StringComparison.Ordinal) ||
                                         methodName.EndsWith("Released", StringComparison.Ordinal) ||
                                         methodName.EndsWith("KeyDown", StringComparison.Ordinal));
                    Assert.True(isEventStyle, $"Non-event async void method '{methodName}' found in {Path.GetFileName(file)}");
                }
            }
        }
    }

    [Fact]
    public async Task CloudWorkerClient_Round3Contracts_UploadRelay_FreeStorePagination_GalleryUrl_AndGanttNoDoubleCount()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "r3-contracts"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            LocalDirectVrcApi = true
        };
        store.SaveConfig(cfg);

        int directStatus = 200;
        int relayCalls = 0;
        bool returnCloudUnauthorized = false;

        var directHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (directStatus == 200)
            {
                return Task.FromResult(JsonOk(new
                {
                    id = "file_direct_ok",
                    versions = new[] { new { version = 1, file = new { url = "https://api.vrchat.cloud/api/1/file/file_direct_ok/1/file" } } }
                }));
            }
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)directStatus)
            {
                Content = new StringContent("{\"error\":{\"message\":\"Missing Credentials\"}}", Encoding.UTF8, "application/json")
            });
        });

        var cloudHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            string body = req.Content != null ? await req.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/vrc/sync/cookies" || path == "/api/vrc/sync/status")
            {
                return JsonOk(new { ok = true, data = new { hasCookie = false } });
            }
            if (path == "/api/gamelog/by-location")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        new { type = "OnPlayerJoined", userId = "usr_mix", displayName = "混合日志玩家", created_at = "2026-11-30T10:00:00Z", time = 600000L },
                        new { type = "OnPlayerLeft", userId = "usr_mix", displayName = "混合日志玩家", created_at = "2026-11-30T10:10:00Z", time = 0L }
                    }
                });
            }
            if (path == "/api/vrc/execute")
            {
                relayCalls++;
                if (returnCloudUnauthorized)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("{\"ok\":false,\"error\":\"Sync key invalid\"}", Encoding.UTF8, "application/json")
                    };
                }
                JObject reqJson = JObject.Parse(body);
                string url = reqJson.Value<string>("url") ?? string.Empty;
                if (url.Contains("/file/image"))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new
                            {
                                id = "file_relay_ok",
                                versions = new[] { new { version = 1, file = new { url = "https://api.vrchat.cloud/api/1/file/file_relay_ok/1/file" } } }
                            })
                        }
                    });
                }
                if (url.Contains("economy/purchases?buyerId=usr_r3&order=desc&sort=purchaseDate&n=50&offset=0"))
                {
                    var p1 = Enumerable.Range(0, 50).Select(i => new { purchaseId = $"pur_{i}", buyerId = "usr_r3", purchaseActive = true, listingId = $"lst_owned_{i}" }).ToArray();
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(p1) } });
                }
                if (url.Contains("economy/purchases?buyerId=usr_r3&order=desc&sort=purchaseDate&n=50&offset=50"))
                {
                    var p2 = new[] { new { purchaseId = "pur_50", buyerId = "usr_r3", purchaseActive = true, listingId = "lst_owned_page2" } };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(p2) } });
                }
                if (url.Contains("economy/purchases?receiverId=usr_r3"))
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
                }
                if (url.Contains("economy/store/shelves"))
                {
                    if (!url.Contains("esto_00000000-0000-0000-0000-000000000000"))
                    {
                        return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
                    }
                    var shelves = new[]
                    {
                        new
                        {
                            listings = new object[]
                            {
                                new { id = "lst_owned_page2", displayName = "二页已领应跳过", priceTokens = 0, imageId = "file_skip" },
                                new { id = "lst_supporter_free", displayName = "会员零币空图串回退", priceTokens = 500, vrcPlusDiscountPrice = 0, imageUrl = "", imageId = "file_abc123" }
                            }
                        }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(shelves) } });
                }
                if (url.Contains("/files?tag=emoji"))
                {
                    var emojis = new[]
                    {
                        new
                        {
                            id = "file_single_ver",
                            name = "单版本表情",
                            mimeType = "image/png",
                            versions = new[] { new { version = 3, created_at = "2026-11-30T00:00:00Z", file = new { url = "https://api.vrchat.cloud/api/1/file/file_single_ver/3/file" } } }
                        }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(emojis) } });
                }
                return JsonOk(new { ok = true, data = new { status = 200, data = "{}" } });
            }
            return JsonOk(new { ok = true, data = new { } });
        });

        string tinyPngDataUrl = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";
        using var direct = new LocalVrcDirectClient(store, new HttpClient(directHandler), new HttpClient(cloudHandler));
        using var client = new CloudWorkerClient(store, direct, new HttpClient(cloudHandler));

        // 1. Direct local upload succeeds with 0 cloud relay calls
        var (dOk, _, dUrl, dId) = await client.UploadVrchatImageViaRelayAsync(cfg, "file/image", "gallery", tinyPngDataUrl);
        Assert.True(dOk);
        Assert.Equal("file_direct_ok", dId);
        Assert.Equal("https://api.vrchat.cloud/api/1/file/file_direct_ok/1/file", dUrl);
        Assert.Equal(0, relayCalls);

        // 2. Direct 401 automatically falls back to cloud relay
        directStatus = 401;
        var (rOk, _, rUrl, rId) = await client.UploadVrchatImageViaRelayAsync(cfg, "file/image", "gallery", tinyPngDataUrl);
        Assert.True(rOk);
        Assert.Equal("file_relay_ok", rId);
        Assert.Contains("file_relay_ok", rUrl);
        Assert.Equal(1, relayCalls);

        // 3. Cloud 401 unauthorized propagates CloudUnauthorizedException cleanly
        returnCloudUnauthorized = true;
        await Assert.ThrowsAsync<CloudUnauthorizedException>(() =>
            client.UploadVrchatImageViaRelayAsync(cfg, "file/image", "gallery", tinyPngDataUrl));
        returnCloudUnauthorized = false;

        var cloudOnlyCfg = new DesktopConfig
        {
            CloudUrl = cfg.CloudUrl,
            SyncSecret = cfg.SyncSecret,
            LocalDirectVrcApi = false
        };

        // 4. FetchFreeStoreItemsAsync paginates >50 purchases with buyerId, skips page2 owned item, honors VRC+ discount, falls back empty imageUrl
        var freeItems = await client.FetchFreeStoreItemsAsync(cloudOnlyCfg, isVrcPlusSupporter: true, currentUserId: "usr_r3");
        var free = Assert.Single(freeItems);
        Assert.Equal("lst_supporter_free", free.ListingId);
        Assert.Equal("https://api.vrchat.cloud/api/1/image/file_abc123/1/128", free.ImageUrl);

        // 5. FetchVrchatGalleryFilesAsync preserves explicit single-element version/file url (never /0/file)
        var emojiFiles = await client.FetchVrchatGalleryFilesAsync(cloudOnlyCfg, "emojis");
        var em = Assert.Single(emojiFiles);
        Assert.Equal("https://api.vrchat.cloud/api/1/file/file_single_ver/3/file", em.ImageUrl);

        // 6. Mixed positive stayMs OnPlayerJoined + zero-time OnPlayerLeft does NOT double-count stay duration
        var ganttMixed = await client.FetchPreviousInstanceVisitorsAsync(cloudOnlyCfg, "wrld_mix:1~public");
        var mixUser = Assert.Single(ganttMixed);
        Assert.Equal(600, mixUser.StaySeconds);
    }

    [Fact]
    public void Batch1Logic_Round3Contracts_Payloads_LocalFavorites_AndCsvImport()
    {
        // 1. EditProfileDialog.BuildProfilePatch: "none" vs "default" produces zero diff; avatarBanner clears customUrl & color
        var initial = new UserProfileEditDraft
        {
            Bio = "简介",
            BannerMode = "customImage",
            BannerCustomUrl = "https://img.example.com/b.png",
            BannerColor = "#112233",
            ActiveThemeId = "default",
            BackgroundType = "none"
        };
        var unchanged = new UserProfileEditDraft
        {
            Bio = "简介",
            BannerMode = "customImage",
            BannerCustomUrl = "https://img.example.com/b.png",
            BannerColor = "#112233",
            ActiveThemeId = "default",
            BackgroundType = "default"
        };
        Assert.Empty(Batch1ImageProcessor.BuildProfilePatch(initial, unchanged));

        var avatarBannerMode = new UserProfileEditDraft
        {
            Bio = "简介",
            BannerMode = "avatarBanner",
            ActiveThemeId = "default",
            BackgroundType = "default"
        };
        var patchBanner = Batch1ImageProcessor.BuildProfilePatch(initial, avatarBannerMode);
        Assert.Equal("avatarBanner", patchBanner["bannerType"]);
        Assert.Equal(string.Empty, patchBanner["bannerCustomUrl"]);
        Assert.Equal(string.Empty, patchBanner["bannerColor"]);

        // 2. GroupEventEditDialog: clearing cover emits explicit "imageId": null
        var evCleared = Batch1ImageProcessor.BuildEventSaveBody(
            "冬季歌会", "活动简介", "music", "group", false,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(2),
            5, 15, 15, isCreate: false, repeatTag: "", imageId: "", imageChanged: true);
        Assert.True(evCleared.ContainsKey("imageId"));
        Assert.Null(evCleared["imageId"]);

        // 3. GroupModerationImportBansDialog: multi-column CSV extracts ONLY userId column (ignores actorId)
        string multiColCsv = "actorId,userId,reason\nusr_aaaa0000-0000-0000-0000-000000000001,usr_bbbb1111-1111-1111-1111-111111111111,spam\nusr_cccc2222-2222-2222-2222-222222222222,usr_target_legacy_99,bot\n";
        var importedIds = Batch1ImageProcessor.ParseTargetUserIdsForBanImport(multiColCsv, out bool timedOut);
        Assert.False(timedOut);
        Assert.Equal(new[] { "usr_bbbb1111-1111-1111-1111-111111111111", "usr_target_legacy_99" }, importedIds);

        // 4. SetAvatarTagsDialog & SetWorldTagsDialog: retain author_tag_/system_ & strip redundant author_tag_
        var mergedAvatarTags = Batch1ImageProcessor.BuildMergedAvatarTags(
            new[] { "author_tag_kemono", "system_approved", "content_gore" },
            new[] { "content_horror", "custom_tag_ignored" });
        Assert.Contains("author_tag_kemono", mergedAvatarTags);
        Assert.Contains("system_approved", mergedAvatarTags);
        Assert.Contains("content_horror", mergedAvatarTags);
        Assert.DoesNotContain("content_gore", mergedAvatarTags);
        Assert.DoesNotContain("custom_tag_ignored", mergedAvatarTags);
        Assert.Equal(new[] { "author_tag_tea", "author_tag_jp" }, Batch1ImageProcessor.ParseWorldAuthorTags("author_tag_tea, jp"));

        // 5. Shared local:friend: bucket contract & cascade fallback independence
        var buckets = new Dictionary<string, List<FavoriteCardItem>>(StringComparer.OrdinalIgnoreCase)
        {
            [Batch1ImageProcessor.BuildLocalFavoriteBucketKey("friend", "常联挚友")] = new()
            {
                new FavoriteCardItem { Id = "usr_fav_1", TargetId = "usr_fav_1", Name = "挚友一号" }
            }
        };
        var friendFavs = Batch1ImageProcessor.CollectLocalFavoriteTargetIds(buckets, "friend");
        Assert.Contains("usr_fav_1", friendFavs);
        Assert.True(Batch1ImageProcessor.RemoveTargetFromLocalFavoriteBuckets(buckets, "friend", "usr_fav_1"));
        Assert.Empty(Batch1ImageProcessor.CollectLocalFavoriteTargetIds(buckets, "friend"));

        var cascade = new DialogNavigationStack();
        int closedCalls = 0;
        using var keepAliveReg = cascade.RegisterCascadeMember("invite-flow", () => closedCalls++);
        var reg2 = cascade.RegisterCascadeMember("invite-flow", () => closedCalls++);
        reg2.Dispose();
        Assert.Equal(1, cascade.CloseCascadeGroup("invite-flow"));
        Assert.Equal(1, closedCalls);
    }

    [Fact]
    public async Task CloudWorkerClient_FreeStoreOwnedFiltering_OfficialProductsSchema_FailClosed_BundleDedup_AndCePur015Cache()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "free-store-owned"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            LocalDirectVrcApi = false
        };
        store.SaveConfig(cfg);

        int buyerPurchaseStatus = 200;
        bool authUserReturnsEmpty = false;
        var seenPurchaseUrls = new List<string>();

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string body = req.Content != null ? await req.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
            if (req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                JObject reqJson = JObject.Parse(body);
                string url = reqJson.Value<string>("url") ?? string.Empty;

                if (url.EndsWith("/auth/user", StringComparison.OrdinalIgnoreCase))
                {
                    if (authUserReturnsEmpty)
                    {
                        return JsonOk(new { ok = true, data = new { status = 401, data = "{\"error\":{\"message\":\"Unauthorized\"}}" } });
                    }
                    return JsonOk(new { ok = true, data = new { status = 200, data = "{\"id\":\"usr_me\",\"displayName\":\"Self\"}" } });
                }

                if (url.Contains("economy/purchases?"))
                {
                    seenPurchaseUrls.Add(url);
                    if (url.Contains("buyerId="))
                    {
                        if (buyerPurchaseStatus != 200)
                        {
                            return JsonOk(new { ok = true, data = new { status = buyerPurchaseStatus, data = "{\"error\":{\"message\":\"Invalid buyerId or limit\"}}" } });
                        }
                        var buyerPurchases = new object[]
                        {
                            // Owned directly by listingId
                            new
                            {
                                purchaseId = "pur_direct",
                                buyerId = "usr_me",
                                receiverId = "usr_me",
                                isGift = false,
                                purchaseActive = true,
                                listingId = "lst_direct_owned",
                                products = new[] { new { id = "prod_direct", displayName = "Direct" } }
                            },
                            // Owned via a different bundle listingId whose products[] contains Basic Cube's productId (plus null element guard)
                            new
                            {
                                purchaseId = "pur_bundle",
                                buyerId = "usr_me",
                                receiverId = "usr_me",
                                isGift = false,
                                purchaseActive = true,
                                listingId = "lst_old_starter_pack",
                                products = new object?[] { null, new { id = "prod_basic_cube", displayName = "Basic Cube" } }
                            },
                            // Refunded / inactive purchase must NOT hide unclaimed listing
                            new
                            {
                                purchaseId = "pur_inactive",
                                buyerId = "usr_me",
                                receiverId = "usr_me",
                                isGift = false,
                                purchaseActive = false,
                                listingId = "lst_refunded_free",
                                products = new[] { new { id = "prod_refunded", displayName = "Refunded" } }
                            },
                            // Gift bought for another user must NOT hide item for buyer
                            new
                            {
                                purchaseId = "pur_gift_out",
                                buyerId = "usr_me",
                                receiverId = "usr_friend_other",
                                isGift = true,
                                purchaseActive = true,
                                listingId = "lst_gifted_to_other",
                                products = new[] { new { id = "prod_gifted_out", displayName = "Gifted Out" } }
                            }
                        };
                        return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(buyerPurchases) } });
                    }

                    if (url.Contains("receiverId="))
                    {
                        var receivedGifts = new object[]
                        {
                            new
                            {
                                purchaseId = "pur_gift_in",
                                buyerId = "usr_friend_sender",
                                receiverId = "usr_me",
                                isGift = true,
                                purchaseActive = true,
                                listingId = "lst_gifted_to_me",
                                products = new[] { new { id = "prod_gifted_in", displayName = "Received Gift" } }
                            }
                        };
                        return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(receivedGifts) } });
                    }
                }

                if (url.Contains("economy/store/shelves"))
                {
                    if (!url.Contains("esto_00000000-0000-0000-0000-000000000000"))
                    {
                        return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
                    }
                    var shelves = new[]
                    {
                        new
                        {
                            listings = new object[]
                            {
                                new { id = "lst_direct_owned", displayName = "已直接领", priceTokens = 0, active = true, productIds = new[] { "prod_direct" } },
                                new { id = "lst_basic_cube", displayName = "Basic Cube", priceTokens = 0, active = true, productIds = new[] { "prod_basic_cube" } },
                                new { id = "lst_gifted_to_me", displayName = "收礼已有", priceTokens = 0, active = true, productIds = new[] { "prod_gifted_in" } },
                                new { id = "lst_ignored_cepur015", displayName = "此前已报CE-PUR-015", priceTokens = 0, active = true, productIds = new[] { "prod_cepur" } },
                                new { id = "lst_refunded_free", displayName = "失效后可再领", priceTokens = 0, active = true, productIds = new[] { "prod_refunded" } },
                                new { id = "lst_gifted_to_other", displayName = "仅送人自己未领", priceTokens = 0, active = true, productIds = new[] { "prod_gifted_out" } },
                                new { id = "lst_bundle_free", displayName = "免费大礼包", priceTokens = 0, active = true, productIds = new[] { "prod_sub_a", "prod_sub_b" } },
                                new { id = "lst_bundle_child", displayName = "礼包内子物品A", priceTokens = 0, active = true, productIds = new[] { "prod_sub_a" } }
                            }
                        }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(shelves) } });
                }
            }
            return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        // 1. Official products[] schema + receiverId gift + ignoredListingIds + bundle dedup (only truly unclaimed non-sub items survive)
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "lst_ignored_cepur015" };
        var (ok, err, items, resolvedUid) = await client.FetchFreeStoreItemsDetailedAsync(cfg, "usr_me", isVrcPlusSupporter: false, ignoredListingIds: ignored);
        Assert.True(ok);
        Assert.Empty(err);
        Assert.Equal("usr_me", resolvedUid);
        Assert.Contains(seenPurchaseUrls, u => u.Contains("buyerId=usr_me&order=desc&sort=purchaseDate&n=50&offset=0"));
        var ids = items.Select(i => i.ListingId).OrderBy(s => s).ToArray();
        Assert.Equal(new[] { "lst_bundle_free", "lst_gifted_to_other", "lst_refunded_free" }, ids);

        // 2. When currentUserId is omitted, auto-resolves via /auth/user and still filters properly
        var autoItems = await client.FetchFreeStoreItemsAsync(cfg, isVrcPlusSupporter: false, ignoredListingIds: ignored);
        Assert.Equal(new[] { "lst_bundle_free", "lst_gifted_to_other", "lst_refunded_free" }, autoItems.Select(i => i.ListingId).OrderBy(s => s).ToArray());

        // 3. Fail-Closed: when economy/purchases returns 400, MUST return PurchasesVerified=false & empty list (never leak owned items!)
        buyerPurchaseStatus = 400;
        var (failOk, failErr, failItems, _) = await client.FetchFreeStoreItemsDetailedAsync(cfg, "usr_me");
        Assert.False(failOk);
        Assert.NotEmpty(failErr);
        Assert.Empty(failItems);
        buyerPurchaseStatus = 200;

        // 4. Fail-Closed: when currentUserId is empty AND /auth/user fails, MUST return PurchasesVerified=false & empty list
        authUserReturnsEmpty = true;
        var (noUserOk, noUserErr, noUserItems, _) = await client.FetchFreeStoreItemsDetailedAsync(cfg, currentUserId: null);
        Assert.False(noUserOk);
        Assert.NotEmpty(noUserErr);
        Assert.Empty(noUserItems);

        // 5. CE-PUR-015 detector & per-user persisted ignore cache + DesktopConfig.Clone preservation
        Assert.True(Batch1ImageProcessor.IsAlreadyOwnedStoreError("(CE-PUR-015) You already own this and it cannot be purchased"));
        Assert.True(Batch1ImageProcessor.IsAlreadyOwnedStoreError("You already owned this item"));
        Assert.False(Batch1ImageProcessor.IsAlreadyOwnedStoreError("HTTP 429 Too Many Requests"));
        Assert.False(Batch1ImageProcessor.IsAlreadyOwnedStoreError(null));

        string merged = Batch1ImageProcessor.MergeIgnoredFreeStoreListingIds("not-json{", "usr_me", new[] { "lst_1", "lst_2", "LST_1" });
        merged = Batch1ImageProcessor.MergeIgnoredFreeStoreListingIds(merged, "usr_other", new[] { "lst_other" });
        var meSet = Batch1ImageProcessor.ParseIgnoredFreeStoreListingIds(merged, "usr_me");
        var otherSet = Batch1ImageProcessor.ParseIgnoredFreeStoreListingIds(merged, "usr_other");
        Assert.Equal(2, meSet.Count);
        Assert.Contains("lst_1", meSet);
        Assert.Contains("lst_2", meSet);
        Assert.DoesNotContain("lst_other", meSet);
        Assert.Single(otherSet);
        Assert.Contains("lst_other", otherSet);

        cfg.IgnoredFreeStoreListingIdsJson = merged;
        Assert.Equal(merged, cfg.Clone().IgnoredFreeStoreListingIdsJson);
    }

    [Fact]
    public async Task CloudWorkerClient_FreeStoreDeepGuards_Page2FailClosed_NoOffsetLoop_AllStoresFail_Bounds_AndSessionIsolation()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "free-store-deep"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.com",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            LocalDirectVrcApi = false
        };
        store.SaveConfig(cfg);

        string scenario = "page2_429";
        int buyerCalls = 0;
        int receiverCalls = 0;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string body = req.Content != null ? await req.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
            if (req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                JObject reqJson = JObject.Parse(body);
                string url = reqJson.Value<string>("url") ?? string.Empty;

                if (url.EndsWith("/auth/user", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new
                            {
                                id = "usr_auto",
                                displayName = "SupporterSelf",
                                tags = new[] { "system_supporter" }
                            })
                        }
                    });
                }

                if (url.Contains("economy/purchases?buyerId="))
                {
                    buyerCalls++;
                    if (scenario == "page2_429")
                    {
                        if (url.Contains("offset=0"))
                        {
                            var p1 = Enumerable.Range(0, 50).Select(i => new { purchaseId = $"pur_a_{i}", buyerId = "usr_deep", purchaseActive = true, listingId = $"lst_a_{i}" }).ToArray();
                            return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(p1) } });
                        }
                        return JsonOk(new { ok = true, data = new { status = 429, data = "{\"error\":{\"message\":\"Too Many Requests\"}}" } });
                    }
                    if (scenario == "duplicate_offset")
                    {
                        // Simulate misbehaving proxy returning identical 50 purchaseIds regardless of offset
                        var samePage = Enumerable.Range(0, 50).Select(i => new { purchaseId = $"pur_dup_{i}", buyerId = "usr_deep", purchaseActive = true, listingId = $"lst_dup_{i}" }).ToArray();
                        return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(samePage) } });
                    }
                    if (scenario == "auto_resolve_and_edge_fields")
                    {
                        var rows = new object[]
                        {
                            // Gift with missing receiverId must NOT hide listing for buyer
                            new { purchaseId = "pur_gift_no_recv", buyerId = "usr_auto", isGift = true, purchaseActive = true, listingId = "lst_gift_no_recv" },
                            // Malformed non-scalar fields must not throw
                            new { purchaseId = "pur_bad_shape", buyerId = new { nested = 1 }, purchaseActive = "yes", listingId = 12345, products = new object[] { 99, new { id = new { bad = true } } } },
                            // Valid owned via hydrated product ID
                            new { purchaseId = "pur_hyd", buyerId = "usr_auto", purchaseActive = true, listingId = "lst_other", products = new[] { new { id = "prod_hydrated_owned" } } }
                        };
                        return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(rows) } });
                    }
                    return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
                }

                if (url.Contains("economy/purchases?receiverId="))
                {
                    receiverCalls++;
                    // Return full 50 rows to verify single-page cap never loops into offset=50
                    var recRows = Enumerable.Range(0, 50).Select(i => new { purchaseId = $"pur_rx_{i}", buyerId = "usr_sender", receiverId = "usr_auto", isGift = true, purchaseActive = true, listingId = $"lst_rx_{i}" }).ToArray();
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(recRows) } });
                }

                if (url.Contains("economy/store/shelves"))
                {
                    if (scenario == "all_stores_fail")
                    {
                        return JsonOk(new { ok = true, data = new { status = 503, data = "{\"error\":{\"message\":\"Service Unavailable\"}}" } });
                    }
                    if (!url.Contains("esto_00000000-0000-0000-0000-000000000000"))
                    {
                        return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
                    }
                    var shelves = new[]
                    {
                        new
                        {
                            listings = new object[]
                            {
                                new { id = "lst_archived", displayName = "已归档不应显示", priceTokens = 0, active = true, archived = true },
                                new { id = "lst_hydrated_skip", displayName = "hydratedProducts已拥有应跳过", priceTokens = 0, active = true, hydratedProducts = new[] { new { id = "prod_hydrated_owned" } } },
                                new { id = "lst_ignored_auto", displayName = "自动解析忽略集应跳过", priceTokens = 0, active = true },
                                new { id = "lst_gift_no_recv", displayName = "赠礼无收礼人不误判已购", priceTokens = 0, active = true },
                                new { id = "lst_vrcp_auto", displayName = "自动解析会员免费", priceTokens = 500, vrcPlusDiscountPrice = 0, active = true, displayNameBad = new { x = 1 } }
                            }
                        }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(shelves) } });
                }
            }
            return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        // 1. Page-2 HTTP 429 MUST fail-closed with friendly Chinese error
        var (p2Ok, p2Err, p2Items, _) = await client.FetchFreeStoreItemsDetailedAsync(cfg, "usr_deep");
        Assert.False(p2Ok);
        Assert.Empty(p2Items);
        Assert.Contains("429", p2Err);
        Assert.Contains("频繁", p2Err);

        // 2. Duplicate offset responses stop after 2 buyer calls instead of spinning 200 pages
        scenario = "duplicate_offset";
        buyerCalls = 0;
        receiverCalls = 0;
        var (dupOk, _, _, _) = await client.FetchFreeStoreItemsDetailedAsync(cfg, "usr_deep");
        Assert.True(dupOk);
        Assert.Equal(2, buyerCalls);
        Assert.Equal(1, receiverCalls); // receiverId capped to single page

        // 3. All 3 stores failing (503) MUST fail-closed with friendly Chinese error
        scenario = "all_stores_fail";
        var (stOk, stErr, stItems, _) = await client.FetchFreeStoreItemsDetailedAsync(cfg, "usr_deep");
        Assert.False(stOk);
        Assert.Empty(stItems);
        Assert.Contains("不可用", stErr);

        // 4. Null currentUserId resolves /auth/user (with system_supporter), invokes ignoredResolver, honors archived & hydratedProducts & malformed shape safety
        scenario = "auto_resolve_and_edge_fields";
        receiverCalls = 0;
        var (autoOk, autoErr, autoItems, resolvedUid) = await client.FetchFreeStoreItemsDetailedAsync(
            cfg,
            currentUserId: null,
            isVrcPlusSupporter: false,
            ignoredListingIds: null,
            ignoredResolver: uid => uid == "usr_auto"
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "lst_ignored_auto" }
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.True(autoOk);
        Assert.Empty(autoErr);
        Assert.Equal("usr_auto", resolvedUid);
        Assert.Equal(1, receiverCalls);
        Assert.Equal(new[] { "lst_gift_no_recv", "lst_vrcp_auto" }, autoItems.Select(x => x.ListingId).OrderBy(s => s).ToArray());

        // 5. FilterOutBundleSubListings: equal-size independent items & empty productIds MUST survive
        var bundleTestInput = new List<(StoreFreeItemDto Item, HashSet<string> ProductIds)>
        {
            (new StoreFreeItemDto { ListingId = "lst_empty_pids" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase)),
            (new StoreFreeItemDto { ListingId = "lst_solo_1" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "p1" }),
            (new StoreFreeItemDto { ListingId = "lst_solo_2" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "p2" }),
            (new StoreFreeItemDto { ListingId = "lst_same_size_clone" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "p1" })
        };
        var bundleSurvivors = Batch1ImageProcessor.FilterOutBundleSubListings(bundleTestInput);
        Assert.Equal(4, bundleSurvivors.Count);

        // 6. MergeIgnoredFreeStoreListingIds bounds: null list, case-insensitive key merge, >128 char id drop, >500 cap, >64 user cap
        string caseDupJson = "{\"usr_CASE\":[\"lst_old\"],\"USR_case\":[\"lst_old2\"]}";
        Assert.Equal(caseDupJson, Batch1ImageProcessor.MergeIgnoredFreeStoreListingIds(caseDupJson, "   ", null));
        string mergedCase = Batch1ImageProcessor.MergeIgnoredFreeStoreListingIds(caseDupJson, "usr_case", null);
        var caseSet = Batch1ImageProcessor.ParseIgnoredFreeStoreListingIds(mergedCase, "USR_CASE");
        Assert.Equal(2, caseSet.Count);
        Assert.Contains("lst_old", caseSet);
        Assert.Contains("lst_old2", caseSet);

        string overlongId = new string('x', 129);
        var manyIds = Enumerable.Range(0, 520).Select(i => $"lst_{i}").Append(overlongId);
        string capped500 = Batch1ImageProcessor.MergeIgnoredFreeStoreListingIds(string.Empty, "usr_cap", manyIds);
        var capSet = Batch1ImageProcessor.ParseIgnoredFreeStoreListingIds(capped500, "usr_cap");
        Assert.Equal(Batch1ImageProcessor.MaxIgnoredFreeListingsPerUser, capSet.Count);
        Assert.DoesNotContain(overlongId, capSet);
        Assert.DoesNotContain("lst_0", capSet);
        Assert.Contains("lst_519", capSet);

        string manyUsersJson = string.Empty;
        for (int u = 0; u < 70; u++)
        {
            manyUsersJson = Batch1ImageProcessor.MergeIgnoredFreeStoreListingIds(manyUsersJson, $"usr_bucket_{u}", new[] { $"lst_u_{u}" });
        }
        Assert.Empty(Batch1ImageProcessor.ParseIgnoredFreeStoreListingIds(manyUsersJson, "usr_bucket_0"));
        Assert.Contains("lst_u_69", Batch1ImageProcessor.ParseIgnoredFreeStoreListingIds(manyUsersJson, "usr_bucket_69"));

        // 7. Per-user in-memory session exclusion cache strictly isolates accounts across switches
        var sessionCache = new Batch1ImageProcessor.FreeStoreSessionExclusionCache();
        sessionCache.Mark("usr_a", new[] { "lst_shared_free" });
        var targetA = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetB = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        sessionCache.CopyInto("usr_a", targetA);
        sessionCache.CopyInto("usr_b", targetB);
        Assert.Contains("lst_shared_free", targetA);
        Assert.Empty(targetB);
        sessionCache.Clear();
        targetA.Clear();
        sessionCache.CopyInto("usr_a", targetA);
        Assert.Empty(targetA);

        // 8. Friendly Chinese error formatter maps raw English API strings cleanly
        Assert.Contains("429", Batch1ImageProcessor.FormatFriendlyStoreApiError("VRChat API error (HTTP 429)"));
        Assert.Contains("登录状态", Batch1ImageProcessor.FormatFriendlyStoreApiError("401 Unauthorized"));
        Assert.Contains("暂时不可用", Batch1ImageProcessor.FormatFriendlyStoreApiError("HTTP 503 Service Unavailable"));
        Assert.Contains("异常", Batch1ImageProcessor.FormatFriendlyStoreApiError("VRChat API error (HTTP 418)"));
    }

    [Fact]
    public void SquareCornerFramelessWindows_AndZeroDuplicateCaptionButtons_StaticGuard()
    {
        string projectRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "VRCX.Desktop"));
        Assert.True(Directory.Exists(projectRoot), $"VRCX.Desktop project directory not found: {projectRoot}");

        // 1. WindowsDwmHelper MUST use DWMWCP_DONOTROUND (1), never DWMWCP_ROUND (2)
        string dwmCode = File.ReadAllText(Path.Combine(projectRoot, "Services", "WindowsDwmHelper.cs"), Encoding.UTF8);
        Assert.Contains("DwmwcpDoNotRound = 1", dwmCode);
        Assert.DoesNotContain("DwmwcpRound", dwmCode);

        // 2. App.axaml MUST globally suppress Avalonia built-in TitleBar & CaptionButtons
        string appXaml = File.ReadAllText(Path.Combine(projectRoot, "App.axaml"), Encoding.UTF8);
        Assert.Contains("Selector=\"TitleBar\"", appXaml);
        Assert.Contains("Selector=\"CaptionButtons\"", appXaml);

        // 3. Every <Window> XAML across MainWindow + all 41 Dialogs must enforce square corners & zero duplicate chrome
        string[] xamlFiles = Directory.GetFiles(Path.Combine(projectRoot, "Views"), "*.axaml", SearchOption.AllDirectories);
        int windowCount = 0;
        var rxWindow = new System.Text.RegularExpressions.Regex(@"<Window\b[^>]*>", System.Text.RegularExpressions.RegexOptions.Singleline);
        var rxRes = new System.Text.RegularExpressions.Regex(@"<Window\.(?:Resources|Styles)>.*?</Window\.(?:Resources|Styles)>", System.Text.RegularExpressions.RegexOptions.Singleline);
        var rxBorder = new System.Text.RegularExpressions.Regex(@"<Border\b[^>]*>", System.Text.RegularExpressions.RegexOptions.Singleline);

        foreach (string path in xamlFiles)
        {
            string raw = File.ReadAllText(path, Encoding.UTF8);
            if (!raw.TrimStart().StartsWith("<Window", StringComparison.Ordinal)) continue;
            windowCount++;
            string fileName = Path.GetFileName(path);

            var wm = rxWindow.Match(raw);
            Assert.True(wm.Success, $"Missing <Window> header in {fileName}");
            string hdr = wm.Value;

            string codeBehindPath = path + ".cs";
            Assert.True(File.Exists(codeBehindPath), $"Missing code-behind for {fileName}");
            string csRaw = File.ReadAllText(codeBehindPath, Encoding.UTF8);
            bool wiresUnifiedChrome =
                csRaw.Contains("DialogWindowHelper.ConfigureModalWindow(", StringComparison.Ordinal) ||
                csRaw.Contains("WindowsDwmHelper.AttachSquareChrome(", StringComparison.Ordinal);
            Assert.True(wiresUnifiedChrome, $"Window {fileName} must wire DialogWindowHelper.ConfigureModalWindow or WindowsDwmHelper.AttachSquareChrome");

            if (string.Equals(fileName, "FullscreenImagePreviewDialog.axaml", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Contains("SystemDecorations=\"None\"", hdr);
                continue;
            }

            Assert.Contains("ExtendClientAreaToDecorationsHint=\"True\"", hdr);
            Assert.Contains("ExtendClientAreaChromeHints=\"NoChrome\"", hdr);
            Assert.Contains("ExtendClientAreaTitleBarHeightHint=\"-1\"", hdr);
            Assert.Contains("SystemDecorations=\"BorderOnly\"", hdr);

            string body = rxRes.Replace(raw, string.Empty);
            var wmBody = rxWindow.Match(body);
            string after = body[wmBody.Index..][(wmBody.Length)..];
            var bm = rxBorder.Match(after);
            Assert.True(bm.Success, $"Missing outer root <Border> in {fileName}");
            Assert.Contains("CornerRadius=\"0\"", bm.Value);
        }

        Assert.True(windowCount >= 42, $"Expected at least 42 <Window> XAML files, found {windowCount}");

        // App.axaml must replace TitleBar & CaptionButtons templates so LocalValue overrides never draw duplicate buttons
        Assert.Contains("<Style Selector=\"TitleBar\">", appXaml);
        Assert.Contains("x:Name=\"PART_CaptionButtons\"", appXaml);
        Assert.Contains("<Style Selector=\"CaptionButtons\">", appXaml);
        Assert.Contains("<ControlTemplate />", appXaml);

        // WindowsDwmHelper must NEVER cache-skip DWMWCP_DONOTROUND and must cleanly release handles by captured IntPtr
        var dwmCalls = new List<(IntPtr Hwnd, int Attr, int Value)>();
        try
        {
            WindowsDwmHelper.ResetForTests();
            WindowsDwmHelper.DwmAttributeWriter = (hwnd, attr, val) =>
            {
                dwmCalls.Add((hwnd, attr, val));
                return 0;
            };
            IntPtr fakeHwnd = new IntPtr(0x123456);
            WindowsDwmHelper.ApplySquareChromeToHandle(fakeHwnd, isDark: true);
            WindowsDwmHelper.ApplySquareChromeToHandle(fakeHwnd, isDark: true); // repeated call with same dark state
            Assert.Equal(1, dwmCalls.Count(c => c.Attr == WindowsDwmHelper.DwmwaUseImmersiveDarkMode));
            Assert.Equal(2, dwmCalls.Count(c => c.Attr == WindowsDwmHelper.DwmwaWindowCornerPreference && c.Value == WindowsDwmHelper.DwmwcpDoNotRound));
            Assert.True(WindowsDwmHelper.HasCachedDarkState(fakeHwnd));

            WindowsDwmHelper.ReleaseHandle(fakeHwnd);
            Assert.False(WindowsDwmHelper.HasCachedDarkState(fakeHwnd));

            WindowsDwmHelper.ApplySquareChromeToHandle(fakeHwnd, isDark: true); // reused HWND after close must re-apply dark attribute
            Assert.Equal(2, dwmCalls.Count(c => c.Attr == WindowsDwmHelper.DwmwaUseImmersiveDarkMode));
        }
        finally
        {
            WindowsDwmHelper.ResetForTests();
        }
    }

    [Fact]
    public async Task CloudEndpoints_Zero404_MemosModerationAndOnlineLocalFavorites_WorkEndToEnd()
    {
        var store = new DesktopConfigStore(_tempDir);
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey,
            LocalDirectVrcApi = false
        };

        var requestedCloudPaths = new List<string>();
        var recordedVrcRequests = new List<(string Method, string Url, string Body)>();
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string pathAndQuery = req.RequestUri!.PathAndQuery;
            requestedCloudPaths.Add($"{req.Method.Method} {pathAndQuery}");

            // Hard fail on any legacy 404 routes
            if (req.Method == HttpMethod.Get &&
                (pathAndQuery.StartsWith("/api/favorites", StringComparison.OrdinalIgnoreCase) ||
                 pathAndQuery.StartsWith("/api/memos", StringComparison.OrdinalIgnoreCase) ||
                 pathAndQuery.StartsWith("/api/moderation", StringComparison.OrdinalIgnoreCase) ||
                 pathAndQuery.Contains("/api/screenshots/", StringComparison.OrdinalIgnoreCase)))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"ok\":false,\"error\":\"Not Found\"}", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Delete && pathAndQuery.StartsWith("/api/favorites?", StringComparison.OrdinalIgnoreCase))
            {
                return JsonOk(new { ok = true });
            }

            if (pathAndQuery.StartsWith("/api/screenshots?", StringComparison.OrdinalIgnoreCase))
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        new { id = "scr_001", world_name = "星光剧场", local_filename = "pic1.png", created_at = "2026-11-30T05:00:00Z" }
                    }
                });
            }

            if (pathAndQuery == "/api/bootstrap?part=memos")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        part = "memos",
                        memos = new[] { new { user_id = "usr_memo_1", memo = "云端备注内容" } },
                        worldMemos = Array.Empty<object>(),
                        avatarMemos = Array.Empty<object>(),
                        notes = Array.Empty<object>()
                    }
                });
            }

            if (pathAndQuery == "/api/bootstrap?part=profiles")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        part = "profiles",
                        moderations = new[]
                        {
                            new { user_id = "usr_blk_1", display_name = "被屏蔽玩家", block = 1, mute = 0, updated_at = "2026-11-29T10:00:00Z" },
                            new { user_id = "usr_mut_1", display_name = "被静音玩家", block = 0, mute = 1, updated_at = "2026-11-29T11:00:00Z" }
                        },
                        userProfiles = Array.Empty<object>()
                    }
                });
            }

            if (pathAndQuery == "/api/bootstrap?part=favorites")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        part = "favorites",
                        favoriteFriends = new[] { new { id = 1, user_id = "usr_loc_1", group_name = "本地密友" } },
                        favoriteWorlds = new[] { new { id = 2, world_id = "wrld_loc_1", group_name = "本地常去" } },
                        favoriteAvatars = new[] { new { id = 3, avatar_id = "avtr_loc_1", group_name = "本地模型" } }
                    }
                });
            }

            if (pathAndQuery == "/api/vrc/execute")
            {
                string bodyText = await req.Content!.ReadAsStringAsync();
                JObject body = JObject.Parse(bodyText);
                string url = body["url"]?.Value<string>() ?? string.Empty;
                string method = body["method"]?.Value<string>() ?? "GET";
                string innerBody = body["body"]?.Value<string>() ?? string.Empty;
                recordedVrcRequests.Add((method, url, innerBody));

                if (url.Contains("/auth/user/playermoderations"))
                {
                    var mods = new[]
                    {
                        new { targetUserId = "usr_blk_1", targetDisplayName = "被屏蔽玩家实时", sourceUserId = "usr_me", sourceDisplayName = "我", type = "block", created = "2026-11-30T01:00:00Z" },
                        new { targetUserId = "usr_hide_1", targetDisplayName = "隐藏模型玩家", sourceUserId = "usr_me", sourceDisplayName = "我", type = "hideAvatar", created = "2026-11-30T02:00:00Z" }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(mods) } });
                }

                if (url.Contains("/auth/user/favoritelimits"))
                {
                    var lim = new
                    {
                        maxFavoriteGroups = new { friend = 3, world = 4, vrcPlusWorld = 4, avatar = 6 },
                        maxFavoritesPerGroup = new { friend = 150, world = 100, vrcPlusWorld = 100, avatar = 50 }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(lim) } });
                }

                if (url.Contains("/favorite/groups"))
                {
                    var groups = new[]
                    {
                        new { id = "fvgrp_1", name = "group_0", displayName = "特别关注", type = "friend", visibility = "private" },
                        new { id = "fvgrp_2", name = "worlds1", displayName = "睡觉世界", type = "world", visibility = "friends" },
                        new { id = "fvgrp_3", name = "vrcPlusWorlds1", displayName = "会员收藏世界", type = "vrcPlusWorld", visibility = "public" },
                        new { id = "fvgrp_4", name = "avatars1", displayName = "常用模型", type = "avatar", visibility = "private" }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(groups) } });
                }

                if (url.EndsWith("/favorites", StringComparison.Ordinal) && method == "POST")
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "{\"id\":\"fvrt_vrcp_new\"}" } });
                }

                // Unified `GET favorites?n=100&offset=0` (no `type=` param) returns all 4 VRChat favorite categories
                if (url.Contains("/api/1/favorites?n=100&offset=0", StringComparison.Ordinal) && !url.Contains("type=", StringComparison.Ordinal))
                {
                    var rows = new object[]
                    {
                        new { id = "fvrt_f1", favoriteId = "usr_fav_1", type = "friend", tags = new[] { "group_0" } },
                        new { id = "fvrt_w1", favoriteId = "wrld_fav_1", type = "world", tags = new[] { "worlds1" } },
                        new { id = "fvrt_vp1", favoriteId = "wrld_vrcp_1", type = "vrcPlusWorld", tags = new[] { "vrcPlusWorlds1" } },
                        new { id = "fvrt_a1", favoriteId = "avtr_fav_1", type = "avatar", tags = new[] { "avatars1" } }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(rows) } });
                }

                if (url.Contains("/worlds/favorites"))
                {
                    var rows = new object[]
                    {
                        new { id = "???", name = "???", favoriteId = "fvrt_broken", favoriteGroup = "worlds1" }, // placeholder MUST be filtered!
                        new { id = "wrld_fav_1", name = "星夜小屋", authorName = "作者甲", occupants = 18, favoriteId = "fvrt_w1", favoriteGroup = "worlds1", thumbnailImageUrl = "https://api.vrchat.cloud/api/1/file/file_w1/1/file" },
                        new { id = "wrld_vrcp_1", name = "会员秘密基地", authorName = "作者丙", occupants = 5, favoriteId = "fvrt_vp1", favoriteGroup = "vrcPlusWorlds1" }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(rows) } });
                }

                if (url.Contains("/avatars/favorites?tag=avatars1", StringComparison.Ordinal))
                {
                    // Real VRChat `/avatars/favorites` response does NOT carry `favoriteGroup` or `favoriteId`!
                    var rows = new object[]
                    {
                        new { id = "avtr_hidden_1", name = "隐藏模型", releaseStatus = "hidden" },
                        new { id = "avtr_fav_1", name = "白雪喵模型", authorName = "作者乙", releaseStatus = "public", thumbnailImageUrl = "https://api.vrchat.cloud/api/1/file/file_a1/1/file" }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(rows) } });
                }

                if (url.Contains("/avatars/favorites?tag=", StringComparison.Ordinal))
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
                }
            }

            return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        // 1. Memos via /api/bootstrap?part=memos
        var memos = await client.FetchUserMemosAsync(cfg);
        Assert.Equal("云端备注内容", memos["usr_memo_1"]);

        // 2. Moderations merged from live playermoderations + /api/bootstrap?part=profiles without duplicate block
        var modsList = await client.FetchModerationListAsync(cfg, "usr_me");
        Assert.Equal(3, modsList.Count);
        Assert.Contains(modsList, m => m.TargetUserId == "usr_blk_1" && m.Type == "block" && m.TargetDisplayName == "被屏蔽玩家实时");
        Assert.Contains(modsList, m => m.TargetUserId == "usr_mut_1" && m.Type == "mute");
        Assert.Contains(modsList, m => m.TargetUserId == "usr_hide_1" && m.Type == "hideAvatar");

        // 3. Local cloud favorites via /api/bootstrap?part=favorites + real cloud group DELETE
        var localBundle = await client.FetchCloudLocalFavoritesAsync(cfg);
        Assert.True(localBundle.CloudLoadSucceeded);
        Assert.Single(localBundle.Friends);
        Assert.Equal("本地密友", localBundle.Friends[0].GroupName);
        Assert.Single(localBundle.Worlds);
        Assert.Single(localBundle.Avatars);

        var (delGrpOk, _) = await client.DeleteCloudLocalFavoriteGroupAsync(cfg, "friend", "本地密友");
        Assert.True(delGrpOk);
        Assert.Contains(requestedCloudPaths, p => p.StartsWith("DELETE /api/favorites?kind=friend&groupName=", StringComparison.Ordinal));

        // 4. Cloud screenshots proxy URL must use real `/api/media/screenshots/{id}` (never dead `/api/screenshots/{id}/image`)
        var shots = await client.FetchCloudScreenshotsAsync(cfg);
        var shot = Assert.Single(shots);
        Assert.Equal("https://cloud.example.test/api/media/screenshots/scr_001", shot.ImageUrl);

        // 5. Online VRChat favorites groups (incl. custom display names, empty slots, vrcPlusWorlds1..4) + items + placeholder/hidden filtering
        var onlineBundle = await client.FetchOnlineFavoritesBundleAsync(cfg);
        Assert.True(onlineBundle.OnlineLoadSucceeded);
        Assert.Contains(onlineBundle.Groups, g => g.Category == "friend" && g.GroupName == "group_0" && g.DisplayName == "特别关注" && g.Capacity == 150);
        Assert.Contains(onlineBundle.Groups, g => g.Category == "friend" && g.GroupName == "group_1"); // empty slot preserved
        Assert.Contains(onlineBundle.Groups, g => g.Category == "world" && g.GroupName == "worlds1" && g.DisplayName == "睡觉世界" && g.VisibilityLabel == "仅好友可见");
        Assert.Contains(onlineBundle.Groups, g => g.Category == "world" && g.GroupName == "vrcPlusWorlds1" && g.DisplayName == "会员收藏世界" && g.VisibilityLabel == "公开" && g.RawType == "vrcPlusWorld");
        Assert.Contains(onlineBundle.Groups, g => g.Category == "world" && g.GroupName == "vrcPlusWorlds4" && g.RawType == "vrcPlusWorld");
        Assert.Contains(onlineBundle.Groups, g => g.Category == "avatar" && g.GroupName == "avatars1" && g.DisplayName == "常用模型" && g.Capacity == 50);
        Assert.Contains(onlineBundle.Items, i => i.Category == "friend" && i.TargetId == "usr_fav_1" && i.GroupName == "group_0" && i.Id == "fvrt_f1");
        Assert.Contains(onlineBundle.Items, i => i.Category == "world" && i.TargetId == "wrld_fav_1" && i.Name == "星夜小屋" && i.OnlineCount == 18);
        Assert.Contains(onlineBundle.Items, i => i.Category == "world" && i.TargetId == "wrld_vrcp_1" && i.GroupName == "vrcPlusWorlds1" && i.Name == "会员秘密基地");
        Assert.DoesNotContain(onlineBundle.Items, i => i.TargetId == "???");
        Assert.Contains(onlineBundle.Items, i => i.Category == "avatar" && i.TargetId == "avtr_fav_1" && i.GroupName == "avatars1" && i.Id == "fvrt_a1" && i.Name == "白雪喵模型");
        Assert.DoesNotContain(onlineBundle.Items, i => i.TargetId == "avtr_hidden_1");

        // 6. AddOnlineFavoriteAsync automatically sends type="vrcPlusWorld" for vrcPlusWorlds* groups
        var (addVrcpOk, _, addVrcpId) = await client.AddOnlineFavoriteAsync(cfg, "world", "wrld_vrcp_2", "vrcPlusWorlds1");
        Assert.True(addVrcpOk);
        Assert.Equal("fvrt_vrcp_new", addVrcpId);
        Assert.Contains(recordedVrcRequests, r => r.Method == "POST" && r.Url.EndsWith("/favorites") && r.Body.Contains("\"type\":\"vrcPlusWorld\""));

        // Ensure zero legacy 404 endpoints were ever hit
        Assert.DoesNotContain(requestedCloudPaths, p => p.StartsWith("GET /api/favorites", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(requestedCloudPaths, p => p.StartsWith("GET /api/memos", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(requestedCloudPaths, p => p.StartsWith("GET /api/moderation", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(requestedCloudPaths, p => p.Contains("/api/screenshots/scr_001/image", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FeedParity_PageSize20_CursorPagination_RichFields_AndRssNeverDumps80()
    {
        // 1. Default page size 20 & Clone normalization
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey
        };
        Assert.Equal(20, cfg.FeedTablePageSize);
        cfg.FeedTablePageSize = 80; // invalid value must clamp back to 20 on Clone
        Assert.Equal(20, cfg.Clone().FeedTablePageSize);
        cfg.FeedTablePageSize = 50;
        Assert.Equal(50, cfg.Clone().FeedTablePageSize);

        // 2. Cloud POST /api/feed/query & GET /api/feed/search contract + rich ParseFeedRow fields
        JObject? lastQueryBody = null;
        string? lastSearchUri = null;
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string pq = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && pq == "/api/feed/query")
            {
                using (var sr = new StringReader(await req.Content!.ReadAsStringAsync()))
                using (var jr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None })
                {
                    lastQueryBody = JObject.Load(jr);
                }
                var rows = new object[]
                {
                    new
                    {
                        rowId = 101,
                        created_at = "2026-11-30T08:00:00.000Z",
                        type = "GPS",
                        userId = "usr_1",
                        displayName = "异瞳白雪喵",
                        location = "wrld_new:12345~region(jp)",
                        worldName = "星光大厅",
                        previousLocation = "wrld_old:67890~private",
                        time = 754000,
                        groupName = "星光群"
                    },
                    new
                    {
                        rowId = 102,
                        created_at = "2026-11-30T07:55:00.000Z",
                        type = "Status",
                        userId = "usr_2",
                        displayName = "好友二",
                        status = "busy",
                        previousStatus = "active",
                        statusDescription = "挂机中",
                        previousStatusDescription = "挂机中"
                    },
                    new
                    {
                        rowId = 103,
                        created_at = "2026-11-30T07:50:00.000Z",
                        type = "Bio",
                        userId = "usr_3",
                        displayName = "好友三",
                        bio = "新简介",
                        previousBio = "旧简介",
                        bioLinks = new[] { "https://vrchat.com" }
                    }
                };
                return JsonOk(new { ok = true, data = rows });
            }
            if (req.Method == HttpMethod.Get && pq.StartsWith("/api/feed/search", StringComparison.Ordinal))
            {
                lastSearchUri = pq;
                return JsonOk(new { ok = true, data = Array.Empty<object>() });
            }
            return JsonOk(new { ok = true, data = Array.Empty<object>() });
        });

        var store = new DesktopConfigStore(_tempDir);
        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        var page = await client.FetchCloudFeedPageAsync(cfg, new FeedQueryRequest
        {
            Types = new[] { "GPS", "Status" },
            VipList = new[] { "usr_1", "usr_2" },
            Limit = 21,
            DateFrom = "2026-11-01T00:00:00Z",
            DateTo = "2026-11-30T23:59:59Z",
            BeforeCreatedAt = "2026-11-30T09:00:00Z",
            BeforeInclusive = true
        });

        Assert.NotNull(lastQueryBody);
        Assert.Equal(21, lastQueryBody!["limit"]!.Value<int>());
        Assert.Equal(new[] { "GPS", "Status" }, lastQueryBody["types"]!.Values<string>().ToArray());
        Assert.Equal(new[] { "usr_1", "usr_2" }, lastQueryBody["vipList"]!.Values<string>().ToArray());
        Assert.Equal("2026-11-30T09:00:00Z", lastQueryBody["beforeCreatedAt"]!.Value<string>());
        Assert.True(lastQueryBody["beforeInclusive"]!.Value<bool>());

        Assert.Equal(3, page.Count);
        Assert.Equal("wrld_old:67890~private", page[0].PreviousLocation);
        Assert.Equal("12分 34秒", page[0].DurationText);
        Assert.Equal("星光群", page[0].GroupName);
        Assert.True(page[0].CanOpenLocation);
        Assert.True(page[1].IsStatusOnlyDotChange);
        Assert.Equal("#2ED319", page[1].PreviousStatusColorHex);
        Assert.Equal("#C80928", page[1].StatusColorHex);
        Assert.Contains("旧简介", page[2].BioDiffText);
        Assert.Contains("新简介", page[2].BioDiffText);
        Assert.Single(page[2].BioLinks);
        Assert.True(Batch1ImageProcessor.MatchesFeedSearchLocal(page[0], "usr_1"));
        Assert.True(Batch1ImageProcessor.MatchesFeedSearchLocal(page[0], "星光群"));
        Assert.True(Batch1ImageProcessor.MatchesFeedSearchLocal(page[2], "https://vrchat.com"));
        Assert.True(Batch1ImageProcessor.MatchesFeedSearchLocal(page[2], "旧简介"));

        // Bio links diff computes removed (-) and added (+) entries cleanly
        page[2].PreviousBioLinks = new List<string> { "https://old.example.com" };
        var linkDiff = page[2].BioLinkDiffItems;
        Assert.Equal(2, linkDiff.Count);
        Assert.Contains(linkDiff, d => d.IsRemoved && d.Url == "https://old.example.com" && d.Prefix == "- ");
        Assert.Contains(linkDiff, d => !d.IsRemoved && d.Url == "https://vrchat.com" && d.Prefix == "+ ");

        // BuildFeedDateIsoBound must produce JS-compatible `.fffZ` UTC timestamps (no `.9990000+00:00`)
        string isoEnd = Batch1ImageProcessor.BuildFeedDateIsoBound("2026-11-30", isEndOfDay: true);
        Assert.EndsWith("Z", isoEnd, StringComparison.Ordinal);
        Assert.DoesNotContain("+00:00", isoEnd, StringComparison.Ordinal);
        Assert.Equal(string.Empty, Batch1ImageProcessor.BuildFeedDateIsoBound("not-a-date", isEndOfDay: false));

        await client.FetchCloudFeedPageAsync(cfg, new FeedQueryRequest { Search = "星光", Types = new[] { "GPS" }, Limit = 50 });
        Assert.NotNull(lastSearchUri);
        Assert.Contains("q=%E6%98%9F%E5%85%89", lastSearchUri!);
        Assert.Contains("types=GPS", lastSearchUri!);

        // 3. Dedup key & oldest cursor helpers match Web `src/stores/feed.js`
        Assert.Equal("GPS|2026-11-30T08:00:00.000Z|usr_1|wrld_new:12345~region(jp)", Batch1ImageProcessor.BuildFeedRowDedupKey(page[0]));
        var (oldest, sameCount) = Batch1ImageProcessor.GetOldestFeedCreatedAtCursor(page);
        Assert.Equal("2026-11-30T07:50:00.000Z", oldest);
        Assert.Equal(1, sameCount);

        // 4. RSS snapshot with 80 items MUST be capped to pageSize=20 on initial merge AND after cloud-loaded empty table (NEVER dump 80!)
        var rss80 = Enumerable.Range(0, 80).Select(i => new FeedEntryItem
        {
            Id = 1000 + i,
            CreatedAt = DateTimeOffset.Parse("2026-11-30T10:00:00Z").AddMinutes(-i).ToString("O"),
            Type = "Online",
            UserId = $"usr_{i}",
            DisplayName = $"好友{i}",
            Location = "private"
        }).ToList();

        var (coldRows, coldHasMore, coldChanged) = Batch1ImageProcessor.MergeRecentFeedRows(
            Array.Empty<FeedEntryItem>(),
            rss80,
            rawPageSize: 20,
            alreadyLoadedFromCloud: false);
        Assert.True(coldChanged);
        Assert.Equal(20, coldRows.Count);
        Assert.True(coldHasMore);

        var (postEmptyRows, postEmptyHasMore, postEmptyChanged) = Batch1ImageProcessor.MergeRecentFeedRows(
            Array.Empty<FeedEntryItem>(),
            rss80,
            rawPageSize: 20,
            alreadyLoadedFromCloud: true);
        Assert.True(postEmptyChanged);
        Assert.Equal(20, postEmptyRows.Count);
        Assert.True(postEmptyHasMore);

        // Unexpanded first page + newer RSS burst stays capped at 20 with HasMore = true
        var rssTick = new List<FeedEntryItem>
        {
            new() { Id = 2001, CreatedAt = "2026-11-30T10:05:00.0000000+00:00", Type = "Online", UserId = "usr_new", DisplayName = "新上线好友", Location = "private" }
        };
        rssTick.AddRange(rss80.Take(10));
        var (unexpandedRows, trimmedHasMore, incChanged) = Batch1ImageProcessor.MergeRecentFeedRows(
            coldRows,
            rssTick,
            rawPageSize: 20,
            alreadyLoadedFromCloud: true,
            historyExpanded: false);
        Assert.True(incChanged);
        Assert.Equal(20, unexpandedRows.Count);
        Assert.True(trimmedHasMore);
        Assert.Equal("usr_new", unexpandedRows[0].UserId);

        // Once user expanded history, prepending a new item keeps all previously loaded rows
        var (expandedRows, _, expChanged) = Batch1ImageProcessor.MergeRecentFeedRows(
            coldRows,
            rssTick,
            rawPageSize: 20,
            alreadyLoadedFromCloud: true,
            historyExpanded: true);
        Assert.True(expChanged);
        Assert.Equal(21, expandedRows.Count);
        Assert.Equal("usr_new", expandedRows[0].UserId);
    }

    [Fact]
    public async Task InventoryBundles_FiltersOfficialBuggyTemplate_AndDetectsUnredeemableErrors()
    {
        var store = new DesktopConfigStore(_tempDir);
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey,
            LocalDirectVrcApi = false,
            IgnoredInventoryBundleIdsJson = "{\"usr_1\":[\"inv_persisted\",\"invt_persisted_tpl\"],\"usr_2\":[\"inv_valid_1\"]}"
        };
        Assert.Equal(cfg.IgnoredInventoryBundleIdsJson, cfg.Clone().IgnoredInventoryBundleIdsJson);

        bool simulateInventoryError = false;
        var consumeRequests = new List<(string Method, string Url)>();
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.PathAndQuery == "/api/vrc/execute")
            {
                var body = JObject.Parse(await req.Content!.ReadAsStringAsync());
                string url = body["url"]?.Value<string>() ?? string.Empty;
                string method = body["method"]?.Value<string>() ?? "GET";
                if (url.Contains("/consume", StringComparison.Ordinal))
                {
                    consumeRequests.Add((method, url));
                    return JsonOk(new { ok = true, data = new { status = 200, data = "{}" } });
                }
                if (url.Contains("inventory?"))
                {
                    if (simulateInventoryError)
                    {
                        return JsonOk(new { ok = true, data = new { status = 503, data = "{\"error\":{\"message\":\"Service Unavailable\"}}" } });
                    }
                    var items = new object[]
                    {
                        // Official Web blacklist: October Open Beta Content Drop
                        new { id = "inv_buggy_oct", templateId = "invt_08e50f24-8807-4ec2-a0f9-9e008371280b", name = "October Open Beta Content Drop", description = "Reference Cube Warp Effect" },
                        // Already consumed / archived
                        new { id = "inv_consumed", templateId = "invt_ok_1", name = "已开启包", consumed = true },
                        new { id = "inv_archived", templateId = "invt_ok_2", name = "已归档包", archived = true },
                        // Persisted ignored bundle by instance ID
                        new { id = "inv_persisted", templateId = "invt_ok_3", name = "已忽略坏包" },
                        // Persisted ignored bundle by template ID
                        new { id = "inv_persisted_by_tpl", templateId = "invt_persisted_tpl", name = "已忽略坏模板包" },
                        // Legitimate unopened bundle (ignored for usr_2 only, MUST remain visible for usr_1)
                        new { id = "inv_valid_1", templateId = "invt_real_gift", name = "新年限定礼包", description = "包含贴纸与挂件", imageId = "file_bundle_1" }
                    };
                    return JsonOk(new { ok = true, data = new { status = 200, data = JsonConvert.SerializeObject(new { data = items }) } });
                }
            }
            return JsonOk(new { ok = true, data = new { status = 200, data = "[]" } });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        var ignoredUsr1 = Batch1ImageProcessor.ParseIgnoredFreeStoreListingIds(cfg.IgnoredInventoryBundleIdsJson, "usr_1");
        var (okFetch, errFetch, bundles) = await client.FetchUnopenedInventoryBundlesDetailedAsync(cfg, ignoredIds: ignoredUsr1);
        Assert.True(okFetch);
        Assert.Equal(string.Empty, errFetch);
        Assert.Single(bundles);
        Assert.Equal("inv_valid_1", bundles[0].InventoryId);
        Assert.Equal("invt_real_gift", bundles[0].TemplateId);
        Assert.Contains("file_bundle_1", bundles[0].ImageUrl);

        // Cross-account isolation: usr_2 has inv_valid_1 ignored but sees inv_persisted & inv_persisted_by_tpl
        var ignoredUsr2 = Batch1ImageProcessor.ParseIgnoredFreeStoreListingIds(cfg.IgnoredInventoryBundleIdsJson, "usr_2");
        var bundlesUsr2 = await client.FetchUnopenedInventoryBundlesAsync(cfg, ignoredIds: ignoredUsr2);
        Assert.Equal(2, bundlesUsr2.Count);
        Assert.DoesNotContain(bundlesUsr2, b => b.InventoryId == "inv_valid_1");

        // HTTP 503 must propagate as Ok=false with error message (never masquerade as empty inventory)
        simulateInventoryError = true;
        var (errOk, errMsg, errItems) = await client.FetchUnopenedInventoryBundlesDetailedAsync(cfg, ignoredIds: ignoredUsr1);
        Assert.False(errOk);
        Assert.False(string.IsNullOrWhiteSpace(errMsg));
        Assert.Empty(errItems);

        // Consume endpoint must hit PUT inventory/{id}/consume
        var (consumeOk, _) = await client.ConsumeInventoryBundleAsync(cfg, "inv_valid_1");
        Assert.True(consumeOk);
        Assert.Contains(consumeRequests, r => r.Method == "PUT" && r.Url.EndsWith("inventory/inv_valid_1/consume", StringComparison.Ordinal));

        // Template-level vs instance-level unredeemable error separation
        Assert.True(Batch1ImageProcessor.IsIgnoredInventoryBundleTemplate("invt_08e50f24-8807-4ec2-a0f9-9e008371280b"));
        Assert.False(Batch1ImageProcessor.IsIgnoredInventoryBundleTemplate("invt_real_gift"));
        Assert.True(Batch1ImageProcessor.IsUnredeemableBundleTemplateError("No inventoryItems created (HTTP 400)"));
        Assert.False(Batch1ImageProcessor.IsUnredeemableBundleTemplateError("Bundle already consumed"));
        Assert.True(Batch1ImageProcessor.IsAlreadyConsumedBundleError("Bundle already consumed"));
        Assert.False(Batch1ImageProcessor.IsAlreadyConsumedBundleError("No inventoryItems created (HTTP 400)"));
        Assert.False(Batch1ImageProcessor.IsUnredeemableInventoryBundleError("HTTP 503 Service Unavailable"));
    }

    [Fact]
    public void WebParity_PaginationTokens_AutoFillRowHeight_AndFeedCarryoverFixes()
    {
        // 1. Reka-UI / Web DataTableLayout pagination token generation (siblingCount=1, showEdges=true)
        var t1 = Batch1ImageProcessor.BuildPaginationPageTokens(1, 1);
        Assert.Single(t1);
        Assert.Equal(1, t1[0].PageNumber);
        Assert.True(t1[0].IsCurrent);

        var t5 = Batch1ImageProcessor.BuildPaginationPageTokens(3, 5);
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, t5.Select(x => x.Label).ToArray());
        Assert.True(t5[2].IsCurrent);

        var tStart = Batch1ImageProcessor.BuildPaginationPageTokens(2, 20);
        Assert.Equal(new[] { "1", "2", "3", "4", "5", "…", "20" }, tStart.Select(x => x.Label).ToArray());

        var tMid = Batch1ImageProcessor.BuildPaginationPageTokens(10, 20);
        Assert.Equal(new[] { "1", "…", "9", "10", "11", "…", "20" }, tMid.Select(x => x.Label).ToArray());
        Assert.True(tMid.Single(x => x.PageNumber == 10).IsCurrent);

        var tEnd = Batch1ImageProcessor.BuildPaginationPageTokens(19, 20);
        Assert.Equal(new[] { "1", "…", "16", "17", "18", "19", "20" }, tEnd.Select(x => x.Label).ToArray());

        // 2. Auto-fill viewport row height (aligned 1:1 with DesktopThemeManager: compact < comfortable [default] < standard)
        var compactSmall = Batch1ImageProcessor.ComputeAutoFillTableMetrics(680, 20, "compact");
        Assert.Equal(30, compactSmall.HeaderHeight);
        Assert.InRange(compactSmall.RowHeight, 30, 32);

        var comfortableDefault = Batch1ImageProcessor.ComputeAutoFillTableMetrics(708, 20, "comfortable");
        Assert.Equal(34, comfortableDefault.HeaderHeight);
        Assert.True(2 + comfortableDefault.HeaderHeight + 20 * (comfortableDefault.RowHeight + 1) <= 708);

        var standardUltraTall = Batch1ImageProcessor.ComputeAutoFillTableMetrics(2200, 20, "standard");
        Assert.Equal(38, standardUltraTall.HeaderHeight);
        Assert.Equal(76, standardUltraTall.RowHeight); // capped at max 76px
        Assert.Equal(14.5, standardUltraTall.CellFontSize);

        // 3. Single-digit date parsing carryover fix (yyyy-M-d / yyyy/M/d)
        string singleStart = Batch1ImageProcessor.BuildFeedDateIsoBound("2026-5-3", isEndOfDay: false);
        string singleEnd = Batch1ImageProcessor.BuildFeedDateIsoBound("2026/5/3", isEndOfDay: true);
        Assert.EndsWith("Z", singleStart, StringComparison.Ordinal);
        Assert.EndsWith("Z", singleEnd, StringComparison.Ordinal);
        Assert.True(string.CompareOrdinal(singleStart, singleEnd) < 0);

        // 4. Search-mode RSS merge must NOT truncate >20 existing search results
        var existingSearchRows = Enumerable.Range(1, 35)
            .Select(i => new FeedEntryItem
            {
                Id = i,
                Type = "Online",
                UserId = $"usr_{i:00}",
                DisplayName = $"Alice_{i:00}",
                CreatedAt = $"2026-11-30T08:{(60 - i):00}:00.000Z"
            })
            .ToList();
        var incomingTick = new List<FeedEntryItem>
        {
            new() { Id = 999, Type = "Online", UserId = "usr_new", DisplayName = "Alice_New", CreatedAt = "2026-11-30T09:30:00.000Z" }
        };
        var (preserved, _, changed) = Batch1ImageProcessor.MergeRecentFeedRows(
            existingSearchRows,
            incomingTick,
            rawPageSize: 20,
            alreadyLoadedFromCloud: true,
            historyExpanded: false,
            preserveExistingAbovePageSize: true);
        Assert.True(changed);
        Assert.Equal(36, preserved.Count);
        Assert.Equal("usr_new", preserved[0].UserId);
    }

    [Fact]
    public async Task WebParity_HistoryDateNavigator_Controller_And_CloudHistoryDatesApi()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "history-dates"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey
        };

        var requestedQueries = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            requestedQueries.Add(req.RequestUri!.PathAndQuery);
            if (req.RequestUri.AbsolutePath == "/api/history/dates")
            {
                if (req.RequestUri.Query.Contains("month=2026-10", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            scope = "feed",
                            activeMonth = "2026-10",
                            days = new[] { "2026-10-12", "2026-10-29" }
                        }
                    }));
                }
                return Task.FromResult(JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        scope = "feed",
                        months = new[]
                        {
                            new { month = "2026-11", approxRows = 120 },
                            new { month = "2026-10", approxRows = 45 }
                        },
                        minMonth = "2026-10",
                        maxMonth = "2026-11",
                        activeMonth = "2026-11",
                        days = new[] { "2026-11-28", "2026-11-30" },
                        latestDay = "2026-11-30",
                        earliestDay = "2026-10-12"
                    }
                }));
            }
            return Task.FromResult(JsonOk(new { ok = true, data = new { } }));
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        var selectionLog = new List<(string Mode, string Value, string From, string To)>();
        var ctrl = new VRCX.Desktop.ViewModels.HistoryTablePaginationController(
            scope: "feed",
            fetchDatesAsync: (scope, tz, month, ct) => client.FetchHistoryDatesAsync(cfg, scope, tz, month, ct),
            onDateSelectionChangedAsync: (mode, val, from, to) =>
            {
                selectionLog.Add((mode, val, from, to));
                return Task.CompletedTask;
            });

        var initBounds = await ctrl.EnsureInitializedAsync();
        Assert.NotNull(initBounds);
        Assert.True(ctrl.ShowDateNavigator);
        Assert.Equal("day", ctrl.DateNavMode);
        Assert.Equal("2026-11-30", ctrl.SelectedDate);
        Assert.True(ctrl.CanGoOlder);
        Assert.False(ctrl.CanGoNewer);
        Assert.Equal(2, ctrl.RecordedMonths.Count);
        Assert.Contains(ctrl.CalendarDays, c => c.DateKey == "2026-11-30" && c.IsSelected && c.IsEnabled);
        Assert.Contains(ctrl.CalendarDays, c => c.DateKey == "2026-11-29" && !c.IsRecorded && !c.IsEnabled);

        // Older within same month: 2026-11-30 -> 2026-11-28
        await ctrl.GoOlderDateAsync();
        Assert.Equal("2026-11-28", ctrl.SelectedDate);
        Assert.True(ctrl.CanGoNewer);

        // Older across month boundary: 2026-11-28 -> fetches month=2026-10 -> selects 2026-10-29
        await ctrl.GoOlderDateAsync();
        Assert.Equal("2026-10-29", ctrl.SelectedDate);
        Assert.Equal("2026-10", ctrl.SelectedMonth);
        Assert.Contains(requestedQueries, q => q.Contains("month=2026-10", StringComparison.Ordinal));

        // Newer across month boundary: 2026-10-29 -> 2026-11-28
        await ctrl.GoNewerDateAsync();
        Assert.Equal("2026-11-28", ctrl.SelectedDate);

        // Switch to month mode, then all mode, then jump to latest
        await ctrl.SetDateNavModeAsync("month");
        Assert.True(ctrl.IsMonthMode);
        Assert.Equal("2026-11", ctrl.DisplayDateLabel);
        Assert.Single(ctrl.YearMonthGroups);

        await ctrl.SetDateNavModeAsync("all");
        Assert.True(ctrl.IsAllMode);
        Assert.Equal(string.Empty, ctrl.ActiveDateFromIso);
        Assert.Equal("全部日期", ctrl.DisplayDateLabel);

        await ctrl.JumpToLatestAsync();
        Assert.True(ctrl.IsDayMode);
        Assert.Equal("2026-11-30", ctrl.SelectedDate);
        Assert.NotEmpty(selectionLog);
    }

    [Fact]
    public void WebParity_GameLogSessions_Builder_AndTableDetailFormatting()
    {
        var locations = new List<Batch1ImageProcessor.GameLogLocationSegmentRaw>
        {
            new()
            {
                Id = 10,
                CreatedAt = "2026-11-29T10:00:00.000Z",
                Location = "wrld_star_rail:12345~private(usr_owner)~region(jp)",
                WorldId = "wrld_star_rail",
                WorldName = "崩铁小窝-愿此行，终抵群星 1.0.3-5",
                TimeMs = 4523000 // 1h 15m 23s
            }
        };

        var events = new List<Batch1ImageProcessor.GameLogSessionRawEvent>
        {
            // 6 players joining within 3 seconds at room start -> MUST aggregate into JoinGroup(6)
            new() { Type = "OnPlayerJoined", CreatedAt = "2026-11-29T10:00:01.000Z", DisplayName = "白いバラの夜", UserId = "usr_1", Location = locations[0].Location, IsFriend = true, IsFavorite = true },
            new() { Type = "OnPlayerJoined", CreatedAt = "2026-11-29T10:00:01.400Z", DisplayName = "露米娅 Lumia", UserId = "usr_2", Location = locations[0].Location, IsFriend = true },
            new() { Type = "OnPlayerJoined", CreatedAt = "2026-11-29T10:00:01.800Z", DisplayName = "玩家三", UserId = "usr_3", Location = locations[0].Location },
            new() { Type = "OnPlayerJoined", CreatedAt = "2026-11-29T10:00:02.200Z", DisplayName = "玩家四", UserId = "usr_4", Location = locations[0].Location },
            new() { Type = "OnPlayerJoined", CreatedAt = "2026-11-29T10:00:02.600Z", DisplayName = "玩家五", UserId = "usr_5", Location = locations[0].Location },
            new() { Type = "OnPlayerJoined", CreatedAt = "2026-11-29T10:00:03.000Z", DisplayName = "玩家六", UserId = "usr_6", Location = locations[0].Location },
            // Stale OnPlayerLeft for usr_1 within initial 5s join burst -> MUST be deduplicated/removed
            new() { Type = "OnPlayerLeft", CreatedAt = "2026-11-29T10:00:03.500Z", DisplayName = "白いバラの夜", UserId = "usr_1", Location = locations[0].Location },
            // Later single join
            new() { Type = "OnPlayerJoined", CreatedAt = "2026-11-29T10:05:00.000Z", DisplayName = "晚到好友", UserId = "usr_7", Location = locations[0].Location, IsFriend = true },
            // 3 consecutive identical VideoPlay events -> MUST collapse to PlayCount == 3
            new() { Type = "VideoPlay", CreatedAt = "2026-11-29T10:10:00.000Z", VideoName = "星穹铁道 OST", VideoUrl = "https://youtu.be/abc", DisplayName = "白いバラの夜", Location = locations[0].Location },
            new() { Type = "VideoPlay", CreatedAt = "2026-11-29T10:10:05.000Z", VideoName = "星穹铁道 OST", VideoUrl = "https://youtu.be/abc", DisplayName = "白いバラの夜", Location = locations[0].Location },
            new() { Type = "VideoPlay", CreatedAt = "2026-11-29T10:10:10.000Z", VideoName = "星穹铁道 OST", VideoUrl = "https://youtu.be/abc", DisplayName = "白いバラの夜", Location = locations[0].Location }
        };

        var segments = Batch1ImageProcessor.BuildGameLogSessions(locations, events, isGameRunning: false);
        Assert.Single(segments);
        GameLogSessionGroup seg = segments[0];
        Assert.Equal("崩铁小窝-愿此行，终抵群星 1.0.3-5", seg.WorldName);
        Assert.DoesNotContain("白いバラの夜", seg.LocationDisplayText);
        Assert.Equal("1小时 15分钟", seg.DurationText);
        Assert.Equal(7, seg.JoinCount);
        Assert.Equal(0, seg.LeaveCount); // 5s duplicate leave removed
        Assert.Equal(1, seg.VideoCount);

        // Events reversed newest-first: VideoPlay(x3), OnPlayerJoined(晚到好友), JoinGroup(6)
        Assert.Equal(3, seg.Events.Count);
        Assert.True(seg.Events[0].IsVideoPlay);
        Assert.Equal(3, seg.Events[0].PlayCount);
        Assert.Equal("×3", seg.Events[0].PlayCountBadgeText);
        Assert.True(seg.Events[1].IsSingleJoin);
        Assert.Equal("晚到好友", seg.Events[1].DisplayName);
        Assert.True(seg.Events[2].IsJoinGroup);
        Assert.Equal(6, seg.Events[2].Count);
        Assert.Equal(6, seg.Events[2].Members.Count);

        // Table detail formatting parity: OnPlayerJoined / OnPlayerLeft MUST have EMPTY detail
        var joinRow = new GameLogRowItem { Type = "OnPlayerJoined", DisplayName = "白いバラの夜", Detail = "白いバラの夜" };
        var leftRow = new GameLogRowItem { Type = "OnPlayerLeft", DisplayName = "白いバラの夜", Detail = "白いバラの夜" };
        var locRow = new GameLogRowItem { Type = "Location", WorldName = "崩铁小窝", Location = "wrld_star_rail:12345~region(jp)" };
        Assert.Equal(string.Empty, joinRow.TableDetailText);
        Assert.Equal(string.Empty, leftRow.TableDetailText);
        Assert.Contains("崩铁小窝", locRow.TableDetailText);
        Assert.Contains("JP", locRow.TableDetailText);
    }

    [Fact]
    public async Task WebParity_CloudGameLogApi_SessionsEndpoints_QueryPagination_AndSixBucketSearch()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "gamelog-api"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey
        };

        var seenRequests = new List<(string Method, string PathAndQuery, string Body)>();
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string body = req.Content != null ? await req.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
            seenRequests.Add((req.Method.Method, req.RequestUri!.PathAndQuery, body));

            if (req.RequestUri.AbsolutePath == "/api/gamelog/stats")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        new { id = 500, created_at = "2026-11-30T08:00:00.000Z", location = "wrld_abc:111~region(jp)", worldId = "wrld_abc", worldName = "星海小屋", time = 3600000, groupName = "" }
                    }
                });
            }
            if (req.RequestUri.AbsolutePath == "/api/gamelog/sessions/events")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        new { type = "OnPlayerJoined", created_at = "2026-11-30T08:01:00.000Z", displayName = "露米娅", userId = "usr_lumia", location = "wrld_abc:111~region(jp)" }
                    }
                });
            }
            if (req.RequestUri.AbsolutePath == "/api/gamelog/query")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new object[]
                    {
                        new { rowId = 1, created_at = "2026-11-30T08:05:00.000Z", type = "OnPlayerJoined", displayName = "白いバラの夜", userId = "usr_rose", location = "wrld_abc:111~region(jp)" },
                        new { rowId = 2, created_at = "2026-11-30T08:00:00.000Z", type = "Location", worldId = "wrld_abc", worldName = "星海小屋", location = "wrld_abc:111~region(jp)", time = 1800000 }
                    }
                });
            }
            if (req.RequestUri.AbsolutePath == "/api/gamelog/search")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        locationRows = new[] { new { id = 2, created_at = "2026-11-30T08:00:00.000Z", location = "wrld_abc:111", world_id = "wrld_abc", world_name = "星海小屋", time = 1200000 } },
                        joinLeaveRows = new[] { new { id = 3, created_at = "2026-11-30T08:02:00.000Z", type = "OnPlayerJoined", display_name = "白いバラの夜", user_id = "usr_rose", location = "wrld_abc:111" } },
                        videoPlayRows = new[] { new { id = 4, created_at = "2026-11-30T08:03:00.000Z", video_url = "https://youtu.be/xyz", video_name = "夜曲", display_name = "白いバラの夜" } }
                    }
                });
            }
            if (req.RequestUri.AbsolutePath == "/api/gamelog/by-location")
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        new { rowId = 9, created_at = "2026-11-30T08:00:00.000Z", type = "Location", worldId = "wrld_abc", worldName = "星海小屋", location = "wrld_abc:111" }
                    }
                });
            }
            return JsonOk(new { ok = true, data = Array.Empty<object>() });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        var segs = await client.FetchGameLogSessionsLocationsAsync(cfg, beforeId: 600, limit: 21);
        Assert.Single(segs);
        Assert.Equal("星海小屋", segs[0].WorldName);
        Assert.Equal(3600000, segs[0].TimeMs);
        Assert.Contains(seenRequests, r => r.PathAndQuery.Contains("kind=sessions_segments", StringComparison.Ordinal) && r.PathAndQuery.Contains("beforeId=600", StringComparison.Ordinal));

        // Chunking guard: 80 locations must be split into 2 POST calls (75 + 5)
        var manyLocs = Enumerable.Range(1, 80).Select(i => $"wrld_{i}:1").ToList();
        var sessEvs = await client.FetchGameLogSessionsEventsAsync(cfg, manyLocs, "2026-11-29T00:00:00.000Z", "2026-11-30T23:59:59.000Z", "usr_me");
        Assert.Equal(2, seenRequests.Count(r => r.PathAndQuery == "/api/gamelog/sessions/events"));
        Assert.NotEmpty(sessEvs);

        // Table query pagination via POST /api/gamelog/query
        var tableRows = await client.FetchCloudGameLogPageAsync(cfg, new GameLogQueryRequest
        {
            Limit = 21,
            DateFrom = "2026-11-30T00:00:00.000Z",
            DateTo = "2026-11-30T23:59:59.999Z"
        });
        Assert.Equal(2, tableRows.Count);
        Assert.Equal(string.Empty, tableRows[0].Detail);
        Assert.Equal(string.Empty, tableRows[0].TableDetailText);
        Assert.Equal("30分钟", tableRows[1].DurationText);

        // 6-bucket search object parser
        var searchRows = await client.FetchCloudGameLogPageAsync(cfg, new GameLogQueryRequest
        {
            Search = "星海",
            ExcludeUserId = "usr_me",
            Limit = 50
        });
        Assert.Equal(3, searchRows.Count);
        Assert.Equal("VideoPlay", searchRows[0].Type); // newest first
        Assert.Equal("OnPlayerJoined", searchRows[1].Type);
        Assert.Equal(string.Empty, searchRows[1].TableDetailText);

        // wrld_ prefix lookup -> /api/gamelog/by-location
        var byLocRows = await client.FetchCloudGameLogPageAsync(cfg, new GameLogQueryRequest
        {
            Search = "wrld_abc",
            ExcludeUserId = "usr_me",
            Limit = 50
        });
        Assert.Single(byLocRows);
        Assert.Contains(seenRequests, r => r.PathAndQuery.StartsWith("/api/gamelog/by-location?location=wrld_abc", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WebParity_FriendsLocations_FourColumnGridMath_AndWorldThumbnailCache()
    {
        // 1. Exact 4-column responsive full-width grid math (matching Web FriendsLocations.vue)
        var wide = Batch1ImageProcessor.ComputeFriendsLocationGridMetrics(960, cardScalePercent: 100, cardSpacingPercent: 100);
        Assert.Equal(4, wide.Columns);
        Assert.Equal(14, wide.Gap);
        Assert.InRange(wide.CardWidth, 224, 236);
        Assert.Equal(126, wide.CardMinHeight);
        // 4 cards + 3 gaps must fill the inner viewport cleanly without wrapping to 3+1
        Assert.True(wide.CardWidth * 4 + wide.Gap * 3 <= 960 - 2);

        var medium = Batch1ImageProcessor.ComputeFriendsLocationGridMetrics(560, 100, 100);
        Assert.Equal(3, medium.Columns);

        var narrow = Batch1ImageProcessor.ComputeFriendsLocationGridMetrics(400, 100, 100);
        Assert.Equal(2, narrow.Columns);

        var tiny = Batch1ImageProcessor.ComputeFriendsLocationGridMetrics(300, 100, 100);
        Assert.Equal(1, tiny.Columns);

        var scaled = Batch1ImageProcessor.ComputeFriendsLocationGridMetrics(960, cardScalePercent: 75, cardSpacingPercent: 50);
        Assert.Equal(4, scaled.Columns);
        Assert.Equal(6, scaled.Gap); // clamped min 6px
        Assert.True(scaled.CardMinHeight >= 94);

        // 2. World thumbnail cache hit via FetchWorldSummaryAsync + TryGetCachedWorldThumbnailUrl
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "world-thumb"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey,
            LocalDirectVrcApi = false
        };
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/vrc/execute")
            {
                return Task.FromResult(JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        status = 200,
                        data = JsonConvert.SerializeObject(new
                        {
                            id = "wrld_test_bg",
                            name = "星穹夜景",
                            thumbnailImageUrl = "https://api.vrchat.cloud/api/1/file/file_world_bg/1/file"
                        })
                    }
                }));
            }
            return Task.FromResult(JsonOk(new { ok = true, data = new { status = 200, data = "{}" } }));
        });
        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        var info = await client.FetchWorldSummaryAsync(cfg, "wrld_test_bg");
        Assert.NotNull(info);
        Assert.True(client.TryGetCachedWorldThumbnailUrl("wrld_test_bg", out string thumbUrl));
        Assert.Contains("file_world_bg", thumbUrl);
    }

    [Fact]
    public void WebParity_AutoFillTable_DefaultDensityZeroOverflow_AndSingleDigitDateBounds()
    {
        // Default 1380x860 Classic window (~708px table viewport) & Lookbook/Archive shell (~654px table viewport):
        // Default "comfortable" density MUST fit all 20 rows + header + 2px outer border + 20*1px row dividers with ZERO scrollbar overflow.
        foreach (double vp in new[] { 708.0, 654.0, 820.0, 1080.0 })
        {
            var m = Batch1ImageProcessor.ComputeAutoFillTableMetrics(vp, 20, "comfortable");
            double renderedHeight = 2 + m.HeaderHeight + 20 * (m.RowHeight + 1);
            Assert.True(renderedHeight <= vp, $"Expected 20-row comfortable table ({renderedHeight}px) <= viewport ({vp}px)");
        }

        // Density ordering matches DesktopThemeManager: compact < comfortable < standard
        var compact = Batch1ImageProcessor.ComputeAutoFillTableMetrics(500, 20, "compact");
        var comfortable = Batch1ImageProcessor.ComputeAutoFillTableMetrics(500, 20, "comfortable");
        var standard = Batch1ImageProcessor.ComputeAutoFillTableMetrics(500, 20, "standard");
        Assert.True(compact.HeaderHeight < comfortable.HeaderHeight && comfortable.HeaderHeight < standard.HeaderHeight);
        Assert.True(compact.RowHeight < comfortable.RowHeight && comfortable.RowHeight < standard.RowHeight);

        // Single-digit date & month bounds parsing
        var (dFrom, dTo) = Batch1ImageProcessor.BuildLocalDayBoundsIso("2026-1-5");
        Assert.EndsWith("Z", dFrom, StringComparison.Ordinal);
        Assert.EndsWith("Z", dTo, StringComparison.Ordinal);
        Assert.True(string.CompareOrdinal(dFrom, dTo) < 0);

        var (mFrom, mTo) = Batch1ImageProcessor.BuildLocalMonthBoundsIso("2026-1");
        Assert.EndsWith("Z", mFrom, StringComparison.Ordinal);
        Assert.EndsWith("Z", mTo, StringComparison.Ordinal);
        Assert.True(string.CompareOrdinal(mFrom, mTo) < 0);

        // 7-day sessions date-range clamp validation
        var tooWide = Batch1ImageProcessor.ValidateSessionsDateRange("2026-11-01", "2026-11-10");
        Assert.False(tooWide.Ok);
        Assert.Contains("7 天", tooWide.Error);

        var validSeven = Batch1ImageProcessor.ValidateSessionsDateRange("2026-11-1", "2026-11-8");
        Assert.True(validSeven.Ok);
        Assert.Equal("2026-11-01", validSeven.NormalizedFrom);
        Assert.Equal("2026-11-08", validSeven.NormalizedTo);
    }

    [Fact]
    public async Task WebParity_HistoryDateNavigator_EpochRaceAndDaysPartialHydration()
    {
        // 1. 401 failure during EnsureInitializedAsync MUST NOT poison DateNavInitialized=true
        int initCalls = 0;
        var authCtrl = new VRCX.Desktop.ViewModels.HistoryTablePaginationController(
            scope: "feed",
            fetchDatesAsync: (scope, tz, month, ct) =>
            {
                initCalls++;
                if (initCalls == 1)
                {
                    throw new CloudUnauthorizedException("401 unauthorized");
                }
                return Task.FromResult<HistoryDatesResponse?>(new HistoryDatesResponse
                {
                    Scope = scope,
                    ActiveMonth = "2026-11",
                    LatestDay = "2026-11-30",
                    EarliestDay = "2026-10-05",
                    DaysPartial = true, // simulate server budget cutoff returning empty days initially
                    Months = new List<HistoryDateMonthItem>
                    {
                        new() { Month = "2026-10", ApproxRows = 50 },
                        new() { Month = "2026-11", ApproxRows = 1200 } // deliberately unsorted input
                    },
                    Days = month == "2026-11"
                        ? new List<string> { "2026-11-28", "2026-11-30" }
                        : (month == "2026-10" ? new List<string> { "2026-10-05" } : new List<string>())
                });
            });

        var failed = await authCtrl.EnsureInitializedAsync();
        Assert.Null(failed);
        Assert.False(authCtrl.DateNavInitialized);

        // Subsequent login succeeds and sorts Months descending
        var okBounds = await authCtrl.EnsureInitializedAsync();
        Assert.NotNull(okBounds);
        Assert.True(authCtrl.DateNavInitialized);
        Assert.Equal("2026-11", authCtrl.RecordedMonths[0].Month);
        Assert.Equal("2026-10", authCtrl.RecordedMonths[1].Month);
        Assert.Equal("1.2k", authCtrl.YearMonthGroups[0].Months[0].ApproxRowsText);

        // Opening popover when daysPartial=true must hydrate 2026-11 days immediately
        await authCtrl.OnDatePopoverOpenedAsync();
        Assert.Contains(authCtrl.CalendarDays, c => c.DateKey == "2026-11-30" && c.IsRecorded);
        Assert.Contains("2 天有记录", authCtrl.CalendarStatusText);

        // Switching to "all" mode MUST NOT close popover (user can still pick a day directly)
        bool closedOnAll = false;
        authCtrl.RequestCloseDatePopover += () => closedOnAll = true;
        await authCtrl.SetDateNavModeAsync("all");
        Assert.False(closedOnAll);
        Assert.True(authCtrl.ShowCalendarDayGrid);

        // 2. ResetDateNavigator() mid-flight during GoOlderDateAsync must drop stale result
        var tcs = new TaskCompletionSource<HistoryDatesResponse?>();
        int selectionCallbacks = 0;
        var raceCtrl = new VRCX.Desktop.ViewModels.HistoryTablePaginationController(
            scope: "gamelog",
            fetchDatesAsync: (scope, tz, month, ct) => tcs.Task,
            onDateSelectionChangedAsync: (_, _, _, _) => { selectionCallbacks++; return Task.CompletedTask; });
        raceCtrl.ApplyOverviewResponse(new HistoryDatesResponse
        {
            Scope = "gamelog",
            ActiveMonth = "2026-11",
            LatestDay = "2026-11-30",
            EarliestDay = "2026-10-15",
            Months = new List<HistoryDateMonthItem>
            {
                new() { Month = "2026-11", ApproxRows = 20 },
                new() { Month = "2026-10", ApproxRows = 10 }
            },
            Days = new List<string> { "2026-11-30" }
        });
        Task olderTask = raceCtrl.GoOlderDateAsync();
        raceCtrl.ResetDateNavigator();
        tcs.SetResult(new HistoryDatesResponse
        {
            Scope = "gamelog",
            ActiveMonth = "2026-10",
            Days = new List<string> { "2026-10-15" }
        });
        await olderTask;
        Assert.Equal(0, selectionCallbacks);
        Assert.Equal(string.Empty, raceCtrl.SelectedDate);
    }

    [Fact]
    public async Task WebParity_DeleteGameLogFallback_AndLegacyQuery404Fallback()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "gamelog-del-fallback"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey
        };

        var seen = new List<(HttpMethod Method, string PathAndQuery)>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            seen.Add((req.Method, req.RequestUri!.PathAndQuery));
            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/api/gamelog/query")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"ok\":false,\"error\":\"not found\"}", Encoding.UTF8, "application/json")
                });
            }
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/api/gamelog")
            {
                return Task.FromResult(JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        new
                        {
                            id = -42,
                            created_at = "2026-11-30T10:00:00.000Z",
                            type = "VideoPlay",
                            videoId = "yt_99",
                            videoName = "Night City Radio",
                            videoUrl = "https://youtu.be/yt_99",
                            displayName = "DJ_Fox"
                        }
                    }
                }));
            }
            return Task.FromResult(JsonOk(new { ok = true, data = new { deleted = 1 } }));
        });
        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        // 1. POST /api/gamelog/query 404 with filters & cursor must fall back to GET /api/gamelog with full query params
        var rows = await client.FetchCloudGameLogPageAsync(cfg, new GameLogQueryRequest
        {
            Types = new[] { "VideoPlay" },
            DateFrom = "2026-11-30T00:00:00.000Z",
            DateTo = "2026-11-30T23:59:59.999Z",
            BeforeCreatedAt = "2026-11-30T12:00:00.000Z",
            BeforeInclusive = true,
            Limit = 21
        });
        Assert.Single(rows);
        Assert.Equal("yt_99: Night City Radio", rows[0].TableDetailText);
        Assert.Contains(seen, s => s.Method == HttpMethod.Get &&
                                   s.PathAndQuery.Contains("types=VideoPlay", StringComparison.Ordinal) &&
                                   s.PathAndQuery.Contains("beforeCreatedAt=", StringComparison.Ordinal) &&
                                   s.PathAndQuery.Contains("beforeInclusive=1", StringComparison.Ordinal));

        // 2. Negative virtual rowId deletion fallback MUST carry videoUrl / data / message (zero silent fake delete)
        var (okVideo, _) = await client.DeleteCloudGameLogRowAsync(cfg, rows[0]);
        Assert.True(okVideo);
        Assert.Contains(seen, s => s.Method == HttpMethod.Delete && s.PathAndQuery.Contains("videoUrl=https%3A%2F%2Fyoutu.be%2Fyt_99", StringComparison.Ordinal));

        var (okEvent, _) = await client.DeleteCloudGameLogRowAsync(cfg, new GameLogRowItem
        {
            Id = -10,
            Type = "Event",
            CreatedAt = "2026-11-30T10:01:00.000Z",
            Detail = "Shader loaded"
        });
        Assert.True(okEvent);
        Assert.Contains(seen, s => s.Method == HttpMethod.Delete && s.PathAndQuery.Contains("data=Shader%20loaded", StringComparison.Ordinal));

        var (okExt, _) = await client.DeleteCloudGameLogRowAsync(cfg, new GameLogRowItem
        {
            Id = 0,
            Type = "External",
            CreatedAt = "2026-11-30T10:02:00.000Z",
            Detail = "OSC ping"
        });
        Assert.True(okExt);
        Assert.Contains(seen, s => s.Method == HttpMethod.Delete && s.PathAndQuery.Contains("message=OSC%20ping", StringComparison.Ordinal));
    }

    [Fact]
    public void WebParity_FriendsLocations_ScaleNoClip_ConfigPersistence_AndTravelingBg()
    {
        // 1. Mathematical no-clip verification across 60%..100% scale for both online (with location) and active/offline cards
        foreach (double scale in new[] { 60.0, 65.0, 75.0, 85.0, 100.0 })
        {
            foreach (bool showLoc in new[] { true, false })
            {
                var m = Batch1ImageProcessor.ComputeFriendsLocationCardLayoutMetrics(scale, showLoc);
                double locEst = showLoc ? Math.Ceiling(m.MetaFontSize * 1.45 * 2.0) : 0;
                double minRequired = 2 + (m.PaddingV * 2) + m.AvatarSize + m.HeaderBottomGap + m.RowMinHeight + (showLoc ? (m.BodySpacing + locEst) : 0);
                Assert.True(m.CardMinHeight >= minRequired,
                    $"Scale {scale}% showLoc={showLoc}: CardMinHeight {m.CardMinHeight} < required {minRequired}");
            }
        }

        // 2. DesktopConfig persistence roundtrip for GameLogTablePageSize + 4 FriendsLocations gear preferences
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "fl-gear-persist"));
        var cfg = new DesktopConfig
        {
            GameLogTablePageSize = 50,
            FriendsLocationShowSameInstance = true,
            FriendsLocationShowCosmetics = false,
            FriendsLocationCardScale = 75,
            FriendsLocationCardSpacing = 60
        };
        store.SaveConfig(cfg);
        var loaded = store.LoadConfig();
        Assert.Equal(50, loaded.GameLogTablePageSize);
        Assert.True(loaded.FriendsLocationShowSameInstance);
        Assert.False(loaded.FriendsLocationShowCosmetics);
        Assert.Equal(75, loaded.FriendsLocationCardScale);
        Assert.Equal(60, loaded.FriendsLocationCardSpacing);

        // 3. ParseFriendObject parses travelingToLocation and guards ShowWorldBackgroundOnFriendCard
        var travelingFriend = CloudWorkerClient.ParseFriendObject(JObject.Parse(@"{
            ""id"": ""usr_travel"",
            ""displayName"": ""Traveler"",
            ""state"": ""online"",
            ""status"": ""active"",
            ""location"": ""traveling"",
            ""travelingToLocation"": ""wrld_dest_777:12345~region(jp)""
        }"));
        Assert.Equal("wrld_dest_777", travelingFriend.EffectiveBackgroundWorldId);
        Assert.False(travelingFriend.ShowWorldBackgroundOnFriendCard); // bitmap not yet loaded
        travelingFriend.State = "offline";
        travelingFriend.Location = "offline";
        Assert.False(travelingFriend.ShowWorldBackgroundOnFriendCard);
    }

    [Fact]
    public async Task InstanceActivity_CloudContract_QueryParams_MsDuration_DetailSplitting_AndDateNav()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "inst-act-contract"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey,
            InstanceActivityBarWidth = 32,
            InstanceActivityDetailVisible = true,
            InstanceActivitySoloInstanceVisible = false,
            InstanceActivityNoFriendInstanceVisible = false
        };
        store.SaveConfig(cfg);
        DesktopConfig loadedCfg = store.LoadConfig();
        Assert.Equal(32, loadedCfg.InstanceActivityBarWidth);
        Assert.True(loadedCfg.InstanceActivityDetailVisible);
        Assert.False(loadedCfg.InstanceActivitySoloInstanceVisible);
        Assert.False(loadedCfg.InstanceActivityNoFriendInstanceVisible);
        Assert.Equal(50, new DesktopConfig { InstanceActivityBarWidth = 999 }.Clone().InstanceActivityBarWidth);

        var seenPaths = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            string pq = req.RequestUri!.PathAndQuery;
            seenPaths.Add(pq);
            if (req.RequestUri.AbsolutePath == "/api/gamelog/instance-activity/dates")
            {
                return Task.FromResult(JsonOk(new
                {
                    ok = true,
                    data = new[]
                    {
                        "2026-11-25T12:00:00.000Z",
                        "2026-11-28T04:00:00.000Z",
                        "2026-11-29T10:30:00.000Z"
                    }
                }));
            }
            if (req.RequestUri.AbsolutePath == "/api/gamelog/instance-activity")
            {
                // Exact Worker response shape from cloud/src/routes/eventsData.ts:4112-4118 (time in milliseconds!)
                return Task.FromResult(JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        currentUserData = new object[]
                        {
                            // Session 1: midnight-crossing (23:30 prev day -> 01:00 selected day, 90 min = 5400000 ms)
                            new
                            {
                                id = 101,
                                created_at = "2026-11-29T01:00:00.000Z",
                                type = "OnPlayerLeft",
                                display_name = "MeSelf",
                                location = "wrld_home_001:1001~private(usr_me)~region(jp)",
                                user_id = "usr_me",
                                time = 5_400_000L
                            },
                            // Session 2: re-entered SAME location hours later (05:00 -> 06:00, 60 min = 3600000 ms)
                            new
                            {
                                id = 102,
                                created_at = "2026-11-29T06:00:00.000Z",
                                type = "OnPlayerLeft",
                                display_name = "MeSelf",
                                location = "wrld_home_001:1001~private(usr_me)~region(jp)",
                                user_id = "usr_me",
                                time = 3_600_000L
                            },
                            // Session 3: solo room (08:00 -> 08:30, 30 min = 1800000 ms)
                            new
                            {
                                id = 103,
                                created_at = "2026-11-29T08:30:00.000Z",
                                type = "OnPlayerLeft",
                                display_name = "MeSelf",
                                location = "wrld_solo_002:2002~region(jp)",
                                user_id = "usr_me",
                                time = 1_800_000L
                            }
                        },
                        detailEntries = new object[]
                        {
                            new object[]
                            {
                                "wrld_home_001:1001~private(usr_me)~region(jp)",
                                new object[]
                                {
                                    new { id = 101, created_at = "2026-11-29T01:00:00.000Z", type = "OnPlayerLeft", display_name = "MeSelf", location = "wrld_home_001:1001~private(usr_me)~region(jp)", user_id = "usr_me", time = 5_400_000L },
                                    new { id = 201, created_at = "2026-11-29T00:50:00.000Z", type = "OnPlayerLeft", display_name = "FavFriend", location = "wrld_home_001:1001~private(usr_me)~region(jp)", user_id = "usr_fav", time = 3_000_000L },
                                    new { id = 102, created_at = "2026-11-29T06:00:00.000Z", type = "OnPlayerLeft", display_name = "MeSelf", location = "wrld_home_001:1001~private(usr_me)~region(jp)", user_id = "usr_me", time = 3_600_000L },
                                    new { id = 202, created_at = "2026-11-29T05:40:00.000Z", type = "OnPlayerLeft", display_name = "StrangerZ", location = "wrld_home_001:1001~private(usr_me)~region(jp)", user_id = "usr_stranger", time = 2_400_000L }
                                }
                            },
                            new object[]
                            {
                                "wrld_solo_002:2002~region(jp)",
                                new object[]
                                {
                                    new { id = 103, created_at = "2026-11-29T08:30:00.000Z", type = "OnPlayerLeft", display_name = "MeSelf", location = "wrld_solo_002:2002~region(jp)", user_id = "usr_me", time = 1_800_000L }
                                }
                            }
                        }
                    }
                }));
            }
            return Task.FromResult(JsonOk(new { ok = true, data = new { } }));
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        DateTimeOffset targetDay = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var dates = await client.FetchInstanceActivityDatesAsync(cfg, "usr_me");
        var fetched = await client.FetchInstanceActivityAsync(cfg, targetDay, "usr_me", "MeSelf");

        // 1. Strict Worker query param contract (MUST be startDate/endDate/userId/displayName, NEVER broken start/end)
        Assert.Contains(seenPaths, p => p.StartsWith("/api/gamelog/instance-activity/dates?userId=usr_me", StringComparison.Ordinal));
        Assert.Contains(seenPaths, p =>
            p.StartsWith("/api/gamelog/instance-activity?", StringComparison.Ordinal) &&
            p.Contains("startDate=", StringComparison.Ordinal) &&
            p.Contains("endDate=", StringComparison.Ordinal) &&
            p.Contains("userId=usr_me", StringComparison.Ordinal) &&
            p.Contains("displayName=MeSelf", StringComparison.Ordinal) &&
            !p.Contains("?start=", StringComparison.Ordinal));
        Assert.Equal(3, dates.Count);

        // 2. Build view data: 3 slices + 3 split detail clusters (same location split into 2 separate sessions!)
        var friendIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "usr_fav" };
        var favIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "usr_fav" };
        var (slices, details) = Batch1ImageProcessor.BuildInstanceActivityViewData(
            fetched,
            "usr_me",
            "MeSelf",
            friendIds,
            favIds,
            wid => wid == "wrld_home_001" ? "星穹小窝" : "静谧花海");

        Assert.Equal(3, slices.Count);
        Assert.Equal(3, details.Count);
        Assert.Equal("星穹小窝", slices[0].WorldName);
        Assert.Equal(5_400_000L, slices[0].EffectiveDurationMs);
        Assert.Equal(2, details[0].UniquePlayerCount);
        Assert.True(details[0].HasFriend);
        Assert.Contains(details[0].Rows, r => r.UserId == "usr_fav" && r.IsFavorite && r.IsFriend);
        Assert.Equal(2, details[1].UniquePlayerCount);
        Assert.False(details[1].HasFriend);
        Assert.True(details[2].IsSolo);

        // 3. Midnight clamp on first slice: 01:00 UTC + 60m + 30m = 150m = 2 小时 30 分钟
        long totalMs = Batch1ImageProcessor.ComputeInstanceActivityTotalOnlineMs(slices, targetDay, TimeZoneInfo.Utc);
        Assert.Equal((60L + 60L + 30L) * 60_000L, totalMs);
        Assert.Equal("2 小时 30 分钟", Batch1ImageProcessor.FormatInstanceActivityDurationZh(totalMs));

        // 4. Filter logic matches Web useChartHelpers.js (solo + no-friend toggles)
        Assert.False(Batch1ImageProcessor.IsInstanceActivityDetailFiltered(details[0], isSoloInstanceVisible: false, isNoFriendInstanceVisible: false));
        Assert.True(Batch1ImageProcessor.IsInstanceActivityDetailFiltered(details[1], isSoloInstanceVisible: true, isNoFriendInstanceVisible: false));
        Assert.True(Batch1ImageProcessor.IsInstanceActivityDetailFiltered(details[2], isSoloInstanceVisible: false, isNoFriendInstanceVisible: true));

        // 5. Recorded-day navigation & auto-jump to latest recorded date
        var recordedSet = new HashSet<string>(StringComparer.Ordinal) { "2026-11-25", "2026-11-28", "2026-11-29" };
        DateTimeOffset? autoLatest = Batch1ImageProcessor.ResolveLatestRecordedDateBeforeOrOn(recordedSet, new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        Assert.NotNull(autoLatest);
        Assert.Equal("2026-11-29", autoLatest!.Value.ToString("yyyy-MM-dd"));
        DateTimeOffset? prevFrom29 = Batch1ImageProcessor.NavigateActivityRecordedDate(recordedSet, autoLatest.Value, isNext: false, localTimeZone: TimeZoneInfo.Utc);
        Assert.Equal("2026-11-28", prevFrom29!.Value.ToString("yyyy-MM-dd"));
        var (prevDisabledAt25, nextDisabledAt25) = Batch1ImageProcessor.ComputeActivityDateNavButtonStates(recordedSet, new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero), localTimeZone: TimeZoneInfo.Utc);
        Assert.True(prevDisabledAt25);
        Assert.False(nextDisabledAt25);
    }

    [Fact]
    public async Task PlayerList_WorldHydration_SelfEnrichment_Sorting_AndZeroDataGridSingleClickGuards()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "player-list-parity"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey
        };

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/gamelog/current-instance")
            {
                return Task.FromResult(JsonOk(new
                {
                    ok = true,
                    data = new object[]
                    {
                        new
                        {
                            type = "Location",
                            created_at = "2026-11-30T08:00:00.000Z",
                            location = "wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c:91713~private(usr_self)~region(jp)",
                            worldName = "崩铁小窝-愿此行，终抵群星 1.0.3-5",
                            groupName = ""
                        },
                        new
                        {
                            type = "OnPlayerJoined",
                            created_at = "2026-11-30T08:00:01.000Z",
                            userId = "usr_self",
                            displayName = "异瞳白雪喵"
                        },
                        new
                        {
                            type = "OnPlayerJoined",
                            created_at = "2026-11-30T08:15:00.000Z",
                            userId = "usr_friend_1",
                            displayName = "白いバラの夜"
                        }
                    }
                }));
            }
            return Task.FromResult(JsonOk(new { ok = true, data = new { } }));
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));
        var (wName, loc, gName, joinedMs, players, recentlyLeft) = await client.FetchCurrentInstancePlayersAsync(cfg);

        Assert.Equal("崩铁小窝-愿此行，终抵群星 1.0.3-5", wName);
        Assert.Contains("wrld_5036fe9b-ebcc-4bfd-81a0-e5611c921a4c", loc);
        Assert.True(joinedMs > 0);
        Assert.Equal(2, players.Count);
        Assert.Empty(recentlyLeft);
        Assert.All(players, p => Assert.True(p.JoinedAtUtcMs > 0));

        // 2. Sorting & icon weight parity (Web columns.jsx)
        var pSelf = new InstancePlayerItem
        {
            UserId = "usr_self",
            DisplayName = "异瞳白雪喵",
            JoinedAtUtcMs = 1000,
            IsSelf = true,
            TrustRank = "Trusted",
            TrustColorHex = "#8143E6",
            PlatformRaw = "standalonewindows",
            PlatformText = "PC"
        };
        pSelf.SetBioLinks(new[] { "https://github.com/vrcx" });
        var pFriend = new InstancePlayerItem
        {
            UserId = "usr_friend_1",
            DisplayName = "白いバラの夜",
            JoinedAtUtcMs = 2000,
            IsFriend = true,
            IsFavorite = true,
            TrustRank = "Known",
            TrustColorHex = "#FF7B42",
            PlatformRaw = "android",
            PlatformText = "Quest"
        };
        Assert.True(pSelf.HasBioLinks);
        Assert.Equal("信任用户", pSelf.TrustRankZh);
        Assert.True(pSelf.IsPcPlatform);
        Assert.True(pFriend.IsAndroidPlatform);
        Assert.True(Batch1ImageProcessor.ComputePlayerIconWeight(pFriend) > Batch1ImageProcessor.ComputePlayerIconWeight(pSelf));

        var byRankDesc = Batch1ImageProcessor.SortInstancePlayers(new[] { pFriend, pSelf }, "rank", descending: true);
        Assert.Equal("usr_self", byRankDesc[0].UserId);
        var byIconDesc = Batch1ImageProcessor.SortInstancePlayers(new[] { pSelf, pFriend }, "icon", descending: true);
        Assert.Equal("usr_friend_1", byIconDesc[0].UserId);
        var byTimerDesc = Batch1ImageProcessor.SortInstancePlayers(new[] { pFriend, pSelf }, "timer", descending: true);
        Assert.Equal("usr_self", byTimerDesc[0].UserId); // Joined earlier (1000 < 2000) => longer stay => first when descending
        var byTimerAsc = Batch1ImageProcessor.SortInstancePlayers(new[] { pSelf, pFriend }, "timer", descending: false);
        Assert.Equal("usr_friend_1", byTimerAsc[0].UserId);

        // 3. Static XAML source guards: ZERO PlayerListGrid DataGrid / DoubleTapped; 1:1 single-click row + Platform before Language + InstanceDetailTimelineChart
        string desktopRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "VRCX.Desktop"));
        string coreSocialXaml = File.ReadAllText(Path.Combine(desktopRoot, "Views", "Pages", "CoreSocialPagesView.axaml"));
        Assert.DoesNotContain("PlayerListGrid", coreSocialXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("OnPlayerGridDoubleTapped", coreSocialXaml, StringComparison.Ordinal);
        Assert.Contains("OnPlayerRowPointerPressed", coreSocialXaml, StringComparison.Ordinal);
        Assert.Contains("OnPlayerListWorldThumbClick", coreSocialXaml, StringComparison.Ordinal);
        int iconHeaderIdx = coreSocialXaml.IndexOf("Text=\"图标\"", StringComparison.Ordinal);
        int platformHeaderIdx = coreSocialXaml.IndexOf("Text=\"平台\"", StringComparison.Ordinal);
        int langHeaderIdx = coreSocialXaml.IndexOf("Text=\"语言\"", StringComparison.Ordinal);
        Assert.True(iconHeaderIdx > 0 && platformHeaderIdx > iconHeaderIdx && langHeaderIdx > platformHeaderIdx,
            "PlayerList columns must match Web columns.jsx order: 图标 -> 平台 -> 语言");

        string analyticsXaml = File.ReadAllText(Path.Combine(desktopRoot, "Views", "Pages", "AnalyticsToolsSettingsView.axaml"));
        Assert.Contains("InstanceDetailTimelineChart", analyticsXaml, StringComparison.Ordinal);
        Assert.Contains("ActivityCalendarCells", analyticsXaml, StringComparison.Ordinal);
        Assert.Contains("InstanceActivityBarWidth", analyticsXaml, StringComparison.Ordinal);
        Assert.Contains("Classes=\"cal-day-btn\"", analyticsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("当日暂无世界活动时间轴记录", analyticsXaml, StringComparison.Ordinal);
        Assert.Contains("AdaptiveHexToBrushConverter", coreSocialXaml, StringComparison.Ordinal);
        Assert.Contains("BadgePlatformAndroidBrush", coreSocialXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void InstanceActivity_StrictWeakOrder32Players_NonUtcDualMidnightClamp_EmptyDates_AndLocationFilter()
    {
        // 1. 32 players with 1.5s staggered joins & reverse display names MUST NEVER throw ArgumentException under .NET IntroSort
        DateTimeOffset baseTime = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var rows32 = new List<InstanceActivityPlayerRow>();
        for (int i = 0; i < 32; i++)
        {
            rows32.Add(new InstanceActivityPlayerRow
            {
                Id = i + 1,
                Location = "wrld_party:1234~region(jp)",
                UserId = $"usr_p_{i:00}",
                DisplayName = $"Player_{32 - i:00}",
                JoinTime = baseTime.AddMilliseconds(i * 1500),
                LeaveTime = baseTime.AddMinutes(30 - (i % 5)),
                DurationMs = 1_500_000L
            });
        }
        var ex = Record.Exception(() => Batch1ImageProcessor.SortClusterPlayersWithThreeSecondStaircase(rows32));
        Assert.Null(ex);
        Assert.Equal(32, rows32.Count);
        // Within first 3s bucket (i=0: 0ms leave +30m, i=1: 1500ms leave +29m), shorter leaveTime comes first (Web staircase order)
        Assert.Equal("usr_p_01", rows32[0].UserId);
        Assert.Equal("usr_p_00", rows32[1].UserId);

        // 2. Non-UTC (+08:00) dual-end midnight clamp: slice crossing both 00:00 and 24:00 local must clamp strictly to 24h
        var utcPlus8 = TimeZoneInfo.CreateCustomTimeZone("TestUTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        DateTimeOffset localDay = new(2026, 11, 29, 4, 0, 0, TimeSpan.Zero); // 2026-11-29 12:00 UTC+8
        var slices = new List<ActivitySliceItem>
        {
            // 2026-11-28 23:00+08 -> 2026-11-29 01:30+08 (only 90 min inside 11-29!)
            new()
            {
                StartTime = new DateTimeOffset(2026, 11, 28, 15, 0, 0, TimeSpan.Zero),
                EndTime = new DateTimeOffset(2026, 11, 28, 17, 30, 0, TimeSpan.Zero),
                DurationMs = 150 * 60_000L
            },
            // 2026-11-29 23:00+08 -> 2026-11-30 02:00+08 (only 60 min inside 11-29!)
            new()
            {
                StartTime = new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero),
                EndTime = new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero),
                DurationMs = 180 * 60_000L
            }
        };
        long clampedMs = Batch1ImageProcessor.ComputeInstanceActivityTotalOnlineMs(slices, localDay, utcPlus8);
        Assert.Equal((90L + 60L) * 60_000L, clampedMs);

        // 3. Confirmed empty recorded dates MUST disable prev/next buttons and every calendar cell
        var emptySet = new HashSet<string>(StringComparer.Ordinal);
        var (prevDis, nextDis) = Batch1ImageProcessor.ComputeActivityDateNavButtonStates(emptySet, localDay, hasConfirmedEmptyDates: true, utcPlus8);
        Assert.True(prevDis);
        Assert.True(nextDis);
        Assert.Null(Batch1ImageProcessor.NavigateActivityRecordedDate(emptySet, localDay, isNext: false, hasConfirmedEmptyDates: true, utcPlus8));
        var calCells = Batch1ImageProcessor.BuildActivityCalendarCells(2026, 11, emptySet, "2026-11-29", hasConfirmedEmptyDates: true);
        Assert.All(calCells.Where(c => !c.IsPlaceholder), c => Assert.False(c.IsEnabled));

        // 4. Orphan location in detailEntries (not in currentUserData) MUST be excluded; bridged re-entry matches SessionKey
        var fetch = new InstanceActivityFetchResult();
        string locVisited = "wrld_vis:111~region(jp)";
        string locOrphan = "wrld_orphan:999~region(us)";
        fetch.CurrentUserRows.Add(new InstanceActivityPlayerRow { Id = 1, Location = locVisited, UserId = "usr_me", DisplayName = "Me", JoinTime = baseTime, LeaveTime = baseTime.AddMinutes(30), DurationMs = 1_800_000 });
        fetch.CurrentUserRows.Add(new InstanceActivityPlayerRow { Id = 2, Location = locVisited, UserId = "usr_me", DisplayName = "Me", JoinTime = baseTime.AddMinutes(40), LeaveTime = baseTime.AddMinutes(70), DurationMs = 1_800_000 });
        fetch.DetailByLocation[locVisited] = new List<InstanceActivityPlayerRow>
        {
            new() { Id = 1, Location = locVisited, UserId = "usr_me", DisplayName = "Me", JoinTime = baseTime, LeaveTime = baseTime.AddMinutes(30), DurationMs = 1_800_000 },
            new() { Id = 9, Location = locVisited, UserId = "usr_afk", DisplayName = "AfkBridge", JoinTime = baseTime.AddMinutes(5), LeaveTime = baseTime.AddMinutes(65), DurationMs = 3_600_000 },
            new() { Id = 2, Location = locVisited, UserId = "usr_me", DisplayName = "Me", JoinTime = baseTime.AddMinutes(40), LeaveTime = baseTime.AddMinutes(70), DurationMs = 1_800_000 }
        };
        fetch.DetailByLocation[locOrphan] = new List<InstanceActivityPlayerRow>
        {
            new() { Id = 88, Location = locOrphan, UserId = "usr_other", DisplayName = "Other", JoinTime = baseTime, LeaveTime = baseTime.AddMinutes(20), DurationMs = 1_200_000 }
        };
        var (builtSlices, builtDetails) = Batch1ImageProcessor.BuildInstanceActivityViewData(
            fetch, "usr_me", "Me", new HashSet<string>(), new HashSet<string>());
        Assert.Single(builtDetails); // orphan filtered out; bridged cluster kept as 1 spanning session
        Assert.Equal(locVisited, builtDetails[0].Location);
        Assert.Equal(baseTime, builtDetails[0].StartTime);
        Assert.Equal(baseTime.AddMinutes(70), builtDetails[0].EndTime);
        Assert.Equal(builtDetails[0].SessionKey, builtSlices[0].SessionKey);
        Assert.Equal(builtDetails[0].SessionKey, builtSlices[1].SessionKey);
    }

    [Fact]
    public async Task PlayerList_EndToEndLoadPlayerList_WorldSwitchClearsStale_LogoutNoGhost_AndOfflinePlatformFallback()
    {
        // 1. Platform helper & InstancePlayerItem property notifications
        Assert.Equal("android", Batch1ImageProcessor.ResolveActiveInstancePlatformRaw("offline", "android"));
        Assert.Equal("standalonewindows", Batch1ImageProcessor.ResolveActiveInstancePlatformRaw("web", "standalonewindows"));
        Assert.Equal(string.Empty, Batch1ImageProcessor.ResolveActiveInstancePlatformRaw("offline", "web"));

        var notified = new List<string>();
        var probeItem = new InstancePlayerItem();
        probeItem.PropertyChanged += (_, e) => { if (!string.IsNullOrEmpty(e.PropertyName)) notified.Add(e.PropertyName); };
        probeItem.IsFriend = true;
        probeItem.PlatformText = "Quest";
        Assert.Contains(nameof(InstancePlayerItem.RelationIconText), notified);
        Assert.Contains(nameof(InstancePlayerItem.IsAndroidPlatform), notified);

        // 2. Real MainViewModel.LoadPlayerListAsync end-to-end driven via StubHttpMessageHandler
        string dir = Path.Combine(_tempDir, "playerlist-e2e");
        var store = new DesktopConfigStore(dir);
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey,
            LocalDirectVrcApi = false
        };
        store.SaveConfig(cfg);

        int phase = 1; // 1 = World A populated; 2 = World B (world fetch 404); 3 = Left room (empty + user offline)
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/gamelog/current-instance")
            {
                if (phase == 1)
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new object[]
                        {
                            new { type = "Location", created_at = "2026-11-30T08:00:00.000Z", location = "wrld_aaaa_1111:1001~private(usr_self)~region(jp)", worldName = "World Alpha" },
                            new { type = "OnPlayerJoined", created_at = "2026-11-30T08:00:01.000Z", userId = "usr_self", displayName = "异瞳白雪喵" },
                            new { type = "OnPlayerJoined", created_at = "2026-11-30T08:01:00.000Z", userId = "usr_left_ghost", displayName = "AlreadyLeft" },
                            // Asymmetric OnPlayerLeft missing userId -> MUST remove usr_left_ghost by displayName!
                            new { type = "OnPlayerLeft", created_at = DateTimeOffset.UtcNow.AddSeconds(-10).ToString("O"), userId = "", displayName = "AlreadyLeft" },
                            new { type = "OnPlayerJoined", created_at = "2026-11-30T08:02:00.000Z", userId = "usr_stranger_x", displayName = "StrangerX" }
                        }
                    });
                }
                if (phase == 2)
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new object[]
                        {
                            new { type = "Location", created_at = "2026-11-30T09:00:00.000Z", location = "wrld_bbbb_2222:2002~region(us)", worldName = "World Beta" },
                            new { type = "OnPlayerJoined", created_at = "2026-11-30T09:00:01.000Z", userId = "usr_self", displayName = "异瞳白雪喵" }
                        }
                    });
                }
                return JsonOk(new { ok = true, data = Array.Empty<object>() });
            }

            if (path == "/api/vrc/execute")
            {
                string body = req.Content != null ? await req.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
                JObject reqJson = JObject.Parse(body);
                string url = reqJson.Value<string>("url") ?? string.Empty;
                if (url.EndsWith("/auth/user", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new
                            {
                                id = "usr_self",
                                displayName = "异瞳白雪喵",
                                status = "active",
                                statusDescription = "实测在线状态",
                                tags = new[] { "system_trust_veteran", "language_zho" },
                                platform = phase == 3 ? "offline" : "standalonewindows",
                                last_platform = "standalonewindows",
                                location = phase == 3 ? "offline" : "wrld_aaaa_1111:1001~private(usr_self)~region(jp)"
                            })
                        }
                    });
                }
                if (url.Contains("worlds/wrld_aaaa_1111", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new
                            {
                                id = "wrld_aaaa_1111",
                                name = "World Alpha Full",
                                authorId = "usr_author_a",
                                authorName = "AuthorAlpha",
                                description = "Alpha Desc",
                                releaseStatus = "public",
                                recommendedCapacity = 16,
                                capacity = 32,
                                created_at = "2026-08-01T00:00:00.000Z",
                                updated_at = "2026-11-20T00:00:00.000Z",
                                tags = new[] { "author_tag_test" },
                                unityPackages = new[] { new { platform = "standalonewindows" }, new { platform = "android" } }
                            })
                        }
                    });
                }
                if (url.Contains("worlds/wrld_bbbb_2222", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk(new { ok = true, data = new { status = 404, data = "{\"error\":{\"message\":\"Not Found\"}}" } });
                }
                if (url.Contains("users/usr_stranger_x", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk(new
                    {
                        ok = true,
                        data = new
                        {
                            status = 200,
                            data = JsonConvert.SerializeObject(new
                            {
                                id = "usr_stranger_x",
                                displayName = "StrangerX",
                                status = "active",
                                statusDescription = "陌生人状态",
                                tags = new[] { "system_trust_known", "language_eng" },
                                platform = "offline",
                                last_platform = "android"
                            })
                        }
                    });
                }
            }
            return JsonOk(new { ok = true, data = new { } });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        // Phase 1: World A populated, asymmetric OnPlayerLeft missing userId removed, RecentlyLeftUserIds recorded,
        // CurrentUser parsed with real Trusted rank & Platform unpolluted by last_platform, stranger offline platform falls back cleanly.
        var (wNameA, locA, _, joinedMsA, playersA, recentlyLeftA) = await client.FetchCurrentInstancePlayersAsync(cfg);
        Assert.Equal("World Alpha", wNameA);
        Assert.Contains("wrld_aaaa_1111", locA);
        Assert.True(joinedMsA > 0);
        Assert.Equal(2, playersA.Count); // AlreadyLeft removed even though OnPlayerLeft lacked userId!
        Assert.DoesNotContain(playersA, p => p.UserId == "usr_left_ghost");
        Assert.Contains("usr_left_ghost", recentlyLeftA);

        CurrentUserProfile? curUserA = await client.FetchCurrentVrchatUserAsync(cfg);
        Assert.NotNull(curUserA);
        Assert.Equal("Trusted", curUserA!.TrustRank);
        Assert.Equal("实测在线状态", curUserA.StatusDescription);
        Assert.Equal("standalonewindows", curUserA.Platform);
        Assert.Equal("ZHO", curUserA.LanguagesLabel);

        var (worldOkA, _, worldA) = await client.FetchWorldFullAsync(cfg, "wrld_aaaa_1111", locA);
        Assert.True(worldOkA);
        Assert.NotNull(worldA);
        Assert.Equal("World Alpha Full", worldA!.Name);
        Assert.Equal("AuthorAlpha", worldA.AuthorName);
        Assert.Equal(16, worldA.RecommendedCapacity);
        Assert.Equal(32, worldA.Capacity);

        JObject? strangerJson = await client.FetchUserPublicProfileAsync(cfg, "usr_stranger_x");
        Assert.NotNull(strangerJson);
        FriendItem strangerParsed = CloudWorkerClient.ParseFriendObject(strangerJson!);
        Assert.Equal("android", Batch1ImageProcessor.ResolveActiveInstancePlatformRaw(strangerParsed.Platform, strangerParsed.LastPlatform));
        Assert.Equal("User", strangerParsed.TrustRank);

        // Phase 2: Switch to World B whose detail returns 404
        phase = 2;
        var (wNameB, locB, _, _, playersB, _) = await client.FetchCurrentInstancePlayersAsync(cfg);
        Assert.Equal("World Beta", wNameB);
        Assert.Contains("wrld_bbbb_2222", locB);
        Assert.Single(playersB);
        var (worldOkB, _, worldB) = await client.FetchWorldFullAsync(cfg, "wrld_bbbb_2222", locB);
        Assert.False(worldOkB);
        Assert.Null(worldB);

        // Phase 3: Quit VRChat -> empty snapshot + offline CurrentUser (Platform stays "offline", NEVER polluted by last_platform!)
        phase = 3;
        var (_, locC, _, _, playersC, _) = await client.FetchCurrentInstancePlayersAsync(cfg);
        Assert.Equal(string.Empty, locC);
        Assert.Empty(playersC);
        CurrentUserProfile? curUserOffline = await client.FetchCurrentVrchatUserAsync(cfg);
        Assert.NotNull(curUserOffline);
        Assert.Equal("offline", curUserOffline!.Location);
        Assert.Equal("offline", curUserOffline.Platform);
    }

    [Fact]
    public void WebParity_TenDefectFixes_GameLogDefault_Tools17_EditorialDimmer_AndXamlGuards()
    {
        // 1. GameLogViewMode defaults to "table" (1:1 Web src/stores/gameLog/index.js:279) and round-trips cleanly
        var defaultCfg = new DesktopConfig();
        Assert.Equal("table", defaultCfg.GameLogViewMode);
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "gamelog-mode-persist"));
        store.SaveConfig(new DesktopConfig { GameLogViewMode = "sessions" });
        Assert.Equal("sessions", store.LoadConfig().GameLogViewMode);
        Assert.Equal("table", new DesktopConfig { GameLogViewMode = "invalid_mode" }.Clone().GameLogViewMode);

        // 2. Lookbook 8-palette cover gradients & glows + 1:1 Web top-level soft dimmer
        foreach (string color in DesktopThemeManager.ThemeColors)
        {
            var stops = DesktopThemeManager.ResolveLookbookCoverStops(color);
            Assert.StartsWith("#", stops.Stop0);
            Assert.StartsWith("#", stops.Stop52);
            Assert.StartsWith("#", stops.Stop100);
            var glows = DesktopThemeManager.ResolveLookbookGlowColors(color);
            Assert.StartsWith("#", glows.Glow1);
            Assert.StartsWith("#", glows.Glow2);
            Assert.StartsWith("#", glows.Glow3);
        }
        var lb69 = DesktopThemeManager.ComputeThemeDimOverlay("lookbook", 69);
        Assert.True(lb69.Active);
        Assert.Equal("#161014", lb69.HexColor);
        Assert.Equal(Math.Round(31.0 / 100.0 * 0.85, 4), lb69.Opacity, 4);

        // 3. Locate VRCX.Desktop XAML files from test binary directory
        string repoDesktopDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "VRCX.Desktop"));
        Assert.True(Directory.Exists(repoDesktopDir), $"Expected VRCX.Desktop directory at {repoDesktopDir}");

        // 3a. Seven categories and seventeen tools, including the native time gallery.
        string toolsXaml = File.ReadAllText(Path.Combine(repoDesktopDir, "Views", "Pages", "ToolsWorkspaceView.axaml"));
        int hubEndIdx = toolsXaml.IndexOf("VIEW 1: GALLERY", StringComparison.Ordinal);
        Assert.True(hubEndIdx > 0);
        string toolsHubXaml = toolsXaml[..hubEndIdx];
        Assert.Equal(7, System.Text.RegularExpressions.Regex.Matches(toolsHubXaml, @"<Expander Classes=""clean-group""").Count);
        Assert.Equal(17, System.Text.RegularExpressions.Regex.Matches(toolsHubXaml, @"Classes=""tool-card""").Count);
        Assert.Contains("CommandParameter=\"time-gallery\"",toolsHubXaml);
        Assert.Contains("<pages:TimeGalleryView ",toolsXaml);
        foreach (string forbiddenKey in new[]
        {
            "screenshot_meta", "vrchat_photos", "steam_screenshots", "vrcx_data",
            "vrchat_logs", "crash_dumps", "vrchat_config", "launch_options",
            "registry_backup", "free_store_items", "inventory_bundles", "verify_2fa"
        })
        {
            Assert.DoesNotContain($"CommandParameter=\"{forbiddenKey}\"", toolsHubXaml, StringComparison.Ordinal);
        }

        // 3b. CoreSocialPagesView.axaml: fixed compact card height + ImageBrush world bg + non-nested session header
        string corePagesXaml = File.ReadAllText(Path.Combine(repoDesktopDir, "Views", "Pages", "CoreSocialPagesView.axaml"));
        Assert.Contains("Height=\"{Binding $parent[UserControl].DataContext.FriendsLocationCardMinHeight}\"", corePagesXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<Image Source=\"{Binding WorldBackgroundBitmap}\"", corePagesXaml, StringComparison.Ordinal);
        Assert.Contains("<ImageBrush Source=\"{Binding WorldBackgroundBitmap}\"", corePagesXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<Button Classes=\"session-header-btn\"", corePagesXaml, StringComparison.Ordinal);

        // 3c. App.axaml & FriendsSidebarPanel.axaml: Expander stretch + non-overlay slim scrollbar + single Grid DockPanel host
        string appXaml = File.ReadAllText(Path.Combine(repoDesktopDir, "App.axaml"));
        Assert.Contains("HorizontalContentAlignment=\"Stretch\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("ScrollViewer.slim-scroll", appXaml, StringComparison.Ordinal);
        Assert.Contains("Button.lb-salon-pill", appXaml, StringComparison.Ordinal);
        Assert.Contains("Button.arc-friends-pill", appXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Button.session-header-btn", appXaml, StringComparison.Ordinal);
        string sidebarXaml = File.ReadAllText(Path.Combine(repoDesktopDir, "Views", "Controls", "FriendsSidebarPanel.axaml"));
        Assert.DoesNotContain("<Image Width=\"34\"", sidebarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<Image Width=\"32\"", sidebarXaml, StringComparison.Ordinal);
        Assert.Contains("AllowAutoHide=\"False\"", sidebarXaml, StringComparison.Ordinal);

        // 3d. MainWindow.axaml: Lookbook cover art/star/dot/dividers, Archive isolated Halo + circular strip avatars, fixed overlay menus, top-level dimmer
        string mainXaml = File.ReadAllText(Path.Combine(repoDesktopDir, "Views", "MainWindow.axaml"));
        Assert.Contains("LookbookCoverBgBrush", mainXaml, StringComparison.Ordinal);
        Assert.Contains("LookbookInnerFrameWhiteBrush", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ThemeDimOverlayBrush", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ClassicHelpOverlay\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ClassicManageOverlay\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"EditorialThemeOverlay\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"EditorialManageOverlay\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("OnTopBarNavHostSizeChanged", mainXaml, StringComparison.Ordinal);
        Assert.Contains("HasActiveOverflowTopNav", mainXaml, StringComparison.Ordinal);

        // 3e. Sitewide AXAML Guard: ZERO circular <Border CornerRadius ClipToBounds="True"> wrapping <Image> anywhere in VRCX.Desktop/Views
        var circularBorderRegex = new System.Text.RegularExpressions.Regex(
            @"<Border\b[^>]*Width=""(\d+)""[^>]*Height=""(\d+)""[^>]*CornerRadius=""(\d+)""[^>]*>([\s\S]{0,400}?)</Border>",
            System.Text.RegularExpressions.RegexOptions.Compiled);
        foreach (string axamlPath in Directory.EnumerateFiles(Path.Combine(repoDesktopDir, "Views"), "*.axaml", SearchOption.AllDirectories))
        {
            string content = File.ReadAllText(axamlPath);
            foreach (System.Text.RegularExpressions.Match m in circularBorderRegex.Matches(content))
            {
                int w = int.Parse(m.Groups[1].Value);
                int h = int.Parse(m.Groups[2].Value);
                int cr = int.Parse(m.Groups[3].Value);
                if (w == h && cr >= (w / 2) - 1 && m.Groups[4].Value.Contains("<Image", StringComparison.Ordinal))
                {
                    Assert.Fail($"Forbidden circular Border+Image found in {Path.GetFileName(axamlPath)} (W={w}, H={h}, CR={cr}); must use <Ellipse><Ellipse.Fill><ImageBrush .../></Ellipse.Fill></Ellipse>.");
                }
            }
        }
    }

    [Fact]
    public void WebParity_DesktopThemeManager_LookbookArchivePalettes_DimmerAndZeroReallocContracts()
    {
        // 1. All 8 Lookbook palettes preserve authentic pastel lookbook.css surface tones (never bleached near-white)
        var expectedLookbookSurfaces = new Dictionary<string, (string Surface, string Card, string Accent)>
        {
            ["default"] = ("#FFFDF9", "#FFFDF9", "#AD4468"),
            ["blue"] = ("#DEF0FF", "#EBF6FF", "#1D6CA6"),
            ["green"] = ("#DCF6E8", "#EAFBF1", "#19734C"),
            ["orange"] = ("#FEE8D6", "#FFF2E6", "#B0461A"),
            ["red"] = ("#FDE0E6", "#FFEDF1", "#B82944"),
            ["rose"] = ("#FDDFEF", "#FFEDF7", "#A83562"),
            ["violet"] = ("#E9E1FD", "#F3EEFF", "#5F40B0"),
            ["yellow"] = ("#FDF2CC", "#FFF9E0", "#855605")
        };
        foreach (var kv in expectedLookbookSurfaces)
        {
            var pal = DesktopThemeManager.ResolvePalette("lookbook", kv.Key, 70);
            Assert.False(pal.IsDark);
            Assert.Equal(kv.Value.Surface, pal.SurfaceBg);
            Assert.Equal(kv.Value.Card, pal.CardBg);
            Assert.Equal(kv.Value.Accent, pal.Accent);
            // Pastel surface MUST NOT be dimmed/grayed in ResolvePalette; brightness is handled exclusively by top-level dimmer!
            var pal100 = DesktopThemeManager.ResolvePalette("lookbook", kv.Key, 100);
            Assert.Equal(pal100.SurfaceBg, pal.SurfaceBg);
            Assert.Equal(pal100.CardBg, pal.CardBg);
        }

        // 2. All 8 Lookbook cover gradients & 3-point radial glows are distinct per accent color
        Assert.Equal(8, DesktopThemeManager.ThemeColors.Select(c => DesktopThemeManager.ResolveLookbookCoverStops(c).Stop0).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(8, DesktopThemeManager.ThemeColors.Select(c => DesktopThemeManager.ResolveLookbookGlowColors(c).Glow1).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // 3. Archive palette preserves clean white stage + distinct azure app/sidebar surfaces
        var arcDef = DesktopThemeManager.ResolvePalette("archive", "default", 85);
        Assert.False(arcDef.IsDark);
        Assert.Equal("#EEF7FD", arcDef.AppBg);
        Assert.Equal("#FFFFFF", arcDef.SurfaceBg);
        Assert.Equal("#0077B6", arcDef.Accent);
        Assert.Equal(arcDef.SurfaceBg, DesktopThemeManager.ResolvePalette("archive", "default", 100).SurfaceBg);

        // 4. Top-level soft dimmer formula 1:1 Web useThemeBrightness.js
        var lb100 = DesktopThemeManager.ComputeThemeDimOverlay("lookbook", 100);
        Assert.False(lb100.Active);
        Assert.Equal(0.0, lb100.Opacity);

        var lb50 = DesktopThemeManager.ComputeThemeDimOverlay("lookbook", 50);
        Assert.True(lb50.Active);
        Assert.Equal("#161014", lb50.HexColor);
        Assert.Equal(0.425, lb50.Opacity, 4);

        var arc85 = DesktopThemeManager.ComputeThemeDimOverlay("archive", 85);
        Assert.True(arc85.Active);
        Assert.Equal("#0E1826", arc85.HexColor);
        Assert.Equal(0.1275, arc85.Opacity, 4);

        foreach (string classicMode in new[] { "dark", "midnight", "light", "system" })
        {
            var dim = DesktopThemeManager.ComputeThemeDimOverlay(classicMode, 60);
            Assert.False(dim.Active);
        }

        // 5. GameLogViewMode normalization & round-trip persistence
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "gamelog-runtime-persist"));
        var cfg = new DesktopConfig();
        Assert.Equal("table", cfg.GameLogViewMode);
        cfg.GameLogViewMode = "sessions";
        store.SaveConfig(cfg);
        Assert.Equal("sessions", store.LoadConfig().GameLogViewMode);
        cfg.GameLogViewMode = "TABLE";
        store.SaveConfig(cfg);
        Assert.Equal("table", store.LoadConfig().GameLogViewMode);
        cfg.GameLogViewMode = "garbage";
        store.SaveConfig(cfg);
        Assert.Equal("table", store.LoadConfig().GameLogViewMode);
    }

    [Fact]
    public void ChatTranslator_UtilsContracts_SanitizeComposePortsPromptsModels_AndXamlGuards()
    {
        // 1. Official 13 chat languages, 18 bio languages (incl. cs/hu from locales.js), and 6 Cloudflare Workers AI presets (4 free + 2 paid)
        Assert.Equal(13, Batch1ImageProcessor.ChatTranslatorLanguages.Count);
        Assert.Contains(Batch1ImageProcessor.ChatTranslatorLanguages, l => l.Code == "vi");
        Assert.Contains(Batch1ImageProcessor.ChatTranslatorLanguages, l => l.Code == "id");
        Assert.Equal(18, Batch1ImageProcessor.BioLanguageOptions.Count);
        Assert.Contains(Batch1ImageProcessor.BioLanguageOptions, l => l.Code == "cs");
        Assert.Contains(Batch1ImageProcessor.BioLanguageOptions, l => l.Code == "hu");
        Assert.Equal(6, Batch1ImageProcessor.CloudflareAiTranslationPresets.Count);
        Assert.Equal(4, Batch1ImageProcessor.CloudflareAiTranslationPresets.Count(p => !p.IsPaid));
        Assert.Equal(2, Batch1ImageProcessor.CloudflareAiTranslationPresets.Count(p => p.IsPaid));
        Assert.Equal("自动检测", Batch1ImageProcessor.GetChatLanguageLabel("auto"));
        Assert.Equal("日本語", Batch1ImageProcessor.GetChatLanguageLabel("ja"));

        // 2. SanitizeOscChatboxText: strips control chars, clamps 9 lines and 144 Unicode runes
        var ctrlCleaned = Batch1ImageProcessor.SanitizeOscChatboxText("Hello\x00\x07\r\nWorld\x1F");
        Assert.Equal("Hello\nWorld", ctrlCleaned.Text);
        Assert.Equal(2, ctrlCleaned.LineCount);
        Assert.False(ctrlCleaned.Truncated);

        string tenLines = string.Join("\n", Enumerable.Range(1, 11).Select(i => $"L{i}"));
        var lineClamped = Batch1ImageProcessor.SanitizeOscChatboxText(tenLines);
        Assert.True(lineClamped.Truncated);
        Assert.Equal(9, lineClamped.LineCount);

        string longRunes = new string('あ', 150);
        var runeClamped = Batch1ImageProcessor.SanitizeOscChatboxText(longRunes);
        Assert.True(runeClamped.Truncated);
        Assert.Equal(144, runeClamped.CharCount);

        // 3. ComposeOscChatboxPayload: all 4 modes + legacy desktop aliases
        Assert.Equal("translated_and_source", Batch1ImageProcessor.NormalizeChatDisplayMode("both"));
        Assert.Equal("source_and_translated", Batch1ImageProcessor.NormalizeChatDisplayMode("source_first"));
        Assert.Equal("Hello\n(你好)", Batch1ImageProcessor.ComposeOscChatboxPayload("你好", "Hello", "translated_and_source").Text);
        Assert.Equal("你好\n(Hello)", Batch1ImageProcessor.ComposeOscChatboxPayload("你好", "Hello", "source_and_translated").Text);
        Assert.Equal("Hello", Batch1ImageProcessor.ComposeOscChatboxPayload("你好", "Hello", "translated_only").Text);
        Assert.Equal("你好", Batch1ImageProcessor.ComposeOscChatboxPayload("你好", "Hello", "source_only").Text);

        // 4. Port parsing, clamping, and relay conflict guard
        Assert.Equal(9000, Batch1ImageProcessor.ParseOscPortString("9000"));
        Assert.Equal(65535, Batch1ImageProcessor.ParseOscPortString("65535"));
        Assert.Equal(9000, Batch1ImageProcessor.ParseOscPortString("80", 9000));
        Assert.Equal(9002, Batch1ImageProcessor.ParseOscPortString("abc", 9002));
        Assert.True(Batch1ImageProcessor.HasOscPortConflict(listenEnabled: true, forwardToVrchat: true, listenPort: 9000, sendPort: 9000));
        Assert.False(Batch1ImageProcessor.HasOscPortConflict(listenEnabled: true, forwardToVrchat: false, listenPort: 9000, sendPort: 9000));
        Assert.False(Batch1ImageProcessor.HasOscPortConflict(listenEnabled: true, forwardToVrchat: true, listenPort: 9002, sendPort: 9000));

        // 5. Public HTTPS SSRF guard + OpenAI `/models` resolver & prompt builder
        Assert.True(Batch1ImageProcessor.IsValidPublicHttpsUrl("https://api.openai.com/v1/chat/completions"));
        Assert.False(Batch1ImageProcessor.IsValidPublicHttpsUrl("http://api.openai.com/v1/chat/completions"));
        Assert.False(Batch1ImageProcessor.IsValidPublicHttpsUrl("file:///etc/passwd"));
        Assert.False(Batch1ImageProcessor.IsValidPublicHttpsUrl("https://localhost/v1/chat/completions"));
        Assert.False(Batch1ImageProcessor.IsValidPublicHttpsUrl("https://127.0.0.1/v1/chat/completions"));
        Assert.False(Batch1ImageProcessor.IsValidPublicHttpsUrl("https://192.168.1.10/v1/chat/completions"));
        Assert.False(Batch1ImageProcessor.IsValidPublicHttpsUrl("https://169.254.169.254/latest/meta-data"));
        Assert.False(Batch1ImageProcessor.IsValidPublicHttpsUrl("https://[::1]/v1/chat/completions"));
        Assert.False(Batch1ImageProcessor.IsValidPublicHttpsUrl("https://user:pass@api.openai.com/v1/chat/completions"));
        Assert.Equal("https://api.openai.com/v1/models", Batch1ImageProcessor.ResolveOpenAiModelsUrl("https://api.openai.com/v1/chat/completions"));
        Assert.Equal("https://api.example.com/v1/models", Batch1ImageProcessor.ResolveOpenAiModelsUrl("https://api.example.com/v1/models"));
        Assert.Equal("https://api.example.com/custom/models", Batch1ImageProcessor.ResolveOpenAiModelsUrl("https://api.example.com/custom"));
        Assert.Equal(string.Empty, Batch1ImageProcessor.ResolveOpenAiModelsUrl("http://api.openai.com/v1/chat/completions"));
        Assert.Equal(string.Empty, Batch1ImageProcessor.ResolveOpenAiModelsUrl("https://127.0.0.1:8080/v1/chat/completions"));
        string prompt = Batch1ImageProcessor.BuildChatTranslationPrompt("zh-CN", "ja");
        Assert.Contains("Simplified Chinese", prompt, StringComparison.Ordinal);
        Assert.Contains("Japanese", prompt, StringComparison.Ordinal);

        // 6. Static XAML & Code-Behind Guards: zero truncated NumericUpDown gear flyout, Tunnel Enter, official Google URL, async void try/catch, 401 & anti-double-chime
        string repoDesktopDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "VRCX.Desktop"));
        string toolsXaml = File.ReadAllText(Path.Combine(repoDesktopDir, "Views", "Pages", "ToolsWorkspaceView.axaml"));
        int chatIdx = toolsXaml.IndexOf("VIEW 16: CHAT TRANSLATOR", StringComparison.Ordinal);
        Assert.True(chatIdx > 0);
        string chatXaml = toolsXaml[chatIdx..];
        Assert.DoesNotContain("NumericUpDown", chatXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("翻译与 OSC 配置", chatXaml, StringComparison.Ordinal);
        Assert.Contains("ToggleSwitch Classes=\"chat-switch\"", chatXaml, StringComparison.Ordinal);
        Assert.Contains("WorkersAiQuotaSweepAngle", chatXaml, StringComparison.Ordinal);
        Assert.Contains("ChatQuickPhrases", chatXaml, StringComparison.Ordinal);
        Assert.Contains("SendPreviewToVrchatCommand", chatXaml, StringComparison.Ordinal);
        Assert.Contains("云端 OSC 设置", toolsXaml, StringComparison.Ordinal);

        string toolsCs = File.ReadAllText(Path.Combine(repoDesktopDir, "Views", "Pages", "ToolsWorkspaceView.axaml.cs"));
        Assert.Contains("RoutingStrategies.Tunnel", toolsCs, StringComparison.Ordinal);
        Assert.Contains("_suppressTopLoad", toolsCs, StringComparison.Ordinal);

        string oscDlgXaml = File.ReadAllText(Path.Combine(repoDesktopDir, "Views", "Dialogs", "CloudOscSettingsDialog.axaml"));
        Assert.Contains("x:Name=\"SendPortBox\" Width=\"96\"", oscDlgXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ListenPortBox\" Width=\"96\"", oscDlgXaml, StringComparison.Ordinal);
        Assert.Contains("桌面端 OSC 监听中继", oscDlgXaml, StringComparison.Ordinal);
        Assert.Contains("聊天框发送选项", oscDlgXaml, StringComparison.Ordinal);

        string transDlgXaml = File.ReadAllText(Path.Combine(repoDesktopDir, "Views", "Dialogs", "TranslationApiDialog.axaml"));
        Assert.Contains("Cloudflare Workers AI（内置免密钥）", transDlgXaml, StringComparison.Ordinal);
        Assert.Contains("获取大语言模型列表", transDlgXaml, StringComparison.Ordinal);
        Assert.Contains("API 密钥（可选）", transDlgXaml, StringComparison.Ordinal);

        string transDlgCs = File.ReadAllText(Path.Combine(repoDesktopDir, "Views", "Dialogs", "TranslationApiDialog.axaml.cs"));
        Assert.Contains("https://translatepress.com/docs/automatic-translation/generate-google-api-key/", transDlgCs, StringComparison.Ordinal);
        Assert.DoesNotContain("youtube.com", transDlgCs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("catch (Exception ex)", transDlgCs, StringComparison.Ordinal);

        string chatVmCs = File.ReadAllText(Path.Combine(repoDesktopDir, "ViewModels", "MainViewModel.ChatTranslator.cs"));
        Assert.Contains("ResolveEffectiveOscSendRoute()", chatVmCs, StringComparison.Ordinal);
        Assert.Contains("sendToVrc: false", chatVmCs, StringComparison.Ordinal);
        Assert.Contains("sendToVrc: OscEnabled", chatVmCs, StringComparison.Ordinal);
        Assert.Contains("ApplyCloudChatConfig(new ChatTranslatorCloudConfigDto())", chatVmCs, StringComparison.Ordinal);
        Assert.Contains("UpdateChatPollTimerState()", chatVmCs, StringComparison.Ordinal);
        Assert.Contains("EnsureCloudTranslationApiLoadedAsync", chatVmCs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CloudWorkerClient_ChatTranslatorEndpoints_ConfigMessagesSendPatchDeleteQuota_AndThreeProviders()
    {
        var store = new DesktopConfigStore(Path.Combine(_tempDir, "chat-translator-api"));
        var cfg = new DesktopConfig
        {
            CloudUrl = "https://cloud.example.test",
            SyncSecret = "vrcx_sync_0123456789abcdef0123456789abcdef",
            CloudAuthMode = DesktopCloudAuthModes.SyncKey
        };

        var capturedRequests = new List<(string Method, string PathAndQuery, string Body)>();
        bool simulateQuotaExhausted = false;
        bool simulateForbiddenTarget = false;
        bool simulateDeleteNetworkError = false;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            string bodyStr = req.Content != null ? await req.Content.ReadAsStringAsync() : string.Empty;
            string pq = req.RequestUri!.PathAndQuery;
            capturedRequests.Add((req.Method.Method, pq, bodyStr));

            if (req.RequestUri.AbsolutePath == "/api/chat/config" && req.Method == HttpMethod.Get)
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        chatDbDedicated = true,
                        config = new
                        {
                            oscEnabled = true,
                            oscSendPort = 9000,
                            oscListenEnabled = true,
                            oscListenPort = 9002,
                            oscForwardToVrchat = true,
                            translateEnabled = true,
                            sourceLang = "zh-CN",
                            targetLang = "ja",
                            displayMode = "translated_and_source",
                            immediate = true,
                            playSfx = false,
                            syncTyping = true,
                            autoTranslateDesktop = true,
                            targetDeviceId = "dev_win_01"
                        }
                    }
                });
            }

            if (req.RequestUri.AbsolutePath == "/api/chat/config" && req.Method == HttpMethod.Put)
            {
                var sent = JObject.Parse(bodyStr);
                return JsonOk(new { ok = true, data = new { chatDbDedicated = true, config = sent } });
            }

            if (req.RequestUri.AbsolutePath == "/api/chat/messages" && req.Method == HttpMethod.Get)
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        hasMore = true,
                        nextBefore = "2026-11-30T10:00:00.000Z",
                        nextBeforeId = "msg_01",
                        chatDbDedicated = true,
                        devices = new[]
                        {
                            new
                            {
                                deviceId = "dev_win_01",
                                deviceName = "Gaming-PC",
                                online = true,
                                realtimeConnected = true,
                                vrcRunning = true,
                                osc = new { enabled = true, sendPort = 9000, listenEnabled = true, listenPort = 9002, forwardToVrchat = true, listenError = "" }
                            }
                        },
                        workersAiQuota = new
                        {
                            utcDate = "2026-11-30",
                            dailyFreeNeurons = 10000,
                            usedNeurons = 1500,
                            remainingNeurons = 8500,
                            remainingPercent = 85.0,
                            requestsToday = 42,
                            cachedHitsToday = 9,
                            exhausted = false
                        },
                        messages = new[]
                        {
                            new
                            {
                                id = "msg_01",
                                direction = "web_to_vrc",
                                sourceText = "你好世界",
                                translatedText = "Hello world",
                                sentText = "Hello world\n(你好世界)",
                                sourceLang = "zh-CN",
                                targetLang = "en",
                                displayMode = "translated_and_source",
                                oscPort = 9000,
                                status = "sent",
                                createdAt = "2026-11-30T10:00:00.000Z"
                            }
                        }
                    }
                });
            }

            if (req.RequestUri.AbsolutePath == "/api/chat/send" && req.Method == HttpMethod.Post)
            {
                var sent = JObject.Parse(bodyStr);
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        deliveryStatus = "dispatched",
                        message = new
                        {
                            id = "msg_02",
                            direction = "web_to_vrc",
                            sourceText = sent.Value<string>("sourceText"),
                            translatedText = sent.Value<string>("translatedText"),
                            sentText = sent.Value<string>("sentText"),
                            targetLang = sent.Value<string>("targetLang"),
                            status = "dispatched",
                            createdAt = "2026-11-30T10:05:00.000Z"
                        }
                    }
                });
            }

            if (req.RequestUri.AbsolutePath == "/api/chat/typing" && req.Method == HttpMethod.Post)
            {
                return JsonOk(new { ok = true, data = new { dispatched = true } });
            }

            if (req.RequestUri.AbsolutePath == "/api/chat/messages/msg_01" && req.Method == HttpMethod.Patch)
            {
                var patchBody = JObject.Parse(bodyStr);
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        message = new
                        {
                            id = "msg_01",
                            direction = "desktop_sync",
                            sourceText = "你好世界",
                            translatedText = patchBody.Value<string>("translatedText"),
                            targetLang = patchBody.Value<string>("targetLang"),
                            status = "synced",
                            createdAt = "2026-11-30T10:00:00.000Z"
                        }
                    }
                });
            }

            if (req.RequestUri.AbsolutePath == "/api/chat/messages" && req.Method == HttpMethod.Delete)
            {
                if (simulateDeleteNetworkError)
                {
                    throw new HttpRequestException("Connection refused (127.0.0.1:443)");
                }
                return JsonOk(new { ok = true, data = new { deleted = true } });
            }

            if (req.RequestUri.AbsolutePath == "/api/chat/translate/workers-ai" && req.Method == HttpMethod.Post)
            {
                if (simulateQuotaExhausted)
                {
                    // Exact Worker status 402 with `error.quota` preserving today's request & cache stats
                    return new HttpResponseMessage((HttpStatusCode)402)
                    {
                        Content = new StringContent(
                            JsonConvert.SerializeObject(new
                            {
                                ok = false,
                                error = new
                                {
                                    code = "WORKERS_AI_QUOTA_EXHAUSTED",
                                    message = "quota reached",
                                    quota = new { dailyFreeNeurons = 10000, usedNeurons = 10000, remainingNeurons = 0, remainingPercent = 0, requestsToday = 43, cachedHitsToday = 9, exhausted = true }
                                }
                            }),
                            Encoding.UTF8,
                            "application/json")
                    };
                }
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        translatedText = "こんにちは世界",
                        quota = new { dailyFreeNeurons = 10000, usedNeurons = 1502, remainingNeurons = 8498, remainingPercent = 85.0, requestsToday = 43, cachedHitsToday = 9, exhausted = false }
                    }
                });
            }

            if (req.RequestUri.AbsolutePath == "/api/vrc/execute" && req.Method == HttpMethod.Post)
            {
                if (simulateForbiddenTarget)
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent(
                            JsonConvert.SerializeObject(new { ok = false, error = new { code = "FORBIDDEN_TARGET", message = "Target host is not allowed" } }),
                            Encoding.UTF8,
                            "application/json")
                    };
                }
                var execBody = JObject.Parse(bodyStr);
                string url = execBody.Value<string>("url") ?? string.Empty;
                if (url.Contains("translation.googleapis.com", StringComparison.Ordinal))
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "{\"data\":{\"translations\":[{\"translatedText\":\"Bonjour\"}]}}" } });
                }
                if (url.EndsWith("/models", StringComparison.Ordinal))
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "{\"data\":[{\"id\":\"gpt-4o-mini\"},{\"id\":\"claude-3-haiku\"}]}" } });
                }
                if (url.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    return JsonOk(new { ok = true, data = new { status = 200, data = "{\"choices\":[{\"message\":{\"content\":\"你好，世界\"}}]}" } });
                }
            }

            if (req.RequestUri.AbsolutePath == "/api/bootstrap" && req.Method == HttpMethod.Get)
            {
                return JsonOk(new
                {
                    ok = true,
                    data = new
                    {
                        part = "core",
                        configs = new Dictionary<string, string>
                        {
                            ["config:vrcx_biolanguage"] = "ja",
                            ["config:vrcx_translationapi"] = "true",
                            ["config:vrcx_translationapitype"] = "openai",
                            ["config:vrcx_translationapikey"] = "sk-test-token",
                            ["config:vrcx_translationgoogleapikey"] = "g-test-token",
                            ["config:vrcx_translationapiendpoint"] = "https://api.openai.com/v1/chat/completions",
                            ["config:vrcx_translationapimodel"] = "gpt-4o-mini",
                            ["config:vrcx_translationapiprompt"] = "Be concise",
                            ["config:vrcx_translationcloudflaremodel"] = "@cf/meta/llama-3.2-3b-instruct",
                            ["config:vrcx_translationcloudflareprompt"] = "Short chatbox"
                        }
                    }
                });
            }

            if (req.RequestUri.AbsolutePath == "/api/config/bundle" && req.Method == HttpMethod.Put)
            {
                return JsonOk(new { ok = true, data = new { saved = true } });
            }

            return JsonOk(new { ok = true, data = new { } });
        });

        using var direct = new LocalVrcDirectClient(store);
        using var client = new CloudWorkerClient(store, direct, new HttpClient(handler));

        // 1. GET & PUT /api/chat/config
        var (loadedCfg, dedicated) = await client.FetchChatTranslatorConfigAsync(cfg);
        Assert.True(dedicated);
        Assert.NotNull(loadedCfg);
        Assert.Equal(9002, loadedCfg!.OscListenPort);
        Assert.Equal("dev_win_01", loadedCfg.TargetDeviceId);

        loadedCfg.OscSendPort = 9010;
        var (savedCfg, _) = await client.SaveChatTranslatorConfigAsync(cfg, loadedCfg);
        Assert.NotNull(savedCfg);
        Assert.Equal(9010, savedCfg!.OscSendPort);

        // 2. GET /api/chat/messages (page + cursor + devices + quota)
        var page = await client.FetchChatMessagesPageAsync(cfg, limit: 20, heartbeat: true);
        Assert.True(page.HasMore);
        Assert.Equal("msg_01", page.NextBeforeId);
        Assert.Single(page.Messages);
        Assert.NotNull(page.Devices);
        Assert.Single(page.Devices!);
        Assert.True(page.Devices![0].RealtimeConnected);
        Assert.NotNull(page.WorkersAiQuota);
        Assert.Equal(8500, page.WorkersAiQuota!.RemainingNeurons);

        // 3. POST /api/chat/send, /api/chat/typing, PATCH /api/chat/messages/{id}, DELETE single & all
        var sendRes = await client.SendCloudChatMessageAsync(cfg, "你好", "Hello", "Hello\n(你好)", "zh-CN", "en", "translated_and_source", true, true, 9000, "dev_win_01");
        Assert.True(sendRes.Ok);
        Assert.Equal("dispatched", sendRes.DeliveryStatus);
        Assert.Equal("msg_02", sendRes.Message!.Id);

        await client.SendCloudChatTypingAsync(cfg, true, 9000, "dev_win_01");
        var patched = await client.PatchCloudChatMessageTranslationAsync(cfg, "msg_01", "こんにちは世界", "ja");
        Assert.NotNull(patched);
        Assert.Equal("こんにちは世界", patched!.TranslatedText);

        var (delOneOk, _) = await client.DeleteCloudChatMessageAsync(cfg, "msg_01");
        var (delAllOk, _) = await client.DeleteCloudChatMessageAsync(cfg, null);
        Assert.True(delOneOk);
        Assert.True(delAllOk);
        Assert.Contains(capturedRequests, r => r.Method == "DELETE" && r.PathAndQuery == "/api/chat/messages?id=msg_01");
        Assert.Contains(capturedRequests, r => r.Method == "DELETE" && r.PathAndQuery == "/api/chat/messages");

        // Delete network failure MUST return localized Chinese (never raw English HttpRequestException)
        simulateDeleteNetworkError = true;
        var (delNetOk, delNetErr) = await client.DeleteCloudChatMessageAsync(cfg, "msg_01");
        Assert.False(delNetOk);
        Assert.DoesNotContain("Connection refused", delNetErr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("拒绝连接", delNetErr, StringComparison.Ordinal);
        simulateDeleteNetworkError = false;

        // 4. Unified 3-provider translation + 402 quota exhaustion (preserving daily stats) + SSRF/FORBIDDEN_TARGET guards + OpenAI models fetch
        var cfRes = await client.TranslateTextUnifiedAsync(cfg, new CloudTranslationApiConfigDto { TranslationApiType = "cloudflare", TranslationApiEnabled = true }, "你好世界", "ja", "zh-CN");
        Assert.True(cfRes.Ok);
        Assert.Equal("こんにちは世界", cfRes.TranslatedText);
        Assert.Equal(8498, cfRes.Quota!.RemainingNeurons);

        simulateQuotaExhausted = true;
        var cfExhausted = await client.TranslateTextUnifiedAsync(cfg, new CloudTranslationApiConfigDto { TranslationApiType = "cloudflare", TranslationApiEnabled = true }, "你好世界", "ja", "zh-CN");
        Assert.False(cfExhausted.Ok);
        Assert.True(cfExhausted.QuotaExhausted);
        Assert.Contains("10,000 Neurons", cfExhausted.ErrorMessage, StringComparison.Ordinal);
        Assert.True(cfExhausted.Quota!.Exhausted);
        Assert.Equal(43, cfExhausted.Quota.RequestsToday);
        Assert.Equal(9, cfExhausted.Quota.CachedHitsToday);
        simulateQuotaExhausted = false;

        var googleRes = await client.TranslateTextUnifiedAsync(cfg, new CloudTranslationApiConfigDto { TranslationApiType = "google", TranslationApiEnabled = true, TranslationGoogleApiKey = "g-test-token" }, "Hello", "fr");
        Assert.True(googleRes.Ok);
        Assert.Equal("Bonjour", googleRes.TranslatedText);

        var openAiRes = await client.TranslateTextUnifiedAsync(cfg, new CloudTranslationApiConfigDto { TranslationApiType = "openai", TranslationApiEnabled = true, TranslationApiEndpoint = "https://api.openai.com/v1/chat/completions", TranslationApiModel = "gpt-4o-mini", TranslationApiKey = "sk-test" }, "Hello world", "zh-CN", allowWhenDisabled: true, isTestEndpoint: true);
        Assert.True(openAiRes.Ok);
        Assert.Equal("你好，世界", openAiRes.TranslatedText);
        Assert.Contains(capturedRequests, r => r.PathAndQuery == "/api/vrc/execute" && r.Body.Contains("\"translationTestEndpoint\":true", StringComparison.Ordinal));

        // Client-side SSRF & plaintext HTTP guards reject before sending any HTTP request
        int reqCountBeforeReject = capturedRequests.Count;
        var httpBlocked = await client.TranslateTextUnifiedAsync(cfg, new CloudTranslationApiConfigDto { TranslationApiType = "openai", TranslationApiEnabled = true, TranslationApiEndpoint = "http://api.openai.com/v1/chat/completions", TranslationApiModel = "gpt-4o-mini" }, "Hi", "zh-CN");
        var loopbackBlocked = await client.FetchOpenAiTranslationModelsAsync(cfg, "https://127.0.0.1:8080/v1/chat/completions", "sk-test");
        Assert.False(httpBlocked.Ok);
        Assert.Contains("公网 https://", httpBlocked.ErrorMessage, StringComparison.Ordinal);
        Assert.False(loopbackBlocked.Ok);
        Assert.Contains("公网 https://", loopbackBlocked.Error, StringComparison.Ordinal);
        Assert.Equal(reqCountBeforeReject, capturedRequests.Count);

        // Cloud 403 FORBIDDEN_TARGET localizes cleanly to Chinese SSRF guidance
        simulateForbiddenTarget = true;
        var forbiddenRes = await client.TranslateTextUnifiedAsync(cfg, new CloudTranslationApiConfigDto { TranslationApiType = "openai", TranslationApiEnabled = true, TranslationApiEndpoint = "https://unlisted.example.com/v1/chat/completions", TranslationApiModel = "gpt-4o-mini" }, "Hi", "zh-CN");
        Assert.False(forbiddenRes.Ok);
        Assert.Contains("公网 https://", forbiddenRes.ErrorMessage, StringComparison.Ordinal);
        simulateForbiddenTarget = false;

        var (modelsOk, models, _) = await client.FetchOpenAiTranslationModelsAsync(cfg, "https://api.openai.com/v1/chat/completions", "sk-test");
        Assert.True(modelsOk);
        Assert.Equal(new[] { "claude-3-haiku", "gpt-4o-mini" }, models.ToArray());

        // 5. GET /api/bootstrap?part=core & PUT /api/config/bundle with STRICT per-provider key isolation (never overwrites other engines' API keys!)
        var apiCfg = await client.FetchCloudTranslationApiConfigAsync(cfg);
        Assert.NotNull(apiCfg);
        Assert.Equal("ja", apiCfg!.BioLanguage);
        Assert.Equal("openai", apiCfg.TranslationApiType);
        Assert.Equal("@cf/meta/llama-3.2-3b-instruct", apiCfg.TranslationCloudflareModel);
        Assert.Equal("Short chatbox", apiCfg.TranslationCloudflarePrompt);

        // Saving OpenAI writes ONLY OpenAI keys (never touches Google or Cloudflare keys)
        await client.SaveCloudTranslationApiConfigAsync(cfg, apiCfg);
        var openAiPut = capturedRequests.Last(r => r.Method == "PUT" && r.PathAndQuery == "/api/config/bundle");
        Assert.Contains("\"bundleKey\":\"vrcx_config\"", openAiPut.Body, StringComparison.Ordinal);
        Assert.Contains("\"config:vrcx_translationapitype\":\"openai\"", openAiPut.Body, StringComparison.Ordinal);
        Assert.Contains("\"config:vrcx_translationapikey\":\"sk-test-token\"", openAiPut.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("config:vrcx_translationgoogleapikey", openAiPut.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("config:vrcx_translationcloudflaremodel", openAiPut.Body, StringComparison.Ordinal);

        // Saving Cloudflare writes ONLY Cloudflare keys (never clears OpenAI/Google API keys!)
        var cfOnlyCfg = new CloudTranslationApiConfigDto
        {
            BioLanguage = "zh-CN",
            TranslationApiEnabled = true,
            TranslationApiType = "cloudflare",
            TranslationCloudflareModel = "@cf/zai-org/glm-4.7-flash",
            TranslationCloudflarePrompt = "Concise"
        };
        await client.SaveCloudTranslationApiConfigAsync(cfg, cfOnlyCfg);
        var cfPut = capturedRequests.Last(r => r.Method == "PUT" && r.PathAndQuery == "/api/config/bundle");
        Assert.Contains("\"config:vrcx_translationcloudflaremodel\":\"@cf/zai-org/glm-4.7-flash\"", cfPut.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("config:vrcx_translationapikey", cfPut.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("config:vrcx_translationgoogleapikey", cfPut.Body, StringComparison.Ordinal);

        // Saving Google writes ONLY Google key (never touches OpenAI/Cloudflare keys)
        var googleOnlyCfg = new CloudTranslationApiConfigDto
        {
            BioLanguage = "en",
            TranslationApiEnabled = true,
            TranslationApiType = "google",
            TranslationGoogleApiKey = "g-new-key"
        };
        await client.SaveCloudTranslationApiConfigAsync(cfg, googleOnlyCfg);
        var googlePut = capturedRequests.Last(r => r.Method == "PUT" && r.PathAndQuery == "/api/config/bundle");
        Assert.Contains("\"config:vrcx_translationgoogleapikey\":\"g-new-key\"", googlePut.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("config:vrcx_translationapikey", googlePut.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("config:vrcx_translationcloudflaremodel", googlePut.Body, StringComparison.Ordinal);
    }

    private static HttpResponseMessage JsonOk(object obj) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonConvert.SerializeObject(obj), Encoding.UTF8, "application/json")
    };
}
