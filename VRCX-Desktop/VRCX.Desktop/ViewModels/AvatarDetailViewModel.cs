using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;

namespace VRCX.Desktop.ViewModels;

public sealed partial class AvatarDetailViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly IDialogNavigationHost _nav;
    private readonly object _ctsLock = new();
    private CancellationTokenSource _cts = new();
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

    public AvatarDetailViewModel(MainViewModel main, IDialogNavigationHost nav)
    {
        _main = main;
        _nav = nav;
    }

    [ObservableProperty] private AvatarDetailPayload? _avatar;
    [ObservableProperty] private string _avatarId = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _authorId = string.Empty;
    [ObservableProperty] private string _authorName = "—";
    [ObservableProperty] private string _description = "—";
    [ObservableProperty] private string _releaseStatus = "private";
    [ObservableProperty] private string _releaseStatusZh = "私有";
    [ObservableProperty] private string _versionText = "v1";
    [ObservableProperty] private string _primaryStyle = "—";
    [ObservableProperty] private string _secondaryStyle = "—";
    [ObservableProperty] private string _performanceSummary = "PC · 中等 / 安卓 · 较差";
    [ObservableProperty] private string _impostorStatusText = "未生成替身";
    [ObservableProperty] private string _createdAtText = "—";
    [ObservableProperty] private string _updatedAtText = "—";
    [ObservableProperty] private string _memoText = string.Empty;
    [ObservableProperty] private string _rawJsonText = "{}";
    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private bool _isOwner;
    [ObservableProperty] private bool _hasImpostor;
    [ObservableProperty] private bool _hasTimeLimitWarning;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorText = string.Empty;
    [ObservableProperty] private Bitmap? _previewBitmap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabInfo))]
    [NotifyPropertyChangedFor(nameof(IsTabJson))]
    private string _activeTab = "info";

    public bool IsTabInfo => ActiveTab == "info";
    public bool IsTabJson => ActiveTab == "json";
    public string StyleSummaryText => $"{PrimaryStyle} / {SecondaryStyle}";
    public string AuthorTagsText => Avatar?.AuthorTags.Count > 0 ? string.Join(" · ", Avatar.AuthorTags) : "未设置";
    public string ContentWarningsText => Avatar == null ? "无" : ResolveContentWarnings(Avatar);
    public string PlatformSummaryText => Avatar?.PlatformPackages.Count > 0
        ? string.Join(" · ", Avatar.PlatformPackages.Select(p => $"{p.PlatformDisplay} ({p.SdkVersion})"))
        : "仅 PC";

    public async Task LoadAsync(string avatarId, string? nameHint = null)
    {
        AvatarId = avatarId.Trim();
        Name = string.IsNullOrWhiteSpace(nameHint) ? AvatarId : nameHint;
        IsOwner = false;
        IsFavorite = false;
        IsLoading = true;
        HasError = false;
        ErrorText = string.Empty;

        CancellationToken ct = ReplaceCts();

        try
        {
            var avTask = _main.Cloud.FetchAvatarFullAsync(_main.CurrentConfig, AvatarId, ct);
            var memoTask = _main.Cloud.FetchBootstrapMemosBundleAsync(_main.CurrentConfig, ct);
            await Task.WhenAll(avTask, memoTask);
            if (ct.IsCancellationRequested) return;

            var (ok, msg, payload) = await avTask;
            if (!ok || payload == null)
            {
                HasError = true;
                ErrorText = string.IsNullOrWhiteSpace(msg) ? "加载模型详情失败，请稍后重试" : msg;
                return;
            }

            Avatar = payload;
            Name = payload.Name;
            AuthorId = payload.AuthorId;
            AuthorName = string.IsNullOrWhiteSpace(payload.AuthorName) ? payload.AuthorId : payload.AuthorName;
            Description = string.IsNullOrWhiteSpace(payload.Description) ? "暂无模型描述" : payload.Description;
            ReleaseStatus = payload.ReleaseStatus;
            ReleaseStatusZh = payload.ReleaseStatus == "public" ? "公开" : "私有";
            VersionText = $"v{payload.Version}";
            PrimaryStyle = string.IsNullOrWhiteSpace(payload.PrimaryStyle) ? "未设置" : payload.PrimaryStyle;
            SecondaryStyle = string.IsNullOrWhiteSpace(payload.SecondaryStyle) ? "未设置" : payload.SecondaryStyle;
            PerformanceSummary = $"PC · {payload.PerformancePc} / 安卓 · {payload.PerformanceAndroid}";
            HasImpostor = payload.HasImpostor;
            ImpostorStatusText = !payload.HasImpostor
                ? "未生成替身"
                : (string.IsNullOrWhiteSpace(payload.ImpostorVersionText)
                    ? "已生成替身"
                    : $"已生成替身（{payload.ImpostorVersionText}）");
            CreatedAtText = CloudWorkerClient.FormatLocalTime(payload.CreatedAt);
            UpdatedAtText = CloudWorkerClient.FormatLocalTime(payload.UpdatedAt);
            RawJsonText = payload.RawJson;
            IsOwner = !string.IsNullOrWhiteSpace(_main.CurrentUser?.UserId) &&
                      string.Equals(payload.AuthorId, _main.CurrentUser.UserId, StringComparison.OrdinalIgnoreCase);

            var (_, _, avatarMemos, _) = await memoTask;
            MemoText = avatarMemos.TryGetValue(AvatarId, out string? am) ? am : string.Empty;

            OnPropertyChanged(nameof(StyleSummaryText));
            OnPropertyChanged(nameof(AuthorTagsText));
            OnPropertyChanged(nameof(ContentWarningsText));
            OnPropertyChanged(nameof(PlatformSummaryText));

            PreviewBitmap = null;
            if (!string.IsNullOrWhiteSpace(payload.ImageUrl))
            {
                _main.ImageCache.LoadInto(payload.ImageUrl, _main.CurrentConfig, bmp =>
                {
                    if (!ct.IsCancellationRequested) PreviewBitmap = bmp;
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
        }
    }

    private static string ResolveContentWarnings(AvatarDetailPayload a)
    {
        var map = new (string Tag, string Zh)[]
        {
            ("content_horror", "恐怖"), ("content_gore", "血腥"), ("content_violence", "暴力"),
            ("content_adult", "成人内容"), ("content_sex", "性暗示")
        };
        var found = map.Where(m => a.Tags.Contains(m.Tag, StringComparer.OrdinalIgnoreCase)).Select(m => m.Zh).ToList();
        return found.Count > 0 ? string.Join(" · ", found) : "无";
    }

    [RelayCommand] public void SelectTab(string? tab) { if (!string.IsNullOrWhiteSpace(tab)) ActiveTab = tab.Trim(); }
    [RelayCommand] public Task RefreshAsync() => LoadAsync(AvatarId, Name);
    [RelayCommand] public Task OpenCreatorUserAsync() => string.IsNullOrWhiteSpace(AuthorId) ? Task.CompletedTask : _nav.OpenUserByIdAsync(AuthorId, AuthorName);
    [RelayCommand] public Task PreviewImageAsync() => _nav.OpenFullscreenPreviewAsync(PreviewBitmap, Avatar?.ImageUrl);
    [RelayCommand] public Task OpenChooseFavoriteAsync() => _nav.OpenChooseFavoriteGroupAsync("avatar", AvatarId, Name, fav => IsFavorite = fav);
    [RelayCommand] public Task OpenEditMemoAsync() => _nav.OpenEditNoteAndMemoAsync("avatar", AvatarId, Name, string.Empty, MemoText, (_, memo) => MemoText = memo);

    [RelayCommand]
    public async Task SelectAvatarAsync()
    {
        await _main.SelectAvatarAsync(new AvatarCardItem { Id = AvatarId, Name = Name });
        _nav.ShowToast($"已发送切换穿戴模型请求：{Name}");
    }

    [RelayCommand]
    public async Task SelectFallbackAsync()
    {
        var (ok, msg) = await _main.Cloud.SelectFallbackAvatarAsync(_main.CurrentConfig, AvatarId, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
    }

    [RelayCommand]
    public Task OpenSetStylesAsync() => Avatar == null ? Task.CompletedTask : _nav.OpenSetAvatarStylesAsync(Avatar, () => _ = RefreshAsync());

    [RelayCommand]
    public Task OpenSetContentTagsAsync()
    {
        var list = new[]
        {
            new BatchAvatarTagItem
            {
                AvatarId = AvatarId,
                Name = Name,
                ReleaseStatus = ReleaseStatus,
                ThumbnailUrl = Avatar?.ThumbnailImageUrl ?? string.Empty,
                ExistingTags = Avatar?.Tags ?? new(),
                IsSelected = true
            }
        };
        return _nav.OpenSetAvatarTagsAsync(list, () => _ = RefreshAsync());
    }

    [RelayCommand]
    public async Task TogglePublicAsync()
    {
        bool toPublic = ReleaseStatus != "public";
        AlertDialogResult res = await _nav.ShowAlertAsync("切换公开状态", $"确定将模型「{Name}」切换为{(toPublic ? "公开" : "私有")}？", "确认切换", false);
        if (!res.Confirmed) return;
        var (ok, msg) = await _main.Cloud.SaveAvatarDetailsAsync(_main.CurrentConfig, AvatarId, new { releaseStatus = toPublic ? "public" : "private" }, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public async Task RenameAvatarAsync()
    {
        PromptDialogResult p = await _nav.ShowPromptAsync("修改模型名称", "输入新的模型名称：", Name, "模型名称");
        if (!p.Confirmed) return;
        var (ok, msg) = await _main.Cloud.SaveAvatarDetailsAsync(_main.CurrentConfig, AvatarId, new { name = p.Value }, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public async Task EditDescriptionAsync()
    {
        PromptDialogResult p = await _nav.ShowPromptAsync("修改模型描述", "输入模型描述说明：", Description, "模型描述", allowEmpty: true);
        if (!p.Confirmed) return;
        var (ok, msg) = await _main.Cloud.SaveAvatarDetailsAsync(_main.CurrentConfig, AvatarId, new { description = p.Value }, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public async Task ToggleImpostorAsync()
    {
        bool create = !HasImpostor;
        AlertDialogResult res = await _nav.ShowAlertAsync(
            create ? "生成模型替身" : "删除模型替身",
            create ? $"确定将「{Name}」加入替身生成队列？" : $"确定删除「{Name}」的替身资源？",
            create ? "开始生成" : "删除替身",
            !create);
        if (!res.Confirmed) return;
        var (ok, msg) = await _main.Cloud.ToggleAvatarImpostorAsync(_main.CurrentConfig, AvatarId, create, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public async Task ChangeAvatarImageAsync()
    {
        ImageCropResult crop = await _nav.OpenImageCropAsync(PreviewBitmap, "更换模型预览图 (4:3)");
        if (!crop.Confirmed || string.IsNullOrEmpty(crop.PngDataUrl)) return;
        var (upOk, upMsg, url, _) = await _main.Cloud.UploadVrchatImageViaRelayAsync(_main.CurrentConfig, "file/image", "avatarimage", crop.PngDataUrl, ct: GetTokenSafe());
        if (!upOk) { _nav.ShowToast(upMsg, true); return; }
        var (ok, msg) = await _main.Cloud.SaveAvatarDetailsAsync(_main.CurrentConfig, AvatarId, new { imageUrl = url }, GetTokenSafe());
        _nav.ShowToast(ok ? "模型预览图已更新" : msg, !ok);
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    public Task ReportAvatarAsync() => _nav.OpenModerationReportAsync("avatar", AvatarId, Name);

    [RelayCommand]
    public async Task DeleteAvatarAsync()
    {
        AlertDialogResult res = await _nav.ShowAlertAsync("删除模型确认", $"高危操作：确定永久删除模型「{Name}」？", "确认删除", true);
        if (!res.Confirmed) return;
        var (ok, msg) = await _main.Cloud.DeleteAvatarAsync(_main.CurrentConfig, AvatarId, GetTokenSafe());
        if (ok) _main.InvalidateSwrCacheKey("my_avatars");
        _nav.ShowToast(msg, !ok);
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
