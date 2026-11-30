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

public sealed partial class FreeStoreItemDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly List<StoreFreeItemDto> _items = new();
    private readonly object _ctsLock = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;
    public bool DoNotShowAgain => DontShowBox.IsChecked == true;

    public FreeStoreItemDialog() => InitializeComponent();

    public FreeStoreItemDialog(MainViewModel? main, IReadOnlyList<StoreFreeItemDto>? initialItems = null)
    {
        InitializeComponent();
        _main = main;
        if (initialItems != null) _items.AddRange(initialItems);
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
        if (_items.Count > 0 || _main == null)
        {
            RenderItems();
            return;
        }
        await LoadItemsAsync();
    }

    private async System.Threading.Tasks.Task LoadItemsAsync()
    {
        if (_main == null) return;
        CancellationToken token = GetLiveToken();
        ClaimAllBtn.IsEnabled = false;
        LoadBar.IsVisible = true;
        StatusText.IsVisible = false;
        ListPanel.Children.Clear();
        ListPanel.Children.Add(new TextBlock
        {
            Text = "正在核实已购记录并检查免费商店物品…",
            FontSize = 12.5,
            Opacity = 0.78,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Avalonia.Thickness(0, 32, 0, 0)
        });
        try
        {
            string? uid = _main.CurrentUser?.UserId;
            var (verified, err, loaded, _) = await _main.Cloud.FetchFreeStoreItemsDetailedAsync(
                _main.CurrentConfig,
                uid,
                isVrcPlusSupporter: _main.CurrentUser?.IsVrcPlusSupporter == true,
                ignoredListingIds: _main.GetExcludedFreeStoreListingIds(uid),
                ignoredResolver: _main.GetExcludedFreeStoreListingIds,
                ct: token);
            if (token.IsCancellationRequested) return;
            if (!verified)
            {
                string friendly = Batch1ImageProcessor.FormatFriendlyStoreApiError(err);
                RenderErrorState($"无法核实已购物品记录，已暂停显示免费商店物品：{friendly}");
                return;
            }
            _items.Clear();
            _items.AddRange(loaded);
            if (_items.Count == 0)
            {
                _main.DialogHost?.ShowToast("所有免费商店物品均已领取，当前无可领取项目");
                Close();
                return;
            }
            RenderItems();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (CloudUnauthorizedException uex)
        {
            _main.HandleCloudUnauthorized(uex.Message);
            Close();
        }
        catch (Exception ex)
        {
            RenderErrorState($"获取免费商店物品失败：{MainViewModel.FormatFriendlyError(ex)}");
        }
        finally
        {
            LoadBar.IsVisible = false;
        }
    }

    private void RenderErrorState(string errorMessage)
    {
        ListPanel.Children.Clear();
        ClaimAllBtn.IsEnabled = false;
        var container = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Avalonia.Thickness(12, 28, 12, 0)
        };
        container.Children.Add(new TextBlock
        {
            Text = errorMessage,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 420
        });
        var retryBtn = new Button
        {
            Content = "重新检查",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        retryBtn.Classes.Add("pill-btn");
        retryBtn.Click += OnRetryLoadClick;
        container.Children.Add(retryBtn);
        ListPanel.Children.Add(container);
        StatusText.Text = errorMessage;
        StatusText.IsVisible = true;
    }

    private async void OnRetryLoadClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await LoadItemsAsync();
        }
        catch { /* handled inside LoadItemsAsync */ }
    }

    private void RenderItems()
    {
        ListPanel.Children.Clear();
        if (_items.Count == 0)
        {
            ListPanel.Children.Add(new TextBlock
            {
                Text = "所有免费商店物品均已领取",
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Avalonia.Thickness(0, 28, 0, 0)
            });
            ClaimAllBtn.IsEnabled = false;
            return;
        }

        ClaimAllBtn.IsEnabled = true;
        foreach (StoreFreeItemDto item in _items)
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
                Child = new TextBlock { Text = "礼", FontSize = 18, FontWeight = Avalonia.Media.FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            stack.Children.Add(thumbBox);
            if (_main != null && !string.IsNullOrWhiteSpace(item.ImageUrl))
            {
                _ = LoadItemImageAsync(thumbBox, item.ImageUrl);
            }
            var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            textCol.Children.Add(new TextBlock
            {
                Text = item.DisplayName,
                FontWeight = FontWeight.SemiBold,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 370
            });
            textCol.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(item.Description) ? "限时免费领取" : item.Description,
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

    private async System.Threading.Tasks.Task LoadItemImageAsync(Border box, string url)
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

    private async void OnClaimAllClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _items.Count == 0) { Close(); return; }
        CancellationToken token = GetLiveToken();
        string? claimUserId = _main.CurrentUser?.UserId;
        ClaimAllBtn.IsEnabled = false;
        LoadBar.IsVisible = true;
        var claimedIds = new List<string>();
        var alreadyOwnedIds = new List<string>();
        bool hitUnauthorized = false;
        bool cacheFlushed = false;

        void FlushCapturedOutcomes()
        {
            if (cacheFlushed) return;
            cacheFlushed = true;
            if (!hitUnauthorized && claimedIds.Count > 0 &&
                !string.IsNullOrWhiteSpace(claimUserId) &&
                string.Equals(_main.CurrentUser?.UserId, claimUserId, StringComparison.OrdinalIgnoreCase))
            {
                _main.MarkSessionClaimedFreeStoreListings(claimUserId, claimedIds);
            }
            if (alreadyOwnedIds.Count > 0 && !string.IsNullOrWhiteSpace(claimUserId))
            {
                bool allowSessionUpdate = !hitUnauthorized &&
                    string.Equals(_main.CurrentUser?.UserId, claimUserId, StringComparison.OrdinalIgnoreCase);
                _main.RecordIgnoredFreeStoreListings(claimUserId, alreadyOwnedIds, updateSessionCache: allowSessionUpdate);
            }
        }

        try
        {
            var remaining = new List<StoreFreeItemDto>();
            string lastErr = string.Empty;
            foreach (StoreFreeItemDto item in _items)
            {
                if (token.IsCancellationRequested) return;
                var (ok, msg) = await _main.Cloud.ClaimFreeStoreItemAsync(_main.CurrentConfig, item.ListingId, token);
                if (ok)
                {
                    claimedIds.Add(item.ListingId);
                }
                else if (Batch1ImageProcessor.IsAlreadyOwnedStoreError(msg))
                {
                    alreadyOwnedIds.Add(item.ListingId);
                }
                else
                {
                    remaining.Add(item);
                    lastErr = Batch1ImageProcessor.FormatFriendlyStoreApiError(msg);
                }
            }

            FlushCapturedOutcomes();
            _items.Clear();
            _items.AddRange(remaining);
            if (remaining.Count == 0)
            {
                string summary = (claimedIds.Count, alreadyOwnedIds.Count) switch
                {
                    (> 0, > 0) => $"已领取 {claimedIds.Count} 件免费物品，另有 {alreadyOwnedIds.Count} 件此前已领取已自动隐藏",
                    (> 0, 0) => $"已成功领取全部 {claimedIds.Count} 件免费商店物品",
                    (0, > 0) => $"列表中的 {alreadyOwnedIds.Count} 件免费商店物品此前均已领取，已自动隐藏",
                    _ => "当前无可领取的免费商店物品"
                };
                _main.DialogHost?.ShowToast(summary);
                Close();
                return;
            }

            RenderItems();
            string ownedPart = alreadyOwnedIds.Count > 0 ? $"，{alreadyOwnedIds.Count} 件已领取已自动隐藏" : string.Empty;
            StatusText.Text = $"已领取 {claimedIds.Count} 件{ownedPart}，{remaining.Count} 件失败：{lastErr}";
            StatusText.IsVisible = true;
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
            // Immediately remove items already claimed or confirmed owned before the exception so retrying never re-submits them.
            if (claimedIds.Count > 0 || alreadyOwnedIds.Count > 0)
            {
                var handled = new HashSet<string>(claimedIds, StringComparer.OrdinalIgnoreCase);
                foreach (string ownedId in alreadyOwnedIds) handled.Add(ownedId);
                _items.RemoveAll(it => handled.Contains(it.ListingId));
                RenderItems();
            }
            StatusText.Text = $"领取中断：{MainViewModel.FormatFriendlyError(ex)}";
            StatusText.IsVisible = true;
            ClaimAllBtn.IsEnabled = _items.Count > 0;
        }
        finally
        {
            FlushCapturedOutcomes();
            LoadBar.IsVisible = false;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
