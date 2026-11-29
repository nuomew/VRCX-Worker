using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class UserDetailDialog : Window
{
    private readonly MainViewModel? _vm;
    private readonly FriendItem? _friend;

    public UserDetailDialog()
    {
        InitializeComponent();
    }

    public UserDetailDialog(MainViewModel vm, FriendItem friend)
    {
        InitializeComponent();
        _vm = vm;
        _friend = friend;
        Icon = App.LoadTrayWindowIcon();
        Title = $"{friend.DisplayName} — 用户详情";
        TitleBarText.Text = Title;

        Opened += (_, _) =>
        {
            var palette = DesktopThemeManager.ResolvePalette(_vm.ThemeMode, _vm.ThemeColor);
            WindowsDwmHelper.ApplyModernChrome(this, palette.IsDark);
        };
        Closed += (_, _) => WindowsDwmHelper.ReleaseWindowState(this);

        AvatarImg.Source = friend.AvatarBitmap;
        DisplayNameText.Text = friend.DisplayName;
        TrustText.Text = friend.TrustRank;
        try { TrustBadge.Background = new SolidColorBrush(Color.Parse(friend.TrustColorHex)); } catch { TrustBadge.Background = Brushes.SlateGray; }
        UserIdText.Text = friend.UserId;
        StatusText.Text = string.IsNullOrWhiteSpace(friend.StatusDescription)
            ? $"{friend.Status} · {friend.PlatformLabel}"
            : $"{friend.Status} · {friend.StatusDescription}";
        LocationText.Text = friend.LocationDisplay;
        BioText.Text = string.IsNullOrWhiteSpace(friend.Bio) ? "（暂无简介）" : friend.Bio;
        MemoBox.Text = friend.Memo;

        bool canJoin = !string.IsNullOrWhiteSpace(friend.Location) && friend.Location.StartsWith("wrld_", StringComparison.Ordinal);
        JoinVrcBtn.IsVisible = canJoin;
        JoinDesktopBtn.IsVisible = canJoin;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnJoinVrcClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || _friend == null) return;
        _vm.JoinLocationInVrchat(_friend.Location);
        FeedbackText.Text = _vm.GlobalStatusMessage;
    }

    private void OnJoinDesktopClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || _friend == null) return;
        _vm.JoinLocationDesktopMode(_friend.Location);
        FeedbackText.Text = _vm.GlobalStatusMessage;
    }

    private async void OnCopyIdClick(object? sender, RoutedEventArgs e)
    {
        if (_friend == null) return;
        try
        {
            if (Clipboard != null)
            {
                await Clipboard.SetTextAsync(_friend.UserId);
                FeedbackText.Text = "已复制 User ID";
            }
        }
        catch (Exception ex)
        {
            FeedbackText.Text = MainViewModel.FormatFriendlyError(ex);
        }
    }

    private async void OnSaveMemoClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || _friend == null) return;
        SaveMemoBtn.IsEnabled = false;
        try
        {
            await _vm.SaveFriendMemoAsync(_friend, MemoBox.Text ?? string.Empty);
            FeedbackText.Text = "云端备注已保存";
            FeedbackText.Foreground = new SolidColorBrush(Color.Parse("#22C55E"));
        }
        catch (Exception ex)
        {
            FeedbackText.Text = MainViewModel.FormatFriendlyError(ex);
            FeedbackText.Foreground = new SolidColorBrush(Color.Parse("#EF4444"));
        }
        finally
        {
            SaveMemoBtn.IsEnabled = true;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
