using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class InstanceAnnouncementDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly string _location;
    private readonly Action? _onSent;
    private string? _imageId;

    public InstanceAnnouncementDialog()
    {
        InitializeComponent();
        _location = string.Empty;
    }

    public InstanceAnnouncementDialog(MainViewModel? main, IDialogNavigationHost? nav, string location, Action? onSent = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _location = location;
        _onSent = onSent;
        TitleBar.SubtitleText = location;
        DialogWindowHelper.ConfigureModalWindow(this, main);
    }

    private async void OnSelectGalleryClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            var (ok, fileId, _) = await _nav.OpenGallerySelectAsync(null);
            if (ok)
            {
                _imageId = fileId;
                ImageStatusText.Text = $"已选图库图片：{fileId}";
            }
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnClearImageClick(object? sender, RoutedEventArgs e)
    {
        _imageId = null;
        ImageStatusText.Text = "未附加配图";
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSendClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        SendBtn.IsEnabled = false;
        StatusText.Text = string.Empty;
        try
        {
            var (ok, msg) = await _main.Cloud.SendInstanceAnnouncementAsync(_main.CurrentConfig, _location, TitleBox.Text ?? "房间公告", MessageBox.Text ?? string.Empty, _imageId);
            if (ok)
            {
                _nav?.ShowToast("房间公告已发送");
                _onSent?.Invoke();
                Close();
            }
            else StatusText.Text = msg;
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SendBtn.IsEnabled = true; }
    }
}
