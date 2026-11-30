using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class InventoryBundleDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly List<InventoryBundleDto> _bundles = new();
    private readonly object _ctsLock = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;
    public bool DoNotShowAgain => DontShowBox.IsChecked == true;

    public InventoryBundleDialog() => InitializeComponent();

    public InventoryBundleDialog(MainViewModel? main, IReadOnlyList<InventoryBundleDto>? initialBundles = null)
    {
        InitializeComponent();
        _main = main;
        if (initialBundles != null) _bundles.AddRange(initialBundles);
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) =>
        {
            bool shouldDispose = false;
            lock (_ctsLock)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    shouldDispose = true;
                }
            }
            if (shouldDispose)
            {
                try { _cts.Cancel(); } catch { /* ignore */ }
                try { _cts.Dispose(); } catch { /* ignore */ }
            }
        };
        Opened += OnDialogOpened;
    }

    private CancellationToken GetLiveToken()
    {
        lock (_ctsLock)
        {
            return _disposed ? new CancellationToken(canceled: true) : _cts.Token;
        }
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        CancellationToken token = GetLiveToken();
        try
        {
            if (_bundles.Count == 0 && _main != null)
            {
                ConsumeBtn.IsEnabled = false;
                LoadBar.IsVisible = true;
                string? uid = _main.CurrentUser?.UserId;
                var (ok, err, loaded) = await _main.Cloud.FetchUnopenedInventoryBundlesDetailedAsync(
                    _main.CurrentConfig,
                    token,
                    _main.GetExcludedInventoryBundleIds(uid));
                if (token.IsCancellationRequested) return;
                if (!ok)
                {
                    StatusText.Text = $"查询库存捆绑包失败：{Batch1ImageProcessor.FormatFriendlyStoreApiError(err)}";
                    StatusText.IsVisible = true;
                    ConsumeBtn.IsEnabled = false;
                    return;
                }
                _bundles.AddRange(loaded);
                if (_bundles.Count == 0)
                {
                    _main.DialogHost?.ShowToast("当前没有可开启的库存捆绑包");
                    Close();
                    return;
                }
            }
            RenderBundles();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (CloudUnauthorizedException uex)
        {
            _main?.HandleCloudUnauthorized(uex.Message);
            Close();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"查询库存捆绑包失败：{MainViewModel.FormatFriendlyError(ex)}";
            StatusText.IsVisible = true;
            ConsumeBtn.IsEnabled = false;
        }
        finally
        {
            LoadBar.IsVisible = false;
        }
    }

    private void RenderBundles()
    {
        ListPanel.Children.Clear();
        if (_bundles.Count == 0)
        {
            ListPanel.Children.Add(new TextBlock
            {
                Text = "当前没有未开启的库存捆绑包",
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Avalonia.Thickness(0, 28, 0, 0)
            });
            ConsumeBtn.IsEnabled = false;
            return;
        }

        ConsumeBtn.IsEnabled = true;
        foreach (InventoryBundleDto b in _bundles)
        {
            var card = new Border { Classes = { "dlg-section" } };
            var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            var thumbBox = new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new Avalonia.CornerRadius(6),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.Parse("#334155")),
                Child = new TextBlock { Text = "包", FontSize = 18, FontWeight = Avalonia.Media.FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            stack.Children.Add(thumbBox);
            if (_main != null && !string.IsNullOrWhiteSpace(b.ImageUrl))
            {
                _ = LoadBundleImageAsync(thumbBox, b.ImageUrl);
            }
            var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            textCol.Children.Add(new TextBlock
            {
                Text = b.Name,
                FontWeight = FontWeight.SemiBold,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 370
            });
            textCol.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(b.Description) ? "点击「使用」立即开启礼包内容" : b.Description,
                FontSize = 11.5,
                Opacity = 0.72,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 370
            });
            stack.Children.Add(textCol);
            card.Child = stack;
            ListPanel.Children.Add(card);
        }
    }

    private async System.Threading.Tasks.Task LoadBundleImageAsync(Border box, string url)
    {
        CancellationToken token = GetLiveToken();
        try
        {
            if (_main == null || token.IsCancellationRequested) return;
            var bmp = await _main.ImageCache.GetOrFetchAsync(url, _main.CurrentConfig, 128, token);
            if (bmp != null && !token.IsCancellationRequested)
            {
                box.Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
            }
        }
        catch { /* keep text badge fallback */ }
    }

    private async void OnConsumeAllClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _bundles.Count == 0) { Close(); return; }
        CancellationToken token = GetLiveToken();
        string? consumeUserId = _main.CurrentUser?.UserId;
        ConsumeBtn.IsEnabled = false;
        LoadBar.IsVisible = true;
        var consumedIds = new List<string>();
        var unredeemableInstanceIds = new List<string>();
        var persistedIgnoreKeys = new List<string>();
        var remaining = new List<InventoryBundleDto>();
        bool hitUnauthorized = false;
        bool flushedExclusions = false;

        bool SameActiveUser() =>
            !string.IsNullOrWhiteSpace(consumeUserId) &&
            string.Equals(_main.CurrentUser?.UserId, consumeUserId, StringComparison.OrdinalIgnoreCase);

        void FlushExclusionsOnce()
        {
            if (flushedExclusions) return;
            flushedExclusions = true;
            bool allowSessionUpdate = !hitUnauthorized && SameActiveUser();
            if (allowSessionUpdate && consumedIds.Count > 0)
            {
                _main.MarkSessionConsumedInventoryBundles(consumeUserId, consumedIds);
            }
            if (persistedIgnoreKeys.Count > 0 && !string.IsNullOrWhiteSpace(consumeUserId))
            {
                _main.RecordIgnoredInventoryBundles(consumeUserId, persistedIgnoreKeys, updateSessionCache: allowSessionUpdate);
            }
        }
        try
        {
            int total = _bundles.Count;
            string lastErr = string.Empty;
            foreach (InventoryBundleDto b in _bundles)
            {
                if (token.IsCancellationRequested) return;
                var (ok, msg) = await _main.Cloud.ConsumeInventoryBundleAsync(_main.CurrentConfig, b.InventoryId, token);
                if (ok)
                {
                    consumedIds.Add(b.InventoryId);
                }
                else if (Batch1ImageProcessor.IsUnredeemableBundleTemplateError(msg))
                {
                    // Template-level broken bundle (e.g. HTTP 400 No inventoryItems created): ignore both instance & template
                    unredeemableInstanceIds.Add(b.InventoryId);
                    persistedIgnoreKeys.Add(b.InventoryId);
                    if (!string.IsNullOrWhiteSpace(b.TemplateId)) persistedIgnoreKeys.Add(b.TemplateId);
                }
                else if (Batch1ImageProcessor.IsAlreadyConsumedBundleError(msg))
                {
                    // Instance-level already consumed: ignore ONLY InventoryId so future bundles of the same template stay claimable
                    unredeemableInstanceIds.Add(b.InventoryId);
                    persistedIgnoreKeys.Add(b.InventoryId);
                }
                else
                {
                    remaining.Add(b);
                    lastErr = Batch1ImageProcessor.FormatFriendlyStoreApiError(msg);
                }
            }

            FlushExclusionsOnce();

            _bundles.Clear();
            _bundles.AddRange(remaining);
            RenderBundles();

            if (remaining.Count == 0)
            {
                string summary = (consumedIds.Count, unredeemableInstanceIds.Count) switch
                {
                    (0, > 0) => "该捆绑包为官方不可开启项目或已失效，已自动隐藏",
                    (> 0, > 0) => $"已开启 {consumedIds.Count} 个捆绑包，另有 {unredeemableInstanceIds.Count} 个不可开启项目已自动隐藏",
                    (> 0, 0) => $"已开启全部 {consumedIds.Count} 个库存捆绑包",
                    _ => "当前没有可开启的库存捆绑包"
                };
                _main.DialogHost?.ShowToast(summary);
                Close();
                return;
            }

            string hiddenPart = unredeemableInstanceIds.Count > 0
                ? $"，{unredeemableInstanceIds.Count} 个不可开启项目已自动隐藏"
                : string.Empty;
            StatusText.Text = $"已开启 {consumedIds.Count}/{total} 个{hiddenPart}，{remaining.Count} 个失败：{lastErr}";
            StatusText.IsVisible = true;
            ConsumeBtn.IsEnabled = true;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (CloudUnauthorizedException uex)
        {
            hitUnauthorized = true;
            _main.HandleCloudUnauthorized(uex.Message);
            Close();
        }
        catch (Exception ex)
        {
            // Immediately remove already-processed bundles before the exception so retrying never double-consumes them.
            if (consumedIds.Count > 0 || unredeemableInstanceIds.Count > 0)
            {
                var handled = new HashSet<string>(consumedIds, StringComparer.OrdinalIgnoreCase);
                foreach (string uidItem in unredeemableInstanceIds) handled.Add(uidItem);
                _bundles.RemoveAll(b => handled.Contains(b.InventoryId));
                RenderBundles();
            }
            StatusText.Text = $"开启中断：{MainViewModel.FormatFriendlyError(ex)}";
            StatusText.IsVisible = true;
            ConsumeBtn.IsEnabled = _bundles.Count > 0;
        }
        finally
        {
            FlushExclusionsOnce();
            LoadBar.IsVisible = false;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
