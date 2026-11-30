using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class ChooseFavoriteGroupDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly string _kind = "friend";
    private readonly string _targetId = string.Empty;
    private readonly Action<bool>? _onChanged;
    private readonly CancellationTokenSource _cts = new();

    public ChooseFavoriteGroupDialog() => InitializeComponent();

    public ChooseFavoriteGroupDialog(
        MainViewModel? main,
        string kind,
        string targetId,
        string displayName,
        Action<bool>? onChanged = null)
    {
        InitializeComponent();
        _main = main;
        _kind = kind;
        _targetId = targetId;
        _onChanged = onChanged;
        TitleBar.SubtitleText = displayName;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
        RenderLocalGroups();
        Opened += OnDialogOpened;
    }

    private static string FormatLocalButtonText(FavoriteGroupChoiceItem grp) =>
        (grp.IsChecked ? $"✓ {grp.DisplayName}" : grp.DisplayName) + (grp.CurrentCount > 0 ? $" ({grp.CurrentCount})" : string.Empty);

    private void RenderLocalGroups()
    {
        LocalGroupsPanel.Children.Clear();
        List<FavoriteGroupChoiceItem> locals = _main != null
            ? _main.GetLocalFavoriteGroupsForTarget(_kind, _targetId)
            : new List<FavoriteGroupChoiceItem>
            {
                new()
                {
                    GroupKey = _kind switch { "world" => "常用世界", "avatar" => "常用模型", _ => "常用好友" },
                    DisplayName = _kind switch { "world" => "常用世界", "avatar" => "常用模型", _ => "常用好友" },
                    IsLocal = true
                }
            };
        foreach (FavoriteGroupChoiceItem g in locals)
        {
            var btn = new Button
            {
                Classes = { "pill-btn" },
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                Content = FormatLocalButtonText(g),
                Tag = g
            };
            btn.Click += OnLocalGroupClick;
            LocalGroupsPanel.Children.Add(btn);
        }
    }

    private async void OnDialogOpened(object? sender, EventArgs e)
    {
        if (_main == null) return;
        StatusText.Text = "正在拉取在线收藏分组...";
        try
        {
            var (ok, msg, online) = await _main.Cloud.FetchOnlineFavoriteGroupsAsync(
                _main.CurrentConfig,
                _kind,
                _targetId,
                _cts.Token);
            if (_cts.IsCancellationRequested) return;
            OnlineGroupsPanel.Children.Clear();
            if (!ok && online.Count == 0)
            {
                StatusText.Text = string.IsNullOrWhiteSpace(msg) ? "拉取在线收藏分组失败" : msg;
                return;
            }
            if (online.Count == 0)
            {
                string defaultKey = _kind switch { "world" => "worlds1", "avatar" => "avatars1", _ => "group_0" };
                online = new List<FavoriteGroupChoiceItem>
                {
                    new() { GroupKey = defaultKey, DisplayName = "默认收藏分组 1", IsLocal = false, MaxCount = _kind == "avatar" ? 50 : (_kind == "friend" ? 150 : 100) }
                };
            }
            foreach (FavoriteGroupChoiceItem g in online)
            {
                var btn = new Button
                {
                    Classes = { "pill-btn" },
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    Content = FormatOnlineButtonText(g),
                    Tag = g
                };
                btn.Click += OnOnlineGroupClick;
                OnlineGroupsPanel.Children.Add(btn);
            }
            StatusText.Text = string.Empty;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private static string FormatOnlineButtonText(FavoriteGroupChoiceItem grp) =>
        grp.IsChecked ? $"✓ {grp.DisplayWithQuota}" : grp.DisplayWithQuota;

    private async void OnOnlineGroupClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || sender is not Button b || b.Tag is not FavoriteGroupChoiceItem grp) return;
        b.IsEnabled = false;
        try
        {
            string itemName = string.IsNullOrWhiteSpace(TitleBar.SubtitleText) ? _targetId : TitleBar.SubtitleText;
            if (grp.IsChecked && !string.IsNullOrWhiteSpace(grp.FavoriteRecordId))
            {
                string removedFavId = grp.FavoriteRecordId;
                bool delOk = await _main.Cloud.DeleteFavoriteAsync(_main.CurrentConfig, removedFavId, _cts.Token);
                if (delOk)
                {
                    grp.IsChecked = false;
                    grp.FavoriteRecordId = string.Empty;
                    grp.CurrentCount = Math.Max(0, grp.CurrentCount - 1);
                    b.Content = FormatOnlineButtonText(grp);
                    _main.SyncOnlineFavoriteMutation(_kind, _targetId, itemName, grp.GroupKey, removedFavId, added: false);
                    StatusText.Text = $"已从在线分组移除：{grp.DisplayName}";
                    _onChanged?.Invoke(false);
                }
                else
                {
                    StatusText.Text = "从在线分组移除失败，请重试";
                }
            }
            else
            {
                string effectiveKind = !string.IsNullOrWhiteSpace(grp.RawType) ? grp.RawType : _kind;
                var (ok, msg, favId) = await _main.Cloud.AddOnlineFavoriteAsync(_main.CurrentConfig, effectiveKind, _targetId, grp.GroupKey, _cts.Token);
                StatusText.Text = msg;
                if (ok)
                {
                    grp.IsChecked = true;
                    grp.FavoriteRecordId = favId;
                    grp.CurrentCount++;
                    b.Content = FormatOnlineButtonText(grp);
                    _main.SyncOnlineFavoriteMutation(_kind, _targetId, itemName, grp.GroupKey, favId, added: true);
                    _onChanged?.Invoke(true);
                }
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { b.IsEnabled = true; }
    }

    private async void OnLocalGroupClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || sender is not Button b || b.Tag is not FavoriteGroupChoiceItem grp) return;
        b.IsEnabled = false;
        try
        {
            bool nextChecked = !grp.IsChecked;
            string itemName = string.IsNullOrWhiteSpace(TitleBar.SubtitleText) ? _targetId : TitleBar.SubtitleText;
            _main.UpdateLocalFavoriteBucketItem(_kind, _targetId, itemName, grp.GroupKey, nextChecked);
            grp.IsChecked = nextChecked;
            grp.CurrentCount = Math.Max(0, grp.CurrentCount + (nextChecked ? 1 : -1));
            b.Content = FormatLocalButtonText(grp);

            if (_main.CurrentConfig.IsConfigured)
            {
                var (ok, msg) = await _main.Cloud.ToggleLocalFavoriteAsync(_main.CurrentConfig, _kind, _targetId, grp.GroupKey, nextChecked, _cts.Token);
                StatusText.Text = ok ? msg : $"已更新本地收藏夹（云端暂未同步：{msg}）";
            }
            else
            {
                StatusText.Text = nextChecked ? $"已添加到本地分组「{grp.DisplayName}」" : $"已从本地分组「{grp.DisplayName}」移除";
            }
            _onChanged?.Invoke(nextChecked);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { b.IsEnabled = true; }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
