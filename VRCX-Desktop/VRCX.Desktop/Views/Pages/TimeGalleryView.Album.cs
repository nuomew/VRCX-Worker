using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Newtonsoft.Json.Linq;
using SkiaSharp;
using VRCX.Desktop.Models;

namespace VRCX.Desktop.Views.Pages;

public partial class TimeGalleryView
{
    private JObject Meta(GalleryPhoto photo) => _marks["photo:" + photo.Id] as JObject ?? new();
    private IEnumerable<string> Tagged(GalleryPhoto p) => (Meta(p)["people"] as JArray ?? []).Select(v => v.ToString());
    private string Person(string id) => _data.Names.GetValueOrDefault(id) ??
        Public.Select(p => p.Players.GetValueOrDefault(id)).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? id;

    private void OpenAlbum(DateTime? date = null, string? person = null)
    {
        _tab = 3;
        _date = date;
        _tags.Clear();
        if (person != null) _tags.Add(person);
        _page = _album = 0;
        _search = "";
        Draw();
    }

    private Grid Cover(GalleryPhoto? photo, string title, string subtitle, double height = 164)
    {
        var image = new Image { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch };
        var heading = Text(title,height > 150 ? 21 : 13);
        heading.Foreground = Brushes.White;
        heading.MaxLines = 2;
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        var caption = Text(subtitle,12);
        caption.Foreground = Brushes.White;
        var overlay = new StackPanel { Spacing = 5, Margin = new Thickness(12), VerticalAlignment = VerticalAlignment.Bottom,
            Children = { heading,caption } };
        var status = Text(photo == null ? "" : photo.HasImage ? "正在载入…" : "仅元数据",12);
        status.Foreground = Brushes.White;
        status.Margin = new Thickness(10,7);
        status.VerticalAlignment = VerticalAlignment.Top;
        var box = new Grid { Height = height, ClipToBounds = true, Background = Brush.Parse("#435871"),
            Children = { image, new Border { Background = new LinearGradientBrush
            {
                StartPoint = RelativePoint.TopLeft, EndPoint = new RelativePoint(0,1,RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#0A101724"),0),new GradientStop(Color.Parse("#DA101724"),1) }
            } },status,overlay } };
        if (photo?.HasImage == true) _ = ThumbnailAsync(photo,image,status,height > 240 ? 1200 : height > 150 ? 800 : 360,_render!.Token);
        return box;
    }

    private async Task ThumbnailAsync(GalleryPhoto p, Image image, TextBlock status, int width, CancellationToken ct)
    {
        try
        {
            await _slots.WaitAsync(ct);
            try
            {
                Check(ct);
                var bytes = await _vm!.Cloud.GalleryMediaAsync(_cfg,p.Id,ct);
                var bmp = await Task.Run(() =>
                {
                    ValidatePicture(bytes);
                    using var input = new MemoryStream(bytes);
                    return Bitmap.DecodeToWidth(input,width);
                },ct);
                if (ct.IsCancellationRequested) { bmp.Dispose(); return; }
                _images.Add(bmp);
                image.Source = bmp;
                status.Text = "";
            }
            finally { _slots.Release(); }
        }
        catch (Exception) { if (!ct.IsCancellationRequested) status.Text = "预览不可用"; }
    }

    private static SKEncodedImageFormat ValidatePicture(byte[] bytes)
    {
        using var codec = SKCodec.Create(new MemoryStream(bytes)) ?? throw new InvalidDataException();
        var size = codec.Info;
        if (size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > 33554432 ||
            size.Height > 8L * size.Width || size.Width > 8L * size.Height) throw new InvalidDataException();
        return codec.EncodedFormat;
    }

    private Control Tiles(IEnumerable<GalleryPhoto> photos)
    {
        var grid = new UniformGrid { Columns = 3 };
        foreach (var photo in photos)
        {
            var tile = Btn("",() => Detail(photo));
            tile.Padding = new Thickness(0);
            tile.Margin = new Thickness(3);
            tile.HorizontalAlignment = HorizontalAlignment.Stretch;
            tile.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            tile.Content = Cover(photo,(Meta(photo)["favorite"]?.Value<bool>() == true ? "★ " : "") + Title(photo.Title),
                $"{photo.At.LocalDateTime:MM-dd HH:mm}   ·   {photo.Storage}",130);
            grid.Children.Add(tile);
        }
        return grid.Children.Count == 0 ? Hint("暂无匹配照片") : grid;
    }

    private Control AlbumPage()
    {
        void Switch(int mode) { _album = mode; _page = 0; _tags.Clear(); Draw(); }
        var tabs = Row(Btn("全部照片",() => Switch(0),_album == 0), Btn("我的收藏",() => Switch(1),_album == 1),
            Btn("私密相册",() => Switch(2),_album == 2));
        var query = new TextBox { Watermark = "世界、标签或入镜人物", Width = 220, Text = _search };
        var date = new CalendarDatePicker { SelectedDate = _date, Watermark = "全部日期", Width = 165 };
        void Filter() { _search = query.Text?.Trim() ?? ""; _date = date.SelectedDate?.Date; _page = 0; Draw(); }
        query.KeyDown += (_,e) => { if (e.Key == Avalonia.Input.Key.Enter) Filter(); };
        var panel = Stack(tabs, Row(query,date,Btn("筛选",Filter,true),Btn("重置",() => OpenAlbum())));
        var available = _data.Photos.Where(p => _marks.Visible(p.Id,_album == 2) &&
            (_album != 1 || Meta(p)["favorite"]?.Value<bool>() == true)).ToArray();
        var people = available.SelectMany(Tagged).Concat(_tags).Distinct().ToArray();
        if (people.Length > 0)
        {
            var picker = new ComboBox { PlaceholderText = "同时入镜的人物", Width = 184, ItemsSource = people.Select(Person).ToList() };
            picker.SelectionChanged += (_,_) =>
            {
                if (picker.SelectedIndex < 0) return;
                _tags.Add(people[picker.SelectedIndex]); _page = 0; Draw();
            };
            var selected = Row(picker);
            foreach (var id in _tags)
                selected.Children.Add(Btn(Person(id) + " ×",() => { _tags.Remove(id); _page = 0; Draw(); },true));
            panel.Children.Add(selected);
        }
        bool Match(string s) => s.Contains(_search,StringComparison.OrdinalIgnoreCase);
        var results = available.Where(p => (_date == null || _date == p.At.LocalDateTime.Date)
            && (Match(p.Title) || Match((string?)Meta(p)["labels"] ?? "") || Tagged(p).Any(id => Match(Person(id))))
            && _tags.IsSubsetOf(Tagged(p))).ToArray();
        panel.Children.Add(Hint($"{results.Length} 张    " + string.Join("    ",results.GroupBy(p => p.Storage)
            .Select(g => $"{g.Key}  {g.Count()} 张  {g.Sum(p => (double)p.Bytes)/1048576:0.##} MB"))));
        const int size = 18;
        int last = Math.Max(0,(results.Length-1)/size);
        _page = Math.Clamp(_page,0,last);
        panel.Children.Add(Tiles(results.Skip(_page*size).Take(size)));
        if (last > 0)
        {
            var prev = Btn("上一页",() => { _page--; Draw(); });
            var next = Btn("下一页",() => { _page++; Draw(); });
            prev.IsEnabled = _page > 0;
            next.IsEnabled = _page < last;
            panel.Children.Add(Row(prev,Text($"{_page+1} / {last+1}"),next));
        }
        return Card(panel);
    }

    private void Detail(GalleryPhoto p)
    {
        if (!_marks.Visible(p.Id,_tab == 3 && _album == 2)) return;
        ClearBody();
        _render = CancellationTokenSource.CreateLinkedTokenSource(_session!.Token);
        var meta = Meta(p);
        var favorite = new CheckBox { Content = "收藏", IsChecked = (bool?)meta["favorite"] == true };
        var hidden = new CheckBox { Content = "私密", IsChecked = (bool?)meta["private"] == true };
        var labels = new TextBox { Watermark = "照片标签，用空格分隔", Text = (string?)meta["labels"], MaxLength = 300 };
        var selected = Tagged(p).ToHashSet();
        var candidates = selected.Concat(p.Players.Keys).Concat(p.Visit?.Spans.Select(s => s.Id) ?? [])
            .Concat(_friends.Keys).Where(id => id != _owner).Distinct().ToArray();
        var search = new TextBox { Watermark = "搜索入镜人物" };
        var choices = Stack();
        void Fill()
        {
            choices.Children.Clear();
            foreach (var id in candidates)
            {
                string name = p.Players.GetValueOrDefault(id) is { Length: > 0 } display ? display : Person(id);
                if (!name.Contains(search.Text?.Trim() ?? "",StringComparison.OrdinalIgnoreCase)) continue;
                var check = new CheckBox { Content = name, IsChecked = selected.Contains(id) };
                check.IsCheckedChanged += (_,_) => { if (check.IsChecked == true) selected.Add(id); else selected.Remove(id); };
                choices.Children.Add(check);
            }
        }
        search.TextChanged += (_,_) => Fill();
        Fill();
        var save = Btn("保存照片标注",() =>
        {
            var value = (JObject)meta.DeepClone();
            value["favorite"] = favorite.IsChecked == true;
            value["private"] = hidden.IsChecked == true;
            value["labels"] = labels.Text?.Trim() ?? "";
            value["people"] = new JArray(selected);
            SaveMark("photo:" + p.Id,value);
        },true);
        var download = Btn("下载照片",() => _ = Run(async ct =>
        {
            if (!await Verify(ct)) return;
            var bytes = await _vm!.Cloud.GalleryMediaAsync(_cfg,p.Id,ct);
            Check(ct);
            string ext = ValidatePicture(bytes) switch { SKEncodedImageFormat.Jpeg => "jpg",
                SKEncodedImageFormat.Png => "png", SKEncodedImageFormat.Webp => "webp", _ => throw new InvalidDataException() };
            var file = await Pick($"VRCX-{p.At.LocalDateTime:yyyyMMdd-HHmmss}",ext,ct);
            if (file != null) await Write(file,bytes,ct);
        }));
        download.IsEnabled = p.HasImage;
        Body.Content = Columns(Card(Text("照片详情",17),Row(favorite,hidden),labels,Text("入镜人物",15),
            Hint("仅勾选确认入镜的人。同场名单仅供参考。"),search,
            new ScrollViewer { Content = choices, MaxHeight = 260 },Row(save,Btn("返回",Draw))),
            Card(Cover(p,Title(p.Title),$"{p.At.LocalDateTime:yyyy-MM-dd HH:mm:ss}    ·    {p.Storage}",340),
                Row(download,Text($"{p.Bytes/1048576d:0.##} MB"))));
    }
}
