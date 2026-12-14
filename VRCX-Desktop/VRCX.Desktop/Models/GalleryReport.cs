using System;
using System.Collections.Generic;
using System.Linq;

namespace VRCX.Desktop.Models;

internal sealed class GalleryReport
{
    public string Title { get; }
    public string Range { get; }
    public string[] Summary { get; }
    public GalleryPhoto[] Photos { get; }
    public (string Label, int Count)[] Activity { get; }
    public (string Name, int Count)[] Worlds { get; }
    public (string Name, TimeSpan Time)[] Friends { get; }

    public GalleryReport(GalleryHistory history, GalleryMarks marks, IReadOnlyDictionary<string,string> friends,
        DateTime from, DateTime until, string scope)
    {
        bool Within(DateTimeOffset t) => t.LocalDateTime.Date >= from && t.LocalDateTime.Date <= until;
        Range = $"{from:yyyy.MM.dd}  —  {until:yyyy.MM.dd}";
        var stops = history.Stops.Where(s => s.Day >= from && s.Day <= until).ToArray();
        var visits = stops.GroupBy(s => s.Visit).ToArray();
        var peak = visits.Where(g => Within(g.Key.Start)).GroupBy(g => g.Key.Start.LocalDateTime.Hour)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key).FirstOrDefault()?.Key;
        var changes = history.Changes.Where(c => Within(c.At)).ToArray();
        Photos = history.Photos.Where(p => Within(p.At) && marks.Visible(p.Id)).ToArray();
        Worlds = visits.GroupBy(g => g.Key.World == "" ? g.Key.Title : g.Key.World).OrderByDescending(g => g.Count())
            .Select(g => (g.First().Key.Title is { Length: > 0 } name ? name : "未记录世界",g.Count())).ToArray();
        Friends = stops.SelectMany(s => s.Together).Where(pair => friends.ContainsKey(pair.Key))
            .GroupBy(pair => pair.Key).Select(g => (history.Name(g.Key),Time:TimeSpan.FromTicks(g.Sum(p => p.Value.Ticks))))
            .OrderByDescending(f => f.Time).ToArray();
        Title = visits.Length == 0 ? "等待下一次出发" : Worlds.Length >= 10 ? "世界旅行家" :
            Photos.Length >= visits.Length ? "光影收藏家" : Friends.Length > 2 ? "聚会召集人" : "时光漫游者";
        Activity = stops.GroupBy(s => s.Day.ToString((until-from).Days > 45 ? "yyyy-MM" : "MM-dd"))
            .OrderBy(g => g.Min(s => s.Day)).Select(g => (g.Key,g.Count())).ToArray();
        var longest = TimeSpan.FromTicks(visits.Select(g => g.Sum(s => s.Duration.Ticks)).DefaultIfEmpty().Max());
        Summary = [scope,$"活跃 {stops.Select(s => s.Day).Distinct().Count()} 天    ·    {visits.Length} 次行程    ·    {Worlds.Length} 个世界",
            $"共 {TimeSpan.FromTicks(stops.Sum(s => s.Duration.Ticks)).TotalHours:0.##} 小时    ·    最长停留 {longest.TotalMinutes:0.#} 分钟",
            $"同场好友 {Friends.Length} 位    ·    新增 {changes.Count(c => c.Kind == "Friend")} 位    ·    移除 {changes.Count(c => c.Kind == "Unfriend")} 位",
            $"照片 {Photos.Length} 张    ·    出发高峰 " + (peak is int hour ? $"{hour:00}:00 – {(hour+1)%24:00}:00" : "暂无记录")];
    }

    public string[] Lines(bool anonymous) => Summary.Concat(Worlds.Take(5).Select((w,i) =>
        $"{(anonymous ? $"世界 {i+1}" : w.Name)}    ·    {w.Count} 次")).Concat(Friends.Take(5).Select((f,i) =>
        $"{(anonymous ? $"好友 {i+1}" : f.Name)}    ·    {f.Time.TotalMinutes:0.#} 分钟")).ToArray();

    public IEnumerable<GalleryPhoto> Pictures(bool anonymous) =>
        anonymous ? [] : Photos.Where(p => p.HasImage).Take(6);
}
