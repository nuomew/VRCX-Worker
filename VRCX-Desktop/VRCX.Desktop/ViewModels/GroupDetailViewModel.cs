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

public sealed partial class GroupDetailViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly IDialogNavigationHost _nav;
    private readonly object _ctsLock = new();
    private CancellationTokenSource _cts = new();
    private bool _suppressGalleryLoad;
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

    public GroupDetailViewModel(MainViewModel main, IDialogNavigationHost nav)
    {
        _main = main;
        _nav = nav;
    }

    [ObservableProperty] private GroupDetailPayload? _group;
    [ObservableProperty] private string _groupId = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _shortCodeTag = string.Empty;
    [ObservableProperty] private string _description = "—";
    [ObservableProperty] private string _rules = "—";
    [ObservableProperty] private string _ownerId = string.Empty;
    [ObservableProperty] private string _ownerDisplayName = "—";
    [ObservableProperty] private string _memberStatsText = "0 名成员";
    [ObservableProperty] private string _joinStateLabel = "自由加入";
    [ObservableProperty] private string _membershipLabel = "未加入";
    [ObservableProperty] private string _languagesSummary = "—";
    [ObservableProperty] private string _createdAtText = "—";
    [ObservableProperty] private string _rawJsonText = "{}";
    [ObservableProperty] private bool _isMember;
    [ObservableProperty] private bool _isRepresenting;
    [ObservableProperty] private bool _isOwner;
    [ObservableProperty] private bool _canManageMembers;
    [ObservableProperty] private bool _canManageRoles;
    [ObservableProperty] private bool _canManagePosts;
    [ObservableProperty] private bool _canManageEvents;
    [ObservableProperty] private bool _canEditGroup;
    [ObservableProperty] private GroupPostEntry? _announcement;
    [ObservableProperty] private string _postSearchQuery = string.Empty;
    [ObservableProperty] private int _selectedGalleryIndex;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorText = string.Empty;
    [ObservableProperty] private Bitmap? _iconBitmap;
    [ObservableProperty] private Bitmap? _bannerBitmap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabInfo))]
    [NotifyPropertyChangedFor(nameof(IsTabPosts))]
    [NotifyPropertyChangedFor(nameof(IsTabMembers))]
    [NotifyPropertyChangedFor(nameof(IsTabPhotos))]
    [NotifyPropertyChangedFor(nameof(IsTabShop))]
    [NotifyPropertyChangedFor(nameof(IsTabJson))]
    private string _activeTab = "info";

    public bool IsTabInfo => ActiveTab == "info";
    public bool IsTabPosts => ActiveTab == "posts";
    public bool IsTabMembers => ActiveTab == "members";
    public bool IsTabPhotos => ActiveTab == "photos";
    public bool IsTabShop => ActiveTab == "shop";
    public bool IsTabJson => ActiveTab == "json";
    public bool HasAnnouncement => Announcement != null && !string.IsNullOrWhiteSpace(Announcement.Text);

    public ObservableCollection<GroupPostEntry> FilteredPosts { get; } = new();
    public ObservableCollection<GroupCalendarEventEntry> UpcomingEvents { get; } = new();
    public ObservableCollection<GroupCalendarEventEntry> PastEvents { get; } = new();
    public ObservableCollection<WorldInstanceItem> ActiveInstances { get; } = new();
    public ObservableCollection<GroupMemberEntry> MembersPreview { get; } = new();
    public ObservableCollection<GroupGalleryEntry> Galleries { get; } = new();
    public ObservableCollection<GroupGalleryImageEntry> GalleryImages { get; } = new();
    public ObservableCollection<GroupRoleEntry> Roles { get; } = new();
    public ObservableCollection<string> Links { get; } = new();

    partial void OnPostSearchQueryChanged(string value) => ApplyPostFilter();
    partial void OnSelectedGalleryIndexChanged(int value)
    {
        if (!_suppressGalleryLoad) _ = LoadSelectedGalleryAsync();
    }

    public async Task LoadAsync(string groupId, string? nameHint = null)
    {
        GroupId = groupId.Trim();
        Name = string.IsNullOrWhiteSpace(nameHint) ? GroupId : nameHint;
        IsOwner = false;
        CanManageMembers = false;
        CanManageRoles = false;
        CanManagePosts = false;
        CanManageEvents = false;
        CanEditGroup = false;
        IsLoading = true;
        HasError = false;
        ErrorText = string.Empty;

        CancellationToken ct = ReplaceCts();

        try
        {
            var (ok, msg, payload) = await _main.Cloud.FetchGroupFullAsync(
                _main.CurrentConfig,
                GroupId,
                _main.CurrentUser?.UserId,
                ct);
            if (ct.IsCancellationRequested) return;
            if (!ok || payload == null)
            {
                HasError = true;
                ErrorText = string.IsNullOrWhiteSpace(msg) ? "加载群组详情失败" : msg;
                return;
            }

            Group = payload;
            Name = payload.Name;
            ShortCodeTag = string.IsNullOrWhiteSpace(payload.ShortCode) ? string.Empty : $"{payload.ShortCode}.{payload.Discriminator}";
            Description = string.IsNullOrWhiteSpace(payload.Description) ? "暂无群组简介" : payload.Description;
            Rules = string.IsNullOrWhiteSpace(payload.Rules) ? "暂无群规" : payload.Rules;
            OwnerId = payload.OwnerId;
            OwnerDisplayName = string.IsNullOrWhiteSpace(payload.OwnerDisplayName) ? payload.OwnerId : payload.OwnerDisplayName;
            MemberStatsText = $"成员数：{payload.MemberCount:N0}（当前在线 {payload.OnlineMemberCount}）";
            JoinStateLabel = payload.JoinState switch
            {
                "request" => "申请审批",
                "invite" => "仅限邀请",
                "closed" => "暂停加入",
                _ => "自由加入"
            };
            IsMember = payload.IsMember;
            IsRepresenting = payload.IsRepresenting;
            MembershipLabel = payload.MembershipStatus switch
            {
                "member" => "已加入",
                "requested" => "已申请",
                "invited" => "待接受邀请",
                _ => "加入群组"
            };
            LanguagesSummary = payload.Languages.Count > 0 ? string.Join(" · ", payload.Languages) : "不限语言";
            CreatedAtText = CloudWorkerClient.FormatLocalTime(payload.CreatedAt);
            RawJsonText = payload.RawJson;

            string? myUid = _main.CurrentUser?.UserId;
            IsOwner = payload.IsOwner(myUid);
            CanManageMembers = IsOwner || payload.HasAnyPermission("group-members-manage", "group-bans-manage", "group-invites-manage", "group-audit-view");
            CanManageRoles = IsOwner || payload.HasAnyPermission("group-roles-manage");
            CanManagePosts = IsOwner || payload.HasAnyPermission("group-announcement-manage");
            CanManageEvents = IsOwner || payload.HasAnyPermission("group-calendar-manage");
            CanEditGroup = IsOwner || payload.HasAnyPermission("group-data-manage");

            Announcement = payload.Announcement;
            OnPropertyChanged(nameof(HasAnnouncement));

            DateTimeOffset now = DateTimeOffset.UtcNow;
            UpcomingEvents.Clear();
            PastEvents.Clear();
            foreach (GroupCalendarEventEntry ev in payload.Events.OrderBy(e => e.StartsAt))
            {
                if (DateTimeOffset.TryParse(ev.EndsAt, out DateTimeOffset ends) && ends < now) PastEvents.Add(ev);
                else UpcomingEvents.Add(ev);
            }

            ActiveInstances.Clear();
            foreach (WorldInstanceItem inst in payload.Instances) ActiveInstances.Add(inst);
            Roles.Clear();
            foreach (GroupRoleEntry role in payload.Roles) Roles.Add(role);
            Galleries.Clear();
            foreach (GroupGalleryEntry gal in payload.Galleries) Galleries.Add(gal);
            Links.Clear();
            foreach (string lk in payload.Links) Links.Add(lk);
            ApplyPostFilter();

            IconBitmap = null;
            BannerBitmap = null;
            if (!string.IsNullOrWhiteSpace(payload.IconUrl))
            {
                _main.ImageCache.LoadInto(payload.IconUrl, _main.CurrentConfig, b => { if (!ct.IsCancellationRequested) IconBitmap = b; }, 256, ct);
            }
            if (!string.IsNullOrWhiteSpace(payload.BannerUrl))
            {
                _main.ImageCache.LoadInto(payload.BannerUrl, _main.CurrentConfig, b => { if (!ct.IsCancellationRequested) BannerBitmap = b; }, 512, ct);
            }
            if (Galleries.Count > 0)
            {
                _suppressGalleryLoad = true;
                try { SelectedGalleryIndex = 0; }
                finally { _suppressGalleryLoad = false; }
                _ = LoadSelectedGalleryAsync();
            }
            if (IsTabMembers) _ = ReloadMembersPreviewAsync();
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

    private void ApplyPostFilter()
    {
        FilteredPosts.Clear();
        if (Group == null) return;
        string q = PostSearchQuery.Trim();
        foreach (GroupPostEntry p in Group.Posts)
        {
            if (string.IsNullOrEmpty(q) ||
                p.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Text.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPosts.Add(p);
            }
        }
    }

    private async Task LoadSelectedGalleryAsync()
    {
        if (Group == null || SelectedGalleryIndex < 0 || SelectedGalleryIndex >= Galleries.Count) return;
        CancellationToken ct = GetTokenSafe();
        string gid = Galleries[SelectedGalleryIndex].GalleryId;
        try
        {
            var imgs = await _main.Cloud.FetchGroupGalleryImagesAsync(_main.CurrentConfig, GroupId, gid, ct);
            if (ct.IsCancellationRequested) return;
            GalleryImages.Clear();
            foreach (GroupGalleryImageEntry img in imgs)
            {
                GalleryImages.Add(img);
                if (!string.IsNullOrWhiteSpace(img.ImageUrl))
                {
                    _main.ImageCache.LoadInto(img.ImageUrl, _main.CurrentConfig, b =>
                    {
                        if (!ct.IsCancellationRequested) img.Bitmap = b;
                    }, 256, ct);
                }
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { _nav.ShowToast($"加载群相册图片失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public async Task ReloadMembersPreviewAsync()
    {
        CancellationToken ct = GetTokenSafe();
        try
        {
            var list = await _main.Cloud.FetchGroupModerationListAsync(_main.CurrentConfig, GroupId, "members", null, ct);
            if (ct.IsCancellationRequested) return;
            MembersPreview.Clear();
            foreach (GroupMemberEntry m in list)
            {
                MembersPreview.Add(m);
                if (!string.IsNullOrWhiteSpace(m.ThumbnailUrl))
                {
                    _main.ImageCache.LoadInto(m.ThumbnailUrl, _main.CurrentConfig, b =>
                    {
                        if (!ct.IsCancellationRequested) m.AvatarBitmap = b;
                    }, 128, ct);
                }
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { _nav.ShowToast($"加载成员预览失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    [RelayCommand]
    public void SelectTab(string? tab)
    {
        if (string.IsNullOrWhiteSpace(tab)) return;
        ActiveTab = tab.Trim();
        if (ActiveTab == "members" && MembersPreview.Count == 0) _ = ReloadMembersPreviewAsync();
        if (ActiveTab == "photos" && GalleryImages.Count == 0 && Galleries.Count > 0) _ = LoadSelectedGalleryAsync();
    }

    [RelayCommand] public Task RefreshAsync() => LoadAsync(GroupId, Name);
    public void NotifyToast(string msg, bool isError = false) => _nav.ShowToast(msg, isError);
    [RelayCommand] public Task OpenOwnerUserAsync() => string.IsNullOrWhiteSpace(OwnerId) ? Task.CompletedTask : _nav.OpenUserByIdAsync(OwnerId, OwnerDisplayName);
    [RelayCommand] public Task OpenMemberUserAsync(string? uid) => string.IsNullOrWhiteSpace(uid) ? Task.CompletedTask : _nav.OpenUserByIdAsync(uid);
    [RelayCommand] public Task OpenInstanceWorldAsync(WorldInstanceItem? inst) => inst == null ? Task.CompletedTask : _nav.OpenWorldAsync(inst.WorldId, inst.DisplayName, inst.Location);
    [RelayCommand] public Task LaunchInstanceAsync(WorldInstanceItem? inst) => inst == null ? Task.CompletedTask : _nav.OpenLaunchAsync(inst.Location, inst.DisplayName);
    [RelayCommand] public Task PreviewBannerAsync() => _nav.OpenFullscreenPreviewAsync(BannerBitmap, Group?.BannerUrl);
    [RelayCommand] public Task PreviewGalleryImageAsync(GroupGalleryImageEntry? img) => img == null ? Task.CompletedTask : _nav.OpenFullscreenPreviewAsync(img.Bitmap, img.ImageUrl);

    [RelayCommand]
    public Task OpenRolesAsync()
    {
        if (Group == null || !IsMember)
        {
            _nav.ShowToast("加入群组后方可浏览或管理身份组", true);
            return Task.CompletedTask;
        }
        return _nav.OpenGroupRolesAsync(Group, () => _ = RefreshAsync());
    }

    [RelayCommand]
    public Task OpenModerationAsync()
    {
        if (Group == null || !CanManageMembers)
        {
            _nav.ShowToast("当前账号缺少群组成员管理权限", true);
            return Task.CompletedTask;
        }
        return _nav.OpenGroupModerationAsync(Group, 0);
    }

    [RelayCommand]
    public Task OpenInviteGroupAsync()
    {
        if (!IsMember)
        {
            _nav.ShowToast("加入群组后才能邀请好友", true);
            return Task.CompletedTask;
        }
        return _nav.OpenInviteGroupAsync(GroupId, null, null);
    }

    [RelayCommand]
    public Task OpenEditGroupAsync()
    {
        if (Group == null || !CanEditGroup)
        {
            _nav.ShowToast("缺少编辑群组资料权限", true);
            return Task.CompletedTask;
        }
        return _nav.OpenGroupEditAsync(Group, () => _ = RefreshAsync());
    }

    [RelayCommand]
    public Task OpenCreatePostAsync()
    {
        if (!CanManagePosts)
        {
            _nav.ShowToast("缺少发布群组公告或帖子权限", true);
            return Task.CompletedTask;
        }
        return _nav.OpenGroupPostEditAsync(GroupId, Roles.ToList(), null, () => _ = RefreshAsync());
    }

    [RelayCommand]
    public Task OpenEditPostAsync(GroupPostEntry? post)
    {
        if (!CanManagePosts)
        {
            _nav.ShowToast("缺少编辑群组帖子权限", true);
            return Task.CompletedTask;
        }
        return _nav.OpenGroupPostEditAsync(GroupId, Roles.ToList(), post, () => _ = RefreshAsync());
    }

    [RelayCommand]
    public Task OpenCreateEventAsync()
    {
        if (!CanManageEvents)
        {
            _nav.ShowToast("缺少创建群组日程权限", true);
            return Task.CompletedTask;
        }
        return _nav.OpenGroupEventEditAsync(GroupId, null, () => _ = RefreshAsync());
    }

    [RelayCommand]
    public Task OpenEditEventAsync(GroupCalendarEventEntry? ev)
    {
        if (!CanManageEvents)
        {
            _nav.ShowToast("缺少编辑群组日程权限", true);
            return Task.CompletedTask;
        }
        return _nav.OpenGroupEventEditAsync(GroupId, ev, () => _ = RefreshAsync());
    }

    [RelayCommand]
    public Task OpenTransferAsync()
    {
        if (Group == null || !IsOwner)
        {
            _nav.ShowToast("仅群主本人有权转让群组所有权", true);
            return Task.CompletedTask;
        }
        return _nav.OpenGroupTransferAsync(Group, () => _ = RefreshAsync());
    }

    [RelayCommand] public Task OpenPreviousInstancesAsync() => _nav.OpenPreviousInstancesListAsync(PreviousInstancesMode.Group, GroupId, Name);
    [RelayCommand] public Task OpenReportGroupAsync() => _nav.OpenModerationReportAsync("group", GroupId, Name);

    [RelayCommand]
    public async Task ToggleJoinOrLeaveAsync()
    {
        if (IsMember)
        {
            AlertDialogResult res = await _nav.ShowAlertAsync("退出群组确认", $"确定要退出群组「{Name}」吗？", "退出群组", true);
            if (!res.Confirmed) return;
            var (ok, msg) = await _main.Cloud.LeaveGroupAsync(_main.CurrentConfig, GroupId, GetTokenSafe());
            _nav.ShowToast(msg, !ok);
            if (ok) await RefreshAsync();
        }
        else
        {
            bool ok = await _main.Cloud.JoinGroupAsync(_main.CurrentConfig, GroupId, GetTokenSafe());
            _nav.ShowToast(ok ? "已加入或提交入群申请" : "加入群组失败", !ok);
            if (ok) await RefreshAsync();
        }
    }

    [RelayCommand]
    public async Task ToggleRepresentAsync()
    {
        bool next = !IsRepresenting;
        var (ok, msg) = await _main.Cloud.SetGroupRepresentationAsync(_main.CurrentConfig, GroupId, next, GetTokenSafe());
        _nav.ShowToast(msg, !ok);
        if (ok) IsRepresenting = next;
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
