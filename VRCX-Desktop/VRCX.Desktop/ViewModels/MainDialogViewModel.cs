using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;

namespace VRCX.Desktop.ViewModels;

public sealed partial class MainDialogViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly IDialogNavigationHost _host;
    private int _disposed;

    public DialogNavigationStack Stack { get; } = new();
    public UserDetailViewModel UserVm { get; }
    public WorldDetailViewModel WorldVm { get; }
    public AvatarDetailViewModel AvatarVm { get; }
    public GroupDetailViewModel GroupVm { get; }
    public PreviousInstancesViewModel PrevVm { get; }

    public MainDialogViewModel(MainViewModel main, IDialogNavigationHost host)
    {
        _main = main;
        _host = host;
        UserVm = new UserDetailViewModel(main, new FriendItem { UserId = main.CurrentUser?.UserId ?? string.Empty, DisplayName = main.CurrentUser?.DisplayName ?? "玩家" });
        UserVm.AttachNavigationHost(host);
        WorldVm = new WorldDetailViewModel(main, host);
        AvatarVm = new AvatarDetailViewModel(main, host);
        GroupVm = new GroupDetailViewModel(main, host);
        PrevVm = new PreviousInstancesViewModel(main, host);
        Stack.StackChanged += SyncBreadcrumbs;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUserView))]
    [NotifyPropertyChangedFor(nameof(IsWorldView))]
    [NotifyPropertyChangedFor(nameof(IsAvatarView))]
    [NotifyPropertyChangedFor(nameof(IsGroupView))]
    [NotifyPropertyChangedFor(nameof(IsPrevListView))]
    [NotifyPropertyChangedFor(nameof(IsPrevInfoView))]
    [NotifyPropertyChangedFor(nameof(ActiveWindowWidth))]
    private DialogNavKind _activeKind = DialogNavKind.User;

    [ObservableProperty] private bool _canGoBack;
    [ObservableProperty] private bool _hasOverflowBreadcrumbs;
    [ObservableProperty] private string _windowTitle = "详情";
    [ObservableProperty] private string _toastMessage = string.Empty;
    [ObservableProperty] private bool _toastIsError;
    [ObservableProperty] private bool _hasToast;

    public bool IsUserView => ActiveKind == DialogNavKind.User;
    public bool IsWorldView => ActiveKind == DialogNavKind.World;
    public bool IsAvatarView => ActiveKind == DialogNavKind.Avatar;
    public bool IsGroupView => ActiveKind == DialogNavKind.Group;
    public bool IsPrevListView => ActiveKind == DialogNavKind.PreviousInstancesList;
    public bool IsPrevInfoView => ActiveKind == DialogNavKind.PreviousInstancesInfo;
    public double ActiveWindowWidth => ActiveKind is DialogNavKind.PreviousInstancesList or DialogNavKind.PreviousInstancesInfo ? 1000 : 1080;

    public ObservableCollection<BreadcrumbChipItem> InlineBreadcrumbs { get; } = new();
    public ObservableCollection<BreadcrumbChipItem> OverflowBreadcrumbs { get; } = new();

    private void SyncBreadcrumbs()
    {
        CanGoBack = Stack.CanGoBack;
        var (overflow, inline) = Stack.GetBreadcrumbs();
        OverflowBreadcrumbs.Clear();
        foreach (var o in overflow) OverflowBreadcrumbs.Add(o);
        InlineBreadcrumbs.Clear();
        foreach (var i in inline) InlineBreadcrumbs.Add(i);
        HasOverflowBreadcrumbs = overflow.Count > 0;
        OnPropertyChanged(nameof(HasOverflowBreadcrumbs));
    }

    public async Task NavigateToEntryAsync(DialogNavEntry entry, bool reset = false)
    {
        if (reset) Stack.ResetWith(entry);
        else Stack.PushOrActivate(entry);
        await ActivateCurrentStackHeadAsync();
    }

    private async Task ActivateCurrentStackHeadAsync()
    {
        DialogNavEntry? cur = Stack.Current;
        if (cur == null) return;
        ActiveKind = cur.Kind;
        WindowTitle = $"{cur.Label} — {ResolveKindLabel(cur.Kind)}";

        switch (cur.Kind)
        {
            case DialogNavKind.User:
                FriendItem friend = cur.Payload as FriendItem
                    ?? _main.AllFriends.FirstOrDefault(x => string.Equals(x.UserId, cur.TargetId, StringComparison.OrdinalIgnoreCase))
                    ?? new FriendItem { UserId = cur.TargetId, DisplayName = cur.Label };
                await UserVm.SwitchTargetAsync(friend);
                break;

            case DialogNavKind.World:
                await WorldVm.LoadAsync(cur.TargetId, cur.Label, cur.Payload as string);
                break;

            case DialogNavKind.Avatar:
                await AvatarVm.LoadAsync(cur.TargetId, cur.Label);
                break;

            case DialogNavKind.Group:
                await GroupVm.LoadAsync(cur.TargetId, cur.Label);
                break;

            case DialogNavKind.PreviousInstancesList:
                await PrevVm.LoadListAsync(cur.HistoryMode, cur.TargetId, cur.Label, cur.Payload as string);
                break;

            case DialogNavKind.PreviousInstancesInfo:
                await PrevVm.LoadInfoAsync(cur.TargetId, cur.Label);
                break;
        }
    }

    public void ShowToast(string msg, bool isError = false)
    {
        ToastMessage = msg;
        ToastIsError = isError;
        HasToast = !string.IsNullOrWhiteSpace(msg);
    }

    [RelayCommand] public void DismissToast() => HasToast = false;

    [RelayCommand]
    public async Task GoBackAsync()
    {
        if (Stack.GoBack()) await ActivateCurrentStackHeadAsync();
    }

    [RelayCommand]
    public async Task JumpToBreadcrumbAsync(int index)
    {
        if (Stack.JumpToIndex(index)) await ActivateCurrentStackHeadAsync();
    }

    [RelayCommand]
    public Task RefreshActiveAsync() => ActiveKind switch
    {
        DialogNavKind.User => UserVm.RefreshActiveProfileAsync(),
        DialogNavKind.World => WorldVm.RefreshAsync(),
        DialogNavKind.Avatar => AvatarVm.RefreshAsync(),
        DialogNavKind.Group => GroupVm.RefreshAsync(),
        DialogNavKind.PreviousInstancesList => PrevVm.LoadListAsync(
            PrevVm.Mode,
            PrevVm.TargetId,
            PrevVm.TargetTitle,
            string.IsNullOrWhiteSpace(PrevVm.TargetDisplayName) ? null : PrevVm.TargetDisplayName),
        DialogNavKind.PreviousInstancesInfo => PrevVm.LoadInfoAsync(PrevVm.InfoLocation, PrevVm.InfoWorldTitle),
        _ => Task.CompletedTask
    };

    private static string ResolveKindLabel(DialogNavKind kind) => kind switch
    {
        DialogNavKind.User => "玩家详情",
        DialogNavKind.World => "世界详情",
        DialogNavKind.Avatar => "模型详情",
        DialogNavKind.Group => "群组详情",
        DialogNavKind.PreviousInstancesList => "曾加入的房间",
        DialogNavKind.PreviousInstancesInfo => "访客与时间线",
        _ => "详情"
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stack.StackChanged -= SyncBreadcrumbs;
        UserVm.Dispose();
        WorldVm.Dispose();
        AvatarVm.Dispose();
        GroupVm.Dispose();
        PrevVm.Dispose();
    }
}
