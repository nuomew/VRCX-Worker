using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class GroupEditDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly GroupDetailPayload? _existing;
    private readonly Action? _onSaved;
    private readonly CancellationTokenSource _cts = new();
    private string? _iconId;
    private string? _bannerId;
    private bool _iconChanged;
    private bool _bannerChanged;

    public GroupEditDialog() => InitializeComponent();

    public GroupEditDialog(MainViewModel? main, IDialogNavigationHost? nav, GroupDetailPayload? existing, Action? onSaved = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _existing = existing;
        _onSaved = onSaved;
        TitleBar.TitleText = existing == null ? "创建新群组" : $"编辑群组 — {existing.Name}";
        bool isCreate = existing == null;
        CreateOnlyRow.IsVisible = isCreate;
        RulesBox.IsEnabled = !isCreate;
        LanguagesBox.IsEnabled = !isCreate;
        if (existing != null)
        {
            NameBox.Text = existing.Name;
            ShortCodeBox.Text = existing.ShortCode;
            DescBox.Text = existing.Description;
            RulesBox.Text = existing.Rules;
            LanguagesBox.Text = string.Join(", ", existing.Languages);
            JoinStateCombo.SelectedIndex = existing.JoinState switch { "request" => 1, "invite" => 2, "closed" => 3, _ => 0 };
        }
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
    }

    private async void OnPickIconClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            var (ok, fid, _) = await _nav.OpenGallerySelectAsync(_existing?.GroupId);
            if (ok) { _iconId = fid; _iconChanged = true; ImageNoteText.Text = string.IsNullOrEmpty(fid) ? "已清除图标选择" : $"已选新图标：{fid}"; }
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnPickBannerClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            var (ok, fid, _) = await _nav.OpenGallerySelectAsync(_existing?.GroupId);
            if (ok) { _bannerId = fid; _bannerChanged = true; ImageNoteText.Text = string.IsNullOrEmpty(fid) ? "已清除横幅选择" : $"已选新横幅：{fid}"; }
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        string name = (NameBox.Text ?? string.Empty).Trim();
        string shortCode = (ShortCodeBox.Text ?? string.Empty).Trim().ToUpperInvariant();
        bool validShortCode = shortCode.Length is >= 3 and <= 6;
        if (validShortCode)
        {
            foreach (char ch in shortCode)
            {
                if (!char.IsAsciiLetterOrDigit(ch)) { validShortCode = false; break; }
            }
        }
        if (name.Length < 3 || !validShortCode)
        {
            StatusText.Text = "群组名称不少于 3 字，且短代码须为 3~6 位英文字母或数字";
            return;
        }
        SaveBtn.IsEnabled = false;
        StatusText.Text = string.Empty;
        try
        {
            var body = new Dictionary<string, object?>
            {
                ["name"] = name,
                ["shortCode"] = shortCode,
                ["description"] = (DescBox.Text ?? string.Empty).Trim(),
                ["joinState"] = (JoinStateCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "open"
            };
            if (_existing == null)
            {
                body["roleTemplate"] = (RoleTemplateCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "default";
                body["privacy"] = (PrivacyCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "default";
            }
            else
            {
                body["rules"] = (RulesBox.Text ?? string.Empty).Trim();
                body["languages"] = (LanguagesBox.Text ?? string.Empty).Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
            if (_iconChanged)
                body["iconId"] = string.IsNullOrWhiteSpace(_iconId) ? null : _iconId;
            if (_bannerChanged)
                body["bannerId"] = string.IsNullOrWhiteSpace(_bannerId) ? null : _bannerId;
            var (ok, msg) = await _main.Cloud.SaveGroupMetadataAsync(_main.CurrentConfig, _existing?.GroupId, body, _cts.Token);
            if (ok) { _nav?.ShowToast(msg); _onSaved?.Invoke(); Close(); }
            else StatusText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SaveBtn.IsEnabled = true; }
    }
}
