using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.Views.Controls;

/// <summary>
/// Pure native Skia 24-hour horizontal Gantt timeline chart 1:1 matching Web `InstanceActivity.vue`
/// (ECharts 3h dashed grid, per-session Y rows, filtered-row 0.4 opacity, hover tooltip, clickable Y-axis labels).
/// </summary>
public sealed class ActivityTimelineChart : Control
{
    public static readonly StyledProperty<IEnumerable<ActivitySliceItem>?> SlicesProperty =
        AvaloniaProperty.Register<ActivityTimelineChart, IEnumerable<ActivitySliceItem>?>(nameof(Slices));

    public static readonly StyledProperty<DateTimeOffset> SelectedDateProperty =
        AvaloniaProperty.Register<ActivityTimelineChart, DateTimeOffset>(nameof(SelectedDate), DateTimeOffset.Now);

    public static readonly StyledProperty<double> BarWidthProperty =
        AvaloniaProperty.Register<ActivityTimelineChart, double>(nameof(BarWidth), 25.0);

    public static readonly StyledProperty<bool> Use24HourClockProperty =
        AvaloniaProperty.Register<ActivityTimelineChart, bool>(nameof(Use24HourClock), true);

    public static readonly StyledProperty<int> RenderVersionProperty =
        AvaloniaProperty.Register<ActivityTimelineChart, int>(nameof(RenderVersion));

    internal static readonly Color[] EChartsPalette =
    {
        Color.Parse("#5470C6"),
        Color.Parse("#91CC75"),
        Color.Parse("#FAC858"),
        Color.Parse("#EE6666"),
        Color.Parse("#73C0DE"),
        Color.Parse("#3BA272"),
        Color.Parse("#FC8452"),
        Color.Parse("#9A60B4"),
        Color.Parse("#EA7CCC")
    };

    internal static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private const double PadLeft = 186;
    private const double PadRight = 44;
    private const double PadTop = 26;
    private const double PadBottom = 34;

    private INotifyCollectionChanged? _subscribed;
    private readonly List<(Rect BarRect, Rect LabelRect, ActivitySliceItem Slice, Color Color)> _hitTargets = new();
    private int _hoveredBarIndex = -1;
    private int _hoveredLabelIndex = -1;
    private bool _isHandCursor;
    private Point _pointerPos;

    public event Action<ActivitySliceItem>? YAxisWorldClicked;

    public IEnumerable<ActivitySliceItem>? Slices
    {
        get => GetValue(SlicesProperty);
        set => SetValue(SlicesProperty, value);
    }

    public DateTimeOffset SelectedDate
    {
        get => GetValue(SelectedDateProperty);
        set => SetValue(SelectedDateProperty, value);
    }

    public double BarWidth
    {
        get => GetValue(BarWidthProperty);
        set => SetValue(BarWidthProperty, value);
    }

    public bool Use24HourClock
    {
        get => GetValue(Use24HourClockProperty);
        set => SetValue(Use24HourClockProperty, value);
    }

    public int RenderVersion
    {
        get => GetValue(RenderVersionProperty);
        set => SetValue(RenderVersionProperty, value);
    }

    static ActivityTimelineChart()
    {
        AffectsRender<ActivityTimelineChart>(SlicesProperty, SelectedDateProperty, BarWidthProperty, Use24HourClockProperty, RenderVersionProperty);
        AffectsMeasure<ActivityTimelineChart>(SlicesProperty, BarWidthProperty);
        SlicesProperty.Changed.AddClassHandler<ActivityTimelineChart>((ctrl, e) =>
        {
            ctrl.RebindCollection(e.NewValue as INotifyCollectionChanged);
            ctrl.InvalidateMeasure();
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

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = Slices?.Count() ?? 0;
        double bw = Math.Clamp(BarWidth, 1, 50);
        double rowStride = Math.Max(18, bw + 12);
        double h = count == 0 ? 0 : Math.Max(130, PadTop + PadBottom + count * rowStride + 14);
        double w = double.IsInfinity(availableSize.Width) ? 800 : Math.Max(320, availableSize.Width);
        return new Size(w, h);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointerPos = e.GetPosition(this);
        int nextBar = -1;
        int nextLabel = -1;
        for (int i = 0; i < _hitTargets.Count; i++)
        {
            if (_hitTargets[i].BarRect.Contains(_pointerPos))
            {
                nextBar = i;
                break;
            }
            if (_hitTargets[i].LabelRect.Contains(_pointerPos))
            {
                nextLabel = i;
                break;
            }
        }
        bool wantHand = nextLabel >= 0;
        if (wantHand != _isHandCursor)
        {
            _isHandCursor = wantHand;
            Cursor = wantHand ? HandCursor : Cursor.Default;
        }
        if (nextBar != _hoveredBarIndex || nextLabel != _hoveredLabelIndex)
        {
            _hoveredBarIndex = nextBar;
            _hoveredLabelIndex = nextLabel;
            InvalidateVisual();
        }
        else if (nextBar >= 0)
        {
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_isHandCursor)
        {
            _isHandCursor = false;
            Cursor = Cursor.Default;
        }
        if (_hoveredBarIndex != -1 || _hoveredLabelIndex != -1)
        {
            _hoveredBarIndex = -1;
            _hoveredLabelIndex = -1;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Point pt = e.GetPosition(this);
        for (int i = 0; i < _hitTargets.Count; i++)
        {
            if (_hitTargets[i].LabelRect.Contains(pt))
            {
                e.Handled = true;
                YAxisWorldClicked?.Invoke(_hitTargets[i].Slice);
                return;
            }
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _hitTargets.Clear();
        var bounds = Bounds;
        if (bounds.Width < 180 || bounds.Height < 40) return;

        var items = Slices?.ToList() ?? new List<ActivitySliceItem>();
        if (items.Count == 0) return;

        IBrush textBrush = ResolveBrush("TextPrimaryBrush", Brushes.White);
        IBrush mutedBrush = ResolveBrush("TextMutedBrush", Brushes.Gray);
        IBrush gridBrush = ResolveBrush("AppBorderBrush", new SolidColorBrush(Color.Parse("#2E2E36")));
        IBrush hoverRowBrush = ResolveBrush("ControlHoverBrush", new SolidColorBrush(Color.Parse("#1FFFFFFF")));

        double bw = Math.Clamp(BarWidth, 1, 50);
        double rowStride = Math.Max(18, bw + 12);
        double chartW = Math.Max(80, bounds.Width - PadLeft - PadRight);
        double chartH = Math.Max(40, items.Count * rowStride);
        double axisBottomY = PadTop + chartH + 4;

        // 3-hour vertical dashed split lines (1:1 Web ECharts xAxis interval: 3h, 00:00..24:00)
        var dashedPen = new Pen(gridBrush, 1.0, new DashStyle(new double[] { 4, 4 }, 0));
        var axisPen = new Pen(gridBrush, 1.0);
        for (int h = 0; h <= 24; h += 3)
        {
            double x = PadLeft + (h / 24.0) * chartW;
            context.DrawLine(h == 0 ? axisPen : dashedPen, new Point(x, PadTop), new Point(x, axisBottomY));
            string tickText = FormatHourTick(h, Use24HourClock);
            var ft = new FormattedText(tickText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 11, mutedBrush);
            double tx = Math.Clamp(x - ft.Width / 2, PadLeft - 14, bounds.Width - ft.Width - 4);
            context.DrawText(ft, new Point(tx, axisBottomY + 7));
        }
        // Baseline X-axis line
        context.DrawLine(axisPen, new Point(PadLeft, axisBottomY), new Point(PadLeft + chartW, axisBottomY));

        var (midnight, nextMidnight) = Batch1ImageProcessor.GetLocalDayBounds(SelectedDate);
        double dayMs = Math.Max(1.0, (nextMidnight - midnight).TotalMilliseconds);

        for (int i = 0; i < items.Count; i++)
        {
            ActivitySliceItem slice = items[i];
            double rowTop = PadTop + i * rowStride;
            double barTop = rowTop + (rowStride - bw) / 2.0;

            if (i == _hoveredBarIndex || i == _hoveredLabelIndex)
            {
                context.DrawRectangle(hoverRowBrush, null, new Rect(PadLeft, rowTop, chartW, rowStride));
            }

            // Y-axis world name label (right-aligned next to Y axis, pixel-measured truncation so CJK never crosses Y axis)
            string rawName = string.IsNullOrWhiteSpace(slice.WorldName) ? slice.Location : slice.WorldName;
            IBrush labelBrush = i == _hoveredLabelIndex
                ? ResolveBrush("AccentBrush", textBrush)
                : (slice.IsFilteredOut ? mutedBrush : textBrush);
            var lbl = CreateFittedText(rawName, PadLeft - 18, 12, labelBrush);
            double lx = Math.Max(4, PadLeft - 10 - lbl.Width);
            double ly = rowTop + (rowStride - lbl.Height) / 2.0;
            using (slice.IsFilteredOut ? context.PushOpacity(0.42) : default)
            {
                context.DrawText(lbl, new Point(lx, ly));
            }
            Rect labelRect = new Rect(4, rowTop, PadLeft - 10, rowStride);

            // Clamp both start and end to exact [midnight, nextMidnight) local day bounds
            DateTimeOffset effStart = slice.StartTime < midnight ? midnight : slice.StartTime;
            DateTimeOffset effEnd = slice.EndTime > nextMidnight ? nextMidnight : slice.EndTime;
            if (effEnd <= effStart) continue;

            double startOffsetMs = Math.Clamp((effStart - midnight).TotalMilliseconds, 0, dayMs);
            double endOffsetMs = Math.Clamp((effEnd - midnight).TotalMilliseconds, startOffsetMs, dayMs);
            double bx = PadLeft + (startOffsetMs / dayMs) * chartW;
            double bWidth = Math.Max(3.0, ((endOffsetMs - startOffsetMs) / dayMs) * chartW);
            double maxRight = PadLeft + chartW;
            if (bx + bWidth > maxRight)
            {
                bWidth = Math.Min(bWidth, chartW);
                bx = Math.Max(PadLeft, maxRight - bWidth);
            }

            Color barColor = EChartsPalette[i % EChartsPalette.Length];
            Rect barRect = new Rect(bx, barTop, bWidth, bw);
            double barOpacity = _hoveredBarIndex >= 0 && _hoveredBarIndex != i ? 0.55 : 1.0;
            using (context.PushOpacity(barOpacity))
            {
                context.DrawRectangle(new SolidColorBrush(barColor), null, barRect, Math.Min(2.5, bw / 2.0), Math.Min(2.5, bw / 2.0));
            }

            _hitTargets.Add((barRect, labelRect, slice, barColor));
        }

        if (_hoveredBarIndex >= 0 && _hoveredBarIndex < _hitTargets.Count)
        {
            var hit = _hitTargets[_hoveredBarIndex];
            var parsed = VrchatLocationParser.ParseLocation(hit.Slice.Location);
            string title = string.IsNullOrWhiteSpace(parsed.InstanceName)
                ? hit.Slice.WorldName
                : $"{hit.Slice.WorldName} #{parsed.InstanceName}";
            string timeFmt = Use24HourClock ? "HH:mm:ss" : "hh:mm:ss tt";
            string sub = $"{hit.Slice.StartTime.ToLocalTime().ToString(timeFmt, CultureInfo.InvariantCulture)} - {hit.Slice.EndTime.ToLocalTime().ToString(timeFmt, CultureInfo.InvariantCulture)}";
            string dur = Batch1ImageProcessor.FormatInstanceActivityDurationZh(hit.Slice.EffectiveDurationMs);
            string extra = string.IsNullOrWhiteSpace(parsed.AccessTypeLabelZh) ? dur : $"{parsed.AccessTypeLabelZh} · {dur}";
            DrawTooltipBubble(context, bounds, _pointerPos, hit.Color, title, sub, extra);
        }
    }

    internal static string FormatHourTick(int hour, bool use24Hour)
    {
        if (use24Hour) return $"{hour:00}:00";
        if (hour == 0 || hour == 24) return "12:00 AM";
        if (hour == 12) return "12:00 PM";
        return hour < 12 ? $"{hour:00}:00 AM" : $"{hour - 12:00}:00 PM";
    }

    internal static void DrawTooltipBubble(
        DrawingContext context,
        Rect bounds,
        Point pointerPos,
        Color accentColor,
        string line1,
        string line2,
        string line3)
    {
        IBrush bgBrush = ResolveAppBrush("CardBgBrush", new SolidColorBrush(Color.Parse("#1F1F24")));
        IBrush borderBrush = ResolveAppBrush("AppBorderBrush", new SolidColorBrush(Color.Parse("#3A3A44")));
        IBrush textBrush = ResolveAppBrush("TextPrimaryBrush", Brushes.White);
        IBrush mutedBrush = ResolveAppBrush("TextMutedBrush", Brushes.LightGray);

        var ft1 = new FormattedText(line1, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold), 12, textBrush);
        var ft2 = new FormattedText(line2, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 11, mutedBrush);
        var ft3 = new FormattedText(line3, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 11, textBrush);

        double padX = 10;
        double padY = 8;
        double boxW = Math.Max(Math.Max(ft1.Width + 16, ft2.Width), ft3.Width) + padX * 2;
        double boxH = ft1.Height + ft2.Height + ft3.Height + padY * 2 + 6;
        double x = pointerPos.X + 14;
        if (x + boxW > bounds.Width - 6) x = Math.Max(6, pointerPos.X - boxW - 14);
        double y = pointerPos.Y - boxH - 8;
        if (y < 4) y = Math.Min(bounds.Height - boxH - 4, pointerPos.Y + 14);
        y = Math.Max(4, y);

        Rect box = new Rect(x, y, boxW, boxH);
        context.DrawRectangle(bgBrush, new Pen(borderBrush, 1.0), box, 6, 6);
        context.DrawEllipse(new SolidColorBrush(accentColor), null, new Point(x + padX + 4, y + padY + ft1.Height / 2), 4, 4);
        context.DrawText(ft1, new Point(x + padX + 14, y + padY));
        context.DrawText(ft2, new Point(x + padX, y + padY + ft1.Height + 3));
        context.DrawText(ft3, new Point(x + padX, y + padY + ft1.Height + ft2.Height + 6));
    }

    internal static FormattedText CreateFittedText(string raw, double maxWidth, double fontSize, IBrush brush)
    {
        string text = (raw ?? string.Empty).Trim();
        var full = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, fontSize, brush);
        if (full.Width <= maxWidth || text.Length <= 2) return full;

        int lo = 1;
        int hi = text.Length - 1;
        FormattedText best = new FormattedText(text[..1] + "…", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, fontSize, brush);
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            var candidate = new FormattedText(text[..mid] + "…", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, fontSize, brush);
            if (candidate.Width <= maxWidth)
            {
                best = candidate;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best;
    }

    internal static IBrush ResolveAppBrush(string key, IBrush fallback)
    {
        if (Application.Current != null && Application.Current.TryFindResource(key, out object? obj) && obj is IBrush b)
            return b;
        return fallback;
    }

    private IBrush ResolveBrush(string key, IBrush fallback) => ResolveAppBrush(key, fallback);
}

/// <summary>
/// Pure native Skia per-instance player timeline Gantt chart 1:1 matching Web `InstanceActivityDetail.vue`
/// (each player on Y-axis with ★/● favorite/friend marker, multi-segment bars per player, clickable Y-axis to open UserDetail).
/// </summary>
public sealed class InstanceDetailTimelineChart : Control
{
    public static readonly StyledProperty<InstanceActivityDetailGroup?> DetailGroupProperty =
        AvaloniaProperty.Register<InstanceDetailTimelineChart, InstanceActivityDetailGroup?>(nameof(DetailGroup));

    public static readonly StyledProperty<double> BarWidthProperty =
        AvaloniaProperty.Register<InstanceDetailTimelineChart, double>(nameof(BarWidth), 25.0);

    public static readonly StyledProperty<bool> Use24HourClockProperty =
        AvaloniaProperty.Register<InstanceDetailTimelineChart, bool>(nameof(Use24HourClock), true);

    private const double PadLeft = 186;
    private const double PadRight = 44;
    private const double PadTop = 20;
    private const double PadBottom = 34;

    private readonly List<(Rect BarRect, int RowIndex, InstanceActivityPlayerRow Row, Color Color)> _barHits = new();
    private readonly List<(Rect LabelRect, InstanceActivityPlayerRow FirstRow)> _labelHits = new();
    private int _hoveredBarIndex = -1;
    private int _hoveredBarRowIndex = -1;
    private int _hoveredLabelIndex = -1;
    private bool _isHandCursor;
    private Point _pointerPos;

    public event Action<InstanceActivityPlayerRow>? YAxisPlayerClicked;

    public InstanceActivityDetailGroup? DetailGroup
    {
        get => GetValue(DetailGroupProperty);
        set => SetValue(DetailGroupProperty, value);
    }

    public double BarWidth
    {
        get => GetValue(BarWidthProperty);
        set => SetValue(BarWidthProperty, value);
    }

    public bool Use24HourClock
    {
        get => GetValue(Use24HourClockProperty);
        set => SetValue(Use24HourClockProperty, value);
    }

    static InstanceDetailTimelineChart()
    {
        AffectsRender<InstanceDetailTimelineChart>(DetailGroupProperty, BarWidthProperty, Use24HourClockProperty);
        AffectsMeasure<InstanceDetailTimelineChart>(DetailGroupProperty, BarWidthProperty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DesktopThemeManager.ThemeApplied += OnThemeApplied;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DesktopThemeManager.ThemeApplied -= OnThemeApplied;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeApplied() => InvalidateVisual();

    private List<(string PlayerKey, InstanceActivityPlayerRow FirstRow, List<InstanceActivityPlayerRow> Entries)> GroupPlayerRows()
    {
        var result = new List<(string, InstanceActivityPlayerRow, List<InstanceActivityPlayerRow>)>();
        var byUserId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byDisplayName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        InstanceActivityDetailGroup? grp = DetailGroup;
        if (grp == null || grp.Rows.Count == 0) return result;
        foreach (InstanceActivityPlayerRow row in grp.Rows)
        {
            string uid = (row.UserId ?? string.Empty).Trim();
            string dname = (row.DisplayName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(uid) && string.IsNullOrEmpty(dname)) continue;

            int existingIdx = -1;
            if (!string.IsNullOrEmpty(uid) && byUserId.TryGetValue(uid, out int uidIdx))
            {
                existingIdx = uidIdx;
            }
            else if (!string.IsNullOrEmpty(dname) && byDisplayName.TryGetValue(dname, out int nameIdx))
            {
                // Merge rows with missing userId into an existing same-displayName row (prevents duplicate Y rows)
                string existingUid = (result[nameIdx].Item2.UserId ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(existingUid))
                {
                    existingIdx = nameIdx;
                }
            }

            if (existingIdx >= 0)
            {
                result[existingIdx].Item3.Add(row);
                if (!string.IsNullOrEmpty(uid) && string.IsNullOrWhiteSpace(result[existingIdx].Item2.UserId))
                {
                    result[existingIdx] = (uid, row, result[existingIdx].Item3);
                    byUserId[uid] = existingIdx;
                }
            }
            else
            {
                int newIdx = result.Count;
                string key = !string.IsNullOrEmpty(uid) ? uid : dname;
                result.Add((key, row, new List<InstanceActivityPlayerRow> { row }));
                if (!string.IsNullOrEmpty(uid)) byUserId[uid] = newIdx;
                if (!string.IsNullOrEmpty(dname) && !byDisplayName.ContainsKey(dname)) byDisplayName[dname] = newIdx;
            }
        }
        return result;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int uniquePlayers = GroupPlayerRows().Count;
        double bw = Math.Clamp(BarWidth, 1, 50);
        double rowStride = Math.Max(18, bw + 10);
        double h = uniquePlayers == 0 ? 60 : Math.Max(110, PadTop + PadBottom + uniquePlayers * rowStride + 14);
        double w = double.IsInfinity(availableSize.Width) ? 800 : Math.Max(320, availableSize.Width);
        return new Size(w, h);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointerPos = e.GetPosition(this);
        int nextBar = -1;
        int nextBarRow = -1;
        int nextLabel = -1;
        for (int i = 0; i < _barHits.Count; i++)
        {
            if (_barHits[i].BarRect.Contains(_pointerPos))
            {
                nextBar = i;
                nextBarRow = _barHits[i].RowIndex;
                break;
            }
        }
        if (nextBar < 0)
        {
            for (int i = 0; i < _labelHits.Count; i++)
            {
                if (_labelHits[i].LabelRect.Contains(_pointerPos))
                {
                    nextLabel = i;
                    break;
                }
            }
        }
        bool wantHand = nextLabel >= 0;
        if (wantHand != _isHandCursor)
        {
            _isHandCursor = wantHand;
            Cursor = wantHand ? ActivityTimelineChart.HandCursor : Cursor.Default;
        }
        if (nextBar != _hoveredBarIndex || nextBarRow != _hoveredBarRowIndex || nextLabel != _hoveredLabelIndex)
        {
            _hoveredBarIndex = nextBar;
            _hoveredBarRowIndex = nextBarRow;
            _hoveredLabelIndex = nextLabel;
            InvalidateVisual();
        }
        else if (nextBar >= 0)
        {
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_isHandCursor)
        {
            _isHandCursor = false;
            Cursor = Cursor.Default;
        }
        if (_hoveredBarIndex != -1 || _hoveredBarRowIndex != -1 || _hoveredLabelIndex != -1)
        {
            _hoveredBarIndex = -1;
            _hoveredBarRowIndex = -1;
            _hoveredLabelIndex = -1;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Point pt = e.GetPosition(this);
        for (int i = 0; i < _labelHits.Count; i++)
        {
            if (_labelHits[i].LabelRect.Contains(pt))
            {
                e.Handled = true;
                YAxisPlayerClicked?.Invoke(_labelHits[i].FirstRow);
                return;
            }
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _barHits.Clear();
        _labelHits.Clear();
        var bounds = Bounds;
        InstanceActivityDetailGroup? grp = DetailGroup;
        if (grp == null || bounds.Width < 180 || bounds.Height < 40) return;

        var players = GroupPlayerRows();
        if (players.Count == 0) return;

        IBrush textBrush = ActivityTimelineChart.ResolveAppBrush("TextPrimaryBrush", Brushes.White);
        IBrush mutedBrush = ActivityTimelineChart.ResolveAppBrush("TextMutedBrush", Brushes.Gray);
        IBrush gridBrush = ActivityTimelineChart.ResolveAppBrush("AppBorderBrush", new SolidColorBrush(Color.Parse("#2E2E36")));
        IBrush hoverRowBrush = ActivityTimelineChart.ResolveAppBrush("ControlHoverBrush", new SolidColorBrush(Color.Parse("#1FFFFFFF")));
        IBrush accentBrush = ActivityTimelineChart.ResolveAppBrush("AccentBrush", textBrush);

        double bw = Math.Clamp(BarWidth, 1, 50);
        double rowStride = Math.Max(18, bw + 10);
        double chartW = Math.Max(80, bounds.Width - PadLeft - PadRight);
        double chartH = Math.Max(40, players.Count * rowStride);
        double axisBottomY = PadTop + chartH + 4;

        DateTimeOffset start = grp.StartTime;
        DateTimeOffset end = grp.EndTime > grp.StartTime ? grp.EndTime : grp.StartTime.AddSeconds(60);
        double spanMs = Math.Max(1000.0, (end - start).TotalMilliseconds);

        // 5-segment dashed time grid across [start, end]
        const int tickCount = 5;
        var dashedPen = new Pen(gridBrush, 1.0, new DashStyle(new double[] { 4, 4 }, 0));
        var axisPen = new Pen(gridBrush, 1.0);
        string axisFmt = Use24HourClock ? "HH:mm" : "hh:mm tt";
        for (int t = 0; t <= tickCount; t++)
        {
            double ratio = (double)t / tickCount;
            double x = PadLeft + ratio * chartW;
            context.DrawLine(t == 0 ? axisPen : dashedPen, new Point(x, PadTop), new Point(x, axisBottomY));
            DateTimeOffset tickTs = start.AddMilliseconds(spanMs * ratio).ToLocalTime();
            var ft = new FormattedText(tickTs.ToString(axisFmt, CultureInfo.InvariantCulture), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 11, mutedBrush);
            double tx = Math.Clamp(x - ft.Width / 2, PadLeft - 14, bounds.Width - ft.Width - 4);
            context.DrawText(ft, new Point(tx, axisBottomY + 7));
        }
        context.DrawLine(axisPen, new Point(PadLeft, axisBottomY), new Point(PadLeft + chartW, axisBottomY));

        for (int i = 0; i < players.Count; i++)
        {
            var (_, firstRow, entries) = players[i];
            double rowTop = PadTop + i * rowStride;
            double barTop = rowTop + (rowStride - bw) / 2.0;

            if (i == _hoveredLabelIndex || i == _hoveredBarRowIndex)
            {
                context.DrawRectangle(hoverRowBrush, null, new Rect(PadLeft, rowTop, chartW, rowStride));
            }

            // Y-axis player label with pure-BMP ★ (favorite) or ● (friend) indicator, pixel-fitted so CJK never overflows Y axis
            string rawName = string.IsNullOrWhiteSpace(firstRow.DisplayName) ? firstRow.UserId : firstRow.DisplayName;
            IBrush nameBrush = i == _hoveredLabelIndex ? accentBrush : textBrush;

            string marker = firstRow.IsFavorite ? "★" : (firstRow.IsFriend ? "●" : string.Empty);
            FormattedText? markerFt = null;
            double markerReserved = 0;
            if (!string.IsNullOrEmpty(marker))
            {
                IBrush markerBrush = new SolidColorBrush(Color.Parse(firstRow.IsFavorite ? "#F59E0B" : "#22C55E"));
                markerFt = new FormattedText(marker, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 11, markerBrush);
                markerReserved = markerFt.Width + 5;
            }

            var nameFt = ActivityTimelineChart.CreateFittedText(rawName, Math.Max(40, PadLeft - 18 - markerReserved), 12, nameBrush);
            double totalLabelW = nameFt.Width + markerReserved;

            double lx = Math.Max(4, PadLeft - 10 - totalLabelW);
            double ly = rowTop + (rowStride - nameFt.Height) / 2.0;
            if (markerFt != null)
            {
                context.DrawText(markerFt, new Point(lx, rowTop + (rowStride - markerFt.Height) / 2.0));
                lx += markerFt.Width + 5;
            }
            context.DrawText(nameFt, new Point(lx, ly));
            _labelHits.Add((new Rect(4, rowTop, PadLeft - 10, rowStride), firstRow));

            Color barColor = ActivityTimelineChart.EChartsPalette[i % ActivityTimelineChart.EChartsPalette.Length];
            var barBrush = new SolidColorBrush(barColor);
            double maxRight = PadLeft + chartW;

            foreach (InstanceActivityPlayerRow entry in entries)
            {
                // Skip non-overlapping entries instead of painting fake 4px bars at the boundary
                double startOff = Math.Clamp((entry.JoinTime - start).TotalMilliseconds, 0, spanMs);
                double endOff = Math.Clamp((entry.LeaveTime - start).TotalMilliseconds, 0, spanMs);
                if (endOff <= startOff) continue;

                double bx = PadLeft + (startOff / spanMs) * chartW;
                double bWidth = Math.Max(3.0, ((endOff - startOff) / spanMs) * chartW);
                if (bx + bWidth > maxRight)
                {
                    bWidth = Math.Min(bWidth, chartW);
                    bx = Math.Max(PadLeft, maxRight - bWidth);
                }

                Rect barRect = new Rect(bx, barTop, bWidth, bw);
                int hitIdx = _barHits.Count;
                double op = _hoveredBarIndex >= 0 && _hoveredBarIndex != hitIdx ? 0.55 : 1.0;
                using (context.PushOpacity(op))
                {
                    context.DrawRectangle(barBrush, null, barRect, Math.Min(2.5, bw / 2.0), Math.Min(2.5, bw / 2.0));
                }
                _barHits.Add((barRect, i, entry, barColor));
            }
        }

        if (_hoveredBarIndex >= 0 && _hoveredBarIndex < _barHits.Count)
        {
            var hit = _barHits[_hoveredBarIndex];
            string relTag = hit.Row.IsFavorite ? "★ 收藏好友" : (hit.Row.IsFriend ? "● 好友" : string.Empty);
            string title = string.IsNullOrEmpty(relTag) ? hit.Row.DisplayName : $"{hit.Row.DisplayName} ({relTag})";
            string timeFmt = Use24HourClock ? "HH:mm:ss" : "hh:mm:ss tt";
            string sub = $"{hit.Row.JoinTime.ToLocalTime().ToString(timeFmt, CultureInfo.InvariantCulture)} - {hit.Row.LeaveTime.ToLocalTime().ToString(timeFmt, CultureInfo.InvariantCulture)}";
            string dur = Batch1ImageProcessor.FormatInstanceActivityDurationZh(hit.Row.DurationMs);
            ActivityTimelineChart.DrawTooltipBubble(context, bounds, _pointerPos, hit.Color, title, sub, dur);
        }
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
