using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VRCX.Desktop.Models;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Dialogs;

namespace VRCX.Desktop.Views.Pages;

public sealed partial class ToolsWorkspaceView : UserControl
{
    private MainViewModel? _subscribedVm;
    private bool _isOscSettingsDialogOpen;
    private bool _isTranslationApiDialogOpen;
    private bool _isLoadingOlderChat;
    private bool _suppressTopLoad;
    private bool _syncingTargetCombo;

    public ToolsWorkspaceView()
    {
        InitializeComponent();
        ChatComposerBox?.AddHandler(InputElement.KeyDownEvent, OnChatComposerKeyDown, RoutingStrategies.Tunnel);
        DetachedFromVisualTree += (_, _) => UnsubscribeVm();
        AttachedToVisualTree += (_, _) => SubscribeVm(Vm);
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        SubscribeVm(Vm);
    }

    private void SubscribeVm(MainViewModel? next)
    {
        if (ReferenceEquals(_subscribedVm, next)) return;
        UnsubscribeVm();
        _subscribedVm = next;
        if (_subscribedVm != null)
        {
            _subscribedVm.RequestScrollChatToBottom += OnVmRequestScrollChatToBottom;
            _subscribedVm.RequestOpenCloudOscSettingsDialog += OnVmRequestOpenCloudOscSettingsDialog;
            _subscribedVm.RequestOpenTranslationApiDialog += OnVmRequestOpenTranslationApiDialog;
            _subscribedVm.PropertyChanged += OnVmPropertyChanged;
            _subscribedVm.ChatAgentDevices.CollectionChanged += OnChatDevicesCollectionChanged;
            SyncChatTargetComboFromVm();
        }
    }

    private void UnsubscribeVm()
    {
        if (_subscribedVm == null) return;
        _subscribedVm.RequestScrollChatToBottom -= OnVmRequestScrollChatToBottom;
        _subscribedVm.RequestOpenCloudOscSettingsDialog -= OnVmRequestOpenCloudOscSettingsDialog;
        _subscribedVm.RequestOpenTranslationApiDialog -= OnVmRequestOpenTranslationApiDialog;
        _subscribedVm.PropertyChanged -= OnVmPropertyChanged;
        _subscribedVm.ChatAgentDevices.CollectionChanged -= OnChatDevicesCollectionChanged;
        _subscribedVm = null;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.OscTargetDeviceId))
        {
            SyncChatTargetComboFromVm();
        }
    }

    private void OnChatDevicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        SyncChatTargetComboFromVm();

    private void SyncChatTargetComboFromVm()
    {
        if (_subscribedVm == null || ChatTargetDeviceCombo == null) return;
        _syncingTargetCombo = true;
        try
        {
            string targetId = _subscribedVm.OscTargetDeviceId ?? string.Empty;
            int autoIdx = -1;
            int idx = -1;
            for (int i = 0; i < _subscribedVm.ChatAgentDevices.Count; i++)
            {
                string devId = _subscribedVm.ChatAgentDevices[i].DeviceId ?? string.Empty;
                if (devId.Length == 0 && autoIdx < 0) autoIdx = i;
                if (string.Equals(devId, targetId, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }
            if (_subscribedVm.ChatAgentDevices.Count > 0)
            {
                // Fall back to Auto ("") option rather than index 0 ("__local__") when a cloud target ID is not yet in list.
                ChatTargetDeviceCombo.SelectedIndex = idx >= 0 ? idx : (autoIdx >= 0 ? autoIdx : 0);
            }
        }
        finally
        {
            _syncingTargetCombo = false;
        }
    }

    private void OnChatTargetDeviceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingTargetCombo || Vm == null || ChatTargetDeviceCombo == null) return;
        int idx = ChatTargetDeviceCombo.SelectedIndex;
        if (idx >= 0 && idx < Vm.ChatAgentDevices.Count)
        {
            Vm.OscTargetDeviceId = Vm.ChatAgentDevices[idx].DeviceId ?? string.Empty;
        }
    }

    private void OnVmRequestScrollChatToBottom()
    {
        _suppressTopLoad = true;
        Dispatcher.UIThread.Post(() =>
        {
            ChatMessagesScrollViewer?.ScrollToEnd();
            Dispatcher.UIThread.Post(() => _suppressTopLoad = false, DispatcherPriority.ApplicationIdle);
        }, DispatcherPriority.Background);
    }

    private void OnVmRequestOpenCloudOscSettingsDialog() => _ = OpenCloudOscSettingsDialogAsync();

    private async System.Threading.Tasks.Task OpenCloudOscSettingsDialogAsync()
    {
        if (_isOscSettingsDialogOpen || Vm == null) return;
        Window? owner = TopLevel.GetTopLevel(this) as Window;
        if (owner == null) return;
        _isOscSettingsDialogOpen = true;
        try
        {
            var dlg = new CloudOscSettingsDialog(Vm);
            await dlg.ShowDialog(owner);
        }
        catch (Exception ex)
        {
            Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex);
        }
        finally
        {
            _isOscSettingsDialogOpen = false;
        }
    }

    private void OnVmRequestOpenTranslationApiDialog() => _ = OpenTranslationApiDialogAsync();

    private async System.Threading.Tasks.Task OpenTranslationApiDialogAsync()
    {
        if (_isTranslationApiDialogOpen || Vm == null) return;
        Window? owner = TopLevel.GetTopLevel(this) as Window;
        if (owner == null) return;
        _isTranslationApiDialogOpen = true;
        try
        {
            await Vm.EnsureCloudTranslationApiLoadedAsync();
            var dlg = new TranslationApiDialog(Vm);
            await dlg.ShowDialog(owner);
        }
        catch (Exception ex)
        {
            Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex);
        }
        finally
        {
            _isTranslationApiDialogOpen = false;
        }
    }

    private void OnChatComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm == null) return;
        if (e.Key == Key.Enter &&
            !e.KeyModifiers.HasFlag(KeyModifiers.Shift) &&
            !e.KeyModifiers.HasFlag(KeyModifiers.Control) &&
            !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            e.Handled = true;
            if (Vm.CanSendOscMessage)
            {
                _ = Vm.SendOscChatCommand.ExecuteAsync(null);
            }
        }
    }

    private async void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_suppressTopLoad || _isLoadingOlderChat || Vm == null || sender is not ScrollViewer sv) return;
        if (!Vm.IsToolsOscChatTab || !Vm.HasMoreChatMessages || Vm.IsChatLoadingMore || Vm.IsChatLoadingMessages)
            return;
        if (sv.Extent.Height <= sv.Viewport.Height + 16 || sv.Offset.Y > 40)
            return;

        _isLoadingOlderChat = true;
        double prevExtent = sv.Extent.Height;
        double prevOffset = sv.Offset.Y;
        try
        {
            await Vm.LoadMoreChatMessagesAsync();
            Dispatcher.UIThread.Post(() =>
            {
                double delta = sv.Extent.Height - prevExtent;
                if (delta > 0)
                {
                    sv.Offset = new Vector(sv.Offset.X, prevOffset + delta);
                }
            }, DispatcherPriority.Background);
        }
        catch { /* handled inside VM */ }
        finally
        {
            _isLoadingOlderChat = false;
        }
    }

    private async void OnCopyChatMessageClick(object? sender, RoutedEventArgs e)
    {
        if (Vm == null || sender is not Button btn || btn.Tag is not OscChatMessageItem msg) return;
        string text = msg.PrimaryText;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard != null)
            {
                await top.Clipboard.SetTextAsync(text);
                Vm.GlobalStatusMessage = "已复制消息内容";
            }
        }
        catch (Exception ex) { Vm.GlobalErrorMessage = MainViewModel.FormatFriendlyError(ex); }
    }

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

    private bool _syncingNumericTextBox;

    private void OnNumericTextBoxTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is TextBox tb && tb.Tag is string tag)
        {
            MainViewModel.ApplyNumericTextBoxSanitize(tb, tag, ref _syncingNumericTextBox);
        }
    }

    private void OnNumericTextBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is TextBox tb && tb.Tag is string tag)
        {
            MainViewModel.CommitAndSyncNumericTextBox(tb, Vm, tag, ref _syncingNumericTextBox);
        }
    }

    private void OnNumericTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Vm != null && sender is TextBox tb && tb.Tag is string tag)
        {
            MainViewModel.CommitAndSyncNumericTextBox(tb, Vm, tag, ref _syncingNumericTextBox);
            e.Handled = true;
        }
    }
}
