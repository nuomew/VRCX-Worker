using System;
using System.IO;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class FullscreenImagePreviewDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly ScaleTransform _imgScale = new(1, 1);
    private readonly RotateTransform _imgRotate = new(0);
    private readonly TranslateTransform _imgTranslate = new(0, 0);
    private readonly CancellationTokenSource _cts = new();
    private Bitmap? _bitmap;
    private readonly string _imageUrl = string.Empty;
    private double _zoom = 1.0;
    private double _angle;
    private bool _dragging;
    private Point _dragStart;
    private Point _dragOriginOffset;

    public FullscreenImagePreviewDialog()
    {
        InitializeComponent();
        InitTransforms();
    }

    public FullscreenImagePreviewDialog(MainViewModel? main, Bitmap? bitmap, string? imageUrl = null)
    {
        InitializeComponent();
        InitTransforms();
        _main = main;
        _bitmap = bitmap;
        _imageUrl = imageUrl ?? string.Empty;
        PreviewImage.Source = bitmap;
        EmptyHint.IsVisible = bitmap == null;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        if (_bitmap == null && _main != null && !string.IsNullOrWhiteSpace(_imageUrl))
        {
            Opened += OnLoadMissingRemoteImage;
        }
    }

    private void OnLoadMissingRemoteImage(object? sender, EventArgs e)
    {
        if (_main == null || string.IsNullOrWhiteSpace(_imageUrl)) return;
        _main.ImageCache.LoadInto(_imageUrl, _main.CurrentConfig, bmp =>
        {
            if (!_cts.IsCancellationRequested && bmp != null)
            {
                _bitmap = bmp;
                PreviewImage.Source = bmp;
                EmptyHint.IsVisible = false;
            }
        }, 1024, _cts.Token);
    }

    private void InitTransforms()
    {
        PreviewImage.RenderTransform = new TransformGroup
        {
            Children = { _imgScale, _imgRotate, _imgTranslate }
        };
    }

    private void OnBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender))
        {
            Close();
        }
    }

    private void OnImageWheel(object? sender, PointerWheelEventArgs e)
    {
        double factor = e.Delta.Y > 0 ? 1.15 : 0.87;
        SetZoom(_zoom * factor);
        e.Handled = true;
    }

    private void OnCanvasPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragging = true;
        _dragStart = e.GetPosition(this);
        _dragOriginOffset = new Point(_imgTranslate.X, _imgTranslate.Y);
        if (sender is IInputElement el) e.Pointer.Capture(el);
        e.Handled = true;
    }

    private void OnCanvasPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging) return;
        Point cur = e.GetPosition(this);
        _imgTranslate.X = _dragOriginOffset.X + (cur.X - _dragStart.X);
        _imgTranslate.Y = _dragOriginOffset.Y + (cur.Y - _dragStart.Y);
    }

    private void OnCanvasPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
    }

    private void OnCanvasPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _dragging = false;

    private void SetZoom(double next)
    {
        _zoom = Math.Clamp(next, 0.1, 10.0);
        _imgScale.ScaleX = _zoom;
        _imgScale.ScaleY = _zoom;
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = GetTopLevel(this);
            if (top?.Clipboard != null && !string.IsNullOrWhiteSpace(_imageUrl))
            {
                await top.Clipboard.SetTextAsync(_imageUrl);
                ShowToast("已复制图片地址");
            }
            else
            {
                ShowToast("当前图像为内存快照，可使用右侧保存按钮导出 PNG");
            }
        }
        catch { /* ignore */ }
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_bitmap == null) return;
        try
        {
            var top = GetTopLevel(this);
            if (top?.StorageProvider == null) return;
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存图片为 PNG",
                SuggestedFileName = $"vrcxd-image-{DateTime.Now:yyyyMMdd-HHmmss}.png",
                DefaultExtension = "png"
            });
            if (file != null)
            {
                await using Stream s = await file.OpenWriteAsync();
                s.SetLength(0);
                _bitmap.Save(s);
                ShowToast("原图已保存");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"保存失败：{MainViewModel.FormatFriendlyError(ex)}");
        }
    }

    private void OnZoomOutClick(object? sender, RoutedEventArgs e) => SetZoom(_zoom * 0.8);
    private void OnZoomInClick(object? sender, RoutedEventArgs e) => SetZoom(_zoom * 1.25);
    private void OnRotateLeftClick(object? sender, RoutedEventArgs e) => _imgRotate.Angle = _angle = (_angle - 90) % 360;
    private void OnRotateRightClick(object? sender, RoutedEventArgs e) => _imgRotate.Angle = _angle = (_angle + 90) % 360;
    private void OnResetClick(object? sender, RoutedEventArgs e)
    {
        SetZoom(1.0);
        _angle = 0;
        _imgRotate.Angle = 0;
        _imgTranslate.X = 0;
        _imgTranslate.Y = 0;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void ShowToast(string msg)
    {
        ToastText.Text = msg;
        ToastBorder.IsVisible = true;
    }
}
