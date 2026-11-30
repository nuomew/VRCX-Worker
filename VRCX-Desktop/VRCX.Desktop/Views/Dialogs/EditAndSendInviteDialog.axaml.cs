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

public sealed partial class EditAndSendInviteDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly DialogNavigationStack? _stack;
    private readonly string _msgType;
    private readonly InviteMessageSlotItem? _slot;
    private readonly string _worldLocation;
    private readonly string _worldName;
    private readonly IReadOnlyList<(string UserId, string DisplayName)> _recipients;
    private readonly string? _photoDataUrl;
    private readonly CancellationTokenSource _cts = new();
    private IDisposable? _cascadeReg;

    public EditAndSendInviteDialog()
    {
        InitializeComponent();
        _msgType = "message";
        _worldLocation = _worldName = string.Empty;
        _recipients = Array.Empty<(string, string)>();
    }

    public EditAndSendInviteDialog(
        MainViewModel? main,
        IDialogNavigationHost? nav,
        DialogNavigationStack? stack,
        string msgType,
        InviteMessageSlotItem slot,
        string worldLocation,
        string worldName,
        IReadOnlyList<(string UserId, string DisplayName)> recipients,
        string? photoDataUrl)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _stack = stack;
        _msgType = msgType;
        _slot = slot;
        _worldLocation = worldLocation;
        _worldName = worldName;
        _recipients = recipients;
        _photoDataUrl = photoDataUrl;
        MsgBox.Text = slot.Message;
        UpdateCounter();
        DialogWindowHelper.ConfigureModalWindow(this, main);
        _cascadeReg = _stack?.RegisterCascadeMember("invite-flow", () => Dispatcher.UIThread.Post(() => { if (IsVisible) Close(); }));
        Closed += (_, _) =>
        {
            _cascadeReg?.Dispose();
            _cascadeReg = null;
            try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ }
        };
    }

    private void OnMsgChanged(object? sender, TextChangedEventArgs e) => UpdateCounter();
    private void UpdateCounter() => CounterText.Text = $"{(MsgBox.Text ?? string.Empty).Length} / 64";
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnSendClick(object? sender, RoutedEventArgs e)
    {
        if (_main?.CurrentUser == null || _slot == null) { Close(); return; }
        SendBtn.IsEnabled = false;
        StatusText.Text = string.Empty;
        try
        {
            CancellationToken ct = _cts.Token;
            string nextMsg = (MsgBox.Text ?? string.Empty).Trim();
            if (!string.Equals(nextMsg, _slot.Message, StringComparison.Ordinal))
            {
                bool saved = await _main.Cloud.UpdateInviteMessageAsync(_main.CurrentConfig, _main.CurrentUser.UserId, _msgType, _slot.Slot, nextMsg, ct);
                if (!saved) { StatusText.Text = "修改槽位文本失败"; return; }
            }

            bool isReq = string.Equals(_msgType, "request", StringComparison.OrdinalIgnoreCase);
            int sent = 0;
            foreach (var r in _recipients)
            {
                if (ct.IsCancellationRequested) break;
                bool isSelf = string.Equals(r.UserId, _main.CurrentUser.UserId, StringComparison.OrdinalIgnoreCase);
                var (ok, _) = isSelf
                    ? await _main.Cloud.SelfInviteToInstanceAsync(_main.CurrentConfig, _worldLocation, ct)
                    : await _main.Cloud.SendInviteWithOptionalPhotoAsync(_main.CurrentConfig, r.UserId, _worldLocation, _worldName, _slot.Slot, isReq, _photoDataUrl, ct);
                if (ok) sent++;
            }
            _nav?.ShowToast($"已保存并发送 {sent}/{_recipients.Count} 条{(isReq ? "加入申请" : "邀请")}");
            _cascadeReg?.Dispose();
            _cascadeReg = null;
            _stack?.CloseCascadeGroup("invite-flow");
            if (IsVisible) Close();
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
        finally { SendBtn.IsEnabled = true; }
    }
}
