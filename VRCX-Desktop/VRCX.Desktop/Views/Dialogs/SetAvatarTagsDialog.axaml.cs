using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class SetAvatarTagsDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly Action? _onSaved;
    private readonly ObservableCollection<BatchAvatarTagItem> _items = new();
    private readonly CancellationTokenSource _cts = new();

    public SetAvatarTagsDialog() => InitializeComponent();

    public SetAvatarTagsDialog(MainViewModel? main, IDialogNavigationHost? nav, IReadOnlyList<BatchAvatarTagItem> avatars, Action? onSaved = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _onSaved = onSaved;
        foreach (var a in avatars)
        {
            _items.Add(a);
            if (_main != null && !string.IsNullOrWhiteSpace(a.ThumbnailUrl))
            {
                _main.ImageCache.LoadInto(a.ThumbnailUrl, _main.CurrentConfig, b => a.ThumbnailBitmap = b, 128, _cts.Token);
            }
        }
        AvatarGrid.ItemsSource = _items;
        UpdateSelectedCount();
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
    }

    private void UpdateSelectedCount() => CountText.Text = $"{_items.Count(x => x.IsSelected)} / {_items.Count}";

    private void OnRowCheckClick(object? sender, RoutedEventArgs e) => UpdateSelectedCount();

    private void OnToggleAllClick(object? sender, RoutedEventArgs e)
    {
        bool target = _items.Any(x => !x.IsSelected);
        foreach (var i in _items) i.IsSelected = target;
        UpdateSelectedCount();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        var targets = _items.Where(x => x.IsSelected).ToList();
        if (targets.Count == 0) { StatusText.Text = "请至少勾选一个模型"; return; }

        SaveBtn.IsEnabled = false;
        try
        {
            var cw = new List<string>();
            if (HorrorBox.IsChecked == true) cw.Add("content_horror");
            if (GoreBox.IsChecked == true) cw.Add("content_gore");
            if (ViolenceBox.IsChecked == true) cw.Add("content_violence");
            if (AdultBox.IsChecked == true) cw.Add("content_adult");
            if (SuggestiveBox.IsChecked == true) cw.Add("content_sex");
            var customList = (CustomContentBox.Text ?? string.Empty)
                .Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (string c in customList)
            {
                if (c.StartsWith("content_", StringComparison.OrdinalIgnoreCase))
                {
                    cw.Add(c);
                }
            }

            int updated = 0;
            foreach (var av in targets)
            {
                var baseTags = av.ExistingTags;
                if (baseTags.Count == 0)
                {
                    var (fullOk, _, fullPayload) = await _main.Cloud.FetchAvatarFullAsync(_main.CurrentConfig, av.AvatarId, _cts.Token);
                    if (fullOk && fullPayload != null && fullPayload.Tags.Count > 0)
                    {
                        baseTags = fullPayload.Tags;
                    }
                }
                var merged = BuildMergedAvatarTags(baseTags, cw);
                var (ok, _) = await _main.Cloud.SaveAvatarDetailsAsync(_main.CurrentConfig, av.AvatarId, new { tags = merged }, _cts.Token);
                if (ok) updated++;
                foreach (string c in customList)
                {
                    if (!c.StartsWith("content_", StringComparison.OrdinalIgnoreCase))
                    {
                        await _main.Cloud.SetCloudAvatarTagAsync(_main.CurrentConfig, av.AvatarId, c, true, _cts.Token);
                    }
                }
            }
            _nav?.ShowToast($"已完成 {updated}/{targets.Count} 个模型的标签更新");
            _onSaved?.Invoke();
            Close();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SaveBtn.IsEnabled = true; }
    }

    public static List<string> BuildMergedAvatarTags(IReadOnlyList<string> baseTags, IReadOnlyList<string> selectedContentTags) =>
        Batch1ImageProcessor.BuildMergedAvatarTags(baseTags, selectedContentTags);
}
