using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VRCX.Desktop.Models;

internal sealed class GalleryMarks
{
    private readonly Dictionary<string, JToken> _values = new();
    private readonly HashSet<string> _hidden = new();
    public JToken? this[string key] => _values.GetValueOrDefault(key);
    public bool Visible(string id, bool personal = false) => !_hidden.Contains(id)
        && (this["photo:" + id]?["private"]?.Value<bool>() == true) == personal;

    // Each photo can be marked by several profiles in the same storage bundle.
    public GalleryMarks(JToken? storage, string owner)
    {
        if (storage is not JObject entries) throw new InvalidDataException("无法读取相册权限");
        foreach (var item in entries.Properties())
        {
            var parts = item.Name.Split(':', 4);
            if (parts.Length != 4 || parts[0] != "timeGallery") continue;
            bool photo = parts[2] == "photo", mine = owner.Length > 0 && owner == parts[1];
            if (!photo && !mine) continue;
            try
            {
                if (item.Value.Type != JTokenType.String) throw new JsonException();
                var value = JsonConvert.DeserializeObject<JToken>(item.Value.Value<string>() ?? "",
                    new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
                if (photo && (value is not JObject || value["private"] is { Type: not JTokenType.Boolean }
                    || value["favorite"] is { Type: not JTokenType.Boolean }
                    || value["people"] is { } people && (people is not JArray || people.Any(p => p.Type != JTokenType.String))
                    || value["labels"] is { Type: not JTokenType.String }))
                {
                    _hidden.Add(parts[3]);
                    continue;
                }
                if (mine && value != null && (photo || value.Type == JTokenType.String))
                    _values[parts[2] + ":" + parts[3]] = value;
                else if (photo && value?["private"]?.Value<bool>() == true) _hidden.Add(parts[3]);
            }
            catch (Exception ex) when (ex is JsonException or InvalidCastException or ArgumentException)
            {
                if (photo) _hidden.Add(parts[3]);
            }
        }
    }
}

internal sealed record GalleryPhoto(string Id, DateTimeOffset At, string World, string Title, string Room,
    string Storage, long Bytes, Dictionary<string, string> Players)
{
    public bool HasImage => Storage != "仅元数据";
    public GalleryVisit? Visit { get; set; }
}

internal sealed record GalleryEvent(DateTimeOffset At, string Id, string Kind, string Name, string Previous = "");
internal sealed record GallerySpan(string Id, DateTimeOffset Start, DateTimeOffset End);
internal sealed class GalleryVisit(DateTimeOffset start, string location, string world, string title, long duration)
{
    public DateTimeOffset Start => start;
    public DateTimeOffset End { get; private set; } = start.AddMilliseconds(duration);
    public string Location => location;
    public string World => world;
    public string Title => title;
    public string Key => World + "@" + Start.ToUnixTimeMilliseconds();
    public List<GalleryEvent> Events { get; } = [];
    public List<GallerySpan> Spans { get; } = [];
    private readonly Dictionary<string, DateTimeOffset> _joined = new();

    public void Add(GalleryEvent e, long ms)
    {
        if (duration > 0 && e.At > End) return;
        if (e.At > End) End = e.At;
        Events.Add(e);
        if (e.Kind == "OnPlayerJoined") _joined.TryAdd(e.Id, e.At);
        else
        {
            if (!_joined.Remove(e.Id, out var from)) from = e.At.AddMilliseconds(-ms);
            Spans.Add(new(e.Id, from < Start ? Start : from, e.At));
        }
    }

    public void Close(DateTimeOffset next)
    {
        if (End > next) End = next;
        foreach (var (id, from) in _joined) Spans.Add(new(id, from, End));
        _joined.Clear();
    }
}

internal sealed record GalleryStop(GalleryVisit Visit, DateTimeOffset Start, DateTimeOffset End,
    Dictionary<string, TimeSpan> Together)
{
    public TimeSpan Duration => End - Start;
    public DateTime Day => Start.LocalDateTime.Date;
}

internal sealed class GalleryHistory
{
    public List<GalleryVisit> Visits { get; } = [];
    public List<GalleryStop> Stops { get; } = [];
    public List<GalleryPhoto> Photos { get; } = [];
    public List<GalleryEvent> Changes { get; } = [];
    public Dictionary<string, string> Names { get; } = new();
    public string Name(string id) => Names.GetValueOrDefault(id, id);
    internal static string Field(JObject r, params string[] keys) =>
        keys.Select(k => r[k]?.ToString()).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";
    internal static string Timestamp(JObject r) => Field(r, "created_at", "createdAt", "dt");
    private static DateTimeOffset? Parse(string text) => DateTimeOffset.TryParse(text,
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) && value.Year is > 1 and < 9998 ? value : null;
    private static string Room(string text) => text.Split(':')[^1].Split('~')[0];

    public GalleryHistory(IEnumerable<JObject> logs, IEnumerable<JObject> photos, IEnumerable<JObject> changes,
        string owner, IReadOnlyDictionary<string,string> friends)
    {
        foreach (var (id, name) in friends) Names[id] = name;
        foreach (var row in changes)
        {
            string id = Field(row, "userId", "user_id"), name = Field(row, "displayName", "display_name");
            if (id == "" || id == owner || Parse(Timestamp(row)) is not { } at) continue;
            if (name.Length > 0) Names.TryAdd(id, name);
            Changes.Add(new(at, id, Field(row, "type", "event"), name, Field(row, "previousDisplayName", "previous_display_name")));
        }
        GalleryVisit? active = null;
        foreach (var (row, time) in logs.Select(r => (row: r, time: Parse(Timestamp(r))))
                     .OrderBy(x => x.time).ThenByDescending(x => (string?)x.row["type"] == "Location"))
        {
            if (time is not { } at) continue;
            string kind = Field(row,"type"), location = Field(row,"location");
            if (!long.TryParse(Field(row,"time"), out long ms) || ms is <= 0 or >= 31536000000) ms = 0;
            if (kind == "Location")
            {
                string world = Field(row, "worldId", "world_id");
                if (world.Length == 0) world = location.Split(':')[0];
                if (active?.Start == at && active.Location == location && active.World == world) continue;
                active?.Close(at);
                active = new(at, location, world, Field(row,"worldName","world_name"), ms);
                Visits.Add(active);
                continue;
            }
            string id = Field(row, "userId", "user_id"), name = Field(row, "displayName", "display_name");
            if (active == null || kind is not ("OnPlayerJoined" or "OnPlayerLeft") || id == "" || id == owner ||
                location != "" && active.Location != "" && location != active.Location) continue;
            if (name != "") Names.TryAdd(id, name);
            active.Add(new(at, id, kind, name), ms);
        }
        active?.Close(DateTimeOffset.MaxValue);
        foreach (var visit in Visits)
        {
            var from = visit.Start;
            do
            {
                DateTimeOffset midnight = new(from.LocalDateTime.Date.AddDays(1));
                var until = midnight < visit.End ? midnight : visit.End;
                var together = new Dictionary<string,TimeSpan>();
                foreach (var span in visit.Spans)
                {
                    if (span.End < from || span.Start > until || span.Start == midnight ||
                        span.End == from && span.Start < from) continue;
                    var elapsed = (span.End < until ? span.End : until) - (span.Start > from ? span.Start : from);
                    together[span.Id] = together.GetValueOrDefault(span.Id) + elapsed;
                }
                Stops.Add(new(visit, from, until, together));
                from = until;
            } while (from < visit.End);
        }
        var seen = new HashSet<string>();
        foreach (var r in photos)
        {
            string id = Field(r,"id");
            if (id == "" || Parse(Field(r,"taken_at","takenAt")) is not { } at || !seen.Add(id)) continue;
            string key = Field(r,"r2_thumb_key","r2ThumbKey"), provider = Field(r,"storageProvider");
            string storage = provider == "local" ? "服务器本地" :
                key.StartsWith("b2:") || provider == "b2" ? "B2" :
                key.StartsWith("screenshots/") || provider == "r2" ? "R2" : key == "" ? "仅元数据" : "服务器本地";
            long.TryParse(Field(r,"thumb_bytes"), out long bytes);
            var players = new Dictionary<string,string>();
            var list = r["players_json"] ?? r["players"];
            if (list?.Type == JTokenType.String)
            {
                try { list = JArray.Parse(list.ToString()); }
                catch (JsonException) { list = null; }
            }
            if (list is JArray entries)
                foreach (var player in entries.OfType<JObject>())
                {
                    string pid = Field(player,"userId","user_id","id"), display = Field(player,"displayName","display_name","name");
                    if (pid != "" && pid != owner) players[pid] = display;
                }
            Photos.Add(new(id, at, Field(r,"world_id","worldId"), Field(r,"world_name","worldName"),
                Room(Field(r,"instance_id","instanceId")), storage, storage == "仅元数据" ? 0 : Math.Max(0,bytes), players));
        }
        Photos.Sort((a,b) => b.At.CompareTo(a.At));
        int index = Visits.Count - 1;
        foreach (var photo in Photos)
        {
            while (index >= 0 && Visits[index].Start > photo.At) index--;
            if (index < 0) break;
            var v = Visits[index];
            if (photo.World != "" && photo.World == v.World && photo.At <= v.End &&
                (photo.Room == "" || photo.Room == Room(v.Location))) photo.Visit = v;
        }
    }
}
