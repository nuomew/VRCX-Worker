using System;
using System.Collections.Generic;
using System.ComponentModel;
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
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Newtonsoft.Json.Linq;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Pages;

public partial class TimeGalleryView : UserControl
{
    private MainViewModel? _vm;
    private DesktopConfig _cfg = null!;
    private string _owner = "";
    private long _epoch;
    private CancellationTokenSource? _session, _render;
    private readonly List<Bitmap> _images = [];
    private readonly SemaphoreSlim _slots = new(4);
    private GalleryPages? _pages;
    private GalleryHistory _data = null!;
    private GalleryMarks _marks = null!;
    private Dictionary<string,string> _friends = new();
    private int _tab;
    private bool _busy, _narrow;
    private DateTime _day, _month, _from, _until;
    private string _friend = "", _query = "", _visit = "";
    private int _album, _page;
    private string _search = "";
    private DateTime? _date;
    private readonly HashSet<string> _tags = [];
    private bool _anonymous = true;

    public TimeGalleryView()
    {
        InitializeComponent();
        string[] titles = ["回忆日历","好友回忆","聚会回放","智能相册","时光报告"];
        string[] icons = ["M3 4h3V2h2v2h8V2h2v2h3v18H3zM5 9v11h14V9zM7 11h4v4H7z",
            "M9 3a4 4 0 1 0 .01 0M1 21v-3a8 6 0 0 1 16 0v3zM16 4a4 4 0 0 1 0 8 6 6 0 0 0 0-8M18 14q5 1 5 7h-4z",
            "M2 3h20v18H2zM4 5v14h16V5zM9 8l7 4-7 4z",
            "M2 3h20v18H2zM4 5v14h16V5zM5 18l5-6 3 3 3-5 3 8zM8 7a2 2 0 1 0 .01 0",
            "M3 21V10h4v11zM10 21V3h4v18zM17 21V7h4v14z"];
        for (int i = 0; i < titles.Length; i++)
        {
            int index = i;
            var button = new Button { Classes = { "tab-underline" }, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(2,8),
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = {
                    new PathIcon { Data = Geometry.Parse(icons[i]), Width = 15, Height = 15 }, new TextBlock { Text = titles[i] } } } };
            button.Click += (_,_) =>
            {
                if (index == 4 && _tab != 4) _anonymous = true;
                _tab = index;
                Draw();
            };
            Tabs.Children.Add(button);
        }
        Refresh.Click += (_,_) => Load(false);
        Older.Click += (_,_) => Load(true);
        AttachedToVisualTree += (_,_) => Bind(DataContext as MainViewModel);
        DetachedFromVisualTree += (_,_) => Bind(null);
        DataContextChanged += (_,_) => { if (this.IsAttachedToVisualTree()) Bind(DataContext as MainViewModel); };
        SizeChanged += (_,e) =>
        {
            bool narrow = e.NewSize.Width < 790;
            if (_narrow == narrow) return;
            _narrow = narrow;
            if (Body.Content is Grid { Tag: "columns" } grid) LayoutColumns(grid);
        };
    }

    private void Bind(MainViewModel? vm)
    {
        if (_vm != null) _vm.PropertyChanged -= Changed;
        Reset();
        _vm = vm;
        if (vm == null) return;
        vm.PropertyChanged += Changed;
        Activate();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentSwrSessionEpoch)) { Reset(); return; }
        if (e.PropertyName is nameof(MainViewModel.ActiveNavKey) or nameof(MainViewModel.ActiveToolsTab)
            or nameof(MainViewModel.CurrentUser) or nameof(MainViewModel.IsCloudAuthenticated)) Activate();
    }

    private void Activate()
    {
        var vm = _vm!;
        string id = vm.CurrentUser?.UserId ?? "";
        if (vm.ActiveNavKey != "gallery_tools" || vm.ActiveToolsTab != "time-gallery" ||
            !vm.IsCloudAuthenticated || id.Length == 0 || id.Contains(':'))
        {
            Reset();
            Status.Text = "请先登录云端并选择账号";
            return;
        }
        if (_owner == id && _epoch == vm.CurrentSwrSessionEpoch && _session != null) return;
        Reset();
        _owner = id;
        _epoch = vm.CurrentSwrSessionEpoch;
        _cfg = vm.CurrentConfig.Clone();
        _session = new();
        Load(false);
    }

    private void Reset()
    {
        _session?.Cancel();
        _session?.Dispose();
        _session = null;
        ClearBody();
        _cfg = null!;
        _pages = null;
        _marks = null!;
        _data = null!;
        _friends = new();
        _owner = _friend = _query = _visit = _search = "";
        _date = null;
        _tags.Clear();
        _tab = _page = _album = 0;
        _anonymous = true;
        _busy = false;
        Older.IsVisible = Tabs.IsEnabled = Refresh.IsEnabled = false;
        Status.Text = "";
    }

    private void ClearBody()
    {
        _render?.Cancel();
        _render?.Dispose();
        _render = null;
        Body.Content = null;
        foreach (var image in _images) image.Dispose();
        _images.Clear();
        Scroll.Offset = default;
    }

    private void Check(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_vm == null || _vm.CurrentSwrSessionEpoch != _epoch || _vm.CurrentUser?.UserId != _owner ||
            !_vm.IsCloudAuthenticated || _vm.CurrentConfig.CloudUrl != _cfg.CloudUrl) throw new OperationCanceledException();
    }

    private async Task Run(Func<CancellationToken,Task> work)
    {
        if (_busy || _session == null) return;
        var ct = _session.Token;
        _busy = true;
        Refresh.IsEnabled = Older.IsEnabled = Tabs.IsEnabled = Body.IsEnabled = false;
        try { Check(ct); await work(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Status.Text = ex switch
            {
                CloudUnauthorizedException => "登录已失效，请重新登录",
                IOException => "无法读取记录或写入文件，请检查权限后重试",
                OperationCanceledException => "请求超时或连接已变化，请刷新重试",
                _ => "操作失败，请检查云端连接与权限后重试"
            };
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                _busy = false;
                Refresh.IsEnabled = Older.IsEnabled = Body.IsEnabled = true;
                Tabs.IsEnabled = _pages != null;
            }
        }
    }

    private void Load(bool older) => _ = Run(async ct =>
    {
        var previous = older ? _pages : null;
        bool first = _pages == null;
        ClearBody();
        _pages = null;
        Older.IsVisible = false;
        Status.Text = "正在读取行程、照片与好友历史…";
        var pages = await _vm!.Cloud.GalleryPagesAsync(_cfg, previous, ct);
        Check(ct);
        var marks = await _vm.Cloud.GalleryMarksAsync(_cfg,_owner,ct);
        Check(ct);
        var friends = _vm.AllFriends.Where(f => f.UserId != "" && f.UserId != _owner)
            .GroupBy(f => f.UserId).ToDictionary(g => g.Key,g => g.First().DisplayName);
        var owner = _owner;
        var data = await Task.Run(() => new GalleryHistory(pages.Logs.Rows, pages.Photos.Rows,
            pages.Changes.Rows,owner,friends),ct);
        Check(ct);
        (_pages,_data,_marks,_friends) = (pages,data,marks,friends);
        if (first)
        {
            _day = Days().DefaultIfEmpty(DateTime.Today).Max();
            _month = Month(_day);
            (_from,_until) = (_month,_month.AddMonths(1).AddDays(-1));
        }
        Draw();
    });

    private string Scope => _pages!.Incomplete ? "分页停滞，仅统计已载入记录" :
        _pages.More ? "还有更早的记录，仅统计已载入数据" : "已载入全部可用记录";
    private void Draw()
    {
        if (_pages == null) return;
        ClearBody();
        _render = CancellationTokenSource.CreateLinkedTokenSource(_session!.Token);
        for (int i = 0; i < Tabs.Children.Count; i++) Tabs.Children[i].Classes.Set("active",i == _tab);
        Older.IsVisible = _pages.More;
        Status.Text = $"{Scope}    ·    {_data.Visits.Count} 次行程    ·    {Public.Count()} 张非私密照片";
        Body.Content = _tab switch { 0 => CalendarPage(), 1 => FriendsPage(), 2 => ReplayPage(),
            3 => AlbumPage(), _ => ReportPage() };
    }

    private IEnumerable<GalleryPhoto> Public => _data.Photos.Where(p => _marks.Visible(p.Id));
    private IEnumerable<DateTime> Days() => _data.Stops.Select(s => s.Day)
        .Concat(Public.Select(p => p.At.LocalDateTime.Date)).Distinct();
    private static DateTime Month(DateTime d) => new(d.Year,d.Month,1);
    private static string Title(string title) => title == "" ? "未记录世界" : title;
    private static string Duration(TimeSpan span) => span.TotalMinutes < 1 ? (span.Ticks == 0 ? "暂无时长" : "不足 1 分钟") :
        (span.TotalHours >= 1 ? $"{(int)span.TotalHours} 小时 " : "") + $"{span.Minutes} 分钟";
    private static TextBlock Text(string value, double size = 13, bool muted = false)
    {
        var t = new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap,
            FontWeight = size >= 15 ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center };
        if (muted) t.Classes.Add("caption");
        return t;
    }
    private static TextBlock Hint(string text) => Text(text,12,true);
    private static Button Btn(string label, Action click, bool selected = false)
    {
        var b = new Button { Content = label, Classes = { "gallery-action" }, HorizontalContentAlignment = HorizontalAlignment.Center };
        b.Classes.Set("selected",selected);
        b.Click += (_,_) => click();
        return b;
    }
    private static StackPanel Stack(params Control[] children)
    {
        var panel = new StackPanel { Spacing = 11 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }
    private static WrapPanel Row(params Control[] children)
    {
        var row = new WrapPanel();
        foreach (var child in children) { child.Margin = new Thickness(0,0,6,5); row.Children.Add(child); }
        return row;
    }
    private static Border Card(params Control[] children) => new() { Classes = { "gallery-card" }, Child = Stack(children) };
    private Grid Columns(Control left, Control right)
    {
        var grid = new Grid { Tag = "columns", Children = { left,right } };
        LayoutColumns(grid);
        return grid;
    }
    private void LayoutColumns(Grid grid)
    {
        grid.ColumnDefinitions = new ColumnDefinitions(_narrow ? "*" : "320,14,*");
        grid.RowDefinitions = new RowDefinitions(_narrow ? "Auto,14,Auto" : "Auto");
        Grid.SetColumn(grid.Children[1],_narrow ? 0 : 2);
        Grid.SetRow(grid.Children[1],_narrow ? 2 : 0);
    }

    private async Task<bool> Verify(CancellationToken ct, string? key = null)
    {
        var fresh = await _vm!.Cloud.GalleryMarksAsync(_cfg,_owner,ct);
        Check(ct);
        if ((key != null && !JToken.DeepEquals(_marks[key],fresh[key])) ||
            _data.Photos.Any(p => _marks.Visible(p.Id) != fresh.Visible(p.Id) ||
                _marks.Visible(p.Id,true) != fresh.Visible(p.Id,true)))
        {
            _marks = fresh;
            _vm.ClearCloudGallery();
            Draw();
            Status.Text = "云端标注已变化，已更新相册，请确认后重试";
            return false;
        }
        // Keep the original edit baseline when a download leaves the form open.
        return true;
    }

    private void SaveMark(string key, JToken? value) => _ = Run(async ct =>
    {
        if (!await Verify(ct,key)) return;
        await _vm!.Cloud.WriteGalleryMarkAsync(_cfg,_owner,key,value,ct);
        Check(ct);
        _vm.ClearCloudGallery();
        ClearBody();
        var pages = _pages;
        _pages = null;
        Older.IsVisible = false;
        _marks = await _vm.Cloud.GalleryMarksAsync(_cfg,_owner,ct);
        Check(ct);
        _pages = pages;
        Draw();
        Status.Text = "已保存到当前账号";
    });

    private Control Note(string key)
    {
        var input = new TextBox { Text = (string?)_marks[key] ?? "", Watermark = "写下只留给自己的回忆…",
            MaxLength = 2000, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 58 };
        return Stack(input,Btn("保存回忆",() => SaveMark(key,string.IsNullOrWhiteSpace(input.Text) ? null : new JValue(input.Text.Trim()))));
    }

    private async Task<IStorageFile?> Pick(string name, string extension, CancellationToken ct)
    {
        var file = await TopLevel.GetTopLevel(this)!.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存到本机", SuggestedFileName = name + "." + extension, DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(extension.ToUpperInvariant()) { Patterns = ["*." + extension] }]
        });
        Check(ct);
        return file;
    }

    private async Task Write(IStorageFile file, byte[] bytes, CancellationToken ct)
    {
        if (!await Verify(ct)) return;
        await using var output = await file.OpenWriteAsync();
        Check(ct);
        output.SetLength(0);
        await output.WriteAsync(bytes,ct);
        Check(ct);
        Status.Text = "文件已保存";
    }
}
