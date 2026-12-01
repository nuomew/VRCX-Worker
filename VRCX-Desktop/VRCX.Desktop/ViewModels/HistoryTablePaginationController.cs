using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;

namespace VRCX.Desktop.ViewModels;

/// <summary>
/// Reusable 1:1 Web `DataTableLayout.vue` + `useHistoryDateNavigation.js` controller shared across
/// Feed, GameLog Table, and any future cloud history tables.
/// </summary>
public sealed partial class HistoryTablePaginationController : ObservableObject
{
    public string Scope { get; }
    public bool AllowAllMode { get; }
    public int[] PageSizeOptions => Batch1ImageProcessor.AllowedFeedPageSizes;

    private readonly Func<string, int, string?, CancellationToken, Task<HistoryDatesResponse?>> _fetchDatesAsync;
    private readonly Func<int, Task>? _onPageSizeChangedAsync;
    private readonly Func<int, Task>? _onPageIndexChangedAsync;
    private readonly Func<Task<bool>>? _onLoadMoreForNextPageAsync;
    private readonly Func<string, string, string, string, Task>? _onDateSelectionChangedAsync;
    private readonly Func<CancellationToken> _getLifetimeToken;

    private readonly Dictionary<string, List<string>> _daysByMonth = new(StringComparer.Ordinal);
    private readonly HashSet<string> _partialMonths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _monthLoadSeq = new(StringComparer.Ordinal);
    private int _navEpoch;
    private int _resetGen;
    private int _initInflightCount;
    private int _monthLoadInflightCount;
    private Task<(string DateFrom, string DateTo)?>? _initInflightTask;
    private bool _suppressPageSizeCallback;
    private bool _suppressMonthComboCallback;

    public ObservableCollection<PaginationPageButtonItem> PageButtons { get; } = new();
    public ObservableCollection<HistoryDateMonthItem> RecordedMonths { get; } = new();
    public ObservableCollection<CalendarDayCellItem> CalendarDays { get; } = new();
    public ObservableCollection<CalendarYearMonthGroupItem> YearMonthGroups { get; } = new();

    [ObservableProperty] private int _pageSize = 20;
    [ObservableProperty] private int _pageIndex; // 0-based
    [ObservableProperty] private int _totalLoadedCount;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isLoadingMore;
    [ObservableProperty] private bool _isSearchActive;
    [ObservableProperty] private bool _useCustomDateRange;

    // Date navigator state
    [ObservableProperty] private bool _dateNavEnabled = true;
    [ObservableProperty] private bool _dateNavInitialized;
    [ObservableProperty] private bool _isLoadingDateIndex;
    [ObservableProperty] private bool _isLoadingMonthDays;
    [ObservableProperty] private string _dateNavMode = "day"; // day | month | all
    [ObservableProperty] private string _selectedDate = string.Empty; // YYYY-MM-DD
    [ObservableProperty] private string _selectedMonth = string.Empty; // YYYY-MM
    [ObservableProperty] private string _viewingCalendarMonth = string.Empty; // YYYY-MM
    [ObservableProperty] private HistoryDateMonthItem? _selectedMonthComboItem;
    [ObservableProperty] private string _earliestDay = string.Empty;
    [ObservableProperty] private string _latestDay = string.Empty;
    [ObservableProperty] private string _activeDateFromIso = string.Empty;
    [ObservableProperty] private string _activeDateToIso = string.Empty;

    public event Action? RequestCloseDatePopover;
    public event Action? RequestScrollTableToTop;

    public HistoryTablePaginationController(
        string scope,
        Func<string, int, string?, CancellationToken, Task<HistoryDatesResponse?>> fetchDatesAsync,
        Func<int, Task>? onPageSizeChangedAsync = null,
        Func<int, Task>? onPageIndexChangedAsync = null,
        Func<Task<bool>>? onLoadMoreForNextPageAsync = null,
        Func<string, string, string, string, Task>? onDateSelectionChangedAsync = null,
        bool allowAllMode = true,
        string defaultMode = "day",
        Func<CancellationToken>? getLifetimeToken = null)
    {
        Scope = scope;
        AllowAllMode = allowAllMode;
        _fetchDatesAsync = fetchDatesAsync;
        _onPageSizeChangedAsync = onPageSizeChangedAsync;
        _onPageIndexChangedAsync = onPageIndexChangedAsync;
        _onLoadMoreForNextPageAsync = onLoadMoreForNextPageAsync;
        _onDateSelectionChangedAsync = onDateSelectionChangedAsync;
        _getLifetimeToken = getLifetimeToken ?? (() => CancellationToken.None);
        _dateNavMode = defaultMode is "month" or "all" ? defaultMode : "day";
        RebuildPageButtons();
    }

    // ── Pagination computed properties ──
    public int CurrentPage => PageIndex + 1;
    public int TotalPages => Math.Max(1, (int)Math.Ceiling(TotalLoadedCount / (double)Math.Max(1, PageSize)));
    public bool CanGoPrevPage => PageIndex > 0 && !IsLoading && !IsLoadingMore;
    public bool CanGoNextPage =>
        !IsLoading &&
        !IsLoadingMore &&
        ((PageIndex + 1 < TotalPages) || (HasMore && !IsSearchActive));
    public bool ShowFallbackLoadMore => !ShowDateNavigator && HasMore && !IsSearchActive;
    public string LoadMoreText => IsLoadingMore ? "加载中…" : "加载更早记录";

    // ── Date Navigator computed properties ──
    public bool HasRecordedDates => RecordedMonths.Count > 0;
    public bool ShowDateNavigator => DateNavEnabled && !IsSearchActive && !UseCustomDateRange && HasRecordedDates;
    public bool IsDayMode => string.Equals(DateNavMode, "day", StringComparison.Ordinal);
    public bool IsMonthMode => string.Equals(DateNavMode, "month", StringComparison.Ordinal);
    public bool IsAllMode => string.Equals(DateNavMode, "all", StringComparison.Ordinal);
    public bool ShowCalendarDayGrid => !IsMonthMode;
    public bool IsDateNavBusy => IsLoading || IsLoadingDateIndex || IsLoadingMonthDays;

    public string DisplayDateLabel
    {
        get
        {
            if (IsLoadingDateIndex) return "读取日期…";
            if (IsAllMode) return "全部日期";
            if (IsMonthMode) return !string.IsNullOrEmpty(SelectedMonth) ? SelectedMonth : "无记录";
            return !string.IsNullOrEmpty(SelectedDate) ? SelectedDate : "无记录";
        }
    }

    public string CalendarStatusText
    {
        get
        {
            if (IsLoadingMonthDays || IsLoadingDateIndex) return "正在读取日期…";
            string ym = !string.IsNullOrEmpty(ViewingCalendarMonth) ? ViewingCalendarMonth : SelectedMonth;
            if (!string.IsNullOrEmpty(ym) && _daysByMonth.TryGetValue(ym, out List<string>? days) && days.Count > 0)
            {
                return $"本月 {days.Count} 天有记录";
            }
            return "本月无记录";
        }
    }

    public bool CanGoOlder
    {
        get
        {
            if (!ShowDateNavigator || IsDateNavBusy || IsAllMode) return false;
            if (IsMonthMode)
            {
                int idx = IndexOfMonth(SelectedMonth);
                return idx >= 0 && idx < RecordedMonths.Count - 1;
            }
            if (string.IsNullOrEmpty(SelectedDate)) return false;
            string month = SelectedDate.Length >= 7 ? SelectedDate[..7] : SelectedMonth;
            if (_daysByMonth.TryGetValue(month, out List<string>? days))
            {
                if (days.Any(d => string.CompareOrdinal(d, SelectedDate) < 0)) return true;
                if (_partialMonths.Contains(month) &&
                    !string.IsNullOrEmpty(EarliestDay) &&
                    string.CompareOrdinal(SelectedDate, EarliestDay) > 0)
                {
                    return true;
                }
            }
            else if (!string.IsNullOrEmpty(EarliestDay) &&
                     string.CompareOrdinal(SelectedDate, EarliestDay) > 0)
            {
                return true;
            }
            int mIdx = IndexOfMonth(month);
            if (mIdx >= 0 && mIdx < RecordedMonths.Count - 1) return true;
            return !string.IsNullOrEmpty(EarliestDay) && string.CompareOrdinal(SelectedDate, EarliestDay) > 0;
        }
    }

    public bool CanGoNewer
    {
        get
        {
            if (!ShowDateNavigator || IsDateNavBusy || IsAllMode) return false;
            if (IsMonthMode)
            {
                int idx = IndexOfMonth(SelectedMonth);
                return idx > 0;
            }
            if (string.IsNullOrEmpty(SelectedDate)) return false;
            string month = SelectedDate.Length >= 7 ? SelectedDate[..7] : SelectedMonth;
            if (_daysByMonth.TryGetValue(month, out List<string>? days))
            {
                if (days.Any(d => string.CompareOrdinal(d, SelectedDate) > 0)) return true;
                if (_partialMonths.Contains(month) &&
                    !string.IsNullOrEmpty(LatestDay) &&
                    string.CompareOrdinal(SelectedDate, LatestDay) < 0)
                {
                    return true;
                }
            }
            else if (!string.IsNullOrEmpty(LatestDay) &&
                     string.CompareOrdinal(SelectedDate, LatestDay) < 0)
            {
                return true;
            }
            int mIdx = IndexOfMonth(month);
            if (mIdx > 0) return true;
            return !string.IsNullOrEmpty(LatestDay) && string.CompareOrdinal(SelectedDate, LatestDay) < 0;
        }
    }

    public bool CanCalendarPrevMonth
    {
        get
        {
            int idx = IndexOfMonth(ViewingCalendarMonth);
            return idx >= 0 && idx < RecordedMonths.Count - 1;
        }
    }

    public bool CanCalendarNextMonth
    {
        get
        {
            int idx = IndexOfMonth(ViewingCalendarMonth);
            return idx > 0;
        }
    }

    public bool CanJumpToLatest
    {
        get
        {
            if (!HasRecordedDates || IsDateNavBusy) return false;
            if (IsAllMode) return true;
            if (IsMonthMode) return !string.Equals(SelectedMonth, RecordedMonths[0].Month, StringComparison.Ordinal);
            return !string.IsNullOrEmpty(LatestDay) && !string.Equals(SelectedDate, LatestDay, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Independent of <see cref="IsDateNavBusy"/>: true only when the user is viewing the latest recorded
    /// day/month (or all/uninitialized), preventing background refreshes from overriding older date navigation
    /// even while calendar month days are loading.
    /// </summary>
    public bool IsViewingLatestDate
    {
        get
        {
            if (!HasRecordedDates || IsAllMode) return true;
            if (IsMonthMode) return string.Equals(SelectedMonth, RecordedMonths[0].Month, StringComparison.Ordinal);
            return string.IsNullOrEmpty(LatestDay) || string.Equals(SelectedDate, LatestDay, StringComparison.Ordinal);
        }
    }

    // ── Property hooks ──
    partial void OnPageSizeChanged(int value)
    {
        int normalized = Batch1ImageProcessor.NormalizeFeedPageSize(value);
        if (normalized != value)
        {
            PageSize = normalized;
            return;
        }
        RebuildPageButtons();
        NotifyPaginationState();
        if (_suppressPageSizeCallback) return;
        RequestScrollTableToTop?.Invoke();
        if (_onPageSizeChangedAsync != null)
        {
            _ = RunSafeAsync(() => _onPageSizeChangedAsync(normalized));
        }
    }

    partial void OnPageIndexChanged(int value)
    {
        RebuildPageButtons();
        NotifyPaginationState();
    }

    partial void OnTotalLoadedCountChanged(int value)
    {
        int maxIdx = Math.Max(0, TotalPages - 1);
        if (PageIndex > maxIdx) PageIndex = maxIdx;
        RebuildPageButtons();
        NotifyPaginationState();
    }

    partial void OnHasMoreChanged(bool value) => NotifyPaginationState();
    partial void OnIsLoadingChanged(bool value) { NotifyPaginationState(); NotifyDateNavState(); }
    partial void OnIsLoadingMoreChanged(bool value) => NotifyPaginationState();
    partial void OnIsSearchActiveChanged(bool value) { NotifyPaginationState(); NotifyDateNavState(); }
    partial void OnUseCustomDateRangeChanged(bool value) { NotifyPaginationState(); NotifyDateNavState(); }
    partial void OnDateNavEnabledChanged(bool value) { NotifyPaginationState(); NotifyDateNavState(); }
    partial void OnIsLoadingDateIndexChanged(bool value) => NotifyDateNavState();
    partial void OnIsLoadingMonthDaysChanged(bool value) => NotifyDateNavState();
    partial void OnDateNavModeChanged(string value) => NotifyDateNavState();
    partial void OnSelectedDateChanged(string value) => NotifyDateNavState();
    partial void OnSelectedMonthChanged(string value) => NotifyDateNavState();
    partial void OnViewingCalendarMonthChanged(string value) => NotifyDateNavState();

    partial void OnSelectedMonthComboItemChanged(HistoryDateMonthItem? value)
    {
        if (_suppressMonthComboCallback || value == null || string.IsNullOrWhiteSpace(value.Month)) return;
        _ = RunSafeAsync(() => ViewCalendarMonthAsync(value.Month, _getLifetimeToken()));
    }

    public void SetPageSizeSilently(int size)
    {
        int normalized = Batch1ImageProcessor.NormalizeFeedPageSize(size);
        _suppressPageSizeCallback = true;
        try { PageSize = normalized; }
        finally { _suppressPageSizeCallback = false; }
    }

    public void SyncPaginationSnapshot(int totalLoadedCount, int pageIndex, bool hasMore, bool isLoading, bool isLoadingMore, bool isSearchActive, bool useCustomDateRange = false)
    {
        IsSearchActive = isSearchActive;
        UseCustomDateRange = useCustomDateRange;
        HasMore = hasMore;
        IsLoading = isLoading;
        IsLoadingMore = isLoadingMore;
        TotalLoadedCount = Math.Max(0, totalLoadedCount);
        int clamped = Math.Clamp(pageIndex, 0, Math.Max(0, TotalPages - 1));
        if (PageIndex != clamped) PageIndex = clamped;
        else
        {
            RebuildPageButtons();
            NotifyPaginationState();
        }
    }

    public void ResetDateNavigator()
    {
        Interlocked.Increment(ref _navEpoch);
        Interlocked.Increment(ref _resetGen);
        _initInflightTask = null;
        _initInflightCount = 0;
        _monthLoadInflightCount = 0;
        _monthLoadSeq.Clear();
        DateNavInitialized = false;
        IsLoadingDateIndex = false;
        IsLoadingMonthDays = false;
        _daysByMonth.Clear();
        _partialMonths.Clear();
        RecordedMonths.Clear();
        CalendarDays.Clear();
        YearMonthGroups.Clear();
        SelectedDate = string.Empty;
        SelectedMonth = string.Empty;
        ViewingCalendarMonth = string.Empty;
        SelectedMonthComboItem = null;
        EarliestDay = string.Empty;
        LatestDay = string.Empty;
        ActiveDateFromIso = string.Empty;
        ActiveDateToIso = string.Empty;
        DateNavMode = "day";
        NotifyDateNavState();
        NotifyPaginationState();
    }

    public Task<(string DateFrom, string DateTo)?> EnsureInitializedAsync(CancellationToken ct = default)
        => EnsureInitializedAsync(forceRefresh: false, ct: ct);

    public async Task<(string DateFrom, string DateTo)?> EnsureInitializedAsync(bool forceRefresh, CancellationToken ct = default)
    {
        if (!DateNavEnabled) return null;
        if (!forceRefresh && DateNavInitialized)
        {
            return ResolveCurrentBounds();
        }
        if (!forceRefresh && _initInflightTask != null)
        {
            return await _initInflightTask;
        }

        Task<(string DateFrom, string DateTo)?> task = RunInitializeCoreAsync(ct);
        _initInflightTask = task;
        try
        {
            return await task;
        }
        finally
        {
            if (ReferenceEquals(_initInflightTask, task))
            {
                _initInflightTask = null;
            }
        }
    }

    private async Task<(string DateFrom, string DateTo)?> RunInitializeCoreAsync(CancellationToken ct)
    {
        int epoch = Interlocked.Increment(ref _navEpoch);
        int resetGen = Volatile.Read(ref _resetGen);
        _initInflightCount++;
        IsLoadingDateIndex = true;
        using var linked = CreateLinkedLifetimeToken(ct);
        try
        {
            int tz = Batch1ImageProcessor.GetLocalJsTimezoneOffsetMinutes();
            HistoryDatesResponse? res = await _fetchDatesAsync(Scope, tz, null, linked.Token);
            if (epoch != Volatile.Read(ref _navEpoch)) return null;

            if (res == null)
            {
                DateNavInitialized = true;
                RecordedMonths.Clear();
                CalendarDays.Clear();
                YearMonthGroups.Clear();
                ActiveDateFromIso = string.Empty;
                ActiveDateToIso = string.Empty;
                NotifyDateNavState();
                NotifyPaginationState();
                return null;
            }

            ApplyOverviewResponse(res);
            DateNavInitialized = true;
            var bounds = ResolveCurrentBounds();
            ActiveDateFromIso = bounds.DateFrom;
            ActiveDateToIso = bounds.DateTo;
            NotifyDateNavState();
            NotifyPaginationState();
            return bounds;
        }
        catch (OperationCanceledException) { return null; }
        catch (CloudUnauthorizedException)
        {
            // Never mark initialized on 401 so a subsequent login cleanly initializes for the new session.
            return null;
        }
        catch
        {
            // Non-fatal fallback only if no reset/switch happened during the request.
            if (epoch != Volatile.Read(ref _navEpoch)) return null;
            DateNavInitialized = true;
            NotifyDateNavState();
            NotifyPaginationState();
            return null;
        }
        finally
        {
            if (resetGen == Volatile.Read(ref _resetGen))
            {
                _initInflightCount = Math.Max(0, _initInflightCount - 1);
                IsLoadingDateIndex = _initInflightCount > 0;
            }
        }
    }

    /// <summary>
    /// Called when the calendar Flyout opens: guarantees `daysPartial` or uncached months immediately hydrate.
    /// </summary>
    public async Task OnDatePopoverOpenedAsync()
    {
        if (!HasRecordedDates || IsMonthMode) return;
        int epoch = Volatile.Read(ref _navEpoch);
        string targetMonth = !string.IsNullOrEmpty(ViewingCalendarMonth)
            ? ViewingCalendarMonth
            : (!string.IsNullOrEmpty(SelectedMonth) ? SelectedMonth : RecordedMonths[0].Month);
        if (string.IsNullOrEmpty(targetMonth)) return;

        bool needsHydrate = !_daysByMonth.TryGetValue(targetMonth, out List<string>? existing) ||
                            existing.Count == 0 ||
                            _partialMonths.Contains(targetMonth);
        if (!needsHydrate) return;

        await EnsureMonthDaysLoadedAsync(targetMonth, _getLifetimeToken());
        if (epoch != Volatile.Read(ref _navEpoch)) return;
        if (string.Equals(ViewingCalendarMonth, targetMonth, StringComparison.Ordinal))
        {
            RebuildCalendarGrid();
        }
        NotifyDateNavState();
    }

    /// <summary>
    /// Hydrates recorded dates directly from an already-fetched response (also used by offline unit tests &amp; QA).
    /// </summary>
    public void ApplyOverviewResponse(HistoryDatesResponse res)
    {
        _daysByMonth.Clear();
        _partialMonths.Clear();
        RecordedMonths.Clear();
        foreach (HistoryDateMonthItem m in res.Months
                     .Where(m => !string.IsNullOrWhiteSpace(m.Month))
                     .GroupBy(m => m.Month, StringComparer.Ordinal)
                     .Select(g => g.First())
                     .OrderByDescending(m => m.Month, StringComparer.Ordinal))
        {
            RecordedMonths.Add(m);
        }

        string activeMonth = !string.IsNullOrWhiteSpace(res.ActiveMonth)
            ? res.ActiveMonth.Trim()
            : (!string.IsNullOrWhiteSpace(res.LatestDay) && res.LatestDay.Length >= 7
                ? res.LatestDay[..7]
                : (RecordedMonths.Count > 0 ? RecordedMonths[0].Month : string.Empty));

        var sortedDays = res.Days
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();
        if (!string.IsNullOrEmpty(activeMonth))
        {
            _daysByMonth[activeMonth] = sortedDays;
            if (res.DaysPartial || (sortedDays.Count == 0 && RecordedMonths.Any(m => string.Equals(m.Month, activeMonth, StringComparison.Ordinal))))
            {
                _partialMonths.Add(activeMonth);
            }
        }

        EarliestDay = res.EarliestDay;
        LatestDay = sortedDays.Count > 0 ? sortedDays[^1] : res.LatestDay;
        SelectedMonth = activeMonth;
        ViewingCalendarMonth = activeMonth;
        SelectedDate = sortedDays.Count > 0 ? sortedDays[^1] : LatestDay;

        if (RecordedMonths.Count == 0)
        {
            ActiveDateFromIso = string.Empty;
            ActiveDateToIso = string.Empty;
        }
        else
        {
            var bounds = ResolveCurrentBounds();
            ActiveDateFromIso = bounds.DateFrom;
            ActiveDateToIso = bounds.DateTo;
        }

        SyncMonthComboSelection();
        RebuildCalendarGrid();
        RebuildYearMonthGroups();
        NotifyDateNavState();
        NotifyPaginationState();
    }

    public void RegisterRecordedTimestamp(string? isoTimestamp)
    {
        if (string.IsNullOrWhiteSpace(isoTimestamp) || !DateNavInitialized) return;
        if (!DateTimeOffset.TryParse(isoTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
        {
            return;
        }
        DateTime local = dto.ToLocalTime().DateTime;
        string day = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string month = day[..7];

        if (!RecordedMonths.Any(m => string.Equals(m.Month, month, StringComparison.Ordinal)))
        {
            int insertIdx = 0;
            while (insertIdx < RecordedMonths.Count && string.CompareOrdinal(RecordedMonths[insertIdx].Month, month) > 0)
            {
                insertIdx++;
            }
            RecordedMonths.Insert(insertIdx, new HistoryDateMonthItem { Month = month, ApproxRows = 1 });
            RebuildYearMonthGroups();
        }

        if (_daysByMonth.TryGetValue(month, out List<string>? days))
        {
            if (!days.Contains(day))
            {
                days.Add(day);
                days.Sort(StringComparer.Ordinal);
                if (string.Equals(ViewingCalendarMonth, month, StringComparison.Ordinal))
                {
                    RebuildCalendarGrid();
                }
            }
        }
        if (string.IsNullOrEmpty(LatestDay) || string.CompareOrdinal(day, LatestDay) > 0)
        {
            LatestDay = day;
        }
        if (string.IsNullOrEmpty(EarliestDay) || string.CompareOrdinal(day, EarliestDay) < 0)
        {
            EarliestDay = day;
        }
        NotifyDateNavState();
    }

    private (string DateFrom, string DateTo) ResolveCurrentBounds()
    {
        if (!HasRecordedDates || IsAllMode)
        {
            return (string.Empty, string.Empty);
        }
        if (IsMonthMode && !string.IsNullOrEmpty(SelectedMonth))
        {
            return Batch1ImageProcessor.BuildLocalMonthBoundsIso(SelectedMonth);
        }
        if (!string.IsNullOrEmpty(SelectedDate))
        {
            return Batch1ImageProcessor.BuildLocalDayBoundsIso(SelectedDate);
        }
        if (!string.IsNullOrEmpty(SelectedMonth))
        {
            return Batch1ImageProcessor.BuildLocalMonthBoundsIso(SelectedMonth);
        }
        return (string.Empty, string.Empty);
    }

    private async Task<List<string>> EnsureMonthDaysLoadedAsync(string month, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(month)) return new List<string>();
        if (_daysByMonth.TryGetValue(month, out List<string>? cached) && !_partialMonths.Contains(month) && cached.Count > 0)
        {
            return cached;
        }
        int epoch = Volatile.Read(ref _navEpoch);
        int resetGen = Volatile.Read(ref _resetGen);
        int seq = _monthLoadSeq.TryGetValue(month, out int prevSeq) ? prevSeq + 1 : 1;
        _monthLoadSeq[month] = seq;
        _monthLoadInflightCount++;
        IsLoadingMonthDays = true;
        using var linked = CreateLinkedLifetimeToken(ct);
        try
        {
            int tz = Batch1ImageProcessor.GetLocalJsTimezoneOffsetMinutes();
            HistoryDatesResponse? res = await _fetchDatesAsync(Scope, tz, month, linked.Token);
            if (epoch != Volatile.Read(ref _navEpoch)) return cached ?? new List<string>();
            if (!_monthLoadSeq.TryGetValue(month, out int latestSeq) || latestSeq != seq)
            {
                return _daysByMonth.TryGetValue(month, out List<string>? newerCached) ? newerCached : (cached ?? new List<string>());
            }
            if (res != null)
            {
                var days = res.Days
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(d => d, StringComparer.Ordinal)
                    .ToList();
                _daysByMonth[month] = days;
                if (!res.DaysPartial) _partialMonths.Remove(month);
                if (string.Equals(ViewingCalendarMonth, month, StringComparison.Ordinal))
                {
                    RebuildCalendarGrid();
                }
                return days;
            }
            return cached ?? new List<string>();
        }
        catch (OperationCanceledException) { return cached ?? new List<string>(); }
        catch { return cached ?? new List<string>(); }
        finally
        {
            if (resetGen == Volatile.Read(ref _resetGen))
            {
                _monthLoadInflightCount = Math.Max(0, _monthLoadInflightCount - 1);
                IsLoadingMonthDays = _monthLoadInflightCount > 0;
            }
        }
    }

    private async Task EmitSelectionChangedAsync()
    {
        var bounds = ResolveCurrentBounds();
        ActiveDateFromIso = bounds.DateFrom;
        ActiveDateToIso = bounds.DateTo;
        SyncMonthComboSelection();
        RebuildCalendarGrid();
        RebuildYearMonthGroups();
        NotifyDateNavState();
        NotifyPaginationState();
        RequestScrollTableToTop?.Invoke();
        if (_onDateSelectionChangedAsync != null)
        {
            string val = IsAllMode ? string.Empty : (IsMonthMode ? SelectedMonth : SelectedDate);
            await _onDateSelectionChangedAsync(DateNavMode, val, bounds.DateFrom, bounds.DateTo);
        }
    }

    // ── Pagination Commands ──
    [RelayCommand]
    public async Task GoPrevPageAsync()
    {
        if (!CanGoPrevPage) return;
        PageIndex = Math.Max(0, PageIndex - 1);
        RequestScrollTableToTop?.Invoke();
        if (_onPageIndexChangedAsync != null) await _onPageIndexChangedAsync(PageIndex);
    }

    [RelayCommand]
    public async Task GoNextPageAsync()
    {
        if (!CanGoNextPage) return;
        if (PageIndex + 1 < TotalPages)
        {
            PageIndex++;
            RequestScrollTableToTop?.Invoke();
            if (_onPageIndexChangedAsync != null) await _onPageIndexChangedAsync(PageIndex);
            return;
        }
        if (HasMore && !IsSearchActive && _onLoadMoreForNextPageAsync != null)
        {
            int epoch = Volatile.Read(ref _navEpoch);
            bool loaded = await _onLoadMoreForNextPageAsync();
            if (epoch != Volatile.Read(ref _navEpoch)) return;
            if (loaded && PageIndex + 1 < TotalPages)
            {
                PageIndex++;
                RequestScrollTableToTop?.Invoke();
                if (_onPageIndexChangedAsync != null) await _onPageIndexChangedAsync(PageIndex);
            }
        }
    }

    [RelayCommand]
    public async Task GoToPageAsync(int targetOneBasedPage)
    {
        if (IsLoading || IsLoadingMore) return;
        int idx = Math.Clamp(targetOneBasedPage - 1, 0, Math.Max(0, TotalPages - 1));
        if (idx == PageIndex) return;
        PageIndex = idx;
        RequestScrollTableToTop?.Invoke();
        if (_onPageIndexChangedAsync != null) await _onPageIndexChangedAsync(PageIndex);
    }

    [RelayCommand]
    public async Task LoadMoreFallbackAsync()
    {
        if (!HasMore || IsLoading || IsLoadingMore || IsSearchActive || _onLoadMoreForNextPageAsync == null) return;
        await _onLoadMoreForNextPageAsync();
    }

    // ── Date Navigator Commands ──
    [RelayCommand]
    public async Task GoOlderDateAsync()
    {
        if (!CanGoOlder) return;
        int epoch = Interlocked.Increment(ref _navEpoch);
        if (IsMonthMode)
        {
            int idx = IndexOfMonth(SelectedMonth);
            if (idx >= 0 && idx < RecordedMonths.Count - 1)
            {
                SelectedMonth = RecordedMonths[idx + 1].Month;
                ViewingCalendarMonth = SelectedMonth;
                await EmitSelectionChangedAsync();
            }
            return;
        }

        string curDate = SelectedDate;
        string currMonth = curDate.Length >= 7 ? curDate[..7] : SelectedMonth;
        List<string> currDays = await EnsureMonthDaysLoadedAsync(currMonth, _getLifetimeToken());
        if (epoch != Volatile.Read(ref _navEpoch) || !IsDayMode) return;

        string? olderInMonth = currDays.LastOrDefault(d => string.CompareOrdinal(d, curDate) < 0);
        if (!string.IsNullOrEmpty(olderInMonth))
        {
            SelectedDate = olderInMonth;
            SelectedMonth = currMonth;
            ViewingCalendarMonth = currMonth;
            await EmitSelectionChangedAsync();
            return;
        }

        int mIdx = IndexOfMonth(currMonth);
        int startIdx = mIdx >= 0 ? mIdx + 1 : 0;
        for (int i = startIdx; i < RecordedMonths.Count; i++)
        {
            string olderMonth = RecordedMonths[i].Month;
            if (!string.IsNullOrEmpty(currMonth) && string.CompareOrdinal(olderMonth, currMonth) >= 0) continue;
            List<string> olderDays = await EnsureMonthDaysLoadedAsync(olderMonth, _getLifetimeToken());
            if (epoch != Volatile.Read(ref _navEpoch) || !IsDayMode) return;
            if (olderDays.Count > 0)
            {
                SelectedMonth = olderMonth;
                ViewingCalendarMonth = olderMonth;
                SelectedDate = olderDays[^1];
                await EmitSelectionChangedAsync();
                return;
            }
        }
    }

    [RelayCommand]
    public async Task GoNewerDateAsync()
    {
        if (!CanGoNewer) return;
        int epoch = Interlocked.Increment(ref _navEpoch);
        if (IsMonthMode)
        {
            int idx = IndexOfMonth(SelectedMonth);
            if (idx > 0)
            {
                SelectedMonth = RecordedMonths[idx - 1].Month;
                ViewingCalendarMonth = SelectedMonth;
                await EmitSelectionChangedAsync();
            }
            return;
        }

        string curDate = SelectedDate;
        string currMonth = curDate.Length >= 7 ? curDate[..7] : SelectedMonth;
        List<string> currDays = await EnsureMonthDaysLoadedAsync(currMonth, _getLifetimeToken());
        if (epoch != Volatile.Read(ref _navEpoch) || !IsDayMode) return;

        string? newerInMonth = currDays.FirstOrDefault(d => string.CompareOrdinal(d, curDate) > 0);
        if (!string.IsNullOrEmpty(newerInMonth))
        {
            SelectedDate = newerInMonth;
            SelectedMonth = currMonth;
            ViewingCalendarMonth = currMonth;
            await EmitSelectionChangedAsync();
            return;
        }

        int mIdx = IndexOfMonth(currMonth);
        int startIdx = mIdx >= 0 ? mIdx - 1 : RecordedMonths.Count - 1;
        for (int i = startIdx; i >= 0; i--)
        {
            string newerMonth = RecordedMonths[i].Month;
            if (!string.IsNullOrEmpty(currMonth) && string.CompareOrdinal(newerMonth, currMonth) <= 0) continue;
            List<string> newerDays = await EnsureMonthDaysLoadedAsync(newerMonth, _getLifetimeToken());
            if (epoch != Volatile.Read(ref _navEpoch) || !IsDayMode) return;
            if (newerDays.Count > 0)
            {
                SelectedMonth = newerMonth;
                ViewingCalendarMonth = newerMonth;
                SelectedDate = newerDays[0];
                await EmitSelectionChangedAsync();
                return;
            }
        }
    }

    [RelayCommand]
    public async Task SetDateNavModeAsync(string? mode)
    {
        string target = (mode ?? "day").Trim().ToLowerInvariant();
        if (target == "all" && !AllowAllMode) target = "day";
        if (target is not ("day" or "month" or "all")) return;
        if (string.Equals(DateNavMode, target, StringComparison.Ordinal)) return;

        int epoch = Interlocked.Increment(ref _navEpoch);
        DateNavMode = target;
        if (target == "all")
        {
            // Keep popover open so user can still pick any specific day directly from the calendar (1:1 Web HistoryDateNavigator.vue).
            await EmitSelectionChangedAsync();
            return;
        }

        if (target == "month")
        {
            if (string.IsNullOrEmpty(SelectedMonth) && RecordedMonths.Count > 0)
            {
                SelectedMonth = RecordedMonths[0].Month;
            }
            ViewingCalendarMonth = SelectedMonth;
            await EmitSelectionChangedAsync();
            return;
        }

        // Switching to "day"
        string targetMonth = !string.IsNullOrEmpty(SelectedMonth)
            ? SelectedMonth
            : (RecordedMonths.Count > 0 ? RecordedMonths[0].Month : string.Empty);
        if (!string.IsNullOrEmpty(targetMonth))
        {
            ViewingCalendarMonth = targetMonth;
            List<string> days = await EnsureMonthDaysLoadedAsync(targetMonth, _getLifetimeToken());
            if (epoch != Volatile.Read(ref _navEpoch) || !IsDayMode) return;
            if (string.IsNullOrEmpty(SelectedDate) || !SelectedDate.StartsWith(targetMonth, StringComparison.Ordinal))
            {
                SelectedDate = days.Count > 0 ? days[^1] : LatestDay;
            }
        }
        await EmitSelectionChangedAsync();
    }

    [RelayCommand]
    public async Task JumpToLatestAsync()
    {
        if (!HasRecordedDates || IsDateNavBusy) return;
        string prevMode = IsAllMode ? "day" : DateNavMode;
        // 1:1 Web `useHistoryDateNavigation.js:601`: force refresh overview index so midnight/new records appear.
        await EnsureInitializedAsync(forceRefresh: true, ct: _getLifetimeToken());
        if (!HasRecordedDates) return;
        int epoch = Volatile.Read(ref _navEpoch);
        DateNavMode = prevMode;
        string newestMonth = RecordedMonths[0].Month;
        SelectedMonth = newestMonth;
        ViewingCalendarMonth = newestMonth;
        if (IsDayMode)
        {
            List<string> days = await EnsureMonthDaysLoadedAsync(newestMonth, _getLifetimeToken());
            if (epoch != Volatile.Read(ref _navEpoch) || !IsDayMode) return;
            SelectedDate = days.Count > 0 ? days[^1] : LatestDay;
        }
        await EmitSelectionChangedAsync();
        RequestCloseDatePopover?.Invoke();
    }

    [RelayCommand]
    public async Task SelectCalendarDayAsync(string? dateKey)
    {
        if (string.IsNullOrWhiteSpace(dateKey) || dateKey.Length != 10) return;
        Interlocked.Increment(ref _navEpoch);
        DateNavMode = "day";
        SelectedDate = dateKey;
        SelectedMonth = dateKey[..7];
        ViewingCalendarMonth = SelectedMonth;
        await EmitSelectionChangedAsync();
        RequestCloseDatePopover?.Invoke();
    }

    [RelayCommand]
    public async Task SelectCalendarMonthAsync(string? monthKey)
    {
        if (string.IsNullOrWhiteSpace(monthKey) || monthKey.Length != 7) return;
        Interlocked.Increment(ref _navEpoch);
        DateNavMode = "month";
        SelectedMonth = monthKey;
        ViewingCalendarMonth = monthKey;
        await EmitSelectionChangedAsync();
        RequestCloseDatePopover?.Invoke();
    }

    [RelayCommand]
    public async Task CalendarPrevMonthAsync()
    {
        int idx = IndexOfMonth(ViewingCalendarMonth);
        if (idx >= 0 && idx < RecordedMonths.Count - 1)
        {
            await ViewCalendarMonthAsync(RecordedMonths[idx + 1].Month, _getLifetimeToken());
        }
    }

    [RelayCommand]
    public async Task CalendarNextMonthAsync()
    {
        int idx = IndexOfMonth(ViewingCalendarMonth);
        if (idx > 0)
        {
            await ViewCalendarMonthAsync(RecordedMonths[idx - 1].Month, _getLifetimeToken());
        }
    }

    public async Task ViewCalendarMonthAsync(string monthKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(monthKey)) return;
        int epoch = Volatile.Read(ref _navEpoch);
        ViewingCalendarMonth = monthKey;
        SyncMonthComboSelection();
        RebuildCalendarGrid();
        NotifyDateNavState();
        await EnsureMonthDaysLoadedAsync(monthKey, ct);
        if (epoch != Volatile.Read(ref _navEpoch) ||
            !string.Equals(ViewingCalendarMonth, monthKey, StringComparison.Ordinal))
        {
            return;
        }
        RebuildCalendarGrid();
        NotifyDateNavState();
    }

    // ── Internals ──
    private CancellationTokenSource CreateLinkedLifetimeToken(CancellationToken ct)
    {
        CancellationToken life = _getLifetimeToken();
        if (life.CanBeCanceled && ct.CanBeCanceled)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(ct, life);
        }
        if (life.CanBeCanceled)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(life);
        }
        if (ct.CanBeCanceled)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(ct);
        }
        return new CancellationTokenSource();
    }

    private int IndexOfMonth(string? month)
    {
        if (string.IsNullOrWhiteSpace(month)) return -1;
        for (int i = 0; i < RecordedMonths.Count; i++)
        {
            if (string.Equals(RecordedMonths[i].Month, month, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    private void SyncMonthComboSelection()
    {
        string target = !string.IsNullOrEmpty(ViewingCalendarMonth) ? ViewingCalendarMonth : SelectedMonth;
        HistoryDateMonthItem? match = RecordedMonths.FirstOrDefault(m => string.Equals(m.Month, target, StringComparison.Ordinal));
        _suppressMonthComboCallback = true;
        try { SelectedMonthComboItem = match; }
        finally { _suppressMonthComboCallback = false; }
    }

    private void RebuildPageButtons()
    {
        List<PaginationPageButtonItem> tokens = Batch1ImageProcessor.BuildPaginationPageTokens(CurrentPage, TotalPages, siblingCount: 1);
        PageButtons.Clear();
        foreach (PaginationPageButtonItem tok in tokens) PageButtons.Add(tok);
    }

    private void RebuildCalendarGrid()
    {
        CalendarDays.Clear();
        string ym = !string.IsNullOrEmpty(ViewingCalendarMonth) ? ViewingCalendarMonth : SelectedMonth;
        if (string.IsNullOrEmpty(ym)) return;
        IReadOnlyCollection<string> days = _daysByMonth.TryGetValue(ym, out List<string>? list)
            ? list
            : Array.Empty<string>();
        foreach (CalendarDayCellItem cell in Batch1ImageProcessor.BuildCalendarMonthGrid(ym, days, SelectedDate))
        {
            CalendarDays.Add(cell);
        }
    }

    private void RebuildYearMonthGroups()
    {
        YearMonthGroups.Clear();
        foreach (CalendarYearMonthGroupItem grp in Batch1ImageProcessor.BuildCalendarYearMonthGroups(RecordedMonths, SelectedMonth))
        {
            YearMonthGroups.Add(grp);
        }
    }

    private void NotifyPaginationState()
    {
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(CanGoPrevPage));
        OnPropertyChanged(nameof(CanGoNextPage));
        OnPropertyChanged(nameof(ShowFallbackLoadMore));
        OnPropertyChanged(nameof(LoadMoreText));
    }

    private void NotifyDateNavState()
    {
        OnPropertyChanged(nameof(HasRecordedDates));
        OnPropertyChanged(nameof(ShowDateNavigator));
        OnPropertyChanged(nameof(IsDayMode));
        OnPropertyChanged(nameof(IsMonthMode));
        OnPropertyChanged(nameof(IsAllMode));
        OnPropertyChanged(nameof(ShowCalendarDayGrid));
        OnPropertyChanged(nameof(IsDateNavBusy));
        OnPropertyChanged(nameof(DisplayDateLabel));
        OnPropertyChanged(nameof(CalendarStatusText));
        OnPropertyChanged(nameof(CanGoOlder));
        OnPropertyChanged(nameof(CanGoNewer));
        OnPropertyChanged(nameof(CanCalendarPrevMonth));
        OnPropertyChanged(nameof(CanCalendarNextMonth));
        OnPropertyChanged(nameof(CanJumpToLatest));
        OnPropertyChanged(nameof(IsViewingLatestDate));
        OnPropertyChanged(nameof(ShowFallbackLoadMore));
    }

    private static async Task RunSafeAsync(Func<Task> action)
    {
        try { await action(); }
        catch { /* non-fatal UI callback */ }
    }
}
