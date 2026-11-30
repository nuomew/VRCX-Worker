using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.ViewModels;

public sealed partial class WorldDetailViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly IDialogNavigationHost _nav;
    private readonly object _ctsLock = new();
    private CancellationTokenSource _cts = new();
    private string? _priorityLocation;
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

    public WorldDetailViewModel(MainViewModel main, IDialogNavigationHost nav)
    {
        _main = main;
        _nav = nav;
    }

    [ObservableProperty] private WorldDetailPayload? _world;
    [ObservableProperty] private string _worldId = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _authorId = string.Empty;
    [ObservableProperty] private string _authorName = "—";
    [ObservableProperty] private string _description = "—";
    [ObservableProperty] private string _releaseStatus = "public";
    [ObservableProperty] private string _releaseStatusZh = "公开";
    [ObservableProperty] private string _capacityText = "—";
    [ObservableProperty] private string _occupantsText = "0 人";
    [ObservableProperty] private string _favoritesText = "0";
    [ObservableProperty] private string _visitsText = "0";
    [ObservableProperty] private string _popularityText = "0";
    [ObservableProperty] private string _heatText = "0";
    [ObservableProperty] private string _versionText = "v1";
    [ObservableProperty] private string _createdAtText = "—";
    [ObservableProperty] private string _updatedAtText = "—";
    [ObservableProperty] private string _pubDateText = "—";
    [ObservableProperty] private string _memoText = string.Empty;
    [ObservableProperty] private string _myVisitCountText = "0 次";
    [ObservableProperty] private string _myTimeSpentText = "0 分钟";
    [ObservableProperty] private string _myLastVisitText = "—";
    [ObservableProperty] private string _rawJsonText = "{}";
    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private bool _isOwner;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorText = string.Empty;
    [ObservableProperty] private Bitmap? _coverBitmap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabInstances))]
    [NotifyPropertyChangedFor(nameof(IsTabShop))]
    [NotifyPropertyChangedFor(nameof(IsTabJson))]
    private string _activeTab = "instances";

    public bool IsTabInstances => ActiveTab == "instances";
    public bool IsTabShop => ActiveTab == "shop";
    public bool IsTabJson => ActiveTab == "json";
    public bool IsInstancesEmpty => !IsLoading && !HasError && Instances.Count == 0;
    public bool HasUdonProducts => UdonProducts.Count > 0;
    public bool HasTags => TagsSummaryList.Count > 0;
    public string VersionAndHeatText => $"{VersionText} · 热度 {HeatText}";
    public string TagsDisplayText => TagsSummaryList.Count > 0 ? string.Join(" · ", TagsSummaryList) : "无特殊标签";
    public string PlatformPackagesSummary => World == null || World.PlatformPackages.Count == 0
        ? "PC / 未知平台"
        : string.Join(" · ", World.PlatformPackages.Select(p => $"{p.PlatformDisplay} ({p.SdkVersion})"));

    public ObservableCollection<WorldInstanceItem> Instances { get; } = new();
    public ObservableCollection<string> TagsSummaryList { get; } = new();
    public ObservableCollection<string> UdonProducts { get; } = new();

    public async Task LoadAsync(string worldId, string? worldNameHint = null, string? priorityLocation = null)
    {
        _priorityLocation = priorityLocation;
        WorldId = worldId.Trim();
        Name = string.IsNullOrWhiteSpace(worldNameHint) ? WorldId : worldNameHint;
        IsOwner = false;
        IsFavorite = false;
        IsLoading = true;
        HasError = false;
        ErrorText = string.Empty;

        CancellationToken ct = ReplaceCts();

        try
        {
            var detailTask = _main.Cloud.FetchWorldFullAsync(_main.CurrentConfig, WorldId, _priorityLocation, ct);
            var statsTask = _main.Cloud.FetchPreviousInstancesAsync(_main.CurrentConfig, PreviousInstancesMode.World, WorldId, null, 20, ct);
            var memosTask = _main.Cloud.FetchBootstrapMemosBundleAsync(_main.CurrentConfig, ct);
            await Task.WhenAll(detailTask, statsTask, memosTask);

            if (ct.IsCancellationRequested) return;
            var (ok, msg, payload) = await detailTask;
            if (!ok || payload == null)
            {
                HasError = true;
                ErrorText = string.IsNullOrWhiteSpace(msg) ? "加载世界详情失败，请稍后重试" : msg;
                return;
            }

            World = payload;
            Name = payload.Name;
            AuthorId = payload.AuthorId;
            AuthorName = string.IsNullOrWhiteSpace(payload.AuthorName) ? payload.AuthorId : payload.AuthorName;
            Description = string.IsNullOrWhiteSpace(payload.Description) ? "暂无世界介绍" : payload.Description;
            ReleaseStatus = payload.ReleaseStatus;
            ReleaseStatusZh = payload.ReleaseStatus switch
            {
                "public" => "公开",
                "private" => "私有",
                "hidden" => "隐藏",
                _ => payload.ReleaseStatus
            };
            CapacityText = payload.RecommendedCapacity > 0
                ? $"建议 {payload.RecommendedCapacity} / 上限 {payload.Capacity}"
                : $"上限 {payload.Capacity} 人";
            OccupantsText = $"{payload.Occupants} 在线（公开 {payload.PublicOccupants} / 私人 {payload.PrivateOccupants}）";
            FavoritesText = payload.Favorites.ToString("N0");
            VisitsText = payload.Visits.ToString("N0");
            PopularityText = payload.Popularity.ToString("N0");
            HeatText = payload.Heat.ToString("N0");
            VersionText = $"v{payload.Version}";
            CreatedAtText = CloudWorkerClient.FormatLocalTime(payload.CreatedAt);
            UpdatedAtText = CloudWorkerClient.FormatLocalTime(payload.UpdatedAt);
            PubDateText = string.IsNullOrWhiteSpace(payload.PublicationDate) || payload.PublicationDate == "none"
                ? "未公开发布"
                : CloudWorkerClient.FormatLocalTime(payload.PublicationDate);
            RawJsonText = payload.RawJson;
            IsOwner = !string.IsNullOrWhiteSpace(_main.CurrentUser?.UserId) &&
                      string.Equals(payload.AuthorId, _main.CurrentUser.UserId, StringComparison.OrdinalIgnoreCase);

            var (visitCount, totalSec, rows) = await statsTask;
            MyVisitCountText = $"{visitCount} 次";
            MyTimeSpentText = PreviousInstanceRowItem.FormatDuration(totalSec);
            MyLastVisitText = rows.FirstOrDefault()?.CreatedAt ?? "暂无记录";

            var (_, worldMemos, _, _) = await memosTask;
            MemoText = worldMemos.TryGetValue(WorldId, out string? wm) ? wm : string.Empty;

            TagsSummaryList.Clear();
            foreach (string tag in payload.Tags.Where(t => !t.StartsWith("system_", StringComparison.OrdinalIgnoreCase)))
            {
                TagsSummaryList.Add(tag.Replace("author_tag_", string.Empty, StringComparison.OrdinalIgnoreCase));
            }
            UdonProducts.Clear();
            foreach (string u in payload.UdonProducts) UdonProducts.Add(u);

            Instances.Clear();
            foreach (WorldInstanceItem inst in payload.Instances) Instances.Add(inst);
            OnPropertyChanged(nameof(IsInstancesEmpty));
            OnPropertyChanged(nameof(HasUdonProducts));
            OnPropertyChanged(nameof(VersionAndHeatText));
            OnPropertyChanged(nameof(HasTags));
            OnPropertyChanged(nameof(TagsDisplayText));
            OnPropertyChanged(nameof(PlatformPackagesSummary));

            CoverBitmap = null;
            if (!string.IsNullOrWhiteSpace(payload.ImageUrl))
            {
                _main.ImageCache.LoadInto(payload.ImageUrl, _main.CurrentConfig, bmp =>
                {
                    if (!ct.IsCancellationRequested) CoverBitmap = bmp;
                }, 512, ct);
            }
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
            OnPropertyChanged(nameof(IsInstancesEmpty));
        }
    }

    [RelayCommand]
    public void SelectTab(string? tab)
    {
        if (!string.IsNullOrWhiteSpace(tab)) ActiveTab = tab.Trim();
    }

    [RelayCommand]
    public Task RefreshAsync() => LoadAsync(WorldId, Name, _priorityLocation);

    [RelayCommand]
    public Task OpenCreatorUserAsync() => string.IsNullOrWhiteSpace(AuthorId)
        ? Task.CompletedTask
        : _nav.OpenUserByIdAsync(AuthorId, AuthorName);

    [RelayCommand]
    public Task OpenNewInstanceAsync() => _nav.OpenNewInstanceAsync(WorldId, Name, () => _ = RefreshAsync());

    [RelayCommand]
    public Task LaunchInstanceAsync(WorldInstanceItem? inst)
    {
        string loc = inst?.Location ?? _priorityLocation ?? WorldId;
        return _nav.OpenLaunchAsync(loc, Name);
    }

    [RelayCommand]
    public async Task SelfInviteInstanceAsync(WorldInstanceItem? inst)
    {
        if (inst == null) return;
        var (ok, msg) = await _main.Cloud.SelfInviteToInstanceAsync(_main.CurrentConfig, inst.Location, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
    }

    [RelayCommand]
    public Task OpenAnnouncementAsync(WorldInstanceItem? inst)
    {
        if (inst == null) return Task.CompletedTask;
        return _nav.OpenInstanceAnnouncementAsync(inst.Location);
    }

    [RelayCommand]
    public Task OpenCalendarLinkAsync(WorldInstanceItem? inst)
    {
        if (inst == null) return Task.CompletedTask;
        return _nav.OpenInstanceCalendarLinkAsync(inst.Location, inst.GroupId, null, () => _ = RefreshAsync());
    }

    [RelayCommand]
    public async Task RenameInstanceAsync(WorldInstanceItem? inst)
    {
        if (inst == null) return;
        PromptDialogResult p = await _nav.ShowPromptAsync(
            "重命名房间",
            $"请输入「{inst.DisplayName}」的新房间名称（1~128 字）：",
            inst.DisplayName,
            "输入自定义房间名",
            @"^.{1,128}$",
            "房间名称长度需在 1~128 字符之间");
        if (!p.Confirmed) return;
        var (ok, msg) = await _main.Cloud.RenameInstanceDisplayNameAsync(_main.CurrentConfig, inst.Location, p.Value, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public async Task CloseInstanceAsync(WorldInstanceItem? inst)
    {
        if (inst == null) return;
        AlertDialogResult confirm = await _nav.ShowAlertAsync("关闭房间确认", $"确定立即关闭房间「{inst.DisplayName}」？此操作不可撤销。", "确认关闭", true);
        if (!confirm.Confirmed) return;
        var (ok, msg) = await _main.Cloud.CloseInstanceAsync(_main.CurrentConfig, inst.Location, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public Task OpenChooseFavoriteAsync() => _nav.OpenChooseFavoriteGroupAsync("world", WorldId, Name, fav => IsFavorite = fav);

    [RelayCommand]
    public Task OpenEditMemoAsync() => _nav.OpenEditNoteAndMemoAsync("world", WorldId, Name, string.Empty, MemoText, (_, memo) => MemoText = memo);

    [RelayCommand]
    public Task OpenSetWorldTagsAsync() => World == null
        ? Task.CompletedTask
        : _nav.OpenSetWorldTagsAsync(World, () => _ = RefreshAsync());

    [RelayCommand]
    public Task OpenAllowedDomainsAsync() => World == null
        ? Task.CompletedTask
        : _nav.OpenWorldAllowedDomainsAsync(World, () => _ = RefreshAsync());

    [RelayCommand]
    public Task OpenPreviousInstancesAsync() => _nav.OpenPreviousInstancesListAsync(PreviousInstancesMode.World, WorldId, Name);

    [RelayCommand]
    public async Task SetAsHomeWorldAsync()
    {
        if (_main.CurrentUser == null) return;
        AlertDialogResult res = await _nav.ShowAlertAsync("设为主世界", $"确定将「{Name}」设为登录后的默认出生点（主世界）？", "设为出生点", false);
        if (!res.Confirmed) return;
        var (ok, msg) = await _main.Cloud.UpdateCurrentUserAsync(_main.CurrentConfig, _main.CurrentUser.UserId, new { homeLocation = WorldId }, GetTokenSafe());
        _nav.ShowToast(ok ? "已将当前世界设为默认出生点" : msg, !ok);
    }

    [RelayCommand]
    public async Task TogglePublishWorldAsync()
    {
        if (World == null) return;
        bool willPublish = !string.Equals(ReleaseStatus, "public", StringComparison.OrdinalIgnoreCase);
        AlertDialogResult res = await _nav.ShowAlertAsync(
            willPublish ? "公开世界" : "下架世界",
            willPublish ? $"确定将「{Name}」发布为公开世界？" : $"确定将「{Name}」下架为私有世界？",
            willPublish ? "发布公开" : "下架私有",
            !willPublish);
        if (!res.Confirmed) return;
        var (ok, msg) = await _main.Cloud.PublishOrUnpublishWorldAsync(_main.CurrentConfig, WorldId, willPublish, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public async Task RenameWorldAsync()
    {
        PromptDialogResult p = await _nav.ShowPromptAsync("修改世界名称", "输入新的世界名称：", Name, "世界名称");
        if (!p.Confirmed) return;
        var (ok, msg) = await _main.Cloud.SaveWorldSettingsAsync(_main.CurrentConfig, WorldId, new { name = p.Value }, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public async Task EditDescriptionAsync()
    {
        PromptDialogResult p = await _nav.ShowPromptAsync("修改世界描述", "输入新的世界介绍描述：", Description, "世界描述", allowEmpty: true);
        if (!p.Confirmed) return;
        var (ok, msg) = await _main.Cloud.SaveWorldSettingsAsync(_main.CurrentConfig, WorldId, new { description = p.Value }, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public async Task ChangeWorldImageAsync()
    {
        ImageCropResult crop = await _nav.OpenImageCropAsync(CoverBitmap, "更换世界封面图 (4:3)");
        if (!crop.Confirmed || string.IsNullOrEmpty(crop.PngDataUrl)) return;
        var (upOk, upMsg, url, _) = await _main.Cloud.UploadVrchatImageViaRelayAsync(_main.CurrentConfig, "file/image", "worldimage", crop.PngDataUrl, ct: GetTokenSafe());
        if (!upOk) { _nav.ShowToast(upMsg, true); return; }
        var (ok, msg) = await _main.Cloud.SaveWorldSettingsAsync(_main.CurrentConfig, WorldId, new { imageUrl = url }, GetTokenSafe());
        _nav.ShowToast(ok ? "世界封面已更新" : msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public async Task DeletePersistDataAsync()
    {
        if (_main.CurrentUser == null) return;
        AlertDialogResult res = await _nav.ShowAlertAsync("删除世界存档数据", $"确定清空自己在「{Name}」内的世界持久化保存数据吗？", "确认清空", true);
        if (!res.Confirmed) return;
        var (ok, msg) = await _main.Cloud.DeleteWorldPersistDataAsync(_main.CurrentConfig, _main.CurrentUser.UserId, WorldId, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
    }

    [RelayCommand]
    public Task ReportWorldAsync() => _nav.OpenModerationReportAsync("world", WorldId, Name);

    [RelayCommand]
    public async Task DeleteWorldAsync()
    {
        AlertDialogResult res = await _nav.ShowAlertAsync("永久删除世界", $"高危操作：确定永久删除自创世界「{Name}」？删除后无法恢复！", "确认删除", true);
        if (!res.Confirmed) return;
        var (ok, msg) = await _main.Cloud.DeleteWorldAsync(_main.CurrentConfig, WorldId, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
    }

    [RelayCommand]
    public Task PreviewCoverAsync() => _nav.OpenFullscreenPreviewAsync(CoverBitmap, World?.ImageUrl);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CancellationTokenSource old;
        lock (_ctsLock) { old = _cts; }
        try { old.Cancel(); } catch { /* ignore */ }
        try { old.Dispose(); } catch { /* ignore */ }
    }
}
