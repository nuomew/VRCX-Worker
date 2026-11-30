using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class GroupModerationImportBansDialog : Window
{
    private readonly MainViewModel? _main;
    private readonly IDialogNavigationHost? _nav;
    private readonly string _groupId = string.Empty;
    private readonly Action? _onCompleted;
    private readonly CancellationTokenSource _cts = new();

    public GroupModerationImportBansDialog() => InitializeComponent();

    public GroupModerationImportBansDialog(MainViewModel? main, IDialogNavigationHost? nav, string groupId, Action? onCompleted = null)
    {
        InitializeComponent();
        _main = main;
        _nav = nav;
        _groupId = groupId;
        _onCompleted = onCompleted;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        Closed += (_, _) => { try { _cts.Cancel(); _cts.Dispose(); } catch { /* ignore */ } };
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        try { _cts.Cancel(); } catch { /* ignore */ }
        Close();
    }

    public static IReadOnlyList<string> ParseTargetUserIds(string? raw, out bool timedOut) =>
        Batch1ImageProcessor.ParseTargetUserIdsForBanImport(raw, out timedOut);

    private async void OnImportClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) { Close(); return; }
        var ids = ParseTargetUserIds(InputBox.Text, out bool timedOut);
        if (timedOut)
        {
            StatusText.Text = "输入解析超时，请精简粘贴内容后再试";
            return;
        }
        if (ids.Count == 0) { StatusText.Text = "未识别到合法的 usr_ 玩家编号"; return; }

        ImportBtn.IsEnabled = false;
        ProgressBar.IsVisible = true;
        ProgressBar.Value = 0;
        ProgressBar.Maximum = ids.Count;
        int okCnt = 0;
        try
        {
            for (int i = 0; i < ids.Count; i++)
            {
                if (_cts.IsCancellationRequested) break;
                var (ok, _) = await _main.Cloud.GroupModerationActionAsync(_main.CurrentConfig, _groupId, "ban", ids[i], ct: _cts.Token);
                if (ok) okCnt++;
                ProgressBar.Value = i + 1;
                StatusText.Text = $"已处理 {i + 1} / {ids.Count}（成功 {okCnt}）";
                if (i < ids.Count - 1) await Task.Delay(1000, _cts.Token);
            }
            _nav?.ShowToast($"批量封禁完成：{okCnt}/{ids.Count}");
            _onCompleted?.Invoke();
            Close();
        }
        catch (OperationCanceledException) { /* canceled cleanly */ }
        catch (CloudUnauthorizedException)
        {
            StatusText.Text = "登录会话已失效，请重新验证后再导入";
        }
        catch (Exception ex)
        {
            StatusText.Text = MainViewModel.FormatFriendlyError(ex);
        }
        finally
        {
            ProgressBar.IsVisible = false;
            ImportBtn.IsEnabled = true;
        }
    }
}
