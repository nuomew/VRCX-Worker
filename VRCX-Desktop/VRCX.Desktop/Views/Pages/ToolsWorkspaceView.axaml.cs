using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;

namespace VRCX.Desktop.Views.Pages;

public sealed partial class ToolsWorkspaceView : UserControl
{
    public ToolsWorkspaceView()
    {
        InitializeComponent();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void OnAvatarSearchTypeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Vm != null && sender is ComboBox cb && cb.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            Vm.PublicAvatarSearchType = val;
        }
    }

    private void OnAvatarSearchPlatformChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Vm != null && sender is ComboBox cb && cb.SelectedItem is ComboBoxItem item && item.Tag is string val)
        {
            Vm.PublicAvatarPlatform = val;
        }
    }

    private async void OnBrowseScreenshotClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider == null) return;
            IReadOnlyList<IStorageFile> files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 VRChat PNG 截图",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("PNG 图片") { Patterns = new[] { "*.png" } }
                }
            });
            if (files.Count > 0)
            {
                string? localPath = files[0].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(localPath))
                {
                    Vm.InspectScreenshotFilePath(localPath);
                }
            }
        }
        catch (Exception ex) { Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnCopyScreenshotMetaClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard != null)
            {
                await top.Clipboard.SetTextAsync(Vm.InspectedScreenshotMetaJson ?? string.Empty);
                Vm.GlobalStatusMessage = "已复制截图元数据到剪贴板";
            }
        }
        catch (Exception ex) { Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
    }

    private async void OnSelectPublicAvatarClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is Button btn && btn.Tag is PublicAvatarSearchCard card)
        {
            try { await Vm.SelectPublicAvatarAsync(card); }
            catch (Exception ex) { Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
        }
    }

    private async void OnUnblockGroupClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is Button btn && btn.Tag is GroupStatusRowItem row)
        {
            try { await Vm.UnblockGroupAsync(row); }
            catch (Exception ex) { Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
        }
    }

    private async void OnAcceptGroupInviteClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is Button btn && btn.Tag is GroupStatusRowItem row)
        {
            try { await Vm.AcceptGroupInviteAsync(row); }
            catch (Exception ex) { Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
        }
    }

    private async void OnDeclineGroupInviteClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is Button btn && btn.Tag is GroupStatusRowItem row)
        {
            try { await Vm.DeclineGroupInviteAsync(row); }
            catch (Exception ex) { Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
        }
    }

    private void OnRestoreRegistryClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is Button btn && btn.Tag is RegistryBackupRecord rec)
        {
            Vm.RestoreRegistryBackup(rec);
        }
    }

    private async void OnInviteTypeClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is Button btn && btn.Tag is string type)
        {
            try { await Vm.LoadInviteMessagesAsync(type); }
            catch (Exception ex) { Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
        }
    }

    private async void OnSaveInviteSlotClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is Button btn && btn.Tag is InviteMessageSlotItem slot)
        {
            try { await Vm.SaveInviteMessageSlotAsync(slot); }
            catch (Exception ex) { Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
        }
    }

    private async void OnCopyExportPreviewClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard != null)
            {
                await top.Clipboard.SetTextAsync(Vm.ExportPreviewText ?? string.Empty);
                Vm.GlobalStatusMessage = "已复制到剪贴板";
            }
        }
        catch (Exception ex) { Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
    }

    private void OnStoreListingCardClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null || sender is not Button btn || btn.Tag is not StoreListingItem item) return;
        Vm.OpenListingDetail(new SearchResultCard
        {
            Id = item.ListingId,
            Name = item.DisplayName
        });
    }
}
