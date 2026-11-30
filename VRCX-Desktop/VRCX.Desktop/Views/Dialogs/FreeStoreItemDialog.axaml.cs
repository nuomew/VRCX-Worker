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
    private readonly CancellationTokenSource _cts = new();
    public bool DoNotShowAgain => DontShowBox.IsChecked == true;

    public FreeStoreItemDialog() => InitializeComponent();

    public FreeStoreItemDialog(MainViewModel? main, IReadOnlyList<StoreFreeItemDto>? initialItems = null)
    {
        InitializeComponent();
        _main = main;
        if (initialItems != null) _items.AddRange(initialItems);
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        Opened += OnDialogOpened;
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        try
        {
            if (_items.Count == 0 && _main != null)
            {
                LoadBar.IsVisible = true;
                var loaded = await _main.Cloud.FetchFreeStoreItemsAsync(
                    _main.CurrentConfig,
                    isVrcPlusSupporter: _main.CurrentUser?.IsVrcPlusSupporter == true,
                    ct: _cts.Token);
                if (_cts.IsCancellationRequested) return;
                _items.AddRange(loaded);
            }
            RenderItems();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            StatusText.Text = $"获取免费商店物品失败：{MainViewModel.FormatFriendlyError(ex)}";
            StatusText.IsVisible = true;
        }
        finally
        {
            LoadBar.IsVisible = false;
        }
    }

    private void RenderItems()
    {
        ListPanel.Children.Clear();
        if (_items.Count == 0)
        {
            ListPanel.Children.Add(new TextBlock
            {
                Text = "当前暂无可领取的限时免费商店物品",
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
            textCol.Children.Add(new TextBlock { Text = item.DisplayName, FontWeight = FontWeight.SemiBold, FontSize = 13 });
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
        try
        {
            if (_main == null || _cts.IsCancellationRequested) return;
            var bmp = await _main.ImageCache.GetOrFetchAsync(url, _main.CurrentConfig, 128, _cts.Token);
            if (bmp != null && !_cts.IsCancellationRequested)
            {
                box.Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
            }
        }
        catch { /* keep text badge fallback */ }
    }

    private async void OnClaimAllClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _items.Count == 0) { Close(); return; }
        ClaimAllBtn.IsEnabled = false;
        LoadBar.IsVisible = true;
        try
        {
            int total = _items.Count;
            var remaining = new List<StoreFreeItemDto>();
            string lastErr = string.Empty;
            foreach (StoreFreeItemDto item in _items)
            {
                if (_cts.IsCancellationRequested) return;
                var (ok, msg) = await _main.Cloud.ClaimFreeStoreItemAsync(_main.CurrentConfig, item.ListingId, _cts.Token);
                if (!ok)
                {
                    remaining.Add(item);
                    lastErr = msg;
                }
            }
            int claimed = total - remaining.Count;
            _items.Clear();
            _items.AddRange(remaining);
            RenderItems();
            StatusText.Text = remaining.Count == 0
                ? $"已成功领取全部 {claimed} 件免费物品"
                : $"已领取 {claimed}/{total} 件，{remaining.Count} 件失败：{lastErr}";
            StatusText.IsVisible = true;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            StatusText.Text = $"领取失败：{MainViewModel.FormatFriendlyError(ex)}";
            StatusText.IsVisible = true;
            ClaimAllBtn.IsEnabled = _items.Count > 0;
        }
        finally
        {
            LoadBar.IsVisible = false;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
