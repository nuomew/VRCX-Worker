using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;

namespace VRCX.Desktop.ViewModels;

public sealed partial class PreviousInstancesViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly IDialogNavigationHost _nav;
    private readonly List<PreviousInstanceRowItem> _allRows = new();
    private readonly List<PreviousInstancePlayerItem> _allPlayers = new();
    private readonly object _ctsLock = new();
    private CancellationTokenSource _cts = new();
    private string _targetDisplayName = string.Empty;
    private int _disposed;

    private CancellationToken GetTokenSafe()
    {
        lock (_ctsLock)
        {
            return _disposed != 0 ? new CancellationToken(canceled: true) : _cts.Token;
        }
    }

    private CancellationToken ReplaceCts()
    {
        var next = new CancellationTokenSource();
        CancellationTokenSource? old = null;
        lock (_ctsLock)
        {
            if (_disposed != 0)
            {
                next.Dispose();
                return new CancellationToken(canceled: true);
            }
            old = _cts;
            _cts = next;
        }
        try { old?.Cancel(); } catch { /* ignore */ }
        try { old?.Dispose(); } catch { /* ignore */ }
        return next.Token;
    }

    public string TargetDisplayName => _targetDisplayName;

    public PreviousInstancesViewModel(MainViewModel main, IDialogNavigationHost nav)
    {
        _main = main;
        _nav = nav;
    }

    [ObservableProperty] private PreviousInstancesMode _mode = PreviousInstancesMode.User;
    [ObservableProperty] private string _targetId = string.Empty;
    [ObservableProperty] private string _targetTitle = string.Empty;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _summaryText = string.Empty;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorText = string.Empty;

    // PrevInfo view state (Table <-> Gantt Timeline toggle)
    [ObservableProperty] private string _infoLocation = string.Empty;
    [ObservableProperty] private string _infoWorldTitle = string.Empty;
    [ObservableProperty] private string _playerSearchQuery = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTableView))]
    [NotifyPropertyChangedFor(nameof(IsChartView))]
    private string _infoViewMode = "table";

    public bool IsTableView => InfoViewMode == "table";
    public bool IsChartView => InfoViewMode == "chart";
    public bool IsRowsEmpty => !IsLoading && !HasError && FilteredRows.Count == 0;
    public bool IsPlayersEmpty => !IsLoading && !HasError && FilteredPlayers.Count == 0;
    public bool IsGroupMode => Mode == PreviousInstancesMode.Group;
    public bool IsNonGroupMode => Mode != PreviousInstancesMode.Group;

    public ObservableCollection<PreviousInstanceRowItem> FilteredRows { get; } = new();
    public ObservableCollection<PreviousInstancePlayerItem> FilteredPlayers { get; } = new();

    partial void OnSearchQueryChanged(string value) => ApplyRowFilter();
    partial void OnPlayerSearchQueryChanged(string value) => ApplyPlayerFilter();

    public async Task LoadListAsync(PreviousInstancesMode mode, string targetId, string title, string? displayName = null)
    {
        string cleanId = targetId.Trim();
        bool sameTarget = Mode == mode && string.Equals(TargetId, cleanId, StringComparison.OrdinalIgnoreCase);
        Mode = mode;
        TargetId = cleanId;
        TargetTitle = title;
        if (displayName != null)
        {
            _targetDisplayName = displayName.Trim();
        }
        else if (!sameTarget)
        {
            _targetDisplayName = string.Empty;
        }
        IsLoading = true;
        HasError = false;
        ErrorText = string.Empty;

        CancellationToken ct = ReplaceCts();

        try
        {
            var (visits, totalSec, rows) = await _main.Cloud.FetchPreviousInstancesAsync(
                _main.CurrentConfig,
                mode,
                TargetId,
                string.IsNullOrWhiteSpace(_targetDisplayName) ? null : _targetDisplayName,
                80,
                ct);
            if (ct.IsCancellationRequested) return;
            _allRows.Clear();
            _allRows.AddRange(rows);
            SummaryText = $"{title} · 累计 {visits} 次相遇 / 总时长 {PreviousInstanceRowItem.FormatDuration(totalSec)}";
            ApplyRowFilter();
            OnPropertyChanged(nameof(IsGroupMode));
            OnPropertyChanged(nameof(IsNonGroupMode));
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            HasError = true;
            ErrorText = MainViewModel.FormatFriendlyError(ex);
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsRowsEmpty));
        }
    }

    public async Task LoadInfoAsync(string location, string worldTitle)
    {
        InfoLocation = location.Trim();
        InfoWorldTitle = string.IsNullOrWhiteSpace(worldTitle) ? location : worldTitle;
        IsLoading = true;
        HasError = false;
        ErrorText = string.Empty;

        CancellationToken ct = ReplaceCts();

        try
        {
            var players = await _main.Cloud.FetchPreviousInstanceVisitorsAsync(_main.CurrentConfig, InfoLocation, 120, ct);
            if (ct.IsCancellationRequested) return;
            _allPlayers.Clear();
            _allPlayers.AddRange(players);
            ApplyPlayerFilter();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            HasError = true;
            ErrorText = MainViewModel.FormatFriendlyError(ex);
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsPlayersEmpty));
        }
    }

    private void ApplyRowFilter()
    {
        FilteredRows.Clear();
        string q = SearchQuery.Trim();
        foreach (PreviousInstanceRowItem r in _allRows)
        {
            if (string.IsNullOrEmpty(q) ||
                r.WorldName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.CreatorName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredRows.Add(r);
            }
        }
        OnPropertyChanged(nameof(IsRowsEmpty));
    }

    private void ApplyPlayerFilter()
    {
        FilteredPlayers.Clear();
        string q = PlayerSearchQuery.Trim();
        foreach (PreviousInstancePlayerItem p in _allPlayers)
        {
            if (string.IsNullOrEmpty(q) || p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPlayers.Add(p);
            }
        }
        OnPropertyChanged(nameof(IsPlayersEmpty));
    }

    [RelayCommand] public void SetInfoViewMode(string? mode) { if (!string.IsNullOrWhiteSpace(mode)) InfoViewMode = mode.Trim(); }
    [RelayCommand] public Task OpenWorldAsync(PreviousInstanceRowItem? row) => row == null || string.IsNullOrWhiteSpace(row.WorldId) ? Task.CompletedTask : _nav.OpenWorldAsync(row.WorldId, row.WorldName, row.Location);
    [RelayCommand] public Task LaunchRowAsync(PreviousInstanceRowItem? row) => row == null ? Task.CompletedTask : _nav.OpenLaunchAsync(row.Location, row.WorldName);
    [RelayCommand] public Task OpenRowInfoAsync(PreviousInstanceRowItem? row) => row == null ? Task.CompletedTask : _nav.OpenPreviousInstanceInfoAsync(row.Location, row.WorldName);
    [RelayCommand] public Task OpenCreatorAsync(PreviousInstanceRowItem? row) => row == null || string.IsNullOrWhiteSpace(row.CreatorUserId) ? Task.CompletedTask : _nav.OpenUserByIdAsync(row.CreatorUserId, row.CreatorName);
    [RelayCommand] public Task OpenPlayerUserAsync(PreviousInstancePlayerItem? p) => p == null || string.IsNullOrWhiteSpace(p.UserId) ? Task.CompletedTask : _nav.OpenUserByIdAsync(p.UserId, p.DisplayName);

    public async Task DeleteRowAsync(PreviousInstanceRowItem? row, bool skipConfirm)
    {
        if (row == null) return;
        if (!skipConfirm)
        {
            AlertDialogResult res = await _nav.ShowAlertAsync("删除历史房间记录", $"确定从本地历史记录中移除「{row.WorldName}」？", "确认删除", true);
            if (!res.Confirmed) return;
        }
        bool isUserMode = Mode == PreviousInstancesMode.User;
        string rawCreated = string.IsNullOrWhiteSpace(row.RawCreatedAt) ? row.CreatedAt : row.RawCreatedAt;
        var (ok, err) = await _main.Cloud.DeleteCloudGameLogRowAsync(_main.CurrentConfig, new GameLogRowItem
        {
            Type = isUserMode ? "user_instance" : "Location",
            CreatedAt = rawCreated,
            Location = row.Location,
            UserId = isUserMode ? TargetId : string.Empty,
            WorldName = row.WorldName,
            DisplayName = isUserMode && !string.IsNullOrWhiteSpace(_targetDisplayName) ? _targetDisplayName : string.Empty
        }, GetTokenSafe());
        if (ok)
        {
            _allRows.Remove(row);
            ApplyRowFilter();
            _nav.ShowToast("已删除该条历史房间记录");
        }
        else
        {
            _nav.ShowToast(string.IsNullOrWhiteSpace(err) ? "删除历史记录失败" : err, true);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CancellationTokenSource old;
        lock (_ctsLock) { old = _cts; }
        try { old.Cancel(); } catch { /* ignore */ }
        try { old.Dispose(); } catch { /* ignore */ }
    }
}
