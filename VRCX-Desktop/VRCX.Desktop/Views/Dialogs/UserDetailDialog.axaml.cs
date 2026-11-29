using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class UserDetailDialog : Window
{
    private readonly MainViewModel? _mainVm;
    private readonly UserDetailViewModel? _detailVm;

    // Parameterless constructor for Avalonia XAML loader / headless rendering
    public UserDetailDialog()
    {
        InitializeComponent();
    }

    public UserDetailDialog(MainViewModel vm, FriendItem friend)
    {
        InitializeComponent();
        _mainVm = vm;
        _detailVm = new UserDetailViewModel(vm, friend);
        DataContext = _detailVm;

        Opened += OnDialogOpened;
        KeyDown += OnDialogKeyDown;
        Closed += (_, _) =>
        {
            WindowsDwmHelper.ReleaseWindowState(this);
            _detailVm.Dispose();
        };
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (_detailVm != null && _detailVm.IsLightboxOpen)
        {
            _detailVm.CloseLightbox();
            e.Handled = true;
            return;
        }
        Close();
        e.Handled = true;
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        try
        {
            if (_mainVm != null)
            {
                var palette = DesktopThemeManager.ResolvePalette(_mainVm.ThemeMode, _mainVm.ThemeColor, _mainVm.ThemeBrightness);
                WindowsDwmHelper.ApplyModernChrome(this, palette.IsDark);
            }
            if (_detailVm != null)
            {
                await _detailVm.InitializeAndLoadAsync();
            }
        }
        catch { /* handled cleanly inside VM or DWM guard */ }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnClearFeedbackClick(object? sender, RoutedEventArgs e)
    {
        if (_detailVm != null) _detailVm.FeedbackMessage = string.Empty;
    }

    private void OnBannerClick(object? sender, RoutedEventArgs e)
    {
        _detailVm?.OpenLightbox(_detailVm.BannerBitmap);
    }

    private void OnAvatarClick(object? sender, RoutedEventArgs e)
    {
        _detailVm?.OpenLightbox(_detailVm.AvatarBitmap);
    }

    private void OnCurrentAvatarThumbClick(object? sender, RoutedEventArgs e)
    {
        _detailVm?.OpenLightbox(_detailVm.CurrentAvatarThumbBitmap);
    }

    private void OnWorldThumbClick(object? sender, RoutedEventArgs e)
    {
        _detailVm?.OpenLightbox(_detailVm.InstanceWorldThumbBitmap);
    }

    private void OnRepGroupBannerClick(object? sender, RoutedEventArgs e)
    {
        _detailVm?.OpenLightbox(_detailVm.RepresentedGroupBannerBitmap);
    }

    private void OnBadgeItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is UserBadgeItem badge)
        {
            _detailVm?.OpenLightbox(badge.BadgeBitmap);
        }
    }

    private void OnLightboxOverlayPressed(object? sender, PointerPressedEventArgs e)
    {
        _detailVm?.CloseLightbox();
    }

    private async void OnPlayerCardClick(object? sender, RoutedEventArgs e)
    {
        if (_detailVm == null || sender is not Button btn || btn.Tag is not string uid || string.IsNullOrWhiteSpace(uid)) return;
        try { await _detailVm.NavigateToUserAsync(uid); }
        catch { /* handled inside VM */ }
    }

    private void OnBioLinkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url)
        {
            _detailVm?.OpenExternalUrl(url);
        }
    }

    private void OnOpenSelfWebProfileClick(object? sender, RoutedEventArgs e)
    {
        if (_detailVm != null && !string.IsNullOrWhiteSpace(_detailVm.UserId))
        {
            _detailVm.OpenExternalUrl($"https://vrchat.com/home/user/{Uri.EscapeDataString(_detailVm.UserId)}");
        }
    }

    private void OnLaunchWorldCardClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string wid)
        {
            _detailVm?.LaunchWorldById(wid);
        }
    }

    private void OnSelectFavWorldGroupClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string grpName)
        {
            _detailVm?.SelectFavWorldGroup(grpName);
        }
    }

    private async void OnCopyProfileUrlClick(object? sender, RoutedEventArgs e)
    {
        if (_detailVm == null || string.IsNullOrWhiteSpace(_detailVm.UserId)) return;
        try { await CopyTextAsync($"https://vrchat.com/home/user/{Uri.EscapeDataString(_detailVm.UserId)}", "已复制个人主页链接"); }
        catch { /* ignore */ }
    }

    private async void OnCopyDisplayNameClick(object? sender, RoutedEventArgs e)
    {
        if (_detailVm == null || string.IsNullOrWhiteSpace(_detailVm.DisplayName)) return;
        try { await CopyTextAsync(_detailVm.DisplayName, $"已复制昵称：{_detailVm.DisplayName}"); }
        catch { /* ignore */ }
    }

    private async void OnCopyUserIdClick(object? sender, RoutedEventArgs e)
    {
        if (_detailVm == null || string.IsNullOrWhiteSpace(_detailVm.UserId)) return;
        try { await CopyTextAsync(_detailVm.UserId, $"已复制 User ID：{_detailVm.UserId}"); }
        catch { /* ignore */ }
    }

    private async void OnCopyRawJsonClick(object? sender, RoutedEventArgs e)
    {
        if (_detailVm == null || string.IsNullOrWhiteSpace(_detailVm.RawJsonText)) return;
        try { await CopyTextAsync(_detailVm.RawJsonText, "已复制完整原始 JSON"); }
        catch { /* ignore */ }
    }

    private void OnRequestUnfriendClick(object? sender, RoutedEventArgs e)
    {
        _detailVm?.RequestUnfriendConfirm();
    }

    private async System.Threading.Tasks.Task CopyTextAsync(string text, string feedback)
    {
        if (Clipboard != null)
        {
            try
            {
                await Clipboard.SetTextAsync(text);
                if (_detailVm != null)
                {
                    _detailVm.FeedbackIsError = false;
                    _detailVm.FeedbackMessage = feedback;
                }
            }
            catch { /* ignore */ }
        }
    }
}
