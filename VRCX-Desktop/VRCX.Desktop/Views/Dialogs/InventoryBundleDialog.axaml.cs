using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class InventoryBundleDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly List<InventoryBundleDto> _bundles = new();
    private readonly CancellationTokenSource _cts = new();
    public bool DoNotShowAgain => DontShowBox.IsChecked == true;

    public InventoryBundleDialog() => InitializeComponent();

    public InventoryBundleDialog(MainViewModel? main, IReadOnlyList<InventoryBundleDto>? initialBundles = null)
    {
        InitializeComponent();
        _main = main;
        if (initialBundles != null) _bundles.AddRange(initialBundles);
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        Opened += OnDialogOpened;
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        try
        {
            if (_bundles.Count == 0 && _main != null)
            {
                LoadBar.IsVisible = true;
                var loaded = await _main.Cloud.FetchUnopenedInventoryBundlesAsync(_main.CurrentConfig, _cts.Token);
                if (_cts.IsCancellationRequested) return;
                _bundles.AddRange(loaded);
            }
            RenderBundles();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            StatusText.Text = $"查询库存捆绑包失败：{MainViewModel.FormatFriendlyError(ex)}";
            StatusText.IsVisible = true;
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
            stack.Children.Add(new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new Avalonia.CornerRadius(6),
                Background = new SolidColorBrush(Color.Parse("#334155")),
                Child = new TextBlock { Text = "包", FontSize = 18, FontWeight = Avalonia.Media.FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
            var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            textCol.Children.Add(new TextBlock { Text = b.Name, FontWeight = FontWeight.SemiBold, FontSize = 13 });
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

    private async void OnConsumeAllClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _bundles.Count == 0) { Close(); return; }
        ConsumeBtn.IsEnabled = false;
        LoadBar.IsVisible = true;
        try
        {
            int total = _bundles.Count;
            var remaining = new List<InventoryBundleDto>();
            string lastErr = string.Empty;
            foreach (InventoryBundleDto b in _bundles)
            {
                if (_cts.IsCancellationRequested) return;
                var (ok, msg) = await _main.Cloud.ConsumeInventoryBundleAsync(_main.CurrentConfig, b.InventoryId, _cts.Token);
                if (!ok)
                {
                    remaining.Add(b);
                    lastErr = msg;
                }
            }
            int done = total - remaining.Count;
            _bundles.Clear();
            _bundles.AddRange(remaining);
            RenderBundles();
            StatusText.Text = remaining.Count == 0
                ? $"已开启全部 {done} 个库存捆绑包"
                : $"已开启 {done}/{total} 个，{remaining.Count} 个失败：{lastErr}";
            StatusText.IsVisible = true;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            StatusText.Text = $"开启失败：{MainViewModel.FormatFriendlyError(ex)}";
            StatusText.IsVisible = true;
            ConsumeBtn.IsEnabled = _bundles.Count > 0;
        }
        finally
        {
            LoadBar.IsVisible = false;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
