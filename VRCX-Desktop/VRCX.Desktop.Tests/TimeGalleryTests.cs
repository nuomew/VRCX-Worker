using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using Xunit;

namespace VRCX.Desktop.Tests;

public sealed class TimeGalleryTests
{
    private static readonly DateTime Day = new(2026,12,12);
    private static string At(int minutes) => new DateTimeOffset(Day.AddMinutes(minutes)).ToString("O");
    private static JObject Log(string type, int minute, string id = "", long ms = 0, string room = "world:12") =>
        JObject.FromObject(new { type, created_at = At(minute), user_id = id, worldName = "Private world", location = room, time = ms });
    private static JObject Photo(string id, int minute, string room = "12") => JObject.FromObject(new
    {
        id, taken_at = At(minute), world_id = "world", instance_id = room, r2_thumb_key = "b2:thumb",
        players_json = "[{\"id\":\"visitor\",\"name\":\"Visitor\"}]"
    });

    [Fact]
    public void SplitVisitsClipFriendsAndExcludeSelfAndOtherRooms()
    {
        var history = new GalleryHistory([
            Log("OnPlayerJoined",-5,"friend"), Log("OnPlayerJoined",-9,"self"), Log("Location",-10,ms:3600000),
            Log("OnPlayerJoined",-4,"wrong",room:"world:2"), Log("OnPlayerLeft",3,"friend"), Log("Location",5)],
            [Photo("match",2,"12~friends"),Photo("wrong",2,"123"),Photo("late",8)],[],"self",new Dictionary<string,string>());
        Assert.Equal(3,history.Stops.Count);
        Assert.Equal(TimeSpan.FromMinutes(5),history.Stops[0].Together.Single().Value);
        Assert.Equal(TimeSpan.FromMinutes(3),history.Stops[1].Together["friend"]);
        Assert.Equal(TimeSpan.FromMinutes(5),history.Stops[1].Duration);
        Assert.Equal(TimeSpan.Zero,history.Stops[2].Duration);
        Assert.Equal("match",history.Photos.Single(p => p.Visit != null).Id);
        Assert.Equal("Visitor",history.Photos[0].Players["visitor"]);
        Assert.DoesNotContain(history.Stops,s => s.Together.ContainsKey("visitor"));
    }

    [Fact]
    public void InvalidOrOtherOwnersPrivateMarksNeverSurfaceEvenInPersonalAlbum()
    {
        var storage = new JObject
        {
            ["timeGallery:me:photo:1"] = "{\"private\":true}",
            ["timeGallery:other:photo:2"] = "{\"private\":true}",
            ["timeGallery:me:photo:2"] = "{\"private\":true}",
            ["timeGallery:me:photo:3"] = "{",
            ["timeGallery:other:photo:4"] = "{\"private\":\"true\"}",
            ["timeGallery:other:photo:5"] = new JObject(),
            ["timeGallery:other:day:2026-12-12"] = "\"other\""
        };
        Assert.Throws<InvalidDataException>(() => new GalleryMarks(null,"me"));
        var m = new GalleryMarks(storage,"me");
        Assert.Null(m["day:2026-12-12"]);
        Assert.False(m.Visible("1"));
        Assert.True(m.Visible("1",true));
        Assert.False(new GalleryMarks(storage,"").Visible("1"));
        foreach (string id in new[] { "2","3","4","5" }) { Assert.False(m.Visible(id)); Assert.False(m.Visible(id,true)); }
        Assert.True(m.Visible("6"));
    }

    [Fact]
    public void AnonymousReportClipsToRangeAndOmitsNamesPhotosAndMemos()
    {
        var friends = new Dictionary<string,string> { ["friend"] = "Private name" };
        var data = new GalleryHistory([Log("Location",-10,ms:1200000), Log("OnPlayerLeft",5,"friend",600000)],
            [Photo("1",2),Photo("2",3),Photo("3",-1)],[Log("Friend",1,"friend")],"me",friends);
        var marks = new GalleryMarks(new JObject { ["timeGallery:me:photo:2"] = "{\"private\":true}",
            ["timeGallery:me:pal:friend"] = "\"Private note\"" },"me");
        var report = new GalleryReport(data,marks,friends,Day,Day,"partial");
        Assert.Equal(TimeSpan.FromMinutes(5),report.Friends.Single().Time);
        Assert.DoesNotContain("Private",string.Join(" ",report.Lines(true)));
        Assert.Contains("Private name",string.Join(" ",report.Lines(false)));
        Assert.DoesNotContain("Private note",string.Join(" ",report.Lines(false)));
        Assert.Empty(report.Pictures(true));
        Assert.Equal("1",report.Pictures(false).Single().Id);
        Assert.Single(report.Photos);
    }

    [Fact]
    public async Task RequestsKeepBoundariesDeferredRowsAndAccountScopedWrites()
    {
        string temp = Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        var store = new DesktopConfigStore(temp);
        using var direct = new LocalVrcDirectClient(store);
        var handler = new HistoryHandler();
        using var client = new CloudWorkerClient(store,direct,new HttpClient(handler));
        var cfg = new DesktopConfig { CloudUrl = "https://example.invalid", CloudAuthMode = DesktopCloudAuthModes.Passcode,
            CloudSessionCookie = "fixture=" + Guid.NewGuid().ToString("N") };
        var pages = await client.GalleryPagesAsync(cfg,null,default);
        Assert.Equal(101,pages.Logs.Rows.Count);
        Assert.False(pages.More);
        Assert.False(pages.Incomplete);
        Assert.Equal(2,pages.Changes.Rows.Count);
        Assert.Equal(201,pages.Photos.Rows.Count);
        await client.WriteGalleryMarkAsync(cfg,"me","day:2026-12-12",new JValue("line\ntext"),default);
        Assert.Equal("\"line\\ntext\"",handler.Patch);
    }

    [Fact]
    public void NewYearActivityUsesLocalChronologicalOrder()
    {
        var data = new GalleryHistory([Log("Location",19*1440),Log("Location",20*1440)],[],[],"me",new Dictionary<string,string>());
        var report = new GalleryReport(data,new GalleryMarks(new JObject(),"me"),new Dictionary<string,string>(),
            Day.AddDays(19),Day.AddDays(20),"");
        Assert.Equal(new[] { "12-31","01-01" },report.Activity.Select(g => g.Label));
    }

    [Fact]
    public async Task DenseBoundaryWidensWithoutDroppingOrDuplicatingEventsAndLargeMediaIsRejected()
    {
        var store = new DesktopConfigStore(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")));
        using var direct = new LocalVrcDirectClient(store);
        var handler = new HistoryHandler { Dense = true };
        using var client = new CloudWorkerClient(store,direct,new HttpClient(handler));
        var cfg = new DesktopConfig { CloudUrl = "https://example.invalid", CloudAuthMode = DesktopCloudAuthModes.Passcode,
            CloudSessionCookie = "fixture=" + Guid.NewGuid().ToString("N") };
        var pages = await client.GalleryPagesAsync(cfg,null,default);
        Assert.False(pages.Incomplete);
        Assert.Equal(102,pages.Logs.Rows.Count);
        Assert.Equal(101,pages.Logs.Rows.Where(r => (string?)r["type"] == "OnPlayerJoined").Select(r => (string?)r["user_id"]).Distinct().Count());
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GalleryMediaAsync(cfg,"large",default));
        Assert.False(handler.BodyRead);
    }

    private sealed class HistoryHandler : HttpMessageHandler
    {
        private int _logs;
        public bool Dense, BodyRead;
        private sealed class LargeContent(HistoryHandler handler) : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream,TransportContext? context)
            {
                handler.BodyRead = true;
                return Task.CompletedTask;
            }
            protected override bool TryComputeLength(out long length) { length = 34*1024*1024; return true; }
        }
        public string? Patch;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var uri = request.RequestUri!;
            object response;
            switch (uri.AbsolutePath)
            {
                case "/api/media/screenshots/large":
                    Assert.Equal("?proxy=1",uri.Query);
                    var content = new LargeContent(this);
                    content.Headers.ContentType = new("image/png");
                    return new(HttpStatusCode.OK) { Content = content };
                case "/api/gamelog/query":
                    var json = JObject.Parse(await request.Content!.ReadAsStringAsync(ct));
                    if (Dense)
                    {
                        var events = Enumerable.Range(0,101).Select(i => Log("OnPlayerJoined",0,i.ToString())).Append(Log("Location",-1));
                        response = new { data = events.Take(json.Value<int>("limit")) };
                        break;
                    }
                    if (_logs++ == 0) response = new { data = Enumerable.Range(0,100).Select(i => Log("Location",-i)) };
                    else
                    {
                        Assert.True(json.Value<bool>("beforeInclusive"));
                        Assert.Equal(DateTimeOffset.Parse(At(-99)).LocalDateTime,json.Value<DateTime>("beforeCreatedAt"));
                        response = new { data = new[] { Log("Location",-99),Log("Location",-100) } };
                    }
                    break;
                case "/api/screenshots":
                    response = new { data = uri.Query.Contains("beforeId=199") ? [Photo("200",0)] :
                        Enumerable.Range(0,200).Select(i => Photo(i.ToString(),0)).ToArray() };
                    break;
                case "/api/friend-log/history":
                    response = uri.Query.Contains("skipChunks=7") ? new { data = new[] { Log("Friend",1,"user") } } :
                        new { data = new[] { Log("Friend",1,"user") }, deferredRows = new[] { Log("Unfriend",0,"user") },
                            truncated = true, nextCursor = At(1), nextSkipChunks = new[] {7} };
                    break;
                case "/api/config/bundle":
                    Patch = (string?)JObject.Parse(await request.Content!.ReadAsStringAsync(ct))["patch"]?["timeGallery:me:day:2026-12-12"];
                    response = new { ok = true };
                    break;
                default: throw new InvalidOperationException();
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(response),Encoding.UTF8,"application/json") };
        }
    }
}
