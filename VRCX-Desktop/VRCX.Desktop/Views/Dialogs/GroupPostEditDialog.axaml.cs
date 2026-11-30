using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class GroupPostEditDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly string _groupId = string.Empty;
    private readonly GroupPostEntry? _existing;
    private readonly Action? _onSaved;
    private readonly List<(string RoleId, CheckBox Box)> _roleChecks = new();
    private readonly CancellationTokenSource _cts = new();
    private string? _imageId;
    private bool _imageChanged;

    public GroupPostEditDialog() => InitializeComponent();

    public GroupPostEditDialog(
        MainViewModel? main,
        IDialogNavigationHost? nav,
        string groupId,
        IReadOnlyList<GroupRoleEntry> roles,
        GroupPostEntry? existing,
        Action? onSaved = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _groupId = groupId;
        _existing = existing;
        _onSaved = onSaved;
        TitleBar.TitleText = existing == null ? "发布新群组帖子" : "编辑群组帖子";
        if (existing != null)
        {
            TitleBox.Text = existing.Title;
            BodyBox.Text = existing.Text;
            _imageId = existing.ImageId;
            if (!string.IsNullOrWhiteSpace(_imageId))
            {
                ImageStatusText.Text = $"当前配图：{_imageId}";
            }
        }
        foreach (GroupRoleEntry r in roles)
        {
            var cb = new CheckBox
            {
                Content = r.Name,
                Margin = new Avalonia.Thickness(0, 0, 14, 6),
                IsChecked = existing != null && existing.RoleIds.Contains(r.RoleId, StringComparer.OrdinalIgnoreCase)
            };
            _roleChecks.Add((r.RoleId, cb));
            RolesPanel.Children.Add(cb);
        }
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
    }

    private async void OnPickImageClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            var (ok, fid, _) = await _nav.OpenGallerySelectAsync(_groupId);
            if (ok)
            {
                _imageId = fid;
                _imageChanged = true;
                ImageStatusText.Text = string.IsNullOrWhiteSpace(fid) ? "已清除配图" : $"已选配图：{fid}";
            }
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        string title = (TitleBox.Text ?? string.Empty).Trim();
        string text = (BodyBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(text))
        {
            StatusText.Text = "帖子标题和正文均不能为空";
            return;
        }
        SaveBtn.IsEnabled = false;
        StatusText.Text = string.Empty;
        try
        {
            var roleIds = _roleChecks.Where(x => x.Box.IsChecked == true).Select(x => x.RoleId).ToList();
            var body = new Dictionary<string, object?>
            {
                ["title"] = title,
                ["text"] = text,
                ["sendNotification"] = NotifyBox.IsChecked == true,
                ["visibility"] = roleIds.Count > 0 ? "group" : "public",
                ["roleIds"] = roleIds
            };
            if (_imageChanged)
                body["imageId"] = string.IsNullOrWhiteSpace(_imageId) ? null : _imageId;
            else if (!string.IsNullOrWhiteSpace(_imageId))
                body["imageId"] = _imageId;
            var (ok, msg) = await _main.Cloud.SaveGroupPostAsync(_main.CurrentConfig, _groupId, _existing?.PostId, body, _cts.Token);
            if (ok) { _nav?.ShowToast(msg); _onSaved?.Invoke(); Close(); }
            else StatusText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SaveBtn.IsEnabled = true; }
    }
}
