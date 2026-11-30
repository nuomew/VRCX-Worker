using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class OpenExternalLinkDialog : Window
{
    private readonly string _url = string.Empty;
    private readonly string? _previewUrl;

    public OpenExternalLinkDialog() => InitializeComponent();

    public OpenExternalLinkDialog(MainViewModel? main, string url)
    {
        InitializeComponent();
        _url = (url ?? string.Empty).Trim();
        UrlText.Text = _url;
        _previewUrl = Batch1ImageProcessor.ResolveVrcdnPreviewUrl(_url);
        if (!string.IsNullOrEmpty(_previewUrl))
        {
            PreviewHintBorder.IsVisible = true;
            PreviewUrlText.Text = _previewUrl;
        }
        DialogWindowHelper.ConfigureModalWindow(this, main);
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = GetTopLevel(this);
            if (top?.Clipboard != null)
            {
                await top.Clipboard.SetTextAsync(_url);
                StatusText.Text = "已复制链接到剪贴板";
                StatusText.IsVisible = true;
            }
        }
        catch { /* ignore */ }
    }

    private void OnOpenClick(object? sender, RoutedEventArgs e) => LaunchTarget(_url);

    private void OnOpenPreviewClick(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_previewUrl))
        {
            LaunchTarget(_previewUrl);
        }
    }

    private void LaunchTarget(string target)
    {
        if (Uri.TryCreate(target, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
                Close();
            }
            catch
            {
                StatusText.Text = "无法拉起系统默认浏览器，请尝试复制链接";
                StatusText.IsVisible = true;
            }
        }
        else
        {
            StatusText.Text = "仅允许打开 HTTP 或 HTTPS 安全链接";
            StatusText.IsVisible = true;
        }
    }
}
