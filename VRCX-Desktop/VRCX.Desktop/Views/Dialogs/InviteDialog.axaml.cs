using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class InviteDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly DialogNavigationStack? _stack;
    private readonly string _location;
    private readonly string _worldName;
    private readonly List<(string UserId, string DisplayName)> _recipients = new();
    private readonly CancellationTokenSource _cts = new();
    private IDisposable? _cascadeReg;

    public InviteDialog()
    {
        InitializeComponent();
        _location = string.Empty;
        _worldName = string.Empty;
    }

    public InviteDialog(
        MainViewModel? main,
        IDialogNavigationHost? nav,
        DialogNavigationStack? stack,
        string location,
        string worldName,
        IReadOnlyList<(string UserId, string DisplayName)>? preset = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _stack = stack;
        _location = location;
        _worldName = worldName;
        LocationSummaryText.Text = $"地点：{worldName} ({location})";
        if (preset != null)
        {
            foreach (var p in preset) AddRecipient(p.UserId, p.DisplayName);
        }
        DialogWindowHelper.ConfigureModalWindow(this, main);
        _cascadeReg = _stack?.RegisterCascadeMember("invite-flow", () => Dispatcher.UIThread.Post(() => { if (IsVisible) Close(); }));
        Closed += (_, _) =>
        {
            _cascadeReg?.Dispose();
            _cascadeReg = null;
            try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ }
        };
        RenderChips();
    }

    private void AddRecipient(string userId, string displayName)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        if (_recipients.Any(r => string.Equals(r.UserId, userId, StringComparison.OrdinalIgnoreCase))) return;
        _recipients.Add((userId, string.IsNullOrWhiteSpace(displayName) ? userId : displayName));
    }

    private void RenderChips()
    {
        SelectedChipsPanel.Children.Clear();
        if (_recipients.Count == 0)
        {
            SelectedChipsPanel.Children.Add(new TextBlock { Text = "尚未选择受邀人，可点击上方按钮快速添加。", FontSize = 12, Opacity = 0.65 });
            return;
        }
        foreach (var r in _recipients.ToList())
        {
            var btn = new Button
            {
                Classes = { "pill-btn" },
                Margin = new Avalonia.Thickness(0, 0, 6, 6),
                MinHeight = 26,
                Padding = new Avalonia.Thickness(9, 3),
                Content = $"{r.DisplayName} ✕",
                Tag = r.UserId
            };
            btn.Click += (_, _) =>
            {
                _recipients.RemoveAll(x => string.Equals(x.UserId, r.UserId, StringComparison.OrdinalIgnoreCase));
                RenderChips();
            };
            SelectedChipsPanel.Children.Add(btn);
        }
    }

    private void OnAddSelfClick(object? sender, RoutedEventArgs e)
    {
        if (_main?.CurrentUser != null)
        {
            AddRecipient(_main.CurrentUser.UserId, _main.CurrentUser.DisplayName + " (自己)");
            RenderChips();
        }
    }

    private void OnAddInRoomFriendsClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) return;
        foreach (FriendItem f in _main.AllFriends.Where(x => string.Equals(x.Location, _location, StringComparison.OrdinalIgnoreCase)))
        {
            AddRecipient(f.UserId, f.DisplayName);
        }
        RenderChips();
    }

    private void OnAddOnlineFriendsClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) return;
        foreach (FriendItem f in _main.AllFriends.Where(x => x.IsOnline).Take(12))
        {
            AddRecipient(f.UserId, f.DisplayName);
        }
        RenderChips();
    }

    private void OnAddFavoriteFriendsClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) return;
        foreach (FriendItem f in _main.AllFriends.Where(x => x.IsFavorite))
        {
            AddRecipient(f.UserId, f.DisplayName);
        }
        RenderChips();
    }

    private async void OnSendWithMessageClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        if (_recipients.Count == 0)
        {
            StatusText.Text = "请先选择至少一位好友";
            return;
        }
        try
        {
            await _nav.OpenSendInviteMessageDialogAsync(
                _recipients[0].UserId,
                _recipients[0].DisplayName,
                _location,
                _worldName,
                isRequestInvite: false,
                batchUsers: _recipients);
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnDirectInviteClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _nav == null) { Close(); return; }
        if (_recipients.Count == 0) { StatusText.Text = "请先添加受邀对象"; return; }
        try
        {
            AlertDialogResult confirm = await _nav.ShowAlertAsync("发送邀请确认", $"确定直接发送房间邀请给这 {_recipients.Count} 位玩家？", "确认邀请", false);
            if (!confirm.Confirmed) return;

            InviteBtn.IsEnabled = false;
            try
            {
                CancellationToken ct = _cts.Token;
                int okCnt = 0;
                foreach (var r in _recipients)
                {
                    if (ct.IsCancellationRequested) break;
                    bool isSelf = string.Equals(r.UserId, _main.CurrentUser?.UserId, StringComparison.OrdinalIgnoreCase);
                    var (ok, _) = isSelf
                        ? await _main.Cloud.SelfInviteToInstanceAsync(_main.CurrentConfig, _location, ct)
                        : await _main.Cloud.InviteUserToInstanceAsync(_main.CurrentConfig, r.UserId, _location, _worldName, messageSlot: null, ct: ct);
                    if (ok) okCnt++;
                }
                _nav.ShowToast($"已发送 {okCnt}/{_recipients.Count} 份房间邀请");
                _cascadeReg?.Dispose();
                _cascadeReg = null;
                _stack?.CloseCascadeGroup("invite-flow");
                if (IsVisible) Close();
            }
            finally { InviteBtn.IsEnabled = true; }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }
}
