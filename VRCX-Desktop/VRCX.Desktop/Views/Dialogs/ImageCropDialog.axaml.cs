using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class ImageCropDialog : Window
{
    private readonly ScaleTransform _imgScale = new(1, 1);
    private readonly RotateTransform _imgRotate = new(0);
    private readonly TranslateTransform _imgPan = new(0, 0);
    private Bitmap? _bitmap;
    private bool _ownsBitmap;
    private int _turns;
    private bool _flipH;
    private bool _flipV;
    private bool _freeAspect;
    private double _zoomFactor = 1.0;
    private double _panX;
    private double _panY;
    private bool _dragging;
    private Point _dragStart;
    private Point _panStart;
    private ImageCropResult _result = new() { Confirmed = false };

    public ImageCropDialog()
    {
        InitializeComponent();
        InitTransforms();
    }

    public ImageCropDialog(MainViewModel? main, Bitmap? initialBitmap = null, string aspectTitle = "裁剪并上传图片 (4:3)")
    {
        InitializeComponent();
        InitTransforms();
        Title = aspectTitle;
        TitleBar.TitleText = aspectTitle;
        if (initialBitmap != null)
        {
            _bitmap = initialBitmap;
            _ownsBitmap = false;
            SourcePreview.Source = initialBitmap;
        }
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) =>
        {
            if (_ownsBitmap)
            {
                _bitmap?.Dispose();
            }
            _bitmap = null;
        };
    }

    private void InitTransforms()
    {
        // Order aligns with Batch1ImageProcessor: Scale(Flip) in source frame FIRST, Rotate clockwise, then screen Pan.
        SourcePreview.RenderTransform = new TransformGroup
        {
            Children = { _imgScale, _imgRotate, _imgPan }
        };
    }

    public ImageCropResult BuildResult() => _result;

    private async void OnPickLocalFileClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = GetTopLevel(this);
            if (top?.StorageProvider == null) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择要裁剪的图像",
                AllowMultiple = false,
                FileTypeFilter = new[] { FilePickerFileTypes.ImageAll }
            });
            if (files.Count == 0) return;
            await using Stream s = await files[0].OpenReadAsync();
            var nextBmp = new Bitmap(s);
            if (_ownsBitmap) _bitmap?.Dispose();
            _bitmap = nextBmp;
            _ownsBitmap = true;
            SourcePreview.Source = _bitmap;
            _panX = 0;
            _panY = 0;
            SyncTransforms();
            StatusText.Text = $"已载入图像 ({_bitmap.PixelSize.Width}×{_bitmap.PixelSize.Height})";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"载入失败：{MainViewModel.FormatFriendlyError(ex)}";
        }
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(CropViewport).Properties.IsLeftButtonPressed) return;
        _dragging = true;
        _dragStart = e.GetPosition(CropViewport);
        _panStart = new Point(_panX, _panY);
        e.Pointer.Capture(CropViewport);
        e.Handled = true;
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging) return;
        Point cur = e.GetPosition(CropViewport);
        _panX = _panStart.X + (cur.X - _dragStart.X);
        _panY = _panStart.Y + (cur.Y - _dragStart.Y);
        SyncTransforms();
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        if (ReferenceEquals(e.Pointer.Captured, CropViewport)) e.Pointer.Capture(null);
    }

    private void OnViewportPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _dragging = false;

    private void SyncTransforms()
    {
        _imgRotate.Angle = _turns * 90;
        _imgScale.ScaleX = (_flipH ? -1 : 1) * _zoomFactor;
        _imgScale.ScaleY = (_flipV ? -1 : 1) * _zoomFactor;
        _imgPan.X = _panX;
        _imgPan.Y = _panY;
    }

    private void OnRotateLeftClick(object? sender, RoutedEventArgs e) { _turns = (_turns + 3) % 4; SyncTransforms(); }
    private void OnRotateRightClick(object? sender, RoutedEventArgs e) { _turns = (_turns + 1) % 4; SyncTransforms(); }
    private void OnFlipHClick(object? sender, RoutedEventArgs e) { _flipH = !_flipH; SyncTransforms(); }
    private void OnFlipVClick(object? sender, RoutedEventArgs e) { _flipV = !_flipV; SyncTransforms(); }

    private void OnZoomChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        _zoomFactor = Math.Clamp(e.NewValue / 100.0, 1.0, 3.0);
        SyncTransforms();
    }

    private void OnToggleAspectClick(object? sender, RoutedEventArgs e)
    {
        _freeAspect = !_freeAspect;
        AspectToggleBtn.Content = _freeAspect ? "⤢ 自由比例" : "⤢ 4:3 比例";
        CropFrame.Width = _freeAspect ? 460 : 400;
        CropFrame.Height = _freeAspect ? 270 : 300;
        CropRatioHint.Text = _freeAspect ? "自由裁剪区（拖动图像微调位置）" : "4:3 裁剪区（拖动图像微调位置）";
    }

    private void OnResetClick(object? sender, RoutedEventArgs e)
    {
        _turns = 0;
        _flipH = false;
        _flipV = false;
        _zoomFactor = 1.0;
        _panX = 0;
        _panY = 0;
        ZoomSlider.Value = 100;
        SyncTransforms();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        _result = new ImageCropResult { Confirmed = false };
        Close();
    }

    private (double X, double Y, double W, double H) ComputeNormalizedCropRect()
    {
        if (_bitmap == null) return (0, 0, 1, 1);
        double vw = CropViewport.Bounds.Width > 10 ? CropViewport.Bounds.Width : 812.0;
        double vh = CropViewport.Bounds.Height > 10 ? CropViewport.Bounds.Height : 380.0;
        double pxW = Math.Max(1.0, _bitmap.PixelSize.Width);
        double pxH = Math.Max(1.0, _bitmap.PixelSize.Height);

        double baseScale = Math.Min(vw / pxW, vh / pxH);
        double baseW = pxW * baseScale;
        double baseH = pxH * baseScale;
        double orientedBaseW = (_turns % 2 == 1) ? baseH : baseW;
        double orientedBaseH = (_turns % 2 == 1) ? baseW : baseH;
        double dispW = Math.Max(1.0, orientedBaseW * _zoomFactor);
        double dispH = Math.Max(1.0, orientedBaseH * _zoomFactor);

        double imgLeft = vw * 0.5 + _panX - dispW * 0.5;
        double imgTop = vh * 0.5 + _panY - dispH * 0.5;

        double frameW = CropFrame.Bounds.Width > 10 ? CropFrame.Bounds.Width : (_freeAspect ? 460.0 : 400.0);
        double frameH = CropFrame.Bounds.Height > 10 ? CropFrame.Bounds.Height : (_freeAspect ? 270.0 : 300.0);
        double frameLeft = vw * 0.5 - frameW * 0.5;
        double frameTop = vh * 0.5 - frameH * 0.5;

        double rawX = (frameLeft - imgLeft) / dispW;
        double rawY = (frameTop - imgTop) / dispH;
        double rawW = frameW / dispW;
        double rawH = frameH / dispH;

        double x0 = Math.Clamp(rawX, 0.0, 0.99);
        double y0 = Math.Clamp(rawY, 0.0, 0.99);
        double x1 = Math.Clamp(rawX + rawW, x0 + 0.01, 1.0);
        double y1 = Math.Clamp(rawY + rawH, y0 + 0.01, 1.0);
        return (x0, y0, x1 - x0, y1 - y0);
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        if (_bitmap == null)
        {
            StatusText.Text = "请先点击左侧「+」按钮选择一张本地图片";
            return;
        }
        try
        {
            var (nx, ny, nw, nh) = ComputeNormalizedCropRect();
            int maxEdge = AutoAdjustBox.IsChecked == true ? 1200 : 2048;
            byte[] png = Batch1ImageProcessor.TransformBitmapToPng(
                _bitmap, _turns, _flipH, _flipV,
                nx, ny, nw, nh,
                out int outW, out int outH, maxEdge);
            _result = new ImageCropResult
            {
                Confirmed = true,
                PngBytes = png,
                PngDataUrl = Batch1ImageProcessor.ToPngDataUrl(png),
                Width = outW,
                Height = outH,
                AutoAdjustApplied = AutoAdjustBox.IsChecked == true
            };
            Close();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"裁剪生成失败：{MainViewModel.FormatFriendlyError(ex)}";
        }
    }
}
