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

public sealed partial class GroupTransferDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly GroupDetailPayload? _group;
    private readonly Action? _onTransferred;
    private readonly CancellationTokenSource _cts = new();
    private string _verifiedTargetUserId = string.Empty;

    public GroupTransferDialog() => InitializeComponent();

    public GroupTransferDialog(MainViewModel? main, IDialogNavigationHost? nav, GroupDetailPayload group, Action? onTransferred = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _group = group;
        _onTransferred = onTransferred;
        TitleBar.SubtitleText = group.Name;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
    }

    private async void OnSearchClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _group == null) return;
        string q = (SearchBox.Text ?? string.Empty).Trim();
        if (q.Length < 3) { StatusText.Text = "请输入至少 3 个字符"; return; }
        CandidatesPanel.Children.Clear();
        TransferBtn.IsEnabled = false;
        StatusText.Text = "正在搜索群组成员...";
        try
        {
            var list = await _main.Cloud.FetchGroupModerationListAsync(_main.CurrentConfig, _group.GroupId, "members", q, _cts.Token);
            if (_cts.IsCancellationRequested) return;
            foreach (GroupMemberEntry m in list)
            {
                var btn = new Button { Classes = { "pill-btn" }, Content = $"{m.DisplayName} ({m.UserId})", Tag = m };
                btn.Click += async (_, _) => await VerifyCandidateAsync(m);
                CandidatesPanel.Children.Add(btn);
            }
            StatusText.Text = list.Count == 0 ? "未检索到匹配的群组成员" : string.Empty;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private async System.Threading.Tasks.Task VerifyCandidateAsync(GroupMemberEntry m)
    {
        if (_main == null || _group == null) return;
        CheckSummaryText.Text = "正在向 VRChat 核验 5 项转让前置资格...";
        TransferBtn.IsEnabled = false;
        try
        {
            var (ok, msg, warnings) = await _main.Cloud.CheckGroupTransferEligibilityAsync(_main.CurrentConfig, _group.GroupId, m.UserId, _cts.Token);
            if (_cts.IsCancellationRequested) return;
            _verifiedTargetUserId = ok ? m.UserId : string.Empty;
            TransferBtn.IsEnabled = ok;
            CheckSummaryText.Text = ok
                ? $"✓ {m.DisplayName} 已通过全部 5 项转让资格检验，可以执行转让。"
                : $"✗ {m.DisplayName} 暂不符合：{msg}" + (warnings.Count > 0 ? "\n" + string.Join("\n", warnings) : string.Empty);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { CheckSummaryText.Text = $"校验失败：{MainViewModel.FormatFriendlyError(ex)}"; }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnTransferClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null || _nav == null || _group == null || string.IsNullOrEmpty(_verifiedTargetUserId)) return;
        try
        {
            AlertDialogResult res = await _nav.ShowAlertAsync("高危确认：转让群组所有权", $"确定永久将群组「{_group.Name}」全部所有权移交给成员 {_verifiedTargetUserId}？该操作不可逆转！", "确认永久转让", true);
            if (!res.Confirmed) return;
            var (ok, msg) = await _main.Cloud.ExecuteGroupTransferAsync(_main.CurrentConfig, _group.GroupId, _verifiedTargetUserId, _cts.Token);
            _nav.ShowToast(msg, !ok);
            if (ok) { _onTransferred?.Invoke(); Close(); }
            else StatusText.Text = msg;
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }
}
