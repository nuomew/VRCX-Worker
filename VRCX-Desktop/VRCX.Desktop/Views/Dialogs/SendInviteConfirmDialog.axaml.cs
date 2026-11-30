using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class SendInviteConfirmDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly DialogNavigationStack? _stack;
    private readonly bool _isRequest;
    private readonly int _slotIndex;
    private readonly string _worldLocation;
    private readonly string _worldName;
    private readonly IReadOnlyList<(string UserId, string DisplayName)> _recipients;
    private readonly string? _photoDataUrl;
    private readonly CancellationTokenSource _cts = new();
    private IDisposable? _cascadeReg;

    public SendInviteConfirmDialog()
    {
        InitializeComponent();
        _worldLocation = _worldName = string.Empty;
        _recipients = Array.Empty<(string, string)>();
    }

    public SendInviteConfirmDialog(
        MainViewModel? main,
        IDialogNavigationHost? nav,
        DialogNavigationStack? stack,
        bool isRequestInvite,
        int slotIndex,
        string slotMessage,
        string worldLocation,
        string worldName,
        IReadOnlyList<(string UserId, string DisplayName)> recipients,
        string? photoDataUrl)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _stack = stack;
        _isRequest = isRequestInvite;
        _slotIndex = slotIndex;
        _worldLocation = worldLocation;
        _worldName = worldName;
        _recipients = recipients;
        _photoDataUrl = photoDataUrl;
        PromptText.Text = $"确定要使用第 {slotIndex} 号槽位消息发送{(isRequestInvite ? "加入申请" : "房间邀请")}吗？（发送后将自动关闭全部层级邀请窗口）";
        SlotPreviewText.Text = string.IsNullOrWhiteSpace(_photoDataUrl) ? slotMessage : $"{slotMessage}（已附带定制图片）";
        DialogWindowHelper.ConfigureModalWindow(this, main);
        _cascadeReg = _stack?.RegisterCascadeMember("invite-flow", () => Dispatcher.UIThread.Post(() => { if (IsVisible) Close(); }));
        Closed += (_, _) =>
        {
            _cascadeReg?.Dispose();
            _cascadeReg = null;
            try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ }
        };
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        if (_main?.CurrentUser == null) { Close(); return; }
        ConfirmBtn.IsEnabled = false;
        StatusText.Text = string.Empty;
        try
        {
            CancellationToken ct = _cts.Token;
            int sent = 0;
            foreach (var r in _recipients)
            {
                if (ct.IsCancellationRequested) break;
                bool isSelf = string.Equals(r.UserId, _main.CurrentUser.UserId, StringComparison.OrdinalIgnoreCase);
                var (ok, _) = isSelf
                    ? await _main.Cloud.SelfInviteToInstanceAsync(_main.CurrentConfig, _worldLocation, ct)
                    : await _main.Cloud.SendInviteWithOptionalPhotoAsync(_main.CurrentConfig, r.UserId, _worldLocation, _worldName, _slotIndex, _isRequest, _photoDataUrl, ct);
                if (ok) sent++;
            }
            _nav?.ShowToast($"已发送 {sent}/{_recipients.Count} 条{(_isRequest ? "加入申请" : "邀请")}");
            _cascadeReg?.Dispose();
            _cascadeReg = null;
            _stack?.CloseCascadeGroup("invite-flow");
            if (IsVisible) Close();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { ConfirmBtn.IsEnabled = true; }
    }
}
