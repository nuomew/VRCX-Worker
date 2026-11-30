using System;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class LaunchDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly string _location;
    private readonly string _worldName;
    private readonly CancellationTokenSource _cts = new();

    public LaunchDialog()
    {
        InitializeComponent();
        _location = string.Empty;
        _worldName = string.Empty;
    }

    public LaunchDialog(MainViewModel? main, IDialogNavigationHost? nav, string location, string worldName)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _location = location;
        _worldName = worldName;
        TitleBar.SubtitleText = worldName;
        LocationBox.Text = location;
        var p = VrchatLocationParser.ParseLocation(location);
        LinkBox.Text = $"https://vrchat.com/home/launch?worldId={Uri.EscapeDataString(p.WorldId)}&instanceId={Uri.EscapeDataString(p.InstanceId)}";
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        Opened += OnDialogOpened;
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        if (_main == null) return;
        try
        {
            var (ok, _, shortUrl, launchUrl) = await _main.Cloud.FetchInstanceShortNameAsync(_main.CurrentConfig, _location, _cts.Token);
            if (_cts.IsCancellationRequested) return;
            if (!string.IsNullOrWhiteSpace(launchUrl)) LinkBox.Text = launchUrl;
            if (ok && !string.IsNullOrWhiteSpace(shortUrl)) ShortLinkBox.Text = shortUrl;
        }
        catch { /* non-fatal */ }
    }

    private async System.Threading.Tasks.Task CopyTextAsync(string? txt, string label)
    {
        if (string.IsNullOrWhiteSpace(txt)) return;
        try
        {
            var top = GetTopLevel(this);
            if (top?.Clipboard != null)
            {
                await top.Clipboard.SetTextAsync(txt);
                StatusText.Text = $"已复制{label}";
                StatusText.IsVisible = true;
            }
        }
        catch { /* ignore */ }
    }

    private async void OnCopyLinkClick(object? sender, RoutedEventArgs e) => await CopyTextAsync(LinkBox.Text, "启动链接");
    private async void OnCopyShortClick(object? sender, RoutedEventArgs e) => await CopyTextAsync(ShortLinkBox.Text, "短链接");
    private async void OnCopyLocClick(object? sender, RoutedEventArgs e) => await CopyTextAsync(LocationBox.Text, "地点标识");

    private async void OnInviteClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            Close();
            await _nav.OpenInviteDialogAsync(_location, _worldName);
        }
        catch (Exception ex) { _nav.ShowToast(MainViewModel.FormatFriendlyError(ex), true); }
    }

    private async void OnSelfInviteClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) return;
        try
        {
            var (ok, msg) = await _main.Cloud.SelfInviteToInstanceAsync(_main.CurrentConfig, _location, _cts.Token);
            if (_cts.IsCancellationRequested) return;
            StatusText.Text = msg;
            StatusText.IsVisible = true;
            _nav?.ShowToast(msg, !ok);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); StatusText.IsVisible = true; }
    }

    private void OnLaunchDesktopClick(object? sender, RoutedEventArgs e)
    {
        _main?.LaunchWorldLocationWithMode(_location, desktopMode: true);
        Close();
    }

    private void OnLaunchVrClick(object? sender, RoutedEventArgs e)
    {
        _main?.LaunchWorldLocationWithMode(_location, desktopMode: false);
        Close();
    }

    private async void OnLaunchSecondClientClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            var res = await _nav.ShowAlertAsync("启动第二个客户端", "确定同时启动第二个 VRChat 游戏客户端进入该房间？", "确认启动", false);
            if (res.Confirmed)
            {
                _main?.LaunchSecondClientLocation(_location);
                Close();
            }
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); StatusText.IsVisible = true; }
    }
}
