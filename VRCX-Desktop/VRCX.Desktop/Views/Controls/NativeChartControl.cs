using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;

namespace VRCX.Desktop.Views.Controls;

/// <summary>
/// Pure native Skia 24-hour horizontal Gantt timeline chart for Instance Activity (zero WebView2 / ECharts JS).
/// Automatically unsubscribes on detach and repaints when theme or software brightness changes.
/// </summary>
public sealed class ActivityTimelineChart : Control
{
    public static readonly StyledProperty<IEnumerable<ActivitySliceItem>?> SlicesProperty =
        AvaloniaProperty.Register<ActivityTimelineChart, IEnumerable<ActivitySliceItem>?>(nameof(Slices));

    private static readonly Color[] Palette =
    {
        Color.Parse("#009FE8"),
        Color.Parse("#22C55E"),
        Color.Parse("#A855F7"),
        Color.Parse("#F59E0B"),
        Color.Parse("#EC4899"),
        Color.Parse("#06B6D4")
    };

    private INotifyCollectionChanged? _subscribed;

    public IEnumerable<ActivitySliceItem>? Slices
    {
        get => GetValue(SlicesProperty);
        set => SetValue(SlicesProperty, value);
    }

    static ActivityTimelineChart()
    {
        AffectsRender<ActivityTimelineChart>(SlicesProperty);
        SlicesProperty.Changed.AddClassHandler<ActivityTimelineChart>((ctrl, e) =>
        {
            ctrl.RebindCollection(e.NewValue as INotifyCollectionChanged);
            ctrl.InvalidateVisual();
        });
    }

    private void RebindCollection(INotifyCollectionChanged? next)
    {
        if (_subscribed != null)
        {
            _subscribed.CollectionChanged -= OnCollectionChanged;
            _subscribed = null;
        }
        if (next != null)
        {
            _subscribed = next;
            next.CollectionChanged += OnCollectionChanged;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DesktopThemeManager.ThemeApplied += OnThemeApplied;
        RebindCollection(Slices as INotifyCollectionChanged);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DesktopThemeManager.ThemeApplied -= OnThemeApplied;
        RebindCollection(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeApplied() => InvalidateVisual();
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = Bounds;
        if (bounds.Width < 80 || bounds.Height < 40) return;

        IBrush textBrush = ResolveBrush("TextPrimaryBrush", Brushes.White);
        IBrush mutedBrush = ResolveBrush("TextMutedBrush", Brushes.Gray);
        IBrush gridBrush = ResolveBrush("AppBorderBrush", new SolidColorBrush(Color.Parse("#2E2E36")));
        IBrush trackBrush = ResolveBrush("ControlBgBrush", new SolidColorBrush(Color.Parse("#27272D")));

        double padLeft = 175;
        double padRight = 18;
        double padTop = 26;
        double padBottom = 16;
        double chartW = Math.Max(40, bounds.Width - padLeft - padRight);
        double chartH = Math.Max(40, bounds.Height - padTop - padBottom);

        var gridPen = new Pen(gridBrush, 1.0);
        for (int h = 0; h <= 24; h += 4)
        {
            double x = padLeft + (h / 24.0) * chartW;
            context.DrawLine(gridPen, new Point(x, padTop), new Point(x, padTop + chartH));
            var ft = new FormattedText(
                $"{h:00}:00",
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                10.5,
                mutedBrush);
            context.DrawText(ft, new Point(Math.Clamp(x - ft.Width / 2, padLeft - 8, bounds.Width - ft.Width - 2), 6));
        }

        var items = Slices?.ToList() ?? new List<ActivitySliceItem>();
        if (items.Count == 0)
        {
            var empty = new FormattedText(
                "当日暂无世界活动时间轴记录，请点击右上角刷新或切换日期。",
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                12.5,
                mutedBrush);
            context.DrawText(empty, new Point((bounds.Width - empty.Width) / 2, padTop + chartH / 2 - empty.Height / 2));
            return;
        }

        var worldGroups = items
            .GroupBy(s => string.IsNullOrWhiteSpace(s.WorldName) ? "Unknown World" : s.WorldName)
            .Take(8)
            .ToList();

        double rowH = Math.Min(34, chartH / Math.Max(1, worldGroups.Count));
        double barH = Math.Max(12, rowH * 0.56);

        for (int i = 0; i < worldGroups.Count; i++)
        {
            var grp = worldGroups[i];
            double y = padTop + i * rowH;

            string label = grp.Key.Length > 22 ? grp.Key[..21] + "…" : grp.Key;
            var lbl = new FormattedText(
                label,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                11.5,
                textBrush);
            context.DrawText(lbl, new Point(6, y + (rowH - lbl.Height) / 2));

            context.DrawRectangle(trackBrush, null, new Rect(padLeft, y + (rowH - barH) / 2, chartW, barH), 4, 4);

            var colorBrush = new SolidColorBrush(Palette[i % Palette.Length]);
            foreach (ActivitySliceItem slice in grp)
            {
                DateTimeOffset sLocal = slice.StartTime.ToLocalTime();
                DateTimeOffset eLocal = slice.EndTime.ToLocalTime();
                double startMin = sLocal.Hour * 60.0 + sLocal.Minute;
                double endMin = eLocal.Date > sLocal.Date ? 1440.0 : Math.Max(startMin + 12.0, eLocal.Hour * 60.0 + eLocal.Minute);
                double bx = padLeft + (startMin / 1440.0) * chartW;
                double bw = Math.Max(8.0, ((endMin - startMin) / 1440.0) * chartW);
                if (bx + bw > padLeft + chartW) bw = Math.Max(6.0, padLeft + chartW - bx);
                context.DrawRectangle(colorBrush, null, new Rect(bx, y + (rowH - barH) / 2, bw, barH), 4, 4);
            }
        }
    }

    private IBrush ResolveBrush(string key, IBrush fallback)
    {
        if (Application.Current != null && Application.Current.TryFindResource(key, out object? obj) && obj is IBrush b)
            return b;
        return fallback;
    }
}

/// <summary>
/// Pure native Skia Mutual Friends relationship network graph matching Web MutualFriends.vue:
/// - Draws ONLY real MutualFriendEdge connections (zero fake polygon edges);
/// - Places node labels radially outward with subtle pill backing so lines never cut across text;
/// - Uses high-contrast visible edges and repaints immediately on theme/brightness updates.
/// </summary>
public sealed class MutualFriendsGraphChart : Control
{
    public static readonly StyledProperty<IEnumerable<MutualFriendStatItem>?> ItemsProperty =
        AvaloniaProperty.Register<MutualFriendsGraphChart, IEnumerable<MutualFriendStatItem>?>(nameof(Items));

    public static readonly StyledProperty<IEnumerable<MutualFriendEdge>?> EdgesProperty =
        AvaloniaProperty.Register<MutualFriendsGraphChart, IEnumerable<MutualFriendEdge>?>(nameof(Edges));

    public static readonly StyledProperty<string?> HighlightQueryProperty =
        AvaloniaProperty.Register<MutualFriendsGraphChart, string?>(nameof(HighlightQuery));

    private static readonly Color[] Palette =
    {
        Color.Parse("#009FE8"),
        Color.Parse("#22C55E"),
        Color.Parse("#A855F7"),
        Color.Parse("#F59E0B"),
        Color.Parse("#EC4899"),
        Color.Parse("#06B6D4")
    };

    private INotifyCollectionChanged? _subItems;
    private INotifyCollectionChanged? _subEdges;

    public IEnumerable<MutualFriendStatItem>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public IEnumerable<MutualFriendEdge>? Edges
    {
        get => GetValue(EdgesProperty);
        set => SetValue(EdgesProperty, value);
    }

    public string? HighlightQuery
    {
        get => GetValue(HighlightQueryProperty);
        set => SetValue(HighlightQueryProperty, value);
    }

    static MutualFriendsGraphChart()
    {
        AffectsRender<MutualFriendsGraphChart>(ItemsProperty, EdgesProperty, HighlightQueryProperty);
        ItemsProperty.Changed.AddClassHandler<MutualFriendsGraphChart>((ctrl, e) =>
        {
            ctrl.Rebind(ref ctrl._subItems, e.NewValue as INotifyCollectionChanged);
            ctrl.InvalidateVisual();
        });
        EdgesProperty.Changed.AddClassHandler<MutualFriendsGraphChart>((ctrl, e) =>
        {
            ctrl.Rebind(ref ctrl._subEdges, e.NewValue as INotifyCollectionChanged);
            ctrl.InvalidateVisual();
        });
    }

    private void Rebind(ref INotifyCollectionChanged? field, INotifyCollectionChanged? next)
    {
        if (field != null)
        {
            field.CollectionChanged -= OnCollectionChanged;
            field = null;
        }
        if (next != null)
        {
            field = next;
            next.CollectionChanged += OnCollectionChanged;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DesktopThemeManager.ThemeApplied += OnThemeApplied;
        Rebind(ref _subItems, Items as INotifyCollectionChanged);
        Rebind(ref _subEdges, Edges as INotifyCollectionChanged);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DesktopThemeManager.ThemeApplied -= OnThemeApplied;
        Rebind(ref _subItems, null);
        Rebind(ref _subEdges, null);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeApplied() => InvalidateVisual();
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        Rect bounds = Bounds;
        if (bounds.Width < 140 || bounds.Height < 140) return;

        IBrush textBrush = ResolveBrush("TextPrimaryBrush", Brushes.White);
        IBrush mutedBrush = ResolveBrush("TextMutedBrush", Brushes.Gray);
        IBrush cardBgBrush = ResolveBrush("CardBgBrush", new SolidColorBrush(Color.Parse("#202025")));
        IBrush accentBrush = ResolveBrush("AccentBrush", new SolidColorBrush(Color.Parse("#3B82F6")));
        IBrush accentFgBrush = ResolveBrush("AccentFgBrush", Brushes.Black);
        IBrush borderBrush = ResolveBrush("AppBorderBrush", new SolidColorBrush(Color.Parse("#3F3F46")));

        var list = Items?.Take(36).ToList() ?? new List<MutualFriendStatItem>();
        if (list.Count == 0)
        {
            var emptyFt = new FormattedText(
                "点击左上角「开始获取」拉取真实共同好友关系拓扑图",
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                13,
                mutedBrush);
            context.DrawText(emptyFt, new Point((bounds.Width - emptyFt.Width) / 2, (bounds.Height - emptyFt.Height) / 2));
            return;
        }

        double cx = bounds.Width / 2.0;
        double cy = bounds.Height / 2.0;
        double maxR = Math.Min(bounds.Width - 180, bounds.Height - 110) * 0.44;
        maxR = Math.Max(70, maxR);
        string q = (HighlightQuery ?? string.Empty).Trim();

        var points = new Point[list.Count];
        var angles = new double[list.Count];
        var radii = new double[list.Count];
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < list.Count; i++)
        {
            indexById[list[i].UserId] = i;
            double ring = i < 12 ? 0.72 : 1.0;
            int ringIdx = i < 12 ? i : i - 12;
            int ringCount = i < 12 ? Math.Min(12, list.Count) : Math.Max(1, list.Count - 12);
            double angle = (2.0 * Math.PI * ringIdx / ringCount) - Math.PI / 2.0;
            angles[i] = angle;
            double r = maxR * ring;
            points[i] = new Point(cx + Math.Cos(angle) * r, cy + Math.Sin(angle) * r);
            radii[i] = Math.Clamp(8.0 + Math.Sqrt(Math.Max(1, list[i].SharedRoomScore)) * 1.4, 8.0, 15.0);
        }

        var center = new Point(cx, cy);

        // Soft hub spokes to center "我" (never overpowering friend-to-friend edges)
        var hubPen = new Pen(new SolidColorBrush(Color.FromArgb(85, 148, 163, 184)), 1.0);
        for (int i = 0; i < list.Count; i++)
        {
            context.DrawLine(hubPen, center, points[i]);
        }

        // Real mutual-friend edges ONLY (high contrast, zero fabricated polygon lines)
        var realEdges = Edges?.ToList() ?? new List<MutualFriendEdge>();
        var mutualPen = new Pen(new SolidColorBrush(Color.FromArgb(190, 56, 189, 248)), 1.6);
        foreach (MutualFriendEdge edge in realEdges)
        {
            if (indexById.TryGetValue(edge.SourceUserId, out int a) &&
                indexById.TryGetValue(edge.TargetUserId, out int b) &&
                a != b)
            {
                context.DrawLine(mutualPen, points[a], points[b]);
            }
        }

        // Draw center "我" hub with guaranteed high-contrast text
        context.DrawEllipse(accentBrush, new Pen(borderBrush, 2), center, 17, 17);
        var meFt = new FormattedText(
            "我",
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(Typeface.Default.FontFamily, FontStyle.Normal, FontWeight.SemiBold),
            12,
            accentFgBrush);
        context.DrawText(meFt, new Point(cx - meFt.Width / 2, cy - meFt.Height / 2));

        // Draw friend nodes and radially-outward labels with clean pill backing so NO line cuts through text
        for (int i = 0; i < list.Count; i++)
        {
            MutualFriendStatItem item = list[i];
            bool matched = !string.IsNullOrEmpty(q) && item.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase);
            var fill = new SolidColorBrush(Palette[i % Palette.Length]);
            var stroke = matched ? new Pen(accentBrush, 2.5) : new Pen(borderBrush, 1.2);
            double nr = matched ? radii[i] + 3 : radii[i];
            context.DrawEllipse(fill, stroke, points[i], nr, nr);

            if (i < 22 || matched)
            {
                string lbl = item.DisplayName.Length > 14 ? item.DisplayName[..13] + "…" : item.DisplayName;
                var lblFt = new FormattedText(
                    lbl,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    Typeface.Default,
                    matched ? 11.5 : 10.5,
                    matched ? textBrush : textBrush);

                double cos = Math.Cos(angles[i]);
                double sin = Math.Sin(angles[i]);
                double lx = points[i].X + cos * (nr + 10) - (cos < -0.25 ? lblFt.Width : (cos > 0.25 ? 0 : lblFt.Width / 2));
                double ly = points[i].Y + sin * (nr + 10) - (sin < -0.25 ? lblFt.Height : (sin > 0.25 ? 0 : lblFt.Height / 2));
                lx = Math.Clamp(lx, 6, bounds.Width - lblFt.Width - 6);
                ly = Math.Clamp(ly, 6, bounds.Height - lblFt.Height - 6);

                var pillRect = new Rect(lx - 4, ly - 1.5, lblFt.Width + 8, lblFt.Height + 3);
                context.DrawRectangle(cardBgBrush, null, pillRect, 4, 4);
                context.DrawText(lblFt, new Point(lx, ly));
            }
        }
    }

    private IBrush ResolveBrush(string key, IBrush fallback)
    {
        if (Application.Current != null && Application.Current.TryFindResource(key, out object? obj) && obj is IBrush b)
            return b;
        return fallback;
    }
}
