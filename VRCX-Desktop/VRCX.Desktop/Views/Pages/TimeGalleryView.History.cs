using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using VRCX.Desktop.Models;

namespace VRCX.Desktop.Views.Pages;

public partial class TimeGalleryView
{
    private void SelectDay(DateTime day)
    {
        _day = day;
        _month = Month(day);
        _visit = "";
        Draw();
    }

    private void Replay(GalleryStop stop)
    {
        _tab = 2;
        _day = stop.Day;
        _month = Month(_day);
        _visit = stop.Visit.Key;
        Draw();
    }

    private Control CalendarPage()
    {
        var days = Days().ToHashSet();
        var stops = _data.Stops.Where(s => s.Day == _day).ToArray();
        var photos = Public.Where(p => p.At.LocalDateTime.Date == _day).ToArray();
        var grid = new UniformGrid { Columns = 7 };
        foreach (char label in "一二三四五六日")
        {
            var week = Hint(label.ToString());
            week.HorizontalAlignment = HorizontalAlignment.Center;
            week.Height = 24;
            grid.Children.Add(week);
        }
        int offset = ((int)_month.DayOfWeek + 6) % 7;
        for (int i = 0; i < 42; i++)
        {
            var date = _month.AddDays(i-offset);
            if (date.Month != _month.Month) { grid.Children.Add(new Border()); continue; }
            var cell = Btn(date.Day.ToString(),() => SelectDay(date),date == _day);
            cell.VerticalContentAlignment = VerticalAlignment.Center;
            cell.HorizontalAlignment = HorizontalAlignment.Stretch;
            cell.Padding = new Thickness(0);
            cell.Margin = new Thickness(1);
            cell.Height = 37;
            if (days.Contains(date))
            {
                cell.FontWeight = FontWeight.Bold;
                cell.Content = new StackPanel { Children = { new TextBlock { Text = date.Day.ToString(), TextAlignment = TextAlignment.Center },
                    new Border { Width = 5, Height = 5, CornerRadius = new CornerRadius(3), Margin = new Thickness(0,2,0,0),
                        Background = Brush.Parse("#E58357") } } };
            }
            grid.Children.Add(cell);
        }
        void Shift(int n) { if (_month.Year + n is > 1 and < 9999) SelectDay(_month.AddMonths(n)); }
        var monthStops = _data.Stops.Where(s => Month(s.Day) == _month);
        var left = Card(Row(Btn("‹",() => Shift(-1)),Text(_month.ToString("yyyy 年 M 月"),17),Btn("›",() => Shift(1))),
            grid,Row(Btn("最近一次",() => SelectDay(days.DefaultIfEmpty(DateTime.Today).Max())),Btn("今天",() => SelectDay(DateTime.Today))),
            Text("这个月",15),Text($"{days.Count(d => Month(d) == _month)} 个活跃日   ·   {Duration(TimeSpan.FromTicks(monthStops.Sum(s => s.Duration.Ticks)))}"),
            Btn("查看本月报告",() => { _tab = 4; Range(_month,_month.AddMonths(1).AddDays(-1)); }));
        var count = stops.SelectMany(s => s.Together.Keys).Distinct().Count(_friends.ContainsKey);
        var heading = $"{_day:yyyy 年 M 月 d 日}";
        var summary = $"{Duration(TimeSpan.FromTicks(stops.Sum(s => s.Duration.Ticks)))}    ·    {stops.Select(s => s.Visit.World).Distinct().Count()} 个世界    ·    {count} 位好友";
        var cover = photos.FirstOrDefault(p => p.HasImage);
        var right = Stack(Cover(cover,heading,summary));
        var route = Stack(Text("当天行程",16));
        foreach (var stop in stops)
            route.Children.Add(StopButton(stop));
        if (stops.Length == 0) route.Children.Add(Hint("这一天没有已载入的行程，试试日历中带圆点的日期。"));
        right.Children.Add(Card(route));
        right.Children.Add(Card(Row(Text($"当天照片  {photos.Length}",16),Btn("进入相册",() => OpenAlbum(_day))),
            Tiles(photos.Take(3))));
        right.Children.Add(Card(Text("这一天的回忆",15),Note($"day:{_day:yyyy-MM-dd}")));
        return Columns(left,right);
    }

    private Button StopButton(GalleryStop stop)
    {
        var b = Btn("",() => Replay(stop));
        b.HorizontalAlignment = HorizontalAlignment.Stretch;
        b.HorizontalContentAlignment = HorizontalAlignment.Left;
        b.Content = Stack(Text($"{stop.Start.LocalDateTime:HH:mm}   {Title(stop.Visit.Title)}",14),
            Hint($"{Duration(stop.Duration)}   ·   {stop.Together.Count} 人同场   ·   查看回放  ›"));
        return b;
    }

    private Control FriendsPage()
    {
        var search = new TextBox { Text = _query, Watermark = "好友名或曾用名", Width = 192 };
        void Find() { _query = search.Text?.Trim() ?? ""; _friend = ""; Draw(); }
        search.KeyDown += (_,e) => { if (e.Key == Avalonia.Input.Key.Enter) Find(); };
        var left = Stack(Text("一起度过的时光",16),Row(search, Btn("搜索",Find)));
        var history = _data.Changes.ToLookup(c => c.Id);
        var visits = _data.Stops.SelectMany(s => s.Together.Keys.Select(id => (id,s))).ToLookup(x => x.id,x => x.s);
        var captured = Public.SelectMany(p => Tagged(p).Concat(p.Players.Keys)).ToHashSet();
        bool Match(string name) => name.Contains(_query,StringComparison.OrdinalIgnoreCase);
        var ids = _friends.Keys.Where(id => (visits.Contains(id) || history.Contains(id) || captured.Contains(id))
            && (Match(_data.Name(id)) || history[id].Any(c => Match(c.Name) || Match(c.Previous))))
            .OrderByDescending(id => visits[id].Sum(s => s.Together[id].Ticks)).ToArray();
        if (!ids.Contains(_friend)) _friend = ids.FirstOrDefault() ?? "";
        if (_friend == "") return Columns(Card(left),Card(Text("还没有匹配的好友回忆",16),Hint("请检查好友列表、搜索词或加载更早记录。")));
        var list = Stack();
        foreach (var id in ids)
        {
            var b = Btn("",() => { _friend = id; Draw(); },id == _friend);
            b.Content = Text($"{_data.Name(id)}    {Duration(TimeSpan.FromTicks(visits[id].Sum(s => s.Together[id].Ticks)))}");
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            list.Children.Add(b);
        }
        left.Children.Add(new ScrollViewer { Content = list, MaxHeight = 480 });
        var stops = visits[_friend].OrderByDescending(s => s.Start).ToArray();
        var changes = history[_friend].OrderByDescending(c => c.At).ToArray();
        var first = changes.Where(c => c.Kind == "Friend").Select(c => c.At.LocalDateTime).DefaultIfEmpty().Min();
        var joint = Public.Where(p => Tagged(p).Contains(_friend)).ToArray();
        var detail = Stack(Text(_data.Name(_friend),21),
            Text($"共同停留  {Duration(TimeSpan.FromTicks(stops.Sum(s => s.Together[_friend].Ticks)))}    ·    {stops.Select(s => s.Visit).Distinct().Count()} 次相遇"),
            Hint(first != default ? $"好友纪念日   {first:yyyy 年 M 月 d 日}" : "没有已载入的加好友记录"));
        if (stops.Length > 0)
        {
            var longest = stops.GroupBy(s => s.Visit).MaxBy(g => g.Sum(s => s.Together[_friend].Ticks))!;
            detail.Children.Add(Text($"首次同场   {stops[^1].Day:yyyy-MM-dd}    ·    最长一次   {Duration(TimeSpan.FromTicks(longest.Sum(s => s.Together[_friend].Ticks)))}"));
            detail.Children.Add(Hint("常去世界    " + string.Join("  /  ",stops.GroupBy(s => s.Visit.Title)
                .OrderByDescending(g => g.Sum(s => s.Together[_friend].Ticks)).Take(3).Select(g => Title(g.Key)))));
        }
        foreach (var change in changes.Take(8))
            detail.Children.Add(Hint($"{change.At.LocalDateTime:yyyy-MM-dd}    " + (change.Previous != "" ?
                $"{change.Previous} → {change.Name}" : change.Kind switch { "Friend" => "成为好友", "Unfriend" => "解除好友", _ => "好友资料更新" })));
        detail.Children.Add(Note("pal:" + _friend));
        var right = Stack(Card(detail),Card(Row(Text($"已标注合影  {joint.Length}",16),Btn("进入相册",() => OpenAlbum(null,_friend))),Tiles(joint.Take(3))));
        foreach (var stop in stops.Take(20)) right.Children.Add(Stack(Hint(stop.Day.ToString("yyyy-MM-dd")),StopButton(stop)));
        return Columns(Card(left),right);
    }

    private Control ReplayPage()
    {
        var dates = Days().OrderDescending().ToArray();
        var list = Stack(Text("聚会日期",16));
        foreach (var day in dates)
        {
            var b = Btn(day.ToString("yyyy 年 M 月 d 日"),() => SelectDay(day),day == _day);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            list.Children.Add(b);
        }
        var right = Stack(Row(Btn("前一天",() => SelectDay(_day.AddDays(-1))),Text(_day.ToString("yyyy-MM-dd"),17),
            Btn("后一天",() => SelectDay(_day.AddDays(1)))));
        var stops = _data.Stops.Where(s => s.Day == _day).ToArray();
        if (!stops.Any(s => s.Visit.Key == _visit)) _visit = stops.FirstOrDefault()?.Visit.Key ?? "";
        if (stops.Length == 0) right.Children.Add(Card(Hint("当天暂无聚会记录，可从左侧选择其他日期。")));
        var shots = Public.Where(p => p.At.LocalDateTime.Date == _day).ToLookup(p => p.Visit);
        foreach (var stop in stops)
        {
            var v = stop.Visit;
            if (_visit != v.Key) { right.Children.Add(StopButton(stop)); continue; }
            var story = Stack(Text(Title(v.Title),18), Hint($"{stop.Start.LocalDateTime:HH:mm} — {stop.End.LocalDateTime:HH:mm}    ·    {Duration(stop.Duration)}"),
                Text("当时在场    " + (stop.Together.Count == 0 ? "暂无记录" : string.Join("、",stop.Together.Keys.Select(_data.Name)))),
                Hint("在场记录不会自动标为入镜人物。"),Text("聚会时间线",15));
            var events = v.Events.Where(e => e.At.LocalDateTime.Date == _day)
                .Select(e => (e.At,Line: (Control)Text($"{e.At.LocalDateTime:HH:mm:ss}    {(e.Kind == "OnPlayerJoined" ? "加入" : "离开")}    {(e.Name == "" ? _data.Name(e.Id) : e.Name)}")));
            var photos = shots[v].Select(p => (p.At,Line: (Control)Btn($"{p.At.LocalDateTime:HH:mm:ss}    查看照片",() => Detail(p))));
            foreach (var item in events.Concat(photos).OrderBy(e => e.At)) story.Children.Add(item.Line);
            story.Children.Add(Note("visit:" + v.Key));
            right.Children.Add(Card(story));
        }
        if (shots[null].Any()) right.Children.Add(Card(Text("未关联行程的照片",15),Tiles(shots[null].Take(6))));
        return Columns(Card(new ScrollViewer { Content = list, MaxHeight = 530 }),right);
    }
}
