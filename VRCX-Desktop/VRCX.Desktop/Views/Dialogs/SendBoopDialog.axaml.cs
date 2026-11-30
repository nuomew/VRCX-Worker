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

public sealed partial class SendBoopDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly string _userId = string.Empty;
    private readonly CancellationTokenSource _cts = new();
    private string _selectedEmojiId = string.Empty;
    private string _selectedEmojiLabel = string.Empty;

    public SendBoopDialog() => InitializeComponent();

    public SendBoopDialog(MainViewModel? main, IDialogNavigationHost? nav, string userId, string displayName)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _userId = userId;
        TitleBar.SubtitleText = displayName;
        DefaultEmojiCombo.SelectedIndex = 0;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        RenderEmojiGrid(Array.Empty<VrchatGalleryFileItem>());
        Opened += OnDialogOpened;
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        if (_main == null || !_main.CurrentConfig.IsConfigured) return;
        try
        {
            var customEmojis = await _main.Cloud.FetchVrchatGalleryFilesAsync(_main.CurrentConfig, "emojis", _cts.Token);
            if (_cts.IsCancellationRequested) return;
            if (customEmojis.Count > 0)
            {
                RenderEmojiGrid(customEmojis);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch { /* Fallback gracefully to official default_* tiles */ }
    }

    private void RenderEmojiGrid(IReadOnlyList<VrchatGalleryFileItem> customEmojis)
    {
        EmojiGrid.Children.Clear();
        foreach (var ce in customEmojis)
        {
            if (string.IsNullOrWhiteSpace(ce.Id)) continue;
            string label = string.IsNullOrWhiteSpace(ce.Name) ? ce.Id : ce.Name;
            AddEmojiTile(ce.Id, "自", label, isCustom: true, imageUrl: ce.ImageUrl);
        }

        // Official VRChat photon default_* IDs (aligned with src/shared/constants/photon.js)
        var defaults = new[]
        {
            ("default_hand_wave", "挥", "挥手"),
            ("default_heart", "♥", "爱心"),
            ("default_thumbs_up", "赞", "点赞"),
            ("default_laugh", "笑", "大笑"),
            ("default_in_love", "爱", "倾心"),
            ("default_fire", "火", "热火"),
            ("default_confetti", "★", "彩纸"),
            ("default_music_note", "音", "音符")
        };
        foreach (var (id, glyph, label) in defaults)
        {
            AddEmojiTile(id, glyph, label, isCustom: false, imageUrl: null);
        }
    }

    private void AddEmojiTile(string id, string glyph, string label, bool isCustom, string? imageUrl)
    {
        var visualBox = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new TextBlock { Text = glyph, FontSize = 20, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = label, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 92 }
            }
        };
        var btn = new Button
        {
            Classes = { "pill-btn" },
            Margin = new Avalonia.Thickness(0, 0, 8, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Tag = (id, label),
            Content = visualBox
        };
        btn.Click += OnTileClick;
        EmojiGrid.Children.Add(btn);

        if (isCustom && !string.IsNullOrWhiteSpace(imageUrl) && _main != null)
        {
            _ = LoadTileBitmapAsync(visualBox, imageUrl);
        }
    }

    private async System.Threading.Tasks.Task LoadTileBitmapAsync(StackPanel panel, string url)
    {
        try
        {
            if (_main == null || _cts.IsCancellationRequested) return;
            var bmp = await _main.ImageCache.GetOrFetchAsync(url, _main.CurrentConfig, 64, _cts.Token);
            if (bmp != null && !_cts.IsCancellationRequested && panel.Children.Count > 0)
            {
                panel.Children[0] = new Image { Source = bmp, Width = 28, Height = 28, Stretch = Stretch.Uniform };
            }
        }
        catch { /* keep text glyph fallback */ }
    }

    private void OnTileClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not ValueTuple<string, string> pair) return;
        _selectedEmojiId = pair.Item1;
        _selectedEmojiLabel = pair.Item2;
        StatusText.Text = $"已选中表情：{_selectedEmojiLabel}";
    }

    private async void OnManageEmojisClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_main != null)
            {
                _main.ActiveNavKey = "gallery_tools";
                await _main.OpenToolByKeyAsync("gallery");
                await _main.SetGallerySubTabAsync("emojis");
            }
            if (Owner is MainDialogWindow mdw && mdw.IsVisible) mdw.Close();
            Close();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSendClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        SendBtn.IsEnabled = false;
        try
        {
            string? eid = !string.IsNullOrWhiteSpace(_selectedEmojiId)
                ? _selectedEmojiId
                : (DefaultEmojiCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var (ok, msg) = await _main.Cloud.SendBoopAsync(_main.CurrentConfig, _userId, string.IsNullOrWhiteSpace(eid) ? null : eid, _cts.Token);
            _nav?.ShowToast(msg, !ok);
            if (ok) Close();
            else StatusText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SendBtn.IsEnabled = true; }
    }
}
