using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class GallerySelectDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly string? _groupId;
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource _loadCts = new();
    private bool _isClosed;
    public (bool Confirmed, string FileId, string ImageUrl) Selection { get; private set; }

    public GallerySelectDialog() => InitializeComponent();

    public GallerySelectDialog(MainViewModel? main, IDialogNavigationHost? nav, string? groupId = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _groupId = string.IsNullOrWhiteSpace(groupId) ? null : groupId.Trim();
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) =>
        {
            _isClosed = true;
            try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ }
            try { _loadCts.Cancel(); _loadCts.Dispose(); } catch { /* ignore */ }
        };
        Opened += async (_, _) => await LoadImagesAsync();
    }

    private CancellationToken ResetLoadToken()
    {
        var next = new CancellationTokenSource();
        var old = Interlocked.Exchange(ref _loadCts, next);
        try { old.Cancel(); old.Dispose(); } catch { /* ignore */ }
        return next.Token;
    }

    private async System.Threading.Tasks.Task LoadImagesAsync()
    {
        if (_isClosed || _main == null) return;
        CancellationToken ct = ResetLoadToken();
        LoadBar.IsVisible = true;
        GridPanel.Children.Clear();
        StatusText.Text = string.Empty;
        try
        {
            var items = new List<(string FileId, string ImageUrl)>();
            bool loadedGroupGallery = false;
            if (!string.IsNullOrEmpty(_groupId))
            {
                var (gOk, _, grp) = await _main.Cloud.FetchGroupFullAsync(_main.CurrentConfig, _groupId, _main.CurrentUser?.UserId, ct);
                if (gOk && grp != null && grp.Galleries.Count > 0)
                {
                    foreach (GroupGalleryEntry gal in grp.Galleries)
                    {
                        var imgs = await _main.Cloud.FetchGroupGalleryImagesAsync(_main.CurrentConfig, _groupId, gal.GalleryId, ct);
                        foreach (GroupGalleryImageEntry img in imgs)
                        {
                            if (!string.IsNullOrWhiteSpace(img.FileId)) items.Add((img.FileId, img.ImageUrl));
                        }
                    }
                    loadedGroupGallery = items.Count > 0;
                }
            }

            if (!loadedGroupGallery)
            {
                var files = await _main.Cloud.FetchVrchatGalleryFilesAsync(_main.CurrentConfig, "gallery", ct);
                foreach (VrchatGalleryFileItem f in files)
                {
                    if (!string.IsNullOrWhiteSpace(f.Id)) items.Add((f.Id, f.ImageUrl));
                }
            }

            if (_cts.IsCancellationRequested) return;
            TitleBar.TitleText = loadedGroupGallery
                ? $"选择群组相册图片 ({items.Count})"
                : $"选择图库图片 ({items.Count} / 64)";

            if (items.Count == 0)
            {
                StatusText.Text = "图库暂无已上传的图片，点击右上角「↑ 上传」可直接裁剪并上传新图。";
                return;
            }
            foreach (var (fid, imageUrl) in items)
            {
                var img = new Image { Width = 180, Height = 180, Stretch = Stretch.UniformToFill };
                if (!string.IsNullOrWhiteSpace(imageUrl))
                {
                    _main.ImageCache.LoadInto(imageUrl, _main.CurrentConfig, bmp =>
                    {
                        if (!_cts.IsCancellationRequested) img.Source = bmp;
                    }, 256, _cts.Token);
                }
                var card = new Button
                {
                    Classes = { "pill-btn" },
                    Margin = new Avalonia.Thickness(0, 0, 12, 12),
                    Padding = new Avalonia.Thickness(4),
                    Content = new Border
                    {
                        Width = 180,
                        Height = 180,
                        CornerRadius = new Avalonia.CornerRadius(8),
                        ClipToBounds = true,
                        Child = img
                    }
                };
                string capturedId = fid;
                string capturedUrl = imageUrl;
                card.Click += (_, _) =>
                {
                    Selection = (true, capturedId, capturedUrl);
                    Close();
                };
                GridPanel.Children.Add(card);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { LoadBar.IsVisible = false; }
    }

    private void OnSelectNoneClick(object? sender, RoutedEventArgs e)
    {
        Selection = (true, string.Empty, string.Empty);
        Close();
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e) => await LoadImagesAsync();

    private async void OnUploadClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _nav == null) return;
        try
        {
            var crop = await _nav.OpenImageCropAsync(null, "裁剪并上传至图库 (4:3)");
            if (!crop.Confirmed || string.IsNullOrEmpty(crop.PngDataUrl)) return;
            LoadBar.IsVisible = true;
            var (ok, msg, url, fid) = await _main.Cloud.UploadVrchatImageViaRelayAsync(
                _main.CurrentConfig,
                "file/image",
                "gallery",
                crop.PngDataUrl,
                ct: _cts.Token);
            if (ok)
            {
                Selection = (true, fid, url);
                Close();
            }
            else
            {
                StatusText.Text = msg;
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { LoadBar.IsVisible = false; }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();
}
