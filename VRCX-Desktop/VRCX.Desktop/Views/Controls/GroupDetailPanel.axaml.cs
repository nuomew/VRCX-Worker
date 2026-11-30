using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Controls;

public sealed partial class GroupDetailPanel : UserControl
{
    public GroupDetailPanel() => InitializeComponent();
    private GroupDetailViewModel? Vm => DataContext as GroupDetailViewModel;

    private async void OnGroupInstWorldClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is WorldInstanceItem inst) await Vm.OpenInstanceWorldAsync(inst); }
        catch { /* handled inside VM */ }
    }

    private async void OnGroupInstLaunchClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is WorldInstanceItem inst) await Vm.LaunchInstanceAsync(inst); }
        catch { /* handled inside VM */ }
    }

    private async void OnEditGroupEventClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is GroupCalendarEventEntry ev) await Vm.OpenEditEventAsync(ev); }
        catch { /* handled inside VM */ }
    }

    private async void OnExportEventIcsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not GroupCalendarEventEntry ev) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider == null) return;
            string safeTitle = Batch1ImageProcessor.SanitizeFileNameSegment(ev.Title, "group-event");
            string safeId = Batch1ImageProcessor.SanitizeFileNameSegment(ev.EventId, "id");
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出群组活动日历文件 (.ics)",
                SuggestedFileName = $"{safeTitle}-{safeId}.ics",
                DefaultExtension = "ics"
            });
            if (file != null)
            {
                await using Stream s = await file.OpenWriteAsync();
                s.SetLength(0);
                byte[] bytes = Batch1ImageProcessor.ToUtf8WithBomBytes(Batch1ImageProcessor.BuildEventIcsContent(ev));
                await s.WriteAsync(bytes, 0, bytes.Length);
                Vm?.NotifyToast("活动日历 (.ics) 已成功导出");
            }
        }
        catch (Exception ex) { Vm?.NotifyToast($"导出日历失败：{MainViewModel.FormatFriendlyError(ex)}", true); }
    }

    private async void OnEditGroupPostClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is GroupPostEntry post) await Vm.OpenEditPostAsync(post); }
        catch { /* handled inside VM */ }
    }

    private async void OnMemberCardClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is GroupMemberEntry mem) await Vm.OpenMemberUserAsync(mem.UserId); }
        catch { /* handled inside VM */ }
    }

    private async void OnGalleryImgClick(object? sender, RoutedEventArgs e)
    {
        try { if (Vm != null && sender is Button b && b.Tag is GroupGalleryImageEntry img) await Vm.PreviewGalleryImageAsync(img); }
        catch { /* handled inside VM */ }
    }

    private async void OnCopyGroupJsonClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard != null) await top.Clipboard.SetTextAsync(Vm.RawJsonText);
        }
        catch { /* ignore */ }
    }
}
