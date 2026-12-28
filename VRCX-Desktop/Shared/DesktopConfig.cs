using System;
using System.Globalization;
using Newtonsoft.Json;
using VRCX.Agent.Core;

namespace VRCX.Desktop.Shared;

public static class DesktopSyncModes
{
    public const string OnOpen = "on_open";
    public const string BackgroundAutoStart = "background_autostart";

    public static string Normalize(string? raw)
    {
        if (string.Equals(raw?.Trim(), BackgroundAutoStart, StringComparison.OrdinalIgnoreCase))
        {
            return BackgroundAutoStart;
        }
        return OnOpen;
    }
}

public static class DesktopCloudAuthModes
{
    public const string SyncKey = "sync_key";
    public const string Passcode = "passcode";

    public static string Normalize(string? raw)
    {
        if (string.Equals(raw?.Trim(), Passcode, StringComparison.OrdinalIgnoreCase))
        {
            return Passcode;
        }
        return SyncKey;
    }
}

/// <summary>
/// Persisted configuration shared by `VRCX.Desktop` (pure native Avalonia Windows app)
/// and `VRCX.SyncPlugin` (ultra-lightweight background sync plugin).
/// Encrypted at rest via Windows DPAPI.
/// </summary>
public sealed class DesktopConfig
{
    public string CloudUrl { get; set; } = string.Empty;
    public string SyncSecret { get; set; } = string.Empty;
    public string CloudAuthMode { get; set; } = DesktopCloudAuthModes.SyncKey;
    public string CloudSessionCookie { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>
    /// Sync mode:
    /// - `on_open`: sync only while VRCX.Desktop is open; stops plugin cleanly on close.
    /// - `background_autostart`: register VRCX.SyncPlugin for Windows startup and keep syncing even when desktop is closed.
    /// </summary>
    public string SyncMode { get; set; } = DesktopSyncModes.OnOpen;

    public bool ProxyEnabled { get; set; }
    public string ProxyAddress { get; set; } = string.Empty;

    /// <summary>True = Desktop executes VRChat API directly from this PC (residential IP / local proxy) and syncs cookies with Cloud. Defaults to false (1:1 Web parity via Cloud Worker `/api/vrc/execute` so existing cloud VRChat sessions and DB_CACHE are reused immediately without proxy/IP-mismatch failures).</summary>
    public bool LocalDirectVrcApi { get; set; } = false;

    /// <summary>True = Closing the main window hides to system tray for instant reopen; false = full window teardown.</summary>
    public bool MinimizeToTrayOnClose { get; set; }

    /// <summary>True = Automatically write VRCX JSON PNG metadata when local VRChat screenshots are captured.</summary>
    public bool WritePngMetadata { get; set; } = true;

    /// <summary>True = Built-in SyncPlugin also uploads captured VRChat screenshots to Cloud Gallery (zero ImageSharp).</summary>
    public bool AutoUploadScreenshots { get; set; } = false;

    /// <summary>True = Enable local native Discord Rich Presence directly from VRCX.Desktop.</summary>
    public bool DiscordRpcEnabled { get; set; } = true;

    /// <summary>UI Theme mode matching Web UI: system | light | dark | midnight | lookbook | archive.</summary>
    public string ThemeMode { get; set; } = "dark";

    /// <summary>Accent / editorial background palette: default | blue | green | orange | red | rose | violet | yellow.</summary>
    public string ThemeColor { get; set; } = "default";

    /// <summary>Editorial theme brightness percentage (50–100).</summary>
    public int ThemeBrightness { get; set; } = 100;

    /// <summary>Explicit UI locale (empty = auto-follow Windows OS UI culture: zh-CN / zh-TW / en / ja / ko).</summary>
    public string Language { get; set; } = string.Empty;

    public int SyncIntervalSeconds { get; set; } = AgentConfig.DefaultSyncIntervalSeconds;
    public int WebSyncIntervalSeconds { get; set; } = 300;
    public bool IsStandaloneServer { get; set; }
    public string VrChatLogDirectory { get; set; } = string.Empty;

    /// <summary>Custom VRChat launch options (e.g. --fps=90 --enable-debug-gui) appended on desktop launches.</summary>
    public string VrchatLaunchOptions { get; set; } = string.Empty;

    /// <summary>Auto-change VRChat status rule configuration (1:1 Web AutoChangeStatusDialog).</summary>
    public bool AutoChangeStatusEnabled { get; set; }
    public string AutoChangeStatusAlone { get; set; } = "join me";
    public int AutoChangeStatusPlayerThreshold { get; set; } = 8;
    public string AutoChangeStatusBusyTarget { get; set; } = "ask me";

    /// <summary>Sidebar, notification, OSC translator & UI preferences persisted cleanly across launches.</summary>
    public bool SidebarGroupByInstance { get; set; } = true;
    public bool SidebarSplitFavoriteFriends { get; set; } = true;
    public bool SidebarHideFriendsInSameInstance { get; set; } = true;
    public bool SidebarSameInstanceAboveFavorites { get; set; } = true;
    public bool SidebarShowOfflineFriends { get; set; } = true;
    public bool FriendLogHideUnfriends { get; set; }
    public bool NotifyDesktopEnabled { get; set; } = true;
    public bool NotifyFriendOnline { get; set; } = true;
    public bool NotifyFriendRequests { get; set; } = true;
    public bool NotifySoundEnabled { get; set; } = true;
    public string OscDisplayFormat { get; set; } = "both"; // both | translated_only | source_first
    public bool OscPlaySfx { get; set; } = true;
    public string OscTranslationProvider { get; set; } = "workers-ai"; // workers-ai | none
    public int OscSendPort { get; set; } = 9000;
    /// <summary>
    /// Desktop-local OSC chat send routing preference:
    /// "" = Auto (direct loopback 127.0.0.1 when local VRChat/local device is selected, cloud relay for remote PCs);
    /// "__local__" = Always direct loopback UDP to 127.0.0.1:{OscSendPort} (never overwrites cloud targetDeviceId);
    /// "<deviceId>" = Specific target PC (local ID uses loopback UDP; remote ID uses Cloud Worker relay).
    /// </summary>
    public string OscSendTargetOverride { get; set; } = string.Empty;
    public bool Use24HourClock { get; set; } = true;
    public bool DiscordHidePrivateWorld { get; set; }
    public string TableDensity { get; set; } = "comfortable"; // standard (舒适) | comfortable (标准) | compact (紧凑)
    public int FeedTablePageSize { get; set; } = 20;
    public int GameLogTablePageSize { get; set; } = 20;
    public string GameLogViewMode { get; set; } = "table"; // table (1:1 Web default) | sessions
    public bool FriendsLocationShowSameInstance { get; set; }
    public bool FriendsLocationShowCosmetics { get; set; } = true;
    public double FriendsLocationCardScale { get; set; } = 100;
    public double FriendsLocationCardSpacing { get; set; } = 100;
    public int InstanceActivityBarWidth { get; set; } = 25;
    public bool InstanceActivityDetailVisible { get; set; } = true;
    public bool InstanceActivitySoloInstanceVisible { get; set; } = true;
    public bool InstanceActivityNoFriendInstanceVisible { get; set; } = true;
    public string HiddenNavKeysJson { get; set; } = string.Empty;
    public string SavedVrchatCredentialsJson { get; set; } = string.Empty;
    public string LocalFavoriteGroupsJson { get; set; } = string.Empty;
    public string IgnoredFreeStoreListingIdsJson { get; set; } = string.Empty;
    public string IgnoredInventoryBundleIdsJson { get; set; } = string.Empty;
    public bool SuppressFreeStoreItemsPrompt { get; set; }
    public bool SuppressInventoryBundlesPrompt { get; set; }

    [JsonIgnore]
    public string EffectiveCloudAuthMode => DesktopCloudAuthModes.Normalize(CloudAuthMode);

    [JsonIgnore]
    public bool HasSyncKey =>
        !string.IsNullOrWhiteSpace(SyncSecret) &&
        HmacSigner.IsValidSyncSecret(SyncSecret);

    [JsonIgnore]
    public bool CanRunSyncKey =>
        EffectiveCloudAuthMode == DesktopCloudAuthModes.SyncKey &&
        HasSyncKey;

    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(CloudUrl) &&
        (EffectiveCloudAuthMode == DesktopCloudAuthModes.Passcode
            ? !string.IsNullOrWhiteSpace(CloudSessionCookie)
            : HasSyncKey);

    [JsonIgnore]
    public string EffectiveSyncMode => DesktopSyncModes.Normalize(SyncMode);

    public string ResolveEffectiveLanguage()
    {
        if (!string.IsNullOrWhiteSpace(Language))
        {
            return Language.Trim();
        }
        string ui = CultureInfo.CurrentUICulture.Name;
        if (ui.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase) ||
            ui.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase) ||
            ui.StartsWith("zh-MO", StringComparison.OrdinalIgnoreCase) ||
            ui.Contains("Hant", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-TW";
        }
        if (ui.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-CN";
        }
        if (ui.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
        {
            return "ja";
        }
        if (ui.StartsWith("ko", StringComparison.OrdinalIgnoreCase))
        {
            return "ko";
        }
        return "en";
    }

    public string EnsureDeviceId()
    {
        if (!string.IsNullOrWhiteSpace(DeviceId) && HmacSigner.IsValidSyncSecret(DeviceId))
        {
            return DeviceId.Trim();
        }
        string seed = $"desktop:{Environment.MachineName}:{Environment.UserName}";
        DeviceId = "desk-" + HmacSigner.Sha256Hex(seed).Substring(0, 12);
        return DeviceId;
    }

    public AgentConfig ToAgentConfig()
    {
        return new AgentConfig
        {
            CloudUrl = CloudUrl.Trim(),
            SyncSecret = SyncSecret.Trim(),
            DeviceId = EnsureDeviceId(),
            DeviceName = DeviceName.Trim(),
            SyncIntervalSeconds = IsStandaloneServer ? 0 : Math.Clamp(SyncIntervalSeconds <= 0 ? 60 : SyncIntervalSeconds, 30, 3600),
            IsStandaloneServer = IsStandaloneServer,
            ProxyEnabled = ProxyEnabled,
            ProxyAddress = ProxyAddress.Trim(),
            AutoUploadScreenshots = AutoUploadScreenshots,
            AutoLaunchAppsEnabled = false,
            WritePngMetadata = WritePngMetadata,
            OscSendPort = Math.Clamp(OscSendPort <= 0 ? 9000 : OscSendPort, 1024, 65535),
            VrChatLogDirectory = VrChatLogDirectory.Trim()
        };
    }

    public DesktopConfig Clone() => new()
    {
        CloudUrl = CloudUrl,
        SyncSecret = SyncSecret,
        CloudAuthMode = CloudAuthMode,
        CloudSessionCookie = CloudSessionCookie,
        DeviceId = DeviceId,
        DeviceName = DeviceName,
        SyncMode = SyncMode,
        ProxyEnabled = ProxyEnabled,
        ProxyAddress = ProxyAddress,
        LocalDirectVrcApi = LocalDirectVrcApi,
        MinimizeToTrayOnClose = MinimizeToTrayOnClose,
        WritePngMetadata = WritePngMetadata,
        AutoUploadScreenshots = AutoUploadScreenshots,
        DiscordRpcEnabled = DiscordRpcEnabled,
        ThemeMode = ThemeMode,
        ThemeColor = ThemeColor,
        ThemeBrightness = Math.Clamp(ThemeBrightness, 50, 100),
        Language = Language,
        SyncIntervalSeconds = SyncIntervalSeconds,
        WebSyncIntervalSeconds = WebSyncIntervalSeconds,
        IsStandaloneServer = IsStandaloneServer,
        VrChatLogDirectory = VrChatLogDirectory,
        VrchatLaunchOptions = VrchatLaunchOptions,
        AutoChangeStatusEnabled = AutoChangeStatusEnabled,
        AutoChangeStatusAlone = AutoChangeStatusAlone,
        AutoChangeStatusPlayerThreshold = AutoChangeStatusPlayerThreshold,
        AutoChangeStatusBusyTarget = AutoChangeStatusBusyTarget,
        SidebarGroupByInstance = SidebarGroupByInstance,
        SidebarSplitFavoriteFriends = SidebarSplitFavoriteFriends,
        SidebarHideFriendsInSameInstance = SidebarHideFriendsInSameInstance,
        SidebarSameInstanceAboveFavorites = SidebarSameInstanceAboveFavorites,
        SidebarShowOfflineFriends = SidebarShowOfflineFriends,
        FriendLogHideUnfriends = FriendLogHideUnfriends,
        NotifyDesktopEnabled = NotifyDesktopEnabled,
        NotifyFriendOnline = NotifyFriendOnline,
        NotifyFriendRequests = NotifyFriendRequests,
        NotifySoundEnabled = NotifySoundEnabled,
        OscDisplayFormat = OscDisplayFormat,
        OscPlaySfx = OscPlaySfx,
        OscTranslationProvider = OscTranslationProvider,
        OscSendPort = Math.Clamp(OscSendPort <= 0 ? 9000 : OscSendPort, 1024, 65535),
        OscSendTargetOverride = (OscSendTargetOverride ?? string.Empty).Trim(),
        Use24HourClock = Use24HourClock,
        DiscordHidePrivateWorld = DiscordHidePrivateWorld,
        TableDensity = TableDensity,
        FeedTablePageSize = FeedTablePageSize is 10 or 15 or 20 or 25 or 50 or 100 ? FeedTablePageSize : 20,
        GameLogTablePageSize = GameLogTablePageSize is 10 or 15 or 20 or 25 or 50 or 100 ? GameLogTablePageSize : 20,
        GameLogViewMode = string.Equals(GameLogViewMode, "sessions", StringComparison.OrdinalIgnoreCase) ? "sessions" : "table",
        FriendsLocationShowSameInstance = FriendsLocationShowSameInstance,
        FriendsLocationShowCosmetics = FriendsLocationShowCosmetics,
        FriendsLocationCardScale = Math.Clamp(FriendsLocationCardScale <= 0 ? 100 : FriendsLocationCardScale, 60, 100),
        FriendsLocationCardSpacing = Math.Clamp(FriendsLocationCardSpacing <= 0 ? 100 : FriendsLocationCardSpacing, 25, 100),
        InstanceActivityBarWidth = Math.Clamp(InstanceActivityBarWidth <= 0 ? 25 : InstanceActivityBarWidth, 1, 50),
        InstanceActivityDetailVisible = InstanceActivityDetailVisible,
        InstanceActivitySoloInstanceVisible = InstanceActivitySoloInstanceVisible,
        InstanceActivityNoFriendInstanceVisible = InstanceActivityNoFriendInstanceVisible,
        HiddenNavKeysJson = HiddenNavKeysJson,
        SavedVrchatCredentialsJson = SavedVrchatCredentialsJson,
        LocalFavoriteGroupsJson = LocalFavoriteGroupsJson,
        IgnoredFreeStoreListingIdsJson = IgnoredFreeStoreListingIdsJson,
        IgnoredInventoryBundleIdsJson = IgnoredInventoryBundleIdsJson,
        SuppressFreeStoreItemsPrompt = SuppressFreeStoreItemsPrompt,
        SuppressInventoryBundlesPrompt = SuppressInventoryBundlesPrompt
    };

    /// <summary>
    /// Validates user-entered Cloud connection parameters once (shared by Gate &amp; ConnectionDialog),
    /// normalizes URL/proxy inputs, enforces sync secret rules, and clears stale session cookies whenever
    /// switching to a different Cloud Origin.
    /// </summary>
    public static bool TryBuildValidatedCandidate(
        DesktopConfig baseConfig,
        string? rawCloudUrl,
        string? rawAuthMode,
        string? rawSyncSecret,
        bool proxyEnabled,
        string? rawProxyAddress,
        string? language,
        out DesktopConfig candidate,
        out string normalizedUrl,
        out string error)
    {
        candidate = baseConfig.Clone();
        error = string.Empty;
        if (!HmacSigner.TryNormalizeCloudUrl(rawCloudUrl, out normalizedUrl))
        {
            error = AgentStrings.InvalidCloudUrlMessage;
            return false;
        }
        if (proxyEnabled)
        {
            var (proxyOk, _, proxyErr) = ProxyHttpClientFactory.NormalizeAndValidateProxyUri(rawProxyAddress ?? string.Empty);
            if (!proxyOk)
            {
                error = proxyErr;
                return false;
            }
        }

        string effectiveMode = DesktopCloudAuthModes.Normalize(rawAuthMode);
        bool sameOrigin = !string.IsNullOrWhiteSpace(baseConfig.CloudUrl) &&
                          HmacSigner.IsSameCloudOrigin(baseConfig.CloudUrl, normalizedUrl);
        if (!sameOrigin)
        {
            // Never leak a stored session cookie from one Cloud Worker origin to another.
            candidate.CloudSessionCookie = string.Empty;
        }

        candidate.CloudUrl = normalizedUrl;
        candidate.CloudAuthMode = effectiveMode;
        candidate.ProxyEnabled = proxyEnabled;
        candidate.ProxyAddress = (rawProxyAddress ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(language))
        {
            candidate.Language = language.Trim();
        }

        if (effectiveMode == DesktopCloudAuthModes.SyncKey)
        {
            string trimmedSecret = (rawSyncSecret ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmedSecret))
            {
                trimmedSecret = baseConfig.SyncSecret;
            }
            if (string.IsNullOrWhiteSpace(trimmedSecret))
            {
                error = "请输入以 vrcx_sync_ 开头的同步密钥。";
                return false;
            }
            bool isSixDigitCode = trimmedSecret.Length == 6;
            for (int i = 0; isSixDigitCode && i < 6; i++)
            {
                if (!char.IsDigit(trimmedSecret[i])) isSixDigitCode = false;
            }
            if (isSixDigitCode)
            {
                error = "请填写云端生成的 vrcx_sync_... 同步密钥，而非 6 位一次性配对码。";
                return false;
            }
            if (!HmacSigner.IsValidSyncSecret(trimmedSecret))
            {
                error = AgentStrings.InvalidSyncSecretMessage;
                return false;
            }
            candidate.SyncSecret = trimmedSecret;
        }
        return true;
    }
}

public sealed class PendingCloudSessionState
{
    private string _originUrl = string.Empty;
    private string _sessionCookie = string.Empty;

    public bool HasSession => !string.IsNullOrWhiteSpace(_originUrl) && !string.IsNullOrWhiteSpace(_sessionCookie);

    public void Store(string? cloudUrl, string? sessionCookie)
    {
        if (string.IsNullOrWhiteSpace(cloudUrl) ||
            string.IsNullOrWhiteSpace(sessionCookie) ||
            !HmacSigner.TryNormalizeCloudUrl(cloudUrl, out string normalized))
        {
            Clear();
            return;
        }
        _originUrl = normalized;
        _sessionCookie = sessionCookie.Trim();
    }

    public bool TryGetForUrl(string? cloudUrl, out string sessionCookie)
    {
        sessionCookie = string.Empty;
        if (!HasSession || string.IsNullOrWhiteSpace(cloudUrl))
        {
            return false;
        }
        if (!HmacSigner.TryNormalizeCloudUrl(cloudUrl, out string normalized))
        {
            return false;
        }
        if (!HmacSigner.IsSameCloudOrigin(_originUrl, normalized))
        {
            return false;
        }
        sessionCookie = _sessionCookie;
        return true;
    }

    public bool IsSameOrigin(string? cloudUrl)
    {
        if (!HasSession || string.IsNullOrWhiteSpace(cloudUrl)) return false;
        return HmacSigner.TryNormalizeCloudUrl(cloudUrl, out string normalized) &&
               HmacSigner.IsSameCloudOrigin(_originUrl, normalized);
    }

    public void Clear()
    {
        _originUrl = string.Empty;
        _sessionCookie = string.Empty;
    }
}

public sealed class SyncPluginRuntimeStatus
{
    public int Pid { get; set; }
    public string Mode { get; set; } = DesktopSyncModes.OnOpen;
    public bool Running { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string LastUploadAt { get; set; } = string.Empty;
    public string LastGameLogUploadAt { get; set; } = string.Empty;
    public long TotalUploadedEvents { get; set; }
    public string LastPullAt { get; set; } = string.Empty;
    public string LastRssSyncedAt { get; set; } = string.Empty;
    public int LastUploadBatches { get; set; }
    public int LastUploadedEvents { get; set; }
    public int RssCachedChunks { get; set; }
    public int SyncIntervalSeconds { get; set; } = AgentConfig.DefaultSyncIntervalSeconds;
    public int WebSyncIntervalSeconds { get; set; } = 300;
    public string DeviceName { get; set; } = string.Empty;
    public bool VrcRunning { get; set; }
    public bool SteamVrRunning { get; set; }
    public long CacheSizeBytes { get; set; }
    public bool OscEnabled { get; set; } = true;
    public bool OscRealtimeConnected { get; set; }
    public bool OscListening { get; set; }
    public int OscSendPort { get; set; } = OscProtocol.DefaultVrChatOscSendPort;
    public int OscListenPort { get; set; } = OscProtocol.DefaultOscRelayListenPort;
    public string OscListenError { get; set; } = string.Empty;
    public bool YieldingToStandaloneAgent { get; set; }
    public int ScreenshotsUploaded { get; set; }
    public string LastError { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}
