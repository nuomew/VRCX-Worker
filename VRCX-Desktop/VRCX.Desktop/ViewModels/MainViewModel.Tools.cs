using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.ViewModels;

/// <summary>
/// Full 1:1 Web 25-tool engine for VRCX.Desktop covering all 8 Web categories:
/// Image (Gallery, Screenshot Metadata), Avatar (Public Avatar Search), Shortcuts (5 folders),
/// Groups (Calendar, Blocked Groups, Group Invites), System (VRChat config.json, Launch Options,
/// Registry Backup/Restore, Auto-Change Status, OSC Translator), Marketplace (VRChat Store,
/// Purchase History), Other (Invite Messages, Moderation Reports, Info Push), and
/// Export Center (Discord Names, Friend Notes, Friends List, Own Avatars).
/// </summary>
public sealed partial class MainViewModel
{
    private static readonly Regex DiscordHandleRegex = new(
        @"(?:discord(?:\.gg/|\s*[:：\-]?\s*@?)|dc\s*[:：\-]\s*@?)([A-Za-z0-9_.#]{2,37})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    // --- Active Tool Sub-View Visibility (17 dedicated native panels) ---
    public bool IsToolsAvatarSearchTab => string.Equals(ActiveToolsTab, "avatar_search", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsGroupCalendarTab => string.Equals(ActiveToolsTab, "group_calendar", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsBlockedGroupsTab => string.Equals(ActiveToolsTab, "blocked_groups", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsGroupInvitesTab => string.Equals(ActiveToolsTab, "group_invites", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsVrchatConfigTab => string.Equals(ActiveToolsTab, "vrchat_config", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsLaunchOptionsTab => string.Equals(ActiveToolsTab, "launch_options", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsRegistryBackupTab => string.Equals(ActiveToolsTab, "registry_backup", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsAutoStatusTab => string.Equals(ActiveToolsTab, "auto_status", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsStoreTab => string.Equals(ActiveToolsTab, "vrchat_store", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsPurchaseHistoryTab => string.Equals(ActiveToolsTab, "purchase_history", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsInviteMessagesTab => string.Equals(ActiveToolsTab, "invite_messages", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsModerationReportsTab => string.Equals(ActiveToolsTab, "moderation_reports", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsInfoPushTab => string.Equals(ActiveToolsTab, "info_push", StringComparison.OrdinalIgnoreCase);
    public bool IsToolsExportCenterTab => string.Equals(ActiveToolsTab, "export_center", StringComparison.OrdinalIgnoreCase);
    public bool ShowToolsBackBar => !IsToolsHubTab;

    public string ActiveToolsSubHeader => ActiveToolsTab switch
    {
        "gallery" => "图片&库存管理",
        "time-gallery" => "时光馆",
        "screenshot_meta" => "截图管理",
        "avatar_search" => "模型查询",
        "group_calendar" => "活动日历",
        "blocked_groups" => "屏蔽群组",
        "group_invites" => "群组邀请",
        "vrchat_config" => "VRChat 配置选项",
        "launch_options" => "启动选项",
        "registry_backup" => "VRChat 设置数据备份工具",
        "auto_status" => "自动切换状态",
        "vrchat_store" => "VRChat 商店",
        "purchase_history" => "购买历史",
        "invite_messages" => "编辑邀请消息",
        "moderation_reports" => "我的举报",
        "info_push" => "信息推送",
        "osc_chat" => "聊天翻译",
        "export_center" => ActiveExportKindTitle,
        _ => "工具"
    };

    // --- 1. Public Avatar Search ---
    public ObservableCollection<PublicAvatarSearchCard> PublicAvatarResults { get; } = new();
    [ObservableProperty] private string _publicAvatarQuery = string.Empty;
    [ObservableProperty] private string _publicAvatarSearchType = "all"; // all | name | author | id
    [ObservableProperty] private string _publicAvatarPlatform = "all";   // all | pc | android | ios
    [ObservableProperty] private int _publicAvatarPage;
    [ObservableProperty] private string _publicAvatarStatusText = "输入模型名称、作者名或 avtr_ ID 开始搜索公开模型库。";

    // --- 2. Group Calendar / Blocked Groups / Group Invites ---
    public ObservableCollection<GroupCalendarEventItem> GroupCalendarEvents { get; } = new();
    [ObservableProperty] private bool _groupCalendarFeaturedOnly;
    public ObservableCollection<GroupStatusRowItem> BlockedGroups { get; } = new();
    public ObservableCollection<GroupStatusRowItem> GroupInvites { get; } = new();

    // --- 3. VRChat Config / Launch Options / Registry Backup / Auto-Status ---
    [ObservableProperty] private string _vrchatConfigPath = string.Empty;
    [ObservableProperty] private string _vrchatConfigJsonText = string.Empty;
    [ObservableProperty] private string _vrchatLaunchOptionsInput = string.Empty;
    public ObservableCollection<RegistryBackupRecord> RegistryBackups { get; } = new();
    [ObservableProperty] private bool _autoStatusEnabled;
    [ObservableProperty] private string _autoStatusAloneTarget = "join me";
    [ObservableProperty] private int _autoStatusPlayerThreshold = 8;
    private string _autoStatusPlayerThresholdText = "8";
    private bool _syncingAutoStatusThresholdText;
    public string AutoStatusPlayerThresholdText
    {
        get => _autoStatusPlayerThresholdText;
        set
        {
            string incoming = value ?? string.Empty;
            string digits = SanitizeUnsignedIntDigits(incoming, 2);
            if (!string.Equals(_autoStatusPlayerThresholdText, digits, StringComparison.Ordinal) ||
                !string.Equals(incoming, digits, StringComparison.Ordinal))
            {
                _autoStatusPlayerThresholdText = digits;
                OnPropertyChanged(nameof(AutoStatusPlayerThresholdText));
            }
            if (int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int parsed) &&
                parsed >= 1 && parsed <= 80 && AutoStatusPlayerThreshold != parsed)
            {
                _syncingAutoStatusThresholdText = true;
                try { AutoStatusPlayerThreshold = parsed; }
                finally { _syncingAutoStatusThresholdText = false; }
            }
        }
    }
    partial void OnAutoStatusPlayerThresholdChanged(int value)
    {
        if (_syncingAutoStatusThresholdText) return;
        SyncNumericText(ref _autoStatusPlayerThresholdText, Math.Clamp(value, 1, 80).ToString(System.Globalization.CultureInfo.InvariantCulture), nameof(AutoStatusPlayerThresholdText));
    }
    public void SyncAutoStatusPlayerThresholdText()
    {
        int safe = Math.Clamp(AutoStatusPlayerThreshold, 1, 80);
        SyncNumericText(ref _autoStatusPlayerThresholdText, safe.ToString(System.Globalization.CultureInfo.InvariantCulture), nameof(AutoStatusPlayerThresholdText));
    }

    public void CommitAutoStatusPlayerThresholdText()
    {
        int next = int.TryParse(_autoStatusPlayerThresholdText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int parsed)
            ? Math.Clamp(parsed, 1, 80)
            : Math.Clamp(AutoStatusPlayerThreshold, 1, 80);
        AutoStatusPlayerThreshold = next;
        SyncNumericText(ref _autoStatusPlayerThresholdText, next.ToString(System.Globalization.CultureInfo.InvariantCulture), nameof(AutoStatusPlayerThresholdText));
    }
    [ObservableProperty] private string _autoStatusBusyTarget = "ask me";

    // --- 4. VRChat Store & Purchase History ---
    public ObservableCollection<StoreListingItem> StoreListings { get; } = new();
    public ObservableCollection<StoreListingItem> FilteredStoreListings { get; } = new();
    [ObservableProperty] private int _vrchatCreditsBalance;
    [ObservableProperty] private string _storeSearchFilter = string.Empty;
    public ObservableCollection<PurchaseTransactionItem> PurchaseHistoryItems { get; } = new();

    partial void OnStoreSearchFilterChanged(string value) => RebuildFilteredStoreListings();

    partial void OnAutoStatusEnabledChanged(bool value)
    {
        if (!_isHydratingConfig) SaveAutoStatusRules();
    }

    partial void OnGroupCalendarFeaturedOnlyChanged(bool value)
    {
        if (!_isHydratingConfig && IsToolsGroupCalendarTab && _config.IsConfigured)
        {
            _ = LoadGroupCalendarAsync();
        }
    }

    public void RebuildFilteredStoreListings()
    {
        string q = (StoreSearchFilter ?? string.Empty).Trim();
        FilteredStoreListings.Clear();
        foreach (var item in StoreListings)
        {
            if (!string.IsNullOrEmpty(q) &&
                !item.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.ShelfTitle.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            FilteredStoreListings.Add(item);
        }
    }

    // --- 5. Invite Messages / Moderation Reports / Info Push ---
    public ObservableCollection<InviteMessageSlotItem> InviteMessageSlots { get; } = new();
    [ObservableProperty] private string _activeInviteMessageType = "message"; // message | request | requestResponse | response
    public ObservableCollection<ModerationReportRowItem> ModerationReports { get; } = new();
    public ObservableCollection<InfoPushRowItem> InfoPushItems { get; } = new();

    // --- 6. Export Center (Discord Names / Notes / Friends List / Own Avatars) ---
    [ObservableProperty] private string _activeExportKind = "friends"; // discord | notes | friends | avatars
    [ObservableProperty] private string _exportPreviewText = string.Empty;
    public ObservableCollection<DiscordNameMatchItem> DiscordNameMatches { get; } = new();
    public string ActiveExportKindTitle => ActiveExportKind switch
    {
        "discord" => "导出好友 Discord 用户名",
        "notes" => "导出好友备注与云端备忘",
        "avatars" => "导出我的模型列表",
        _ => "导出好友列表"
    };

    private void NotifyAllToolsTabProperties()
    {
        OnPropertyChanged(nameof(IsToolsAvatarSearchTab));
        OnPropertyChanged(nameof(IsToolsGroupCalendarTab));
        OnPropertyChanged(nameof(IsToolsBlockedGroupsTab));
        OnPropertyChanged(nameof(IsToolsGroupInvitesTab));
        OnPropertyChanged(nameof(IsToolsVrchatConfigTab));
        OnPropertyChanged(nameof(IsToolsLaunchOptionsTab));
        OnPropertyChanged(nameof(IsToolsRegistryBackupTab));
        OnPropertyChanged(nameof(IsToolsAutoStatusTab));
        OnPropertyChanged(nameof(IsToolsStoreTab));
        OnPropertyChanged(nameof(IsToolsPurchaseHistoryTab));
        OnPropertyChanged(nameof(IsToolsInviteMessagesTab));
        OnPropertyChanged(nameof(IsToolsModerationReportsTab));
        OnPropertyChanged(nameof(IsToolsInfoPushTab));
        OnPropertyChanged(nameof(IsToolsExportCenterTab));
        OnPropertyChanged(nameof(ShowToolsBackBar));
        OnPropertyChanged(nameof(ActiveToolsSubHeader));
        UpdateChatPollTimerState();
        if (!IsToolsOscChatTab)
        {
            NotifyChatTypingStopped();
        }
    }

    private void HydrateToolsConfig(DesktopConfig cfg)
    {
        VrchatLaunchOptionsInput = cfg.VrchatLaunchOptions ?? string.Empty;
        AutoStatusEnabled = cfg.AutoChangeStatusEnabled;
        AutoStatusAloneTarget = string.IsNullOrWhiteSpace(cfg.AutoChangeStatusAlone) ? "join me" : cfg.AutoChangeStatusAlone;
        AutoStatusPlayerThreshold = Math.Clamp(cfg.AutoChangeStatusPlayerThreshold <= 0 ? 8 : cfg.AutoChangeStatusPlayerThreshold, 1, 80);
        SyncNumericText(ref _autoStatusPlayerThresholdText, AutoStatusPlayerThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture), nameof(AutoStatusPlayerThresholdText));
        AutoStatusBusyTarget = string.IsNullOrWhiteSpace(cfg.AutoChangeStatusBusyTarget) ? "ask me" : cfg.AutoChangeStatusBusyTarget;
    }

    [RelayCommand]
    public async Task OpenToolByKeyAsync(string? toolKey)
    {
        if (string.IsNullOrWhiteSpace(toolKey)) return;
        string key = toolKey.Trim().ToLowerInvariant();
        if (key == "osc_chat" || key == "chat-translator")
        {
            ActiveToolsTab = "osc_chat";
            await EnsureChatTranslatorLoadedAsync();
            return;
        }
        if (key.StartsWith("export:", StringComparison.Ordinal))
        {
            ActiveExportKind = key["export:".Length..];
            OnPropertyChanged(nameof(ActiveExportKindTitle));
            ActiveToolsTab = "export_center";
            BuildExportPreview();
            return;
        }

        if (key == "free_store_items")
        {
            await OpenFreeStoreItemsCheckedAsync();
            return;
        }
        if (key == "inventory_bundles")
        {
            await OpenInventoryBundlesCheckedAsync();
            return;
        }
        if (key == "verify_2fa")
        {
            if (DialogHost != null)
            {
                try
                {
                    OtpDialogResult otp = await DialogHost.ShowOtpAsync("totp");
                    if (otp.Confirmed && !string.IsNullOrWhiteSpace(otp.Code))
                    {
                        var (ok, _, msg) = await _cloud.VerifyVrchatTwoFactorAsync(_config, otp.Mode, otp.Code, _lifeCts.Token);
                        DialogHost.ShowToast(ok ? "两步验证码校验成功，当前登录态有效" : (string.IsNullOrWhiteSpace(msg) ? "两步验证码校验失败" : msg), !ok);
                    }
                }
                catch (OperationCanceledException) { /* ignore */ }
                catch (Exception ex) { HandleCloudOrGeneralError(ex); }
            }
            return;
        }

        ActiveToolsTab = key;
        switch (key)
        {
            case "gallery":
                await LoadGalleryAsync();
                break;
            case "screenshot_meta":
                InspectLatestScreenshotMetadata();
                break;
            case "group_calendar":
                await LoadGroupCalendarAsync();
                break;
            case "blocked_groups":
                await LoadBlockedGroupsAsync();
                break;
            case "group_invites":
                await LoadGroupInvitesAsync();
                break;
            case "vrchat_config":
                ReloadVrchatConfig();
                break;
            case "launch_options":
                VrchatLaunchOptionsInput = _config.VrchatLaunchOptions ?? string.Empty;
                break;
            case "registry_backup":
                RefreshRegistryBackups();
                break;
            case "auto_status":
                HydrateToolsConfig(_config);
                break;
            case "vrchat_store":
                await LoadVrchatStoreAsync();
                break;
            case "purchase_history":
                await LoadPurchaseHistoryAsync();
                break;
            case "invite_messages":
                await LoadInviteMessagesAsync(ActiveInviteMessageType);
                break;
            case "moderation_reports":
                await LoadModerationReportsAsync();
                break;
            case "info_push":
                await LoadInfoPushesAsync();
                break;
        }
    }

    [RelayCommand]
    public void ClearPublicAvatarSearch()
    {
        PublicAvatarQuery = string.Empty;
        PublicAvatarResults.Clear();
        PublicAvatarPage = 0;
        PublicAvatarStatusText = "输入模型名称、作者名或模型 ID 查询公开模型。";
    }

    [RelayCommand]
    public void BackToToolsHub() => ActiveToolsTab = "hub";

    // --- Public Avatar Search Commands ---
    [RelayCommand]
    public async Task SearchPublicAvatarsAsync()
    {
        if (string.IsNullOrWhiteSpace(PublicAvatarQuery)) return;
        IsLoading = true;
        PublicAvatarStatusText = "正在搜索公开模型库…";
        try
        {
            var rows = await _cloud.SearchPublicAvatarsAsync(_config, PublicAvatarQuery, PublicAvatarSearchType, PublicAvatarPlatform, PublicAvatarPage, _lifeCts.Token);
            PublicAvatarResults.Clear();
            foreach (var r in rows)
            {
                PublicAvatarResults.Add(r);
                if (!string.IsNullOrWhiteSpace(r.ThumbnailUrl))
                {
                    PublicAvatarSearchCard cap = r;
                    _imageCache.LoadInto(cap.ThumbnailUrl, _config, bmp => cap.ThumbnailBitmap = bmp);
                }
            }
            PublicAvatarStatusText = rows.Count > 0 ? $"第 {PublicAvatarPage + 1} 页 · 找到 {rows.Count} 个公开模型" : "未找到匹配的公开模型";
        }
        catch (Exception ex)
        {
            PublicAvatarStatusText = $"搜索失败：{ex.Message}";
        }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task PrevPublicAvatarPageAsync()
    {
        if (PublicAvatarPage <= 0) return;
        PublicAvatarPage--;
        await SearchPublicAvatarsAsync();
    }

    [RelayCommand]
    public async Task NextPublicAvatarPageAsync()
    {
        PublicAvatarPage++;
        await SearchPublicAvatarsAsync();
    }

    [RelayCommand]
    public async Task SelectPublicAvatarAsync(PublicAvatarSearchCard? card)
    {
        if (card == null) return;
        try
        {
            bool ok = await _cloud.SelectVrchatAvatarAsync(_config, card.Id, _lifeCts.Token);
            GlobalStatusMessage = ok ? $"已切换为公开模型：{card.Name}" : "切换模型失败（请确认已登录 VRChat）";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    // --- Group Calendar / Blocked Groups / Group Invites Commands ---
    [RelayCommand]
    public async Task LoadGroupCalendarAsync()
    {
        IsLoading = true;
        try
        {
            var rows = await _cloud.FetchGroupCalendarAsync(_config, GroupCalendarFeaturedOnly, _lifeCts.Token);
            GroupCalendarEvents.Clear();
            foreach (var r in rows) GroupCalendarEvents.Add(r);
            GlobalStatusMessage = $"已加载 {rows.Count} 条群组活动日程";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task LoadBlockedGroupsAsync()
    {
        IsLoading = true;
        try
        {
            var rows = await _cloud.FetchMyGroupsByStatusAsync(_config, CurrentUser?.UserId ?? string.Empty, "userblocked", _lifeCts.Token);
            BlockedGroups.Clear();
            foreach (var r in rows) BlockedGroups.Add(r);
            GlobalStatusMessage = $"已加载 {rows.Count} 个已屏蔽群组";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task UnblockGroupAsync(GroupStatusRowItem? row)
    {
        if (row == null || CurrentUser == null) return;
        try
        {
            if (await _cloud.UnblockOrDeclineGroupAsync(_config, row.GroupId, CurrentUser.UserId, _lifeCts.Token))
            {
                BlockedGroups.Remove(row);
                GlobalStatusMessage = $"已解除屏蔽群组：{row.Name}";
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public async Task LoadGroupInvitesAsync()
    {
        IsLoading = true;
        try
        {
            var rows = await _cloud.FetchMyGroupsByStatusAsync(_config, CurrentUser?.UserId ?? string.Empty, "invited", _lifeCts.Token);
            GroupInvites.Clear();
            foreach (var r in rows) GroupInvites.Add(r);
            GlobalStatusMessage = $"已加载 {rows.Count} 条群组邀请";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task AcceptGroupInviteAsync(GroupStatusRowItem? row)
    {
        if (row == null) return;
        try
        {
            if (await _cloud.JoinGroupAsync(_config, row.GroupId, _lifeCts.Token))
            {
                GroupInvites.Remove(row);
                GlobalStatusMessage = $"已加入群组：{row.Name}";
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public async Task DeclineGroupInviteAsync(GroupStatusRowItem? row)
    {
        if (row == null || CurrentUser == null) return;
        try
        {
            if (await _cloud.UnblockOrDeclineGroupAsync(_config, row.GroupId, CurrentUser.UserId, _lifeCts.Token))
            {
                GroupInvites.Remove(row);
                GlobalStatusMessage = $"已拒绝群组邀请：{row.Name}";
            }
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    // --- VRChat Config / Launch Options / Registry Backup / Auto-Status Commands ---
    [RelayCommand]
    public void ReloadVrchatConfig()
    {
        var (_, path, json) = _nativeEngine.ReadVrchatConfigJson();
        VrchatConfigPath = path;
        VrchatConfigJsonText = json;
    }

    [RelayCommand]
    public void SaveVrchatConfig()
    {
        var (_, msg) = _nativeEngine.SaveVrchatConfigJson(VrchatConfigJsonText);
        GlobalStatusMessage = msg;
    }

    [RelayCommand]
    public void AppendLaunchOptionPreset(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset)) return;
        string current = (VrchatLaunchOptionsInput ?? string.Empty).Trim();
        if (!current.Contains(preset, StringComparison.OrdinalIgnoreCase))
        {
            VrchatLaunchOptionsInput = string.IsNullOrEmpty(current) ? preset : $"{current} {preset}";
        }
    }

    [RelayCommand]
    public void SaveLaunchOptions()
    {
        DesktopConfig cfg = _configStore.LoadConfig();
        cfg.VrchatLaunchOptions = (VrchatLaunchOptionsInput ?? string.Empty).Trim();
        _configStore.SaveConfig(cfg);
        _config = cfg;
        GlobalStatusMessage = "已保存 VRChat 启动参数（进房启动时自动生效）";
    }

    [RelayCommand]
    public void RefreshRegistryBackups()
    {
        RegistryBackups.Clear();
        foreach (var rec in _nativeEngine.ListRegistryBackups()) RegistryBackups.Add(rec);
    }

    [RelayCommand]
    public void CreateRegistryBackup()
    {
        var (_, msg) = _nativeEngine.BackupVrchatRegistry();
        RefreshRegistryBackups();
        GlobalStatusMessage = msg;
    }

    [RelayCommand]
    public void RestoreRegistryBackup(RegistryBackupRecord? rec)
    {
        if (rec == null) return;
        var (_, msg) = _nativeEngine.RestoreVrchatRegistry(rec.FilePath);
        GlobalStatusMessage = msg;
    }

    [RelayCommand]
    public void SaveAutoStatusRules()
    {
        CommitAutoStatusPlayerThresholdText();
        DesktopConfig cfg = _configStore.LoadConfig();
        cfg.AutoChangeStatusEnabled = AutoStatusEnabled;
        cfg.AutoChangeStatusAlone = AutoStatusAloneTarget;
        cfg.AutoChangeStatusPlayerThreshold = Math.Clamp(AutoStatusPlayerThreshold, 1, 80);
        cfg.AutoChangeStatusBusyTarget = AutoStatusBusyTarget;
        _configStore.SaveConfig(cfg);
        _config = cfg;
        GlobalStatusMessage = AutoStatusEnabled
            ? $"已启用自动状态规则（独处→{AutoStatusAloneTarget} / 满{AutoStatusPlayerThreshold}人→{AutoStatusBusyTarget}）"
            : "已关闭自动切换状态规则";
    }

    // --- VRChat Store & Purchase History Commands ---
    [RelayCommand]
    public async Task LoadVrchatStoreAsync()
    {
        IsLoading = true;
        try
        {
            var (credits, items) = await _cloud.FetchVrchatStoreAsync(_config, CurrentUser?.UserId ?? string.Empty, _lifeCts.Token);
            VrchatCreditsBalance = credits;
            StoreListings.Clear();
            foreach (var it in items) StoreListings.Add(it);
            RebuildFilteredStoreListings();
            GlobalStatusMessage = $"VRChat 商店已加载 {items.Count} 件商品（余额 {credits:N0} VRC+）";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task LoadPurchaseHistoryAsync()
    {
        IsLoading = true;
        try
        {
            var rows = await _cloud.FetchPurchaseHistoryAsync(_config, CurrentUser?.UserId ?? string.Empty, _lifeCts.Token);
            PurchaseHistoryItems.Clear();
            foreach (var r in rows) PurchaseHistoryItems.Add(r);
            GlobalStatusMessage = $"已加载 {rows.Count} 条购买交易记录";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    // --- Invite Messages / Moderation Reports / Info Push Commands ---
    [RelayCommand]
    public async Task LoadInviteMessagesAsync(string? messageType)
    {
        string type = string.IsNullOrWhiteSpace(messageType) ? ActiveInviteMessageType : messageType;
        ActiveInviteMessageType = type;
        IsLoading = true;
        try
        {
            var rows = await _cloud.FetchInviteMessagesAsync(_config, CurrentUser?.UserId ?? string.Empty, type, _lifeCts.Token);
            InviteMessageSlots.Clear();
            foreach (var r in rows) InviteMessageSlots.Add(r);
            GlobalStatusMessage = $"已加载 {rows.Count} 条「{type}」模板消息";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task SaveInviteMessageSlotAsync(InviteMessageSlotItem? slot)
    {
        if (slot == null || CurrentUser == null) return;
        try
        {
            bool ok = await _cloud.UpdateInviteMessageAsync(_config, CurrentUser.UserId, slot.MessageType, slot.Slot, slot.Message, _lifeCts.Token);
            GlobalStatusMessage = ok ? $"已更新模板 #{slot.Slot}" : "更新模板失败（可能处于 VRChat 60 分钟冷却中或未登录）";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
    }

    [RelayCommand]
    public async Task LoadModerationReportsAsync()
    {
        IsLoading = true;
        try
        {
            var rows = await _cloud.FetchModerationReportsAsync(_config, _lifeCts.Token);
            ModerationReports.Clear();
            foreach (var r in rows) ModerationReports.Add(r);
            GlobalStatusMessage = $"已加载 {rows.Count} 条举报与审核记录";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    public async Task LoadInfoPushesAsync()
    {
        IsLoading = true;
        try
        {
            var rows = await _cloud.FetchInfoPushesAsync(_config, _lifeCts.Token);
            InfoPushItems.Clear();
            foreach (var r in rows) InfoPushItems.Add(r);
            GlobalStatusMessage = $"已加载 {rows.Count} 条 VRChat 官方公告推送";
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsLoading = false; }
    }

    // --- Unified Export Center (Discord Names / Notes / Friends List / Own Avatars) ---
    [RelayCommand]
    public void BuildExportPreview()
    {
        var sb = new StringBuilder();
        DiscordNameMatches.Clear();
        switch (ActiveExportKind)
        {
            case "discord":
                sb.AppendLine("DisplayName,UserId,DiscordHandle,Source");
                foreach (FriendItem f in AllFriends)
                {
                    Match m = DiscordHandleRegex.Match(f.Bio ?? string.Empty);
                    string source = "Bio";
                    if (!m.Success)
                    {
                        m = DiscordHandleRegex.Match(f.Memo ?? string.Empty);
                        source = "Memo";
                    }
                    if (!m.Success)
                    {
                        m = DiscordHandleRegex.Match(f.StatusDescription ?? string.Empty);
                        source = "Status";
                    }
                    if (m.Success)
                    {
                        string handle = m.Groups[1].Value.Trim();
                        DiscordNameMatches.Add(new DiscordNameMatchItem { UserId = f.UserId, DisplayName = f.DisplayName, DiscordHandle = handle, SourceField = source });
                        sb.AppendLine($"{CsvEscape(f.DisplayName)},{CsvEscape(f.UserId)},{CsvEscape(handle)},{source}");
                    }
                }
                if (DiscordNameMatches.Count == 0)
                {
                    sb.AppendLine("# 未在好友简介/备注中匹配到 Discord 账号（同步完整好友资料后点击重新生成）");
                }
                break;

            case "notes":
                sb.AppendLine("UserId,DisplayName,Memo");
                foreach (FriendItem f in AllFriends.Where(x => !string.IsNullOrWhiteSpace(x.Memo)))
                {
                    sb.AppendLine($"{CsvEscape(f.UserId)},{CsvEscape(f.DisplayName)},{CsvEscape(f.Memo)}");
                }
                break;

            case "avatars":
                sb.AppendLine("AvatarId,Name,ReleaseStatus,Platform");
                foreach (AvatarCardItem a in MyAvatars)
                {
                    sb.AppendLine($"{CsvEscape(a.Id)},{CsvEscape(a.Name)},{CsvEscape(a.ReleaseStatus)},{CsvEscape(a.PlatformsLabel)}");
                }
                break;

            default:
                sb.AppendLine("UserId,DisplayName,TrustRank,Status,Location,Favorite,Memo");
                foreach (FriendItem f in AllFriends)
                {
                    sb.AppendLine($"{CsvEscape(f.UserId)},{CsvEscape(f.DisplayName)},{CsvEscape(f.TrustRank)},{CsvEscape(f.Status)},{CsvEscape(f.LocationDisplay)},{f.IsFavorite},{CsvEscape(f.Memo)}");
                }
                break;
        }
        ExportPreviewText = sb.ToString();
    }

    [RelayCommand]
    public void SaveActiveExportFile()
    {
        try
        {
            BuildExportPreview();
            string fileName = $"vrcxd-export-{ActiveExportKind}-{DateTime.Now:yyyyMMdd-HHmmss}.csv";
            string path = Path.Combine(_configStore.DataDirectory, fileName);
            Directory.CreateDirectory(_configStore.DataDirectory);
            File.WriteAllText(path, ExportPreviewText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            GlobalStatusMessage = $"已导出至：{path}";
        }
        catch (Exception ex)
        {
            HandleCloudOrGeneralError(ex);
        }
    }

    private static string CsvEscape(string? s) => Batch1ImageProcessor.EscapeCsvCell(s);
}
