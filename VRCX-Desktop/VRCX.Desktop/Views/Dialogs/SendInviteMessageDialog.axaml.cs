using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class SendInviteMessageDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly DialogNavigationStack? _stack;
    private readonly string _targetUserId;
    private readonly string _targetDisplayName;
    private readonly string _worldLocation;
    private readonly string _worldName;
    private readonly bool _isRequest;
    private readonly IReadOnlyList<(string UserId, string DisplayName)> _batchUsers;
    private readonly CancellationTokenSource _cts = new();
    private string? _photoDataUrl;
    private IDisposable? _cascadeReg;

    public SendInviteMessageDialog()
    {
        InitializeComponent();
        _targetUserId = _targetDisplayName = _worldLocation = _worldName = string.Empty;
        _batchUsers = Array.Empty<(string, string)>();
    }

    public SendInviteMessageDialog(
        MainViewModel? main,
        IDialogNavigationHost? nav,
        DialogNavigationStack? stack,
        string targetUserId,
        string targetDisplayName,
        string worldLocation,
        string worldName,
        bool isRequestInvite,
        IReadOnlyList<(string UserId, string DisplayName)>? batchUsers = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _stack = stack;
        _targetUserId = targetUserId;
        _targetDisplayName = targetDisplayName;
        _worldLocation = worldLocation;
        _worldName = worldName;
        _isRequest = isRequestInvite;
        _batchUsers = batchUsers ?? new[] { (targetUserId, targetDisplayName) };
        string title = isRequestInvite ? "发送加入申请消息" : "发送邀请消息";
        Title = title;
        TitleBar.TitleText = title;
        TitleBar.SubtitleText = $"接收对象：{_batchUsers.Count} 位 ({targetDisplayName})";
        DialogWindowHelper.ConfigureModalWindow(this, main);
        _cascadeReg = _stack?.RegisterCascadeMember("invite-flow", () => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) Close();
        }));
        Closed += (_, _) =>
        {
            _cascadeReg?.Dispose();
            _cascadeReg = null;
            try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ }
        };
        Opened += async (_, _) => await LoadSlotsAsync();
    }

    private async System.Threading.Tasks.Task LoadSlotsAsync()
    {
        if (_main?.CurrentUser == null) return;
        LoadBar.IsVisible = true;
        try
        {
            string msgType = _isRequest ? "request" : "message";
            var rawSlots = await _main.Cloud.FetchInviteMessagesAsync(_main.CurrentConfig, _main.CurrentUser.UserId, msgType, _cts.Token);
            if (_cts.IsCancellationRequested) return;
            SlotsPanel.Children.Clear();
            if (rawSlots.Count == 0)
            {
                for (int i = 0; i < 6; i++)
                {
                    rawSlots.Add(new InviteMessageSlotItem { Slot = i, Message = $"槽位 {i} 默认消息", RemainingCooldownMinutes = 0 });
                }
            }
            foreach (var s in rawSlots)
            {
                var row = new Border { Classes = { "dlg-section" }, Padding = new Avalonia.Thickness(12, 8) };
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("76,*,90,Auto") };
                grid.Children.Add(new TextBlock { Text = $"槽位 {s.Slot}", FontWeight = Avalonia.Media.FontWeight.SemiBold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });

                var msgBtn = new Button
                {
                    Background = Avalonia.Media.Brushes.Transparent,
                    BorderThickness = new Avalonia.Thickness(0),
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                    Content = new TextBlock { Text = s.Message, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis }
                };
                Grid.SetColumn(msgBtn, 1);
                msgBtn.Click += async (_, _) =>
                {
                    try { await OpenConfirmSlotAsync(s); }
                    catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
                };
                grid.Children.Add(msgBtn);

                var cd = new TextBlock
                {
                    Text = s.RemainingCooldownMinutes > 0 ? $"{s.RemainingCooldownMinutes} 分钟" : "可编辑",
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Margin = new Avalonia.Thickness(0, 0, 12, 0),
                    FontSize = 11.5
                };
                Grid.SetColumn(cd, 2);
                grid.Children.Add(cd);

                var editBtn = new Button { Classes = { "icon-btn-sm" }, Content = "✎" };
                ToolTip.SetTip(editBtn, "编辑并发送此槽位消息");
                Grid.SetColumn(editBtn, 3);
                editBtn.Click += async (_, _) =>
                {
                    try { await OpenEditSlotAsync(s); }
                    catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
                };
                grid.Children.Add(editBtn);

                row.Child = grid;
                SlotsPanel.Children.Add(row);
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { LoadBar.IsVisible = false; }
    }

    private System.Threading.Tasks.Task OpenEditSlotAsync(InviteMessageSlotItem slot)
    {
        if (_nav == null) return System.Threading.Tasks.Task.CompletedTask;
        string msgType = _isRequest ? "request" : "message";
        return _nav.OpenEditAndSendInviteAsync(msgType, slot, _worldLocation, _worldName, _batchUsers, _photoDataUrl);
    }

    private System.Threading.Tasks.Task OpenConfirmSlotAsync(InviteMessageSlotItem slot)
    {
        if (_nav == null) return System.Threading.Tasks.Task.CompletedTask;
        return _nav.OpenSendInviteConfirmAsync(_isRequest, slot, _worldLocation, _worldName, _batchUsers, _photoDataUrl);
    }

    private async void OnPickPhotoClick(object? sender, RoutedEventArgs e)
    {
        if (_nav == null) return;
        try
        {
            ImageCropResult crop = await _nav.OpenImageCropAsync(null, "选择并裁剪邀请附图 (4:3)");
            if (crop.Confirmed && !string.IsNullOrEmpty(crop.PngDataUrl))
            {
                _photoDataUrl = crop.PngDataUrl;
                PhotoLabel.Text = $"已附加定制邀请图 ({crop.Width}×{crop.Height})";
            }
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnClearPhotoClick(object? sender, RoutedEventArgs e)
    {
        _photoDataUrl = null;
        PhotoLabel.Text = "高级会员专属 · 可附带一张定制图片消息（未选择）";
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e) => await LoadSlotsAsync();
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();
}
