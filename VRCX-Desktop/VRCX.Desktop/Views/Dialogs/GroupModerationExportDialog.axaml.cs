using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class GroupModerationExportDialog : Window
{
    private readonly bool _isBansMode;
    private readonly IReadOnlyList<GroupMemberEntry> _rows;

    public GroupModerationExportDialog()
    {
        InitializeComponent();
        _rows = Array.Empty<GroupMemberEntry>();
    }

    public GroupModerationExportDialog(MainViewModel? main, string groupName, bool isBansMode, IReadOnlyList<GroupMemberEntry> rows)
    {
        InitializeComponent();
        _isBansMode = isBansMode;
        _rows = rows;
        string title = isBansMode ? "导出群组封禁列表 (CSV)" : "导出群组审核日志 (CSV)";
        Title = title;
        TitleBar.TitleText = title;
        TitleBar.SubtitleText = groupName;
        DialogWindowHelper.ConfigureModalWindow(this, main);
        RebuildCsv();
    }

    private void OnColumnsChanged(object? sender, RoutedEventArgs e) => RebuildCsv();

    private void RebuildCsv()
    {
        if (CsvPreviewBox == null) return;
        var cols = new List<(string Header, Func<GroupMemberEntry, string?> Selector)>();
        if (ColIdBox.IsChecked == true) cols.Add(("玩家编号", r => r.UserId));
        if (ColNameBox.IsChecked == true) cols.Add(("昵称", r => r.DisplayName));
        if (ColNoteBox.IsChecked == true) cols.Add(("管理员备注", r => r.ManagerNotes));
        if (ColExtraBox.IsChecked == true) cols.Add((_isBansMode ? "封禁时间" : "事件描述", r => _isBansMode ? r.BannedAt : r.Description));
        CsvPreviewBox.Text = Batch1ImageProcessor.BuildCsv(_rows, cols);
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = GetTopLevel(this);
            if (top?.Clipboard != null) { await top.Clipboard.SetTextAsync(CsvPreviewBox.Text ?? string.Empty); StatusText.Text = "CSV 文本已复制到剪贴板"; }
        }
        catch { /* ignore */ }
    }

    private async void OnSaveFileClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = GetTopLevel(this);
            if (top?.StorageProvider == null) return;
            string safeGroup = Batch1ImageProcessor.SanitizeFileNameSegment(TitleBar.SubtitleText, "group");
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存导出 CSV 文件",
                SuggestedFileName = _isBansMode ? $"{safeGroup}-bans.csv" : $"{safeGroup}-audit-logs.csv",
                DefaultExtension = "csv"
            });
            if (file != null)
            {
                await using Stream s = await file.OpenWriteAsync();
                s.SetLength(0);
                byte[] utf8BomBytes = Batch1ImageProcessor.ToUtf8WithBomBytes(CsvPreviewBox.Text ?? string.Empty);
                await s.WriteAsync(utf8BomBytes);
                StatusText.Text = "文件已保存（含 UTF-8 BOM）";
            }
        }
        catch (Exception ex) { StatusText.Text = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
